using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using AirportParking.API.Security;
using AirportParking.Application.Common.Interfaces;
using AirportParking.Domain.Entities;
using AirportParking.Infrastructure.Persistence;
using Azure.Core;
using Azure.Identity;
using Microsoft.Data.SqlClient;

namespace AirportParking.API.Iot;

/// <summary>
/// Raspberry Pi -> Azure IoT Hub -> Event Grid -> este backend -> Azure SQL.
///
/// Configuración (variables de entorno de Container Apps):
///   Iot__HubHost            aeropark-iot-isc09.azure-devices.net
///   Iot__DeviceId           raspberry-estacionamiento
///   Iot__WebhookKey         clave que va en la URL del webhook de Event Grid (?clave=...)
///   Iot__FotosContainerUrl  https://&lt;cuenta&gt;.blob.core.windows.net/fotos
///   Iot__ServiceConnectionString  cadena de la política "service" de IoT Hub (secreto) — para comandos
///   Iot__FotosSas           token SAS de solo lectura del contenedor (secreto) — para ver fotos
/// Si no hay cadena/SAS, se usa la identidad administrada.
/// </summary>
public static class IotEndpoints
{
    private static readonly TokenCredential Credential = new DefaultAzureCredential();
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(30) };
    private static readonly Regex RutaFotoValida = new(@"^[A-Za-z0-9_\-]+/[A-Za-z0-9_\-\.]+\.jpe?g$", RegexOptions.Compiled);
    private static readonly string[] EstadosDentro = ["EN_ACCESO", "ESTACIONADO", "EN_SALIDA"];

    public static void MapIotEndpoints(this WebApplication app)
    {
        var iot = app.MapGroup("/api/v1/iot").WithTags("IoT Hub (Raspberry)");

        // ------------------------------------------------------------ Webhook de Event Grid
        iot.MapPost("/eventgrid", async (HttpContext ctx, IParkingStore store, IConfiguration config, ILoggerFactory lf) =>
        {
            var log = lf.CreateLogger("IotEventGrid");
            var esperada = config["Iot:WebhookKey"];
            if (string.IsNullOrWhiteSpace(esperada) || ctx.Request.Query["clave"] != esperada)
                return Results.Unauthorized();

            JsonNode? cuerpo;
            try { cuerpo = await JsonNode.ParseAsync(ctx.Request.Body); }
            catch { return Results.BadRequest(); }
            if (cuerpo is not JsonArray eventos) return Results.BadRequest();

            foreach (var ev in eventos)
            {
                var tipo = ev?["eventType"] is JsonValue tv && tv.TryGetValue<string>(out var t) ? t : null;

                // Validación inicial de la suscripción de Event Grid
                if (tipo == "Microsoft.EventGrid.SubscriptionValidationEvent")
                    return Results.Ok(new { validationResponse = ev?["data"]?["validationCode"]?.ToString() });

                if (tipo != "Microsoft.Devices.DeviceTelemetry") continue;

                var deviceId = ev?["data"]?["systemProperties"]?["iothub-connection-device-id"]?.ToString() ?? "desconocido";
                var mensaje = LeerCuerpo(ev?["data"]?["body"]);
                if (mensaje == null) continue;

                try
                {
                    await ProcesarMensajeAsync(mensaje, deviceId, store);
                }
                catch (Exception ex)
                {
                    // Se registra y se sigue: si devolvemos error, Event Grid reintenta todo el lote.
                    log.LogError(ex, "No se pudo procesar el mensaje de {Device}: {Mensaje}", deviceId, mensaje.ToJsonString());
                }
            }
            return Results.Ok();
        });

        // ------------------------------------------------------------ Foto (proxy de Blob con identidad administrada)
        iot.MapGet("/foto", async (string ruta, IConfiguration config) =>
        {
            var baseUrl = config["Iot:FotosContainerUrl"]?.TrimEnd('/');
            if (string.IsNullOrWhiteSpace(baseUrl)) return Results.Problem("Iot:FotosContainerUrl no configurado", statusCode: 503);
            if (!RutaFotoValida.IsMatch(ruta)) return Results.BadRequest(new { error = "Ruta de foto inválida." });

            var sas = config["Iot:FotosSas"]?.TrimStart('?');
            using var req = new HttpRequestMessage(HttpMethod.Get,
                string.IsNullOrWhiteSpace(sas) ? $"{baseUrl}/{ruta}" : $"{baseUrl}/{ruta}?{sas}");
            if (string.IsNullOrWhiteSpace(sas))
            {
                var token = await Credential.GetTokenAsync(new TokenRequestContext(["https://storage.azure.com/.default"]), default);
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token.Token);
            }
            req.Headers.Add("x-ms-version", "2023-11-03");
            using var resp = await Http.SendAsync(req);
            if (!resp.IsSuccessStatusCode)
                return Results.NotFound(new { error = "Foto no encontrada." });
            var bytes = await resp.Content.ReadAsByteArrayAsync();
            return Results.File(bytes, "image/jpeg");
        }).RequireAdmin();

        // ------------------------------------------------------------ Comando a la Raspberry (direct method)
        iot.MapPost("/comando", async (ComandoIotRequest req, IConfiguration config) =>
        {
            var accion = (req.Accion ?? "").ToUpperInvariant();
            if (accion is not ("ABRIR" or "CERRAR" or "EMERGENCIA" or "DESARMAR"))
                return Results.BadRequest(new { error = "Acción inválida. Usa ABRIR, CERRAR, EMERGENCIA o DESARMAR." });
            var objetivo = (req.Objetivo ?? "entrada").ToLowerInvariant() == "salida" ? "salida" : "entrada";
            var (ok, status, detalle) = await EnviarComandoAsync(config, accion, objetivo);
            return ok
                ? Results.Ok(new { enviado = true, accion, objetivo, respuesta = detalle })
                : Results.Json(new { enviado = false, error = detalle }, statusCode: status == 404 ? 409 : 502);
        }).RequireAdmin();

        // ------------------------------------------------------------ Estado del estacionamiento para la app
        app.MapGet("/api/v1/parking/estado", async (HttpContext ctx, IParkingStore store) =>
        {
            var esAdmin = ctx.IsAdmin();
            var misPlacas = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (!esAdmin && ctx.CustomerId() is { } cid)
                foreach (var v in await store.GetVehiclesByCustomerAsync(cid))
                    misPlacas.Add(Normalizar(v.PlacaNormalizada));

            bool Visible(string? placa) => esAdmin || (placa != null && misPlacas.Contains(Normalizar(placa)));

            var bays = (await store.GetAllBaysAsync()).OrderBy(b => b.BayNumber).ToList();
            var cajones = bays.Select(b =>
            {
                var ocupado = !b.Status.Equals("free", StringComparison.OrdinalIgnoreCase);
                var placa = ocupado && b.CurrentPlate is { Length: > 1 } p && p != "—" ? p : null;
                return new
                {
                    numero = b.BayNumber,
                    nombre = b.Name,
                    ocupado,
                    placa = Visible(placa) ? placa : (placa != null ? "Ocupado" : null),
                    distancia = b.SensorDistance,
                    desde = b.OccupiedSince,
                };
            }).ToList();

            var dentro = new List<object>();
            DateTime? ultimaSenal = null;
            JsonNode? ultimoEstado = null;
            if (store is SqlParkingStore sql)
            {
                await using var conn = await sql.OpenConnectionAsync();
                await using (var cmd = new SqlCommand(@"
                    SELECT Placa, Estado, EspacioAsignado, EspacioReal, HoraEntrada, FotoEntrada, DeviceId
                    FROM aeropark.EdgeAccesos
                    WHERE Estado IN ('EN_ACCESO','ESTACIONADO','EN_SALIDA')
                    ORDER BY HoraEntrada DESC", conn))
                await using (var r = await cmd.ExecuteReaderAsync())
                {
                    while (await r.ReadAsync())
                    {
                        var placa = (string)r["Placa"];
                        if (!Visible(placa)) continue;
                        var espacioReal = r["EspacioReal"] is int er && er > 0 ? er : (int?)null;
                        var foto = r["FotoEntrada"] as string;
                        var device = r["DeviceId"] as string;
                        dentro.Add(new
                        {
                            placa,
                            estado = (string)r["Estado"],
                            espacio = espacioReal ?? (r["EspacioAsignado"] is int ea && ea > 0 ? ea : (int?)null),
                            estacionado = espacioReal != null,
                            horaEntrada = r["HoraEntrada"] as string,
                            foto = esAdmin && !string.IsNullOrEmpty(foto) && !string.IsNullOrEmpty(device)
                                ? $"/v1/iot/foto?ruta={Uri.EscapeDataString($"{device}/{foto}")}"
                                : null,
                        });
                    }
                }
                await using (var cmd = new SqlCommand("SELECT TOP 1 EstadoJson, RecibidoEn FROM aeropark.EdgeEstado ORDER BY RecibidoEn DESC", conn))
                await using (var r = await cmd.ExecuteReaderAsync())
                {
                    if (await r.ReadAsync())
                    {
                        ultimaSenal = DateTime.SpecifyKind((DateTime)r["RecibidoEn"], DateTimeKind.Utc);
                        try { ultimoEstado = JsonNode.Parse((string)r["EstadoJson"]); } catch { }
                    }
                }
            }

            var online = ultimaSenal != null && DateTime.UtcNow - ultimaSenal.Value < TimeSpan.FromMinutes(3);
            return Results.Ok(new
            {
                total = cajones.Count,
                libres = cajones.Count(c => !c.ocupado),
                ocupados = cajones.Count(c => c.ocupado),
                raspberryEnLinea = online,
                ultimaSenal,
                emergencia = Bool(ultimoEstado?["em"]),
                motivoEmergencia = esAdmin && ultimoEstado?["me"] is JsonValue me && me.TryGetValue<string>(out var motivo) ? motivo : null,
                plumaEntradaAbierta = Bool(ultimoEstado?["pe"]),
                plumaSalidaAbierta = Bool(ultimoEstado?["ps"]),
                cajones,
                dentro,
            });
        }).RequireUser();
    }

    /// <summary>Manda el comando a la Raspberry como direct method "comando" (identidad administrada, sin claves).</summary>
    public static async Task<(bool Ok, int Status, string Detalle)> EnviarComandoAsync(IConfiguration config, string accion, string objetivo)
    {
        var cadena = ParsearCadena(config["Iot:ServiceConnectionString"]);
        var host = cadena.GetValueOrDefault("HostName") ?? config["Iot:HubHost"];
        var device = config["Iot:DeviceId"];
        if (string.IsNullOrWhiteSpace(host) || string.IsNullOrWhiteSpace(device))
            return (false, 503, "IoT Hub no configurado (Iot__ServiceConnectionString o Iot__HubHost, e Iot__DeviceId).");

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Post,
                $"https://{host}/twins/{Uri.EscapeDataString(device)}/methods?api-version=2021-04-12");
            if (cadena.TryGetValue("SharedAccessKey", out var clave) && cadena.TryGetValue("SharedAccessKeyName", out var politica))
            {
                req.Headers.TryAddWithoutValidation("Authorization", CrearSasIotHub(host, politica, clave));
            }
            else
            {
                var token = await Credential.GetTokenAsync(new TokenRequestContext(["https://iothubs.azure.net/.default"]), default);
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token.Token);
            }
            req.Content = new StringContent(JsonSerializer.Serialize(new
            {
                methodName = "comando",
                responseTimeoutInSeconds = 15,
                payload = new { accion, objetivo },
            }), Encoding.UTF8, "application/json");
            using var resp = await Http.SendAsync(req);
            var texto = await resp.Content.ReadAsStringAsync();
            return resp.IsSuccessStatusCode
                ? (true, 200, texto)
                : (false, (int)resp.StatusCode, resp.StatusCode == System.Net.HttpStatusCode.NotFound
                    ? "La Raspberry no está conectada a IoT Hub."
                    : $"IoT Hub respondió {(int)resp.StatusCode}: {texto}");
        }
        catch (Exception ex)
        {
            return (false, 502, ex.Message);
        }
    }

    // ------------------------------------------------------------------------------------------

    private static JsonObject? LeerCuerpo(JsonNode? body)
    {
        if (body is JsonObject obj) return obj;
        if (body is JsonValue val && val.TryGetValue<string>(out var texto))
        {
            // Si la Raspberry no marca el mensaje como JSON UTF-8, Event Grid manda el cuerpo en base64.
            try { return JsonNode.Parse(Encoding.UTF8.GetString(Convert.FromBase64String(texto))) as JsonObject; }
            catch { try { return JsonNode.Parse(texto) as JsonObject; } catch { return null; } }
        }
        return null;
    }

    private static async Task ProcesarMensajeAsync(JsonObject m, string deviceId, IParkingStore store)
    {
        switch (m["t"]?.ToString())
        {
            case "estado": await ProcesarEstadoAsync(m, deviceId, store); break;
            case "evento": await ProcesarEventoAsync(m, deviceId, store); break;
            case "acceso": await ProcesarAccesoAsync(m["r"] as JsonObject, deviceId, store); break;
        }
    }

    /// <summary>{"t":"estado","pe":bool,"ps":bool,"em":bool,"me":str,"up":str,"c":[[numero,ocupado,placa,cm],...]}</summary>
    private static async Task ProcesarEstadoAsync(JsonObject m, string deviceId, IParkingStore store)
    {
        if (m["c"] is JsonArray cajones)
        {
            foreach (var c in cajones.OfType<JsonArray>())
            {
                var numero = c[0] is JsonValue nv && nv.TryGetValue<int>(out var n) ? n : 0;
                var ocupado = c[1] is JsonValue ov && ((ov.TryGetValue<int>(out var oi) && oi == 1) || (ov.TryGetValue<bool>(out var ob) && ob));
                var placa = c.Count > 2 && c[2] is JsonValue pv && pv.TryGetValue<string>(out var ps) ? ps : null;
                double? cm = c.Count > 3 && c[3] is JsonValue cv && cv.TryGetValue<double>(out var d) ? d : null;

                var bay = await store.GetBayByIdAsync($"bay-{numero:00}");
                if (bay == null) continue;
                var estabaLibre = bay.Status.Equals("free", StringComparison.OrdinalIgnoreCase);
                bay.Status = ocupado ? "occupied" : "free";
                bay.CurrentPlate = ocupado ? (placa ?? "SIN PLACA") : "—";
                bay.CurrentVehicle = ocupado ? "Detectado por sensor" : "Despejado";
                bay.SensorDistance = cm.HasValue ? $"{cm.Value.ToString("0.#", CultureInfo.InvariantCulture)} cm" : "sin lectura";
                bay.OccupiedSince = ocupado ? (estabaLibre ? DateTime.UtcNow : bay.OccupiedSince ?? DateTime.UtcNow) : (DateTime?)null;
                await store.UpdateBayAsync(bay);
            }
        }

        var emergencia = Bool(m["em"]);
        var plumaEntrada = Bool(m["pe"]);
        await store.SetBarrierStatusAsync(emergencia ? "EMERGENCY_LOCK" : plumaEntrada ? "OPEN" : "CLOSED");

        if (store is SqlParkingStore sql)
        {
            await using var conn = await sql.OpenConnectionAsync();
            await using var cmd = new SqlCommand(@"
                UPDATE aeropark.EdgeEstado SET EstadoJson = @j, RecibidoEn = SYSUTCDATETIME() WHERE DeviceId = @d;
                IF @@ROWCOUNT = 0 INSERT INTO aeropark.EdgeEstado (DeviceId, EstadoJson) VALUES (@d, @j);", conn);
            cmd.Parameters.AddWithValue("@d", deviceId);
            cmd.Parameters.AddWithValue("@j", m.ToJsonString());
            await cmd.ExecuteNonQueryAsync();
        }
    }

    /// <summary>{"t":"evento","tipo":"ENTRADA","placa":"ABC123D","espacio":2,"detalle":"...","foto":"20261207_..._entrada.jpg"}</summary>
    private static async Task ProcesarEventoAsync(JsonObject m, string deviceId, IParkingStore store)
    {
        var tipo = m["tipo"]?.ToString() ?? "EVENTO";
        var placa = m["placa"]?.ToString();
        int? espacio = m["espacio"] is JsonValue ev && ev.TryGetValue<int>(out var esp) ? esp : null;
        var detalle = m["detalle"]?.ToString();
        var foto = m["foto"]?.ToString();

        await store.LogAccessEventAsync(new AccessEvent
        {
            LaneId = deviceId,
            LaneType = tipo,
            PlacaNormalizada = string.IsNullOrWhiteSpace(placa) ? "—" : Normalizar(placa),
            ConfianzaLpr = 1.0,
            Decision = tipo is "EMERGENCIA" or "ESPACIO_INCORRECTO" ? "ALERT" : "ALLOW",
            Motivo = string.Join(" · ", new[] { tipo, espacio is > 0 ? $"cajón {espacio}" : null, detalle }.Where(x => !string.IsNullOrWhiteSpace(x))),
            EvidenciaImageUrl = string.IsNullOrWhiteSpace(foto) ? null : $"{deviceId}/{foto}",
            Timestamp = DateTime.UtcNow,
        });
    }

    /// <summary>{"t":"acceso","r":{id, placa, estado, horaEntrada, fotoEntrada, espacioAsignado, espacioReal, ... , minutos, total}}</summary>
    private static async Task ProcesarAccesoAsync(JsonObject? r, string deviceId, IParkingStore store)
    {
        if (r == null || store is not SqlParkingStore sql) return;
        string? S(string k) => r[k] is JsonValue v && v.TryGetValue<string>(out var s) && s.Length > 0 ? s : null;
        int I(string k) => r[k] is JsonValue v && v.TryGetValue<int>(out var i) ? i : 0;
        decimal Dm(string k) => r[k] is JsonValue v && v.TryGetValue<decimal>(out var d) ? d : 0m;

        var id = S("id");
        var placa = S("placa");
        if (id == null || placa == null) return;
        var estado = S("estado") ?? "EN_ACCESO";
        var total = Dm("total");

        await using var conn = await sql.OpenConnectionAsync();
        await using var cmd = new SqlCommand(@"
            MERGE aeropark.EdgeAccesos AS t
            USING (SELECT @Id AS Id) AS s ON t.Id = s.Id
            WHEN MATCHED THEN UPDATE SET Placa=@Placa, Estado=@Estado, TipoAsignacion=@Tipo, EspacioAsignado=@EA, EspacioReal=@ER,
                HoraEntrada=@HE, HoraEstacionado=@HEst, HoraSalida=@HS, FotoEntrada=@FE, FotoSalida=@FS,
                Minutos=@Min, Total=@Total, DeviceId=@Dev, UpdatedAt=SYSUTCDATETIME()
            WHEN NOT MATCHED THEN INSERT (Id, Placa, Estado, TipoAsignacion, EspacioAsignado, EspacioReal, HoraEntrada, HoraEstacionado,
                HoraSalida, FotoEntrada, FotoSalida, Minutos, Total, DeviceId)
                VALUES (@Id, @Placa, @Estado, @Tipo, @EA, @ER, @HE, @HEst, @HS, @FE, @FS, @Min, @Total, @Dev);
            -- El cobro se suma una sola vez, cuando el acceso termina
            UPDATE aeropark.EdgeAccesos SET CobroRegistrado = 1
            OUTPUT inserted.Total
            WHERE Id = @Id AND Estado = 'FINALIZADO' AND CobroRegistrado = 0 AND Total > 0;", conn);
        cmd.Parameters.AddWithValue("@Id", id);
        cmd.Parameters.AddWithValue("@Placa", Normalizar(placa));
        cmd.Parameters.AddWithValue("@Estado", estado);
        cmd.Parameters.AddWithValue("@Tipo", (object?)S("tipoAsignacion") ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@EA", I("espacioAsignado") is var ea and > 0 ? (object)ea : DBNull.Value);
        cmd.Parameters.AddWithValue("@ER", I("espacioReal") is var er and > 0 ? (object)er : DBNull.Value);
        cmd.Parameters.AddWithValue("@HE", (object?)S("horaEntrada") ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@HEst", (object?)S("horaEstacionado") ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@HS", (object?)S("horaSalida") ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@FE", (object?)S("fotoEntrada") ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@FS", (object?)S("fotoSalida") ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@Min", I("minutos"));
        cmd.Parameters.AddWithValue("@Total", total);
        cmd.Parameters.AddWithValue("@Dev", deviceId);
        var cobrado = await cmd.ExecuteScalarAsync();
        if (cobrado is decimal monto && monto > 0)
            await store.AddCashlessRevenueAsync(monto);
    }

    /// <summary>"HostName=...;SharedAccessKeyName=service;SharedAccessKey=..." -> diccionario.</summary>
    private static Dictionary<string, string> ParsearCadena(string? cadena)
    {
        var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(cadena)) return d;
        foreach (var parte in cadena.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var i = parte.IndexOf('=');
            if (i > 0) d[parte[..i].Trim()] = parte[(i + 1)..].Trim();
        }
        return d;
    }

    /// <summary>Token SAS de IoT Hub (válido 1 hora) firmado con la clave de la política de acceso.</summary>
    private static string CrearSasIotHub(string host, string politica, string claveBase64)
    {
        var recurso = Uri.EscapeDataString(host.ToLowerInvariant());
        var expira = DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds();
        using var hmac = new System.Security.Cryptography.HMACSHA256(Convert.FromBase64String(claveBase64));
        var firma = Convert.ToBase64String(hmac.ComputeHash(Encoding.UTF8.GetBytes($"{recurso}\n{expira}")));
        return $"SharedAccessSignature sr={recurso}&sig={Uri.EscapeDataString(firma)}&se={expira}&skn={politica}";
    }

    private static bool Bool(JsonNode? n) =>
        n is JsonValue v && ((v.TryGetValue<bool>(out var b) && b) || (v.TryGetValue<int>(out var i) && i != 0));

    private static string Normalizar(string placa) =>
        new string(placa.ToUpperInvariant().Where(char.IsLetterOrDigit).ToArray());
}

public record ComandoIotRequest(string? Accion, string? Objetivo);
