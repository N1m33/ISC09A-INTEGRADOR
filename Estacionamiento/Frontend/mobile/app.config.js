/**
 * Configuración dinámica de Expo (extiende app.json).
 *
 * Variables (se leen al compilar / al hacer `npx expo start`):
 *   EXPO_PUBLIC_API_URL   URL del backend, terminada en /api
 *                         Azure:  https://<tu-app>.azurewebsites.net/api
 *                         LAN:    http://192.168.x.x:5000/api
 *   ALLOW_HTTP=true       Permite HTTP sin cifrar en Android (solo pruebas con la laptop).
 *                         Las builds de Azure (HTTPS) no lo necesitan.
 */
module.exports = ({ config }) => {
  const allowHttp = process.env.ALLOW_HTTP === 'true';

  return {
    ...config,
    plugins: [
      ...(config.plugins || []),
      'expo-dev-client',
      [
        'expo-build-properties',
        {
          android: { usesCleartextTraffic: allowHttp },
          ios: allowHttp ? { networkInspector: true } : {},
        },
      ],
    ],
    extra: {
      ...(config.extra || {}),
      apiUrl: process.env.EXPO_PUBLIC_API_URL || null,
    },
  };
};
