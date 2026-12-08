using System.Data;
using System.Security.Cryptography;
using System.Text;
using AirportParking.Application.Common.Interfaces;
using AirportParking.Domain.Entities;
using Microsoft.Data.SqlClient;

namespace AirportParking.Infrastructure.Persistence;

/// <summary>
/// Almacén en Azure SQL Database (ADO.NET puro, sin EF).
/// Autenticación sin contraseña: la cadena usa "Authentication=Active Directory Default",
/// así que en Azure usa la identidad administrada y en la laptop la sesión de `az login`.
/// Todas las tablas viven en el esquema [aeropark].
/// </summary>
public sealed class SqlParkingStore : IParkingStore
{
    private readonly string _connectionString;
    private readonly IPasswordHasher _hasher;
    private readonly ICryptographyService _crypto;
    private readonly SemaphoreSlim _initLock = new(1, 1);
    private volatile bool _initialized;

    public SqlParkingStore(string connectionString, IPasswordHasher hasher, ICryptographyService crypto)
    {
        _connectionString = connectionString;
        _hasher = hasher;
        _crypto = crypto;
    }

    // ------------------------------------------------------------------ infraestructura

    /// <summary>Conexión abierta (con el esquema ya creado) para consultas propias, p. ej. el módulo IoT.</summary>
    public Task<SqlConnection> OpenConnectionAsync() => OpenAsync();

    private async Task<SqlConnection> OpenAsync()
    {
        await EnsureInitializedAsync();
        return await OpenRawAsync();
    }

    private async Task<SqlConnection> OpenRawAsync()
    {
        var conn = new SqlConnection(_connectionString);
        // La base serverless puede estar en pausa: el primer intento puede tardar o fallar mientras despierta.
        for (var intento = 1; ; intento++)
        {
            try
            {
                await conn.OpenAsync();
                return conn;
            }
            catch (SqlException) when (intento < 4)
            {
                await Task.Delay(TimeSpan.FromSeconds(5 * intento));
            }
        }
    }

    private async Task EnsureInitializedAsync()
    {
        if (_initialized) return;
        await _initLock.WaitAsync();
        try
        {
            if (_initialized) return;
            await using var conn = await OpenRawAsync();
            foreach (var batch in SchemaBatches())
            {
                await using var cmd = new SqlCommand(batch, conn) { CommandTimeout = 120 };
                await cmd.ExecuteNonQueryAsync();
            }
            await SeedIfEmptyAsync(conn);
            _initialized = true;
        }
        finally
        {
            _initLock.Release();
        }
    }

    /// <summary>Lee database/azure-sql/01_aeropark_schema.sql copiado junto al ejecutable.</summary>
    private static IEnumerable<string> SchemaBatches()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Sql", "01_aeropark_schema.sql");
        if (!File.Exists(path))
            throw new FileNotFoundException("No se encontró el script de esquema SQL", path);

        var sb = new StringBuilder();
        foreach (var line in File.ReadLines(path))
        {
            if (line.Trim().Equals("GO", StringComparison.OrdinalIgnoreCase))
            {
                if (sb.ToString().Trim().Length > 0) yield return sb.ToString();
                sb.Clear();
            }
            else
            {
                sb.AppendLine(line);
            }
        }
        if (sb.ToString().Trim().Length > 0) yield return sb.ToString();
    }

    /// <summary>La primera vez copia los datos demo del almacén en memoria (usuarios, cajones, tarifa...).</summary>
    private async Task SeedIfEmptyAsync(SqlConnection conn)
    {
        await using (var check = new SqlCommand("SELECT COUNT(*) FROM aeropark.Customers", conn))
        {
            if ((int)(await check.ExecuteScalarAsync())! > 0) return;
        }

        var demo = new InMemoryParkingStore(_hasher, _crypto);
        foreach (var email in new[] { "laura@aeropark.mx", "admin@aeropark.mx" })
        {
            var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(email)));
            var c = await demo.GetCustomerByEmailHashAsync(hash);
            if (c == null) continue;
            await InsertCustomerAsync(conn, c);
            foreach (var v in await demo.GetVehiclesByCustomerAsync(c.Id))
                await InsertVehicleAsync(conn, v);
        }
        foreach (var b in await demo.GetAllBaysAsync())
            await UpsertBayAsync(conn, b);
        await InsertTariffAsync(conn, await demo.GetCurrentTariffAsync());
        foreach (var plate in new[] { "SEG001MX", "AMB999MX" })
        {
            var le = await demo.GetListEntryAsync(plate);
            if (le != null) await InsertListEntryAsync(conn, le);
        }
        foreach (var a in await demo.GetSecurityAlertsAsync())
            await InsertAlertAsync(conn, a);
        var stay = await demo.GetActiveStayByPlateAsync("ABC123D");
        if (stay != null) await InsertStayAsync(conn, stay);
        await SetStateAsync(conn, "BarrierStatus", "CLOSED");
    }

    private static SqlCommand Cmd(SqlConnection conn, string sql, params (string Name, object? Value)[] ps)
    {
        var cmd = new SqlCommand(sql, conn);
        foreach (var (name, value) in ps)
            cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return cmd;
    }

    private static async Task<List<T>> QueryAsync<T>(SqlCommand cmd, Func<SqlDataReader, T> map)
    {
        var list = new List<T>();
        await using var r = await cmd.ExecuteReaderAsync();
        while (await r.ReadAsync()) list.Add(map(r));
        return list;
    }

    private static string? S(SqlDataReader r, string col) => r[col] is DBNull ? null : (string)r[col];
    private static DateTime? D(SqlDataReader r, string col) => r[col] is DBNull ? null : (DateTime)r[col];

    private static string NormalizePlate(string plate) =>
        plate.Replace("-", "").Replace(" ", "").Trim().ToUpperInvariant();

    private static DateTime TodayMexico() =>
        TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, MexicoTz()).Date;

    private static TimeZoneInfo MexicoTz()
    {
        try { return TimeZoneInfo.FindSystemTimeZoneById("America/Mexico_City"); }
        catch { return TimeZoneInfo.FindSystemTimeZoneById("Central Standard Time (Mexico)"); }
    }

    // ------------------------------------------------------------------ Customers

    private static Customer MapCustomer(SqlDataReader r) => new()
    {
        Id = (string)r["Id"],
        ExternalId = S(r, "ExternalId"),
        Nombre = (string)r["Nombre"],
        CorreoCifrado = (string)r["CorreoCifrado"],
        CorreoHash = (string)r["CorreoHash"],
        TelefonoCifrado = (string)r["TelefonoCifrado"],
        PasswordHash = (string)r["PasswordHash"],
        PasswordSalt = (string)r["PasswordSalt"],
        Idioma = (string)r["Idioma"],
        Estado = (string)r["Estado"],
        Role = (string)r["Role"],
        CreatedAt = (DateTime)r["CreatedAt"],
        UpdatedAt = D(r, "UpdatedAt"),
    };

    public async Task<Customer?> GetCustomerByEmailHashAsync(string emailHash)
    {
        await using var conn = await OpenAsync();
        await using var cmd = Cmd(conn, "SELECT * FROM aeropark.Customers WHERE CorreoHash = @h", ("@h", emailHash.ToUpperInvariant()));
        return (await QueryAsync(cmd, MapCustomer)).FirstOrDefault();
    }

    public async Task<Customer?> GetCustomerByIdAsync(string customerId)
    {
        await using var conn = await OpenAsync();
        await using var cmd = Cmd(conn, "SELECT * FROM aeropark.Customers WHERE Id = @id", ("@id", customerId));
        return (await QueryAsync(cmd, MapCustomer)).FirstOrDefault();
    }

    public async Task AddCustomerAsync(Customer customer)
    {
        await using var conn = await OpenAsync();
        await InsertCustomerAsync(conn, customer);
    }

    private static async Task InsertCustomerAsync(SqlConnection conn, Customer c)
    {
        await using var cmd = Cmd(conn, @"INSERT INTO aeropark.Customers
            (Id, ExternalId, Nombre, CorreoCifrado, CorreoHash, TelefonoCifrado, PasswordHash, PasswordSalt, Idioma, Estado, Role, CreatedAt)
            VALUES (@Id, @ExternalId, @Nombre, @CorreoCifrado, @CorreoHash, @TelefonoCifrado, @PasswordHash, @PasswordSalt, @Idioma, @Estado, @Role, @CreatedAt)",
            ("@Id", c.Id), ("@ExternalId", c.ExternalId), ("@Nombre", c.Nombre), ("@CorreoCifrado", c.CorreoCifrado),
            ("@CorreoHash", c.CorreoHash.ToUpperInvariant()), ("@TelefonoCifrado", c.TelefonoCifrado), ("@PasswordHash", c.PasswordHash),
            ("@PasswordSalt", c.PasswordSalt), ("@Idioma", c.Idioma), ("@Estado", c.Estado), ("@Role", c.Role), ("@CreatedAt", c.CreatedAt));
        await cmd.ExecuteNonQueryAsync();
    }

    // ------------------------------------------------------------------ Vehicles

    private static Vehicle MapVehicle(SqlDataReader r) => new()
    {
        Id = (string)r["Id"],
        CustomerId = (string)r["CustomerId"],
        PlacaNormalizada = (string)r["PlacaNormalizada"],
        Alias = S(r, "Alias"),
        Marca = S(r, "Marca"),
        Modelo = S(r, "Modelo"),
        Color = S(r, "Color"),
        EsPredeterminado = (bool)r["EsPredeterminado"],
        IsActive = (bool)r["IsActive"],
        CreatedAt = (DateTime)r["CreatedAt"],
        UpdatedAt = D(r, "UpdatedAt"),
    };

    public async Task<IEnumerable<Vehicle>> GetVehiclesByCustomerAsync(string customerId)
    {
        await using var conn = await OpenAsync();
        await using var cmd = Cmd(conn, "SELECT * FROM aeropark.Vehicles WHERE CustomerId = @c AND IsActive = 1 ORDER BY EsPredeterminado DESC, CreatedAt", ("@c", customerId));
        return await QueryAsync(cmd, MapVehicle);
    }

    public async Task<Vehicle?> GetVehicleByPlateAsync(string plate)
    {
        await using var conn = await OpenAsync();
        await using var cmd = Cmd(conn, "SELECT TOP 1 * FROM aeropark.Vehicles WHERE PlacaNormalizada = @p", ("@p", NormalizePlate(plate)));
        return (await QueryAsync(cmd, MapVehicle)).FirstOrDefault();
    }

    public async Task AddVehicleAsync(Vehicle vehicle)
    {
        await using var conn = await OpenAsync();
        await InsertVehicleAsync(conn, vehicle);
    }

    private static async Task InsertVehicleAsync(SqlConnection conn, Vehicle v)
    {
        await using var cmd = Cmd(conn, @"INSERT INTO aeropark.Vehicles
            (Id, CustomerId, PlacaNormalizada, Alias, Marca, Modelo, Color, EsPredeterminado, IsActive, CreatedAt)
            VALUES (@Id, @CustomerId, @Placa, @Alias, @Marca, @Modelo, @Color, @Pred, @Active, @CreatedAt)",
            ("@Id", v.Id), ("@CustomerId", v.CustomerId), ("@Placa", NormalizePlate(v.PlacaNormalizada)), ("@Alias", v.Alias),
            ("@Marca", v.Marca), ("@Modelo", v.Modelo), ("@Color", v.Color), ("@Pred", v.EsPredeterminado),
            ("@Active", v.IsActive), ("@CreatedAt", v.CreatedAt));
        await cmd.ExecuteNonQueryAsync();
    }

    // ------------------------------------------------------------------ Parking bays

    private static ParkingBay MapBay(SqlDataReader r) => new()
    {
        Id = (string)r["Id"],
        BayNumber = (int)r["BayNumber"],
        Name = (string)r["Name"],
        TerminalId = (string)r["TerminalId"],
        Status = (string)r["Status"],
        CurrentPlate = (string)r["CurrentPlate"],
        CurrentVehicle = (string)r["CurrentVehicle"],
        SensorDistance = (string)r["SensorDistance"],
        OccupiedSince = D(r, "OccupiedSince"),
        RatePerHour = (decimal)r["RatePerHour"],
        CreatedAt = (DateTime)r["CreatedAt"],
        UpdatedAt = D(r, "UpdatedAt"),
    };

    public async Task<IEnumerable<ParkingBay>> GetAllBaysAsync()
    {
        await using var conn = await OpenAsync();
        await using var cmd = Cmd(conn, "SELECT * FROM aeropark.ParkingBays ORDER BY BayNumber");
        return await QueryAsync(cmd, MapBay);
    }

    public async Task<ParkingBay?> GetBayByIdAsync(string id)
    {
        await using var conn = await OpenAsync();
        await using var cmd = Cmd(conn, "SELECT * FROM aeropark.ParkingBays WHERE Id = @id", ("@id", id));
        return (await QueryAsync(cmd, MapBay)).FirstOrDefault();
    }

    public async Task UpdateBayAsync(ParkingBay bay)
    {
        await using var conn = await OpenAsync();
        await UpsertBayAsync(conn, bay);
    }

    private static async Task UpsertBayAsync(SqlConnection conn, ParkingBay b)
    {
        await using var cmd = Cmd(conn, @"
            UPDATE aeropark.ParkingBays SET BayNumber=@n, Name=@name, TerminalId=@t, Status=@s, CurrentPlate=@p,
                CurrentVehicle=@v, SensorDistance=@d, OccupiedSince=@o, RatePerHour=@r, UpdatedAt=SYSUTCDATETIME()
            WHERE Id=@Id;
            IF @@ROWCOUNT = 0
                INSERT INTO aeropark.ParkingBays (Id, BayNumber, Name, TerminalId, Status, CurrentPlate, CurrentVehicle, SensorDistance, OccupiedSince, RatePerHour, CreatedAt)
                VALUES (@Id, @n, @name, @t, @s, @p, @v, @d, @o, @r, @c);",
            ("@Id", b.Id), ("@n", b.BayNumber), ("@name", b.Name), ("@t", b.TerminalId), ("@s", b.Status),
            ("@p", b.CurrentPlate), ("@v", b.CurrentVehicle), ("@d", b.SensorDistance), ("@o", b.OccupiedSince),
            ("@r", b.RatePerHour), ("@c", b.CreatedAt));
        await cmd.ExecuteNonQueryAsync();
    }

    // ------------------------------------------------------------------ Bookings

    private static Booking MapBooking(SqlDataReader r) => new()
    {
        Id = (string)r["Id"],
        CustomerId = (string)r["CustomerId"],
        VehicleId = (string)r["VehicleId"],
        ZoneId = (string)r["ZoneId"],
        FechaInicio = (DateTime)r["FechaInicio"],
        FechaFin = (DateTime)r["FechaFin"],
        MontoTotal = (decimal)r["MontoTotal"],
        Moneda = (string)r["Moneda"],
        Estado = (string)r["Estado"],
        CodigoQr = (string)r["CodigoQr"],
        CreatedAt = (DateTime)r["CreatedAt"],
        UpdatedAt = D(r, "UpdatedAt"),
    };

    public async Task<IEnumerable<Booking>> GetBookingsByCustomerAsync(string customerId)
    {
        await using var conn = await OpenAsync();
        await using var cmd = Cmd(conn, "SELECT * FROM aeropark.Bookings WHERE CustomerId = @c ORDER BY FechaInicio DESC", ("@c", customerId));
        return await QueryAsync(cmd, MapBooking);
    }

    public async Task<Booking?> GetActiveBookingByPlateAsync(string plate)
    {
        // Igual que el almacén en memoria, pero filtrando por la placa del vehículo de la reserva.
        var now = DateTime.UtcNow;
        await using var conn = await OpenAsync();
        await using var cmd = Cmd(conn, @"
            SELECT TOP 1 b.* FROM aeropark.Bookings b
            LEFT JOIN aeropark.Vehicles v ON v.Id = b.VehicleId
            WHERE b.Estado = 'CONFIRMED' AND b.FechaInicio <= @desde AND b.FechaFin >= @hasta
              AND (v.PlacaNormalizada = @p OR v.Id IS NULL)
            ORDER BY CASE WHEN v.PlacaNormalizada = @p THEN 0 ELSE 1 END, b.FechaInicio",
            ("@desde", now.AddHours(2)), ("@hasta", now.AddHours(-1)), ("@p", NormalizePlate(plate)));
        return (await QueryAsync(cmd, MapBooking)).FirstOrDefault();
    }

    public async Task AddBookingAsync(Booking booking)
    {
        await using var conn = await OpenAsync();
        await using var cmd = Cmd(conn, @"INSERT INTO aeropark.Bookings
            (Id, CustomerId, VehicleId, ZoneId, FechaInicio, FechaFin, MontoTotal, Moneda, Estado, CodigoQr, CreatedAt)
            VALUES (@Id, @c, @v, @z, @i, @f, @m, @mon, @e, @q, @created)",
            ("@Id", booking.Id), ("@c", booking.CustomerId), ("@v", booking.VehicleId), ("@z", booking.ZoneId),
            ("@i", booking.FechaInicio), ("@f", booking.FechaFin), ("@m", booking.MontoTotal), ("@mon", booking.Moneda),
            ("@e", booking.Estado), ("@q", booking.CodigoQr), ("@created", booking.CreatedAt));
        await cmd.ExecuteNonQueryAsync();
    }

    // ------------------------------------------------------------------ Stays

    private static Stay MapStay(SqlDataReader r) => new()
    {
        Id = (string)r["Id"],
        BookingId = S(r, "BookingId"),
        PlacaNormalizada = (string)r["PlacaNormalizada"],
        CarrilEntrada = (string)r["CarrilEntrada"],
        FechaIngreso = (DateTime)r["FechaIngreso"],
        CarrilSalida = S(r, "CarrilSalida"),
        FechaSalida = D(r, "FechaSalida"),
        MontoCalculado = (decimal)r["MontoCalculado"],
        EstadoCobro = (string)r["EstadoCobro"],
        CreatedAt = (DateTime)r["CreatedAt"],
        UpdatedAt = D(r, "UpdatedAt"),
    };

    public async Task<Stay?> GetActiveStayByPlateAsync(string plate)
    {
        await using var conn = await OpenAsync();
        await using var cmd = Cmd(conn, "SELECT TOP 1 * FROM aeropark.Stays WHERE PlacaNormalizada = @p AND FechaSalida IS NULL ORDER BY FechaIngreso DESC",
            ("@p", NormalizePlate(plate)));
        return (await QueryAsync(cmd, MapStay)).FirstOrDefault();
    }

    public async Task AddStayAsync(Stay stay)
    {
        await using var conn = await OpenAsync();
        await InsertStayAsync(conn, stay);
    }

    private static async Task InsertStayAsync(SqlConnection conn, Stay s)
    {
        await using var cmd = Cmd(conn, @"INSERT INTO aeropark.Stays
            (Id, BookingId, PlacaNormalizada, CarrilEntrada, FechaIngreso, CarrilSalida, FechaSalida, MontoCalculado, EstadoCobro, CreatedAt)
            VALUES (@Id, @b, @p, @ce, @fi, @cs, @fs, @m, @e, @c)",
            ("@Id", s.Id), ("@b", s.BookingId), ("@p", NormalizePlate(s.PlacaNormalizada)), ("@ce", s.CarrilEntrada),
            ("@fi", s.FechaIngreso), ("@cs", s.CarrilSalida), ("@fs", s.FechaSalida), ("@m", s.MontoCalculado),
            ("@e", s.EstadoCobro), ("@c", s.CreatedAt));
        await cmd.ExecuteNonQueryAsync();
    }

    public async Task UpdateStayAsync(Stay stay)
    {
        await using var conn = await OpenAsync();
        await using var cmd = Cmd(conn, @"UPDATE aeropark.Stays SET BookingId=@b, CarrilSalida=@cs, FechaSalida=@fs,
                MontoCalculado=@m, EstadoCobro=@e, UpdatedAt=SYSUTCDATETIME() WHERE Id=@Id",
            ("@Id", stay.Id), ("@b", stay.BookingId), ("@cs", stay.CarrilSalida), ("@fs", stay.FechaSalida),
            ("@m", stay.MontoCalculado), ("@e", stay.EstadoCobro));
        await cmd.ExecuteNonQueryAsync();
    }

    // ------------------------------------------------------------------ Tariffs

    public async Task<Tariff> GetCurrentTariffAsync()
    {
        await using var conn = await OpenAsync();
        await using var cmd = Cmd(conn, "SELECT TOP 1 * FROM aeropark.Tariffs WHERE IsActive = 1 ORDER BY Version DESC");
        var list = await QueryAsync(cmd, r => new Tariff
        {
            Id = (string)r["Id"],
            Version = (int)r["Version"],
            FraccionMinutos = (int)r["FraccionMinutos"],
            CostoFraccion = (decimal)r["CostoFraccion"],
            TopeDiario = (decimal)r["TopeDiario"],
            ToleranciaSalidaMinutos = (int)r["ToleranciaSalidaMinutos"],
            VigenciaDesde = (DateTime)r["VigenciaDesde"],
            VigenciaHasta = D(r, "VigenciaHasta"),
            IsActive = (bool)r["IsActive"],
            CreatedAt = (DateTime)r["CreatedAt"],
        });
        return list.FirstOrDefault() ?? new Tariff();
    }

    private static async Task InsertTariffAsync(SqlConnection conn, Tariff t)
    {
        await using var cmd = Cmd(conn, @"INSERT INTO aeropark.Tariffs
            (Id, Version, FraccionMinutos, CostoFraccion, TopeDiario, ToleranciaSalidaMinutos, VigenciaDesde, VigenciaHasta, IsActive, CreatedAt)
            VALUES (@Id, @v, @f, @c, @t, @tol, @d, @h, @a, @created)",
            ("@Id", t.Id), ("@v", t.Version), ("@f", t.FraccionMinutos), ("@c", t.CostoFraccion), ("@t", t.TopeDiario),
            ("@tol", t.ToleranciaSalidaMinutos), ("@d", t.VigenciaDesde), ("@h", t.VigenciaHasta), ("@a", t.IsActive),
            ("@created", t.CreatedAt));
        await cmd.ExecuteNonQueryAsync();
    }

    // ------------------------------------------------------------------ Lists

    public async Task<ListEntry?> GetListEntryAsync(string plate)
    {
        await using var conn = await OpenAsync();
        await using var cmd = Cmd(conn, @"SELECT TOP 1 * FROM aeropark.ListEntries
            WHERE PlacaNormalizada = @p AND IsActive = 1 AND (VigenciaHasta IS NULL OR VigenciaHasta > SYSUTCDATETIME())",
            ("@p", NormalizePlate(plate)));
        return (await QueryAsync(cmd, r => new ListEntry
        {
            Id = (string)r["Id"],
            PlacaNormalizada = (string)r["PlacaNormalizada"],
            TipoLista = (string)r["TipoLista"],
            Justificacion = (string)r["Justificacion"],
            VigenciaHasta = D(r, "VigenciaHasta"),
            IsActive = (bool)r["IsActive"],
            CreatedAt = (DateTime)r["CreatedAt"],
        })).FirstOrDefault();
    }

    private static async Task InsertListEntryAsync(SqlConnection conn, ListEntry e)
    {
        await using var cmd = Cmd(conn, @"INSERT INTO aeropark.ListEntries (Id, PlacaNormalizada, TipoLista, Justificacion, VigenciaHasta, IsActive, CreatedAt)
            VALUES (@Id, @p, @t, @j, @v, @a, @c)",
            ("@Id", e.Id), ("@p", NormalizePlate(e.PlacaNormalizada)), ("@t", e.TipoLista), ("@j", e.Justificacion),
            ("@v", e.VigenciaHasta), ("@a", e.IsActive), ("@c", e.CreatedAt));
        await cmd.ExecuteNonQueryAsync();
    }

    // ------------------------------------------------------------------ Security alerts

    public async Task<IEnumerable<SecurityAlert>> GetSecurityAlertsAsync()
    {
        await using var conn = await OpenAsync();
        await using var cmd = Cmd(conn, "SELECT * FROM aeropark.SecurityAlerts ORDER BY CreatedAt DESC");
        return await QueryAsync(cmd, r => new SecurityAlert
        {
            Id = (string)r["Id"],
            PlacaNormalizada = (string)r["PlacaNormalizada"],
            DelitoReportado = (string)r["DelitoReportado"],
            FuenteBoletin = (string)r["FuenteBoletin"],
            ConfianzaCoincidencia = (double)r["ConfianzaCoincidencia"],
            EstadoDictamen = (string)r["EstadoDictamen"],
            DictaminadoPor = S(r, "DictaminadoPor"),
            JustificacionDictamen = S(r, "JustificacionDictamen"),
            FechaDictamen = D(r, "FechaDictamen"),
            CreatedAt = (DateTime)r["CreatedAt"],
            UpdatedAt = D(r, "UpdatedAt"),
        });
    }

    public async Task AddSecurityAlertAsync(SecurityAlert alert)
    {
        await using var conn = await OpenAsync();
        await InsertAlertAsync(conn, alert);
    }

    private static async Task InsertAlertAsync(SqlConnection conn, SecurityAlert a)
    {
        await using var cmd = Cmd(conn, @"INSERT INTO aeropark.SecurityAlerts
            (Id, PlacaNormalizada, DelitoReportado, FuenteBoletin, ConfianzaCoincidencia, EstadoDictamen, DictaminadoPor, JustificacionDictamen, FechaDictamen, CreatedAt)
            VALUES (@Id, @p, @d, @f, @c, @e, @por, @j, @fd, @created)",
            ("@Id", a.Id), ("@p", NormalizePlate(a.PlacaNormalizada)), ("@d", a.DelitoReportado), ("@f", a.FuenteBoletin),
            ("@c", a.ConfianzaCoincidencia), ("@e", a.EstadoDictamen), ("@por", a.DictaminadoPor),
            ("@j", a.JustificacionDictamen), ("@fd", a.FechaDictamen), ("@created", a.CreatedAt));
        await cmd.ExecuteNonQueryAsync();
    }

    public async Task UpdateSecurityAlertAsync(SecurityAlert alert)
    {
        await using var conn = await OpenAsync();
        await using var cmd = Cmd(conn, @"UPDATE aeropark.SecurityAlerts SET EstadoDictamen=@e, DictaminadoPor=@por,
                JustificacionDictamen=@j, FechaDictamen=@fd, UpdatedAt=SYSUTCDATETIME() WHERE Id=@Id",
            ("@Id", alert.Id), ("@e", alert.EstadoDictamen), ("@por", alert.DictaminadoPor),
            ("@j", alert.JustificacionDictamen), ("@fd", alert.FechaDictamen));
        await cmd.ExecuteNonQueryAsync();
    }

    // ------------------------------------------------------------------ Access events & revenue

    public async Task LogAccessEventAsync(AccessEvent e)
    {
        await using var conn = await OpenAsync();
        await using var cmd = Cmd(conn, @"INSERT INTO aeropark.AccessEvents
            (Id, LaneId, LaneType, PlacaNormalizada, ConfianzaLpr, Decision, Motivo, EvidenciaImageUrl, Timestamp, CreatedAt)
            VALUES (@Id, @l, @lt, @p, @c, @d, @m, @img, @ts, @created)",
            ("@Id", e.Id), ("@l", e.LaneId), ("@lt", e.LaneType), ("@p", e.PlacaNormalizada), ("@c", e.ConfianzaLpr),
            ("@d", e.Decision), ("@m", e.Motivo), ("@img", e.EvidenciaImageUrl), ("@ts", e.Timestamp), ("@created", e.CreatedAt));
        await cmd.ExecuteNonQueryAsync();
    }

    public async Task<IEnumerable<AccessEvent>> GetRecentEventsAsync(int limit = 10)
    {
        await using var conn = await OpenAsync();
        await using var cmd = Cmd(conn, "SELECT TOP (@n) * FROM aeropark.AccessEvents ORDER BY Timestamp DESC", ("@n", Math.Clamp(limit, 1, 500)));
        return await QueryAsync(cmd, r => new AccessEvent
        {
            Id = (string)r["Id"],
            LaneId = (string)r["LaneId"],
            LaneType = (string)r["LaneType"],
            PlacaNormalizada = (string)r["PlacaNormalizada"],
            ConfianzaLpr = (double)r["ConfianzaLpr"],
            Decision = (string)r["Decision"],
            Motivo = (string)r["Motivo"],
            EvidenciaImageUrl = S(r, "EvidenciaImageUrl"),
            Timestamp = (DateTime)r["Timestamp"],
            CreatedAt = (DateTime)r["CreatedAt"],
        });
    }

    public async Task<decimal> GetTodayCashlessRevenueAsync()
    {
        await using var conn = await OpenAsync();
        await using var cmd = Cmd(conn, "SELECT Monto FROM aeropark.DailyRevenue WHERE Dia = @d", ("@d", TodayMexico()));
        var v = await cmd.ExecuteScalarAsync();
        return v is decimal m ? m : 0m;
    }

    public async Task AddCashlessRevenueAsync(decimal amount)
    {
        await using var conn = await OpenAsync();
        await using var cmd = Cmd(conn, @"
            UPDATE aeropark.DailyRevenue SET Monto = Monto + @m WHERE Dia = @d;
            IF @@ROWCOUNT = 0 INSERT INTO aeropark.DailyRevenue (Dia, Monto) VALUES (@d, @m);",
            ("@d", TodayMexico()), ("@m", amount));
        await cmd.ExecuteNonQueryAsync();
    }

    // ------------------------------------------------------------------ Barrier state

    public async Task<string> GetBarrierStatusAsync()
    {
        await using var conn = await OpenAsync();
        await using var cmd = Cmd(conn, "SELECT [Value] FROM aeropark.SystemState WHERE [Key] = 'BarrierStatus'");
        return (await cmd.ExecuteScalarAsync()) as string ?? "CLOSED";
    }

    public async Task SetBarrierStatusAsync(string status)
    {
        await using var conn = await OpenAsync();
        await SetStateAsync(conn, "BarrierStatus", status);
    }

    private static async Task SetStateAsync(SqlConnection conn, string key, string value)
    {
        await using var cmd = Cmd(conn, @"
            UPDATE aeropark.SystemState SET [Value] = @v, UpdatedAt = SYSUTCDATETIME() WHERE [Key] = @k;
            IF @@ROWCOUNT = 0 INSERT INTO aeropark.SystemState ([Key], [Value]) VALUES (@k, @v);",
            ("@k", key), ("@v", value));
        await cmd.ExecuteNonQueryAsync();
    }
}
