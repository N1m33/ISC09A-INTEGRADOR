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

> El backend guarda los datos en memoria (`InMemoryParkingStore`): en App Service se reinician cada vez que la app se reinicia o se redespliega.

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

## 2. Publicar el backend en Azure App Service

```powershell
winget install -e --id Microsoft.AzureCLI      # solo la primera vez
az login
cd Estacionamiento
Copy-Item Backend\.env.example Backend\.env    # llénalo desde el Portal de Azure (no se sube al repo)
.\scripts\deploy-azure.ps1 -AppName aeropark-isc09
```

- Si el nombre `aeropark-isc09` ya está ocupado, usa otro y cámbialo también en `Frontend/mobile/eas.json`.
- Para volver a subir solo el código: `.\scripts\deploy-azure.ps1 -AppName aeropark-isc09 -SoloCodigo`.
- Para ver los logs: `az webapp log tail -g rg-aeropark -n aeropark-isc09`.
- Prueba: `https://aeropark-isc09.azurewebsites.net/health` y `/api/v1/azure/status`.

## 3. Apuntar la Raspberry a Azure

Obtén la clave de dispositivo (en la laptop):

```powershell
az webapp config appsettings list -g rg-aeropark -n aeropark-isc09 --query "[?name=='Edge__DeviceKey'].value" -o tsv
```

En la Raspberry (`ssh alejandro@alexviramontes.local`), agrega a `~/.bashrc` (o al servicio systemd):

```bash
export BACKEND_URL="https://aeropark-isc09.azurewebsites.net/api/v1"
export EDGE_DEVICE_KEY="<la clave de arriba>"
```

En el código real de la Raspberry (`app_conexion.py`), cada petición al backend debe llevar el encabezado:

```python
headers = {"Content-Type": "application/json", "X-Device-Key": os.environ.get("EDGE_DEVICE_KEY", "")}
```

Mientras `Edge__DeviceKey` no esté configurado en Azure, el backend acepta a la Raspberry sin clave (modo compatibilidad).

### Endpoints `/edge/*` y `/cliente/*`

Si se agregan al `Program.cs` (están en el código que aún no se ha subido), protégelos así:

```csharp
var edgeGroup = app.MapGroup("/api/v1/edge");            // GET estado/accesos/foto: abiertos o .RequireUser()
edgeGroup.MapPost("/estado", ...).RequireAdminOrDevice(); // lo manda la Raspberry
edgeGroup.MapPost("/comando", ...).RequireAdmin();        // solo operación
var clienteGroup = app.MapGroup("/api/v1/cliente").RequireUser();
// y dentro: if (!ctx.IsAdmin() && ctx.CustomerId() != customerId) return Results.Forbid();
```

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
- Persistencia en Azure Tables en lugar de memoria.
