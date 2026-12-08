# AeroPark: app móvil conectada a Azure

Rama: `estacionamiento/movil-azure` (sale de `estacionamiento/develop`).

## Qué cambió

| Parte | Cambio |
|---|---|
| App | `src/services/apiClient.ts` es el único cliente HTTP. Usa `EXPO_PUBLIC_API_URL`, tiene timeout de 10 s y manda `Authorization: Bearer <JWT>`. Si recibe 401 cierra la sesión. Ya no queda ningún `localhost` en las pantallas. |
| App | Login real con JWT guardado en `expo-secure-store`. El "modo demo" sin backend solo funciona con `EXPO_PUBLIC_DEMO_MODE=true` y sin conexión. La huella o Face ID solo desbloquean una sesión real ya guardada. |
| App | En Android/iOS la sirena de emergencia usa vibración (Web Audio solo existe en web). |
| App | `app.config.js`, `eas.json` (perfiles `development`, `lan`, `preview`, `production`), `.env.example`, `expo-dev-client` y `expo-build-properties`. |
| Backend | `Security/JwtAuth.cs`: JWT HS256 sin paquetes extra. `/auth/login` y `/auth/register` devuelven un JWT real y existe `GET /auth/me`. |
| Backend | Permisos: `/vehicles` y `/bookings` (crear y `/my`) requieren sesión, y el `customerId` sale del token. `/admin/*` requiere rol ADMIN. `/access/*`, `/bays/{id}/toggle` y `/azure/*` (excepto `status`) aceptan un admin o la Raspberry con el encabezado `X-Device-Key`. |
| Backend | `/health`, CORS configurable (`Cors__AllowedOrigins`) y `scripts/deploy-azure.ps1`. |
| Edge | `simulated_raspberry.py` lee `BACKEND_URL` y `EDGE_DEVICE_KEY` de variables de entorno. |

Usuarios de prueba (memoria del backend): `laura@aeropark.mx` y `admin@aeropark.mx`, contraseña `AeroPark2026!`.

> Si existe `ConnectionStrings__Sql`, el backend guarda los datos en Azure SQL (`SqlParkingStore`). Si no, los guarda en memoria y se borran al reiniciar.

## 1. Compilar y probar el backend en la laptop

```powershell
cd Estacionamiento\Backend
dotnet build
cd EstacionamientoInteligente.API
dotnet run --urls "http://0.0.0.0:5000"
```

En otra terminal:

```powershell
Invoke-RestMethod http://localhost:5000/health
$t = (Invoke-RestMethod http://localhost:5000/api/v1/auth/login -Method Post -ContentType application/json -Body '{"email":"laura@aeropark.mx","password":"AeroPark2026!"}').token
Invoke-RestMethod http://localhost:5000/api/v1/vehicles -Headers @{ Authorization = "Bearer $t" }
```

Sin el encabezado `Authorization`, `/api/v1/vehicles` debe responder 401.

## 2. Backend en Azure (gratis)

Recursos en el grupo `nube9no` (suscripción Azure for Students), todos en opciones gratuitas:

| Recurso | Nombre | Notas |
|---|---|---|
| Azure SQL (oferta gratis) | servidor `estacionamientosql`, base **`aeropark`** | Gratis cada mes: 100,000 vCore-segundos y 32 GB. Si se agota, **se pausa** en lugar de cobrar. Tablas en el esquema `aeropark`, más una copia de `dbo.cajones` y `dbo.historial_asignaciones`. |
| Container Apps (consumo) | entorno `env-aeropark-c`, app **`aeropark-backend`** | Se apaga sola (0 réplicas) cuando no hay tráfico. 0.25 vCPU / 0.5 GiB. Sin Log Analytics, para no generar costo. |
| Imagen | `ghcr.io/<dueño>/aeropark-api:latest` (dueño = `isc09upa` o tu usuario si usas un fork) | La construye GitHub Actions (`.github/workflows/aeropark-backend.yml`). |

**URL del backend:** `https://aeropark-backend.jollyriver-5c3c7d32.centralus.azurecontainerapps.io`

- Salud: `/health` y `/api/health/db`. La segunda prueba la base; la primera vez puede tardar ~1 min si la base estaba en pausa.
- El backend entra a SQL con un **usuario de base de datos con contraseña** (`aeropark_app`). La cadena de conexión está guardada como secreto en Container Apps (`sql-conn`), nunca en el repo.
- Para IoT Hub usa la cadena de la política `service` (secreto `iot-service`) y para ver las fotos un SAS de solo lectura del contenedor (secreto `fotos-sas`, vence en 1 año).
- Motivo: Azure creó el entorno como *Container Apps Express* (preview), que no deja actualizar apps con identidad administrada.
- Al arrancar, el backend crea las tablas que falten y siembra los usuarios demo.
- No se usa App Service: Azure for Students tiene cuota 0 para el plan F1. `scripts/deploy-azure.ps1` queda solo como referencia.

Para cambiar a una imagen nueva (Cloud Shell del portal):

```bash
az containerapp update -g nube9no -n aeropark-backend --image ghcr.io/<dueño>/aeropark-api:latest
```

> Para no salirse de lo gratis: el plan de consumo regala cada mes 180,000 vCPU-segundos y 360,000 GiB-segundos. Si la Raspberry manda datos cada 2–3 s las 24 horas, la app nunca se apaga y se pasa del regalo (unos US$14 al mes con 0.25 vCPU). Enciende la Raspberry solo en pruebas o demos, o haz que mande el estado solo cuando cambie.

## 3. Raspberry Pi → Azure IoT Hub

```
Raspberry (smart_parking.py + iot_conexion.py)
   │  estado de cajones (solo si cambia + latido cada 60 s), eventos, accesos, fotos (file upload)
   ▼
Azure IoT Hub F1 (gratis, 8,000 mensajes/día) ──► Event Grid ──► backend /api/v1/iot/eventgrid ──► Azure SQL
   ▲                                                                     │
   └─────────── direct method "comando" (ABRIR/CERRAR/EMERGENCIA/DESARMAR) ◄┘  (botones de la app)
```

- IoT Hub: `aeropark-iot-isc09` (plan F1), dispositivo `raspberry-estacionamiento`.
- Fotos: se guardan en Blob Storage (contenedor `fotos`) con el *file upload* de IoT Hub. La app las muestra con `/api/v1/iot/foto`, solo para admin.
- La placa la sigue leyendo la Raspberry con Azure AI Vision (`VISION_ENDPOINT`/`VISION_KEY` en su `config_azure.py`). Si no hay clave, se escribe con el teclado.
- La app consulta `/api/v1/parking/estado`, que trae los cajones libres y ocupados (sensores ultrasónicos) y los autos que están dentro (placa, cajón, hora y foto).

### Configurar la Raspberry (`ssh alejandro@alexviramontes.local`)

```bash
cd ~/estacionamiento            # carpeta donde está smart_parking.py
pip3 install azure-iot-device azure-storage-blob
nano config_azure.py            # pega IOTHUB_DEVICE_CONNECTION_STRING (y VISION_KEY si la usas)
python3 smart_parking.py        # debe decir "IoT Hub: enviando estado, eventos y fotos a Azure."
```

La cadena de conexión del dispositivo se copia del portal: **IoT Hub `aeropark-iot-isc09` → Dispositivos → `raspberry-estacionamiento` → Cadena de conexión principal**. Solo va en la Raspberry. `config_azure.py` está en `.gitignore` y nunca debe subirse al repo; la plantilla que sí se sube es `config_azure.example.py`.

Si `IOTHUB_DEVICE_CONNECTION_STRING` está vacío, `smart_parking.py` usa `app_conexion.py` como antes.

## 4. Probar la app en el celular

La app usa **Expo SDK 51**. La versión actual de Expo Go ya no abre proyectos con ese SDK, así que se usa una **app de desarrollo propia** (equivale a Expo Go, pero de AeroPark):

```powershell
cd Estacionamiento\Frontend\mobile
npm install
npm install -g eas-cli
eas login
eas init                                       # solo la primera vez, enlaza el proyecto
eas build -p android --profile development     # ~15 min; instala el APK que te da
```

Ya con esa app instalada:

- **Contra Azure:** `copy .env.example .env` (deja la URL de Azure) y luego `npx expo start --dev-client`.
- **Contra la laptop:** `cd Estacionamiento; .\start-movil-lan.ps1`.

Escanea el QR con la app AeroPark (dev). Los cambios de código se recargan al momento.

## 5. APK final

```powershell
cd Estacionamiento\Frontend\mobile
eas build -p android --profile preview
```

Este perfil compila con `EXPO_PUBLIC_API_URL` de Azure (HTTPS). Descarga el APK del enlace que te da EAS y ábrelo en el celular (permite "instalar apps desconocidas").

## Pendiente (siguientes pasos)

- Integrar el código que no está en GitHub (`edge/raspberry/`, `/edge`, `/cliente`, `MiEstanciaScreen`, `OperacionPanel`) y protegerlo como se indica arriba.
- Tiempo real: hoy el panel admin hace polling cada 5 s. Siguiente paso: SignalR.
- Notificaciones push de emergencia (Expo Notifications).
