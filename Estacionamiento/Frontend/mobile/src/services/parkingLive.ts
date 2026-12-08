import { useCallback, useEffect, useRef, useState } from 'react';
import { AppState } from 'react-native';
import { api } from './apiClient';

/** Respuesta de GET /api/v1/parking/estado (datos que manda la Raspberry por IoT Hub). */
export interface CajonEnVivo {
  numero: number;
  nombre: string;
  ocupado: boolean;
  /** Placa (solo visible para admin o si es un vehículo del cliente); "Ocupado" si está oculta. */
  placa: string | null;
  distancia: string;
  desde: string | null;
}

export interface AutoDentro {
  placa: string;
  estado: 'EN_ACCESO' | 'ESTACIONADO' | 'EN_SALIDA' | string;
  espacio: number | null;
  estacionado: boolean;
  horaEntrada: string | null;
  /** Ruta relativa al API para la foto de la placa (solo admin). */
  foto: string | null;
}

export interface EstadoParking {
  total: number;
  libres: number;
  ocupados: number;
  raspberryEnLinea: boolean;
  ultimaSenal: string | null;
  emergencia: boolean;
  motivoEmergencia: string | null;
  plumaEntradaAbierta: boolean;
  plumaSalidaAbierta: boolean;
  cajones: CajonEnVivo[];
  dentro: AutoDentro[];
}

/**
 * Consulta el estado del estacionamiento cada `intervaloMs` mientras la app está en primer plano.
 * En segundo plano deja de consultar (así el backend gratuito puede apagarse solo).
 */
export const useEstadoParking = (intervaloMs = 5000) => {
  const [estado, setEstado] = useState<EstadoParking | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [cargando, setCargando] = useState(true);
  const activo = useRef(true);

  const cargar = useCallback(async () => {
    // La primera consulta del día puede tardar: el backend y la base despiertan.
    const res = await api.get<EstadoParking>('/v1/parking/estado', { timeoutMs: 60000 });
    if (!activo.current) return;
    if (res.data) {
      setEstado(res.data);
      setError(null);
    } else {
      setError(res.error);
    }
    setCargando(false);
  }, []);

  useEffect(() => {
    activo.current = true;
    let timer: ReturnType<typeof setInterval> | null = null;
    const arrancar = () => {
      if (timer) return;
      cargar();
      timer = setInterval(cargar, intervaloMs);
    };
    const detener = () => {
      if (timer) clearInterval(timer);
      timer = null;
    };
    arrancar();
    const sub = AppState.addEventListener('change', (s) => (s === 'active' ? arrancar() : detener()));
    return () => {
      activo.current = false;
      detener();
      sub.remove();
    };
  }, [cargar, intervaloMs]);

  return { estado, error, cargando, recargar: cargar };
};

/** Envía un comando a la Raspberry real (solo admin): ABRIR / CERRAR / EMERGENCIA / DESARMAR. */
export const enviarComandoRaspberry = (
  accion: 'ABRIR' | 'CERRAR' | 'EMERGENCIA' | 'DESARMAR',
  objetivo: 'entrada' | 'salida' = 'entrada'
) => api.post<{ enviado: boolean }>('/v1/iot/comando', { accion, objetivo }, { timeoutMs: 30000 });
