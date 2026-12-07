import { getSecureItem, STORAGE_KEYS } from './secureStore';

/**
 * Cliente HTTP único de AeroPark.
 *
 * La URL del backend se toma de EXPO_PUBLIC_API_URL (se fija al compilar):
 *   - Azure App Service:  https://<tu-app>.azurewebsites.net/api
 *   - Laptop en la red:   http://192.168.x.x:5000/api   (solo desarrollo)
 *
 * Nunca usar 'localhost' desde el celular: ahí 'localhost' es el propio teléfono.
 * Ningún secreto de Azure vive en la app; solo se habla con el backend.
 */
const DEFAULT_URL = 'http://localhost:5000/api';
const DEFAULT_TIMEOUT_MS = 10000;

const trimSlash = (url: string) => url.replace(/\/+$/, '');

export const API_BASE_URL = trimSlash(process.env.EXPO_PUBLIC_API_URL || DEFAULT_URL);

/** Construye la URL absoluta de un endpoint (útil para <Image source={{ uri }} />). */
export const apiUrl = (endpoint: string): string =>
  `${API_BASE_URL}${endpoint.startsWith('/') ? endpoint : `/${endpoint}`}`;

export interface ApiResponse<T> {
  data: T | null;
  error: string | null;
  status: number;
}

export interface RequestOptions extends RequestInit {
  /** Milisegundos antes de abortar la petición (por defecto 10 s). */
  timeoutMs?: number;
  /** Si es false no se envía el token Bearer. */
  auth?: boolean;
}

// Callback opcional para cerrar sesión cuando el backend responde 401.
let unauthorizedHandler: (() => void) | null = null;
export const setUnauthorizedHandler = (handler: (() => void) | null) => {
  unauthorizedHandler = handler;
};

const parseError = async (response: Response): Promise<string> => {
  const text = await response.text().catch(() => '');
  if (!text) return `HTTP ${response.status}`;
  try {
    const json = JSON.parse(text);
    return json.error || json.title || json.message || text;
  } catch {
    return text;
  }
};

export const request = async <T>(
  endpoint: string,
  options: RequestOptions = {}
): Promise<ApiResponse<T>> => {
  const { timeoutMs = DEFAULT_TIMEOUT_MS, auth = true, headers: extraHeaders, ...init } = options;
  const controller = new AbortController();
  const timer = setTimeout(() => controller.abort(), timeoutMs);

  try {
    const headers: Record<string, string> = {
      Accept: 'application/json',
      ...(init.body ? { 'Content-Type': 'application/json' } : {}),
      ...(extraHeaders as Record<string, string>),
    };

    if (auth) {
      const token = await getSecureItem(STORAGE_KEYS.AUTH_TOKEN);
      if (token) headers['Authorization'] = `Bearer ${token}`;
    }

    const response = await fetch(apiUrl(endpoint), {
      ...init,
      headers,
      signal: controller.signal,
    });

    if (response.status === 401 && auth && unauthorizedHandler) {
      unauthorizedHandler();
    }

    if (!response.ok) {
      return { data: null, error: await parseError(response), status: response.status };
    }

    if (response.status === 204) {
      return { data: null, error: null, status: 204 };
    }

    const text = await response.text();
    const data = (text ? JSON.parse(text) : null) as T;
    return { data, error: null, status: response.status };
  } catch (error: any) {
    const aborted = error?.name === 'AbortError';
    return {
      data: null,
      error: aborted
        ? `Tiempo de espera agotado (${timeoutMs / 1000}s) al contactar ${API_BASE_URL}`
        : error?.message || 'Error de red o conexión al servidor',
      status: 0,
    };
  } finally {
    clearTimeout(timer);
  }
};

export const api = {
  get: <T>(endpoint: string, options?: RequestOptions) =>
    request<T>(endpoint, { ...options, method: 'GET' }),
  post: <T>(endpoint: string, body?: unknown, options?: RequestOptions) =>
    request<T>(endpoint, {
      ...options,
      method: 'POST',
      body: body === undefined ? undefined : JSON.stringify(body),
    }),
  del: <T>(endpoint: string, options?: RequestOptions) =>
    request<T>(endpoint, { ...options, method: 'DELETE' }),
};

export default { request, api, apiUrl, API_BASE_URL };
