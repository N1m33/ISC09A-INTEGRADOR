import React, { useState } from 'react';
import { View, Text, StyleSheet, Image, TouchableOpacity, ActivityIndicator } from 'react-native';
import { BentoCard } from '@/components/ui/BentoCard';
import { useAuthStore } from '@/store/authStore';
import { apiUrl } from '@/services/apiClient';
import { useEstadoParking, AutoDentro } from '@/services/parkingLive';
import { ApplePalette, Radii } from '@/theme/tokens';

const C = ApplePalette.light;

const formatoPlaca = (p: string) =>
  /^[A-Z]{3}\d{3}[A-Z]$/.test(p) ? `${p.slice(0, 3)}-${p.slice(3, 6)}-${p.slice(6)}` : p;

const hora = (texto: string | null) => (texto ? texto.slice(11, 16) : '—');

const textoEstado: Record<string, string> = {
  EN_ACCESO: 'Entrando',
  ESTACIONADO: 'Estacionado',
  EN_SALIDA: 'Saliendo',
};

const FotoPlaca: React.FC<{ ruta: string }> = ({ ruta }) => {
  const { token } = useAuthStore();
  const [fallo, setFallo] = useState(false);
  if (fallo) return <View style={[styles.foto, styles.fotoVacia]}><Text style={styles.fotoTexto}>Sin foto</Text></View>;
  return (
    <Image
      style={styles.foto}
      resizeMode="cover"
      onError={() => setFallo(true)}
      source={{ uri: apiUrl(ruta), headers: token ? { Authorization: `Bearer ${token}` } : undefined }}
    />
  );
};

const FilaAuto: React.FC<{ auto: AutoDentro; mostrarFoto: boolean }> = ({ auto, mostrarFoto }) => (
  <View style={styles.fila}>
    {mostrarFoto && auto.foto ? <FotoPlaca ruta={auto.foto} /> : null}
    <View style={{ flex: 1 }}>
      <Text style={styles.placa}>{formatoPlaca(auto.placa)}</Text>
      <Text style={styles.detalle}>
        {textoEstado[auto.estado] ?? auto.estado}
        {auto.espacio ? ` · cajón ${auto.espacio}` : ''} · entró {hora(auto.horaEntrada)}
      </Text>
    </View>
  </View>
);

export interface EstadoEnVivoProps {
  /** admin: placas de todos y fotos. cliente: solo disponibilidad y sus propios autos. */
  modo: 'admin' | 'cliente';
}

/**
 * Cajones libres/ocupados (sensores ultrasónicos de la Raspberry) y autos dentro del
 * estacionamiento (placas leídas por la cámara + Azure AI Vision), vía IoT Hub.
 */
export const EstadoEnVivo: React.FC<EstadoEnVivoProps> = ({ modo }) => {
  const { estado, error, cargando, recargar } = useEstadoParking(modo === 'admin' ? 4000 : 8000);

  if (cargando && !estado) {
    return (
      <BentoCard variant="elevated" style={styles.card}>
        <ActivityIndicator color={C.accent} />
        <Text style={styles.detalle}>Conectando con el estacionamiento…</Text>
      </BentoCard>
    );
  }

  if (!estado) {
    return (
      <BentoCard variant="elevated" style={styles.card}>
        <Text style={styles.titulo}>Estacionamiento</Text>
        <Text style={styles.detalle}>No se pudo obtener el estado. {error ?? ''}</Text>
        <TouchableOpacity onPress={recargar} style={styles.boton}>
          <Text style={styles.botonTexto}>Reintentar</Text>
        </TouchableOpacity>
      </BentoCard>
    );
  }

  return (
    <BentoCard variant="elevated" style={styles.card}>
      <View style={styles.encabezado}>
        <Text style={styles.titulo}>Estacionamiento en vivo</Text>
        <View style={styles.enLinea}>
          <View style={[styles.punto, { backgroundColor: estado.raspberryEnLinea ? C.success : C.textTertiary }]} />
          <Text style={styles.detalle}>{estado.raspberryEnLinea ? 'Sensores en línea' : 'Sensores sin señal'}</Text>
        </View>
      </View>

      {estado.emergencia ? (
        <View style={styles.alerta}>
          <Text style={styles.alertaTexto}>
            EMERGENCIA ACTIVA{estado.motivoEmergencia ? `: ${estado.motivoEmergencia}` : ''}
          </Text>
        </View>
      ) : null}

      <Text style={styles.grande}>
        {estado.libres} <Text style={styles.grandeSub}>de {estado.total} cajones libres</Text>
      </Text>

      <View style={styles.cajones}>
        {estado.cajones.map((c) => (
          <View
            key={c.numero}
            style={[styles.cajon, { backgroundColor: c.ocupado ? '#FEE2E2' : '#DCFCE7', borderColor: c.ocupado ? C.destructive : C.success }]}
          >
            <Text style={styles.cajonNumero}>{c.numero}</Text>
            <Text style={[styles.cajonEstado, { color: c.ocupado ? C.destructive : C.success }]}>
              {c.ocupado ? 'OCUPADO' : 'LIBRE'}
            </Text>
            {c.ocupado && c.placa ? <Text style={styles.cajonPlaca} numberOfLines={1}>{formatoPlaca(c.placa)}</Text> : null}
            {modo === 'admin' ? <Text style={styles.cajonCm}>{c.distancia}</Text> : null}
          </View>
        ))}
      </View>

      {modo === 'admin' || estado.dentro.length > 0 ? (
        <>
          <Text style={styles.subtitulo}>
            {modo === 'admin' ? `Autos dentro (${estado.dentro.length})` : 'Tus autos dentro'}
          </Text>
          {estado.dentro.length === 0 ? (
            <Text style={styles.detalle}>No hay autos registrados dentro.</Text>
          ) : (
            estado.dentro.map((a) => <FilaAuto key={`${a.placa}-${a.horaEntrada}`} auto={a} mostrarFoto={modo === 'admin'} />)
          )}
        </>
      ) : null}

      {modo === 'admin' ? (
        <Text style={styles.pie}>
          Pluma entrada: {estado.plumaEntradaAbierta ? 'abierta' : 'cerrada'} · salida: {estado.plumaSalidaAbierta ? 'abierta' : 'cerrada'}
        </Text>
      ) : null}
    </BentoCard>
  );
};

const styles = StyleSheet.create({
  card: { padding: 16, gap: 10, marginBottom: 16 },
  encabezado: { flexDirection: 'row', justifyContent: 'space-between', alignItems: 'center', flexWrap: 'wrap', gap: 6 },
  titulo: { fontSize: 17, fontWeight: '700', color: C.textPrimary },
  subtitulo: { fontSize: 14, fontWeight: '700', color: C.textPrimary, marginTop: 6 },
  enLinea: { flexDirection: 'row', alignItems: 'center', gap: 6 },
  punto: { width: 8, height: 8, borderRadius: 4 },
  grande: { fontSize: 34, fontWeight: '800', color: C.textPrimary },
  grandeSub: { fontSize: 15, fontWeight: '500', color: C.textSecondary },
  cajones: { flexDirection: 'row', gap: 8 },
  cajon: { flex: 1, borderWidth: 1.5, borderRadius: Radii.squircleSmall, paddingVertical: 10, alignItems: 'center', gap: 2 },
  cajonNumero: { fontSize: 18, fontWeight: '800', color: C.textPrimary },
  cajonEstado: { fontSize: 10, fontWeight: '800', letterSpacing: 0.5 },
  cajonPlaca: { fontSize: 10, color: C.textPrimary, fontWeight: '600' },
  cajonCm: { fontSize: 9, color: C.textTertiary },
  fila: { flexDirection: 'row', alignItems: 'center', gap: 10, paddingVertical: 6, borderTopWidth: 1, borderTopColor: C.borderHairline },
  foto: { width: 64, height: 44, borderRadius: 6, backgroundColor: C.surfaceSecondary },
  fotoVacia: { alignItems: 'center', justifyContent: 'center' },
  fotoTexto: { fontSize: 9, color: C.textTertiary },
  placa: { fontSize: 15, fontWeight: '800', color: C.textPrimary, letterSpacing: 0.5 },
  detalle: { fontSize: 12, color: C.textSecondary },
  pie: { fontSize: 11, color: C.textTertiary, marginTop: 4 },
  alerta: { backgroundColor: C.destructive, borderRadius: 8, padding: 8 },
  alertaTexto: { color: '#FFFFFF', fontWeight: '800', fontSize: 12 },
  boton: { alignSelf: 'flex-start', backgroundColor: C.accent, paddingHorizontal: 14, paddingVertical: 8, borderRadius: 8 },
  botonTexto: { color: '#FFFFFF', fontWeight: '700' },
});
