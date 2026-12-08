using System.Security.Cryptography;
using System.Text;
using AirportParking.Application.Common.Interfaces;
using AirportParking.Application.DTOs;
using AirportParking.Domain.Entities;
using AirportParking.Infrastructure;
using AirportParking.Infrastructure.Azure;
using AirportParking.API.Security;
using AirportParking.API.Iot;

var builder = WebApplication.CreateBuilder(args);

builder.Configuration.AddJsonFile("appsettings.Local.json", optional: true, reloadOnChange: true);

// Configurar Servicios de Arquitectura Limpia
builder.Services.AddOpenApi();
builder.Services.AddInfrastructureServices(sqlConnectionString: builder.Configuration.GetConnectionString("Sql"));
builder.Services.AddSingleton<JwtTokenService>();

// Habilitar CORS para permitir llamadas desde el Panel Admin Web y la App Móvil Expo
builder.Services.AddCors(options =>
{
    options.AddPolicy("AllowAll", policy =>
    {
        // En Azure: Cors__AllowedOrigins = "https://mi-web.azurestaticapps.net,https://otro.com".
        // Si está vacío se permite todo (la app nativa no usa CORS; solo afecta a la versión web).
        var origins = (builder.Configuration["Cors:AllowedOrigins"] ?? "")
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (origins.Length > 0)
            policy.WithOrigins(origins).AllowAnyMethod().AllowAnyHeader();
        else
            policy.AllowAnyOrigin().AllowAnyMethod().AllowAnyHeader();
    });
});

var app = builder.Build();

app.UseCors("AllowAll");
app.UseJwtAuth();

// Salud para Azure App Service (Health check) y pruebas rápidas desde el celular.
app.MapGet("/health", () => Results.Ok(new { status = "ok", timestamp = DateTime.UtcNow }));
app.MapGet("/api/health", () => Results.Ok(new { status = "ok", timestamp = DateTime.UtcNow }));
// Comprueba la base de datos (Azure SQL o memoria). La primera llamada puede tardar si la base estaba en pausa.
app.MapGet("/api/health/db", async (IParkingStore store) =>
{
    try
    {
        var bays = (await store.GetAllBaysAsync()).Count();
        return Results.Ok(new { status = "ok", store = store.GetType().Name, bays });
    }
    catch (Exception ex)
    {
        return Results.Json(new { status = "error", store = store.GetType().Name, error = ex.GetType().Name, message = ex.Message }, statusCode: 503);
    }
});

if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
}

// ==============================================================================
// 1. Endpoints de Autenticación (/api/v1/auth)
// ==============================================================================
var authGroup = app.MapGroup("/api/v1/auth").WithTags("Authentication");

authGroup.MapPost("/login", async (LoginRequest request, IParkingStore store, IPasswordHasher hasher, JwtTokenService jwt) =>
{
    var emailHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(request.Email.ToLowerInvariant())));
    var customer = await store.GetCustomerByEmailHashAsync(emailHash);

    if (customer == null || !hasher.VerifyPassword(request.Password, customer.PasswordHash, customer.PasswordSalt))
    {
        return Results.Json(new { error = "Credenciales incorrectas o usuario no registrado." }, statusCode: 401);
    }

    var token = jwt.CreateToken(customer.Id, request.Email, customer.Role);
    return Results.Ok(new AuthResponse(token, customer.Id, customer.Nombre, request.Email, customer.Role));
});

authGroup.MapGet("/me", (HttpContext ctx) => Results.Ok(new
{
    customerId = ctx.CustomerId(),
    email = ctx.User.FindFirst(JwtTokenService.ClaimEmail)?.Value,
    role = ctx.User.FindFirst(JwtTokenService.ClaimRole)?.Value
})).RequireUser();

authGroup.MapPost("/register", async (RegisterRequest request, IParkingStore store, IPasswordHasher hasher, ICryptographyService crypto, JwtTokenService jwt) =>
{
    var emailHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(request.Email.ToLowerInvariant())));
    var existing = await store.GetCustomerByEmailHashAsync(emailHash);
    if (existing != null)
    {
        return Results.Conflict(new { error = "Ya existe una cuenta registrada con este correo electrónico." });
    }

    var (hash, salt) = hasher.HashPassword(request.Password);
    var newCustomer = new Customer
    {
        Id = $"cust-{Guid.NewGuid():N}"[..12],
        Nombre = request.Nombre,
        CorreoCifrado = crypto.Encrypt(request.Email),
        CorreoHash = emailHash,
        TelefonoCifrado = crypto.Encrypt(request.Telefono),
        PasswordHash = hash,
        PasswordSalt = salt,
        Estado = "ACTIVE"
    };

    await store.AddCustomerAsync(newCustomer);

    if (!string.IsNullOrWhiteSpace(request.Placa))
    {
        var normalizedPlate = request.Placa.ToUpperInvariant().Trim();
        var vehicle = new Vehicle
        {
            Id = $"veh-{Guid.NewGuid():N}"[..12],
            CustomerId = newCustomer.Id,
            PlacaNormalizada = normalizedPlate,
            Alias = !string.IsNullOrWhiteSpace(request.MarcaModelo) ? request.MarcaModelo : "Auto Principal",
            Marca = !string.IsNullOrWhiteSpace(request.MarcaModelo) ? request.MarcaModelo.Split(' ').FirstOrDefault() ?? "Auto" : "Auto",
            Modelo = request.MarcaModelo ?? "Sedan",
            Color = "Blanco",
            EsPredeterminado = true,
            IsActive = true,
            CreatedAt = DateTime.UtcNow
        };
        await store.AddVehicleAsync(vehicle);
    }

    var token = jwt.CreateToken(newCustomer.Id, request.Email, "CUSTOMER");
    return Results.Created($"/api/v1/auth/me", new AuthResponse(token, newCustomer.Id, newCustomer.Nombre, request.Email, "CUSTOMER"));
});

// ==============================================================================
// 2. Endpoints de Vehículos (/api/v1/vehicles)
// ==============================================================================
var vehicleGroup = app.MapGroup("/api/v1/vehicles").WithTags("Vehicles").RequireUser();

// El cliente solo ve lo suyo (customerId del token). Un admin puede consultar otro con ?customerId=.
static string ResolveCustomerId(HttpContext ctx, string? requested) =>
    ctx.IsAdmin() && !string.IsNullOrWhiteSpace(requested) ? requested : ctx.CustomerId()!;

vehicleGroup.MapGet("/", async (HttpContext ctx, IParkingStore store, string? customerId) =>
{
    var cid = ResolveCustomerId(ctx, customerId);
    var vehicles = await store.GetVehiclesByCustomerAsync(cid);
    var dtos = vehicles.Select(v => new VehicleDto(
        v.Id,
        v.CustomerId,
        v.PlacaNormalizada,
        v.Alias,
        v.Marca,
        v.Modelo,
        v.Color,
        v.EsPredeterminado
    ));
    return Results.Ok(dtos);
});

vehicleGroup.MapPost("/", async (HttpContext ctx, RegisterVehicleRequest req, IParkingStore store, string? customerId) =>
{
    var cid = ResolveCustomerId(ctx, customerId);
    var cleanPlate = req.Placa.Replace("-", "").Replace(" ", "").Trim().ToUpperInvariant();

    var vehicle = new Vehicle
    {
        Id = $"veh-{Guid.NewGuid():N}"[..10],
        CustomerId = cid,
        PlacaNormalizada = cleanPlate,
        Alias = req.Alias ?? req.Placa,
        Marca = req.Marca ?? "AeroPark Car",
        Modelo = req.Modelo ?? "Modelo Standard",
        Color = req.Color ?? "Blanco",
        EsPredeterminado = req.EsPredeterminado,
        IsActive = true
    };

    await store.AddVehicleAsync(vehicle);
    return Results.Created($"/api/v1/vehicles/{vehicle.Id}", vehicle);
});

// ==============================================================================
// 3. Endpoints de Reservas (/api/v1/bookings)
// ==============================================================================
var bookingGroup = app.MapGroup("/api/v1/bookings").WithTags("Bookings");

bookingGroup.MapGet("/availability", async (IParkingStore store) =>
{
    var bays = (await store.GetAllBaysAsync()).ToList();
    var freeCount = bays.Count(b => b.Status == "free");
    var occupancyPercent = Math.Round(((4 - freeCount) / 4.0) * 100);

    var availability = new List<TerminalAvailabilityDto>
    {
        new("T2", "Terminal 2 (Banco de Pruebas 4 Cajones)", 4, freeCount, $"{occupancyPercent}%", 45.00m),
        new("T1", "Terminal 1 (Larga Estancia Techada)", 250, 120, "52%", 35.00m)
    };

    return Results.Ok(availability);
});

bookingGroup.MapPost("/", async (HttpContext ctx, CreateBookingRequest req, IParkingStore store) =>
{
    var booking = new Booking
    {
        Id = $"book-{Guid.NewGuid():N}"[..10],
        CustomerId = ResolveCustomerId(ctx, req.CustomerId),
        VehicleId = req.VehicleId,
        ZoneId = req.Zone,
        FechaInicio = req.FechaInicio,
        FechaFin = req.FechaFin,
        MontoTotal = req.MontoTotal,
        Estado = "CONFIRMED",
        CodigoQr = $"AEROPARK-{Guid.NewGuid():N}"[..18].ToUpperInvariant()
    };

    await store.AddBookingAsync(booking);
    return Results.Created($"/api/v1/bookings/{booking.Id}", booking);
}).RequireUser();

bookingGroup.MapGet("/my", async (HttpContext ctx, IParkingStore store, string? customerId) =>
{
    var cid = ResolveCustomerId(ctx, customerId);
    var bookings = await store.GetBookingsByCustomerAsync(cid);
    return Results.Ok(bookings);
}).RequireUser();

// ==============================================================================
// 4. Endpoints de Acceso LPR y Barrera (/api/v1/access)
// ==============================================================================
// Raspberry (X-Device-Key) o personal de operación (JWT ADMIN).
var accessGroup = app.MapGroup("/api/v1/access").WithTags("Access & Lanes").RequireAdminOrDevice();

accessGroup.MapPost("/evaluate", async (AccessEvaluationRequest request, IAccessDecisionService decisionService) =>
{
    var result = await decisionService.EvaluateAccessAsync(request);
    return Results.Ok(result);
});

accessGroup.MapPost("/barrier", async (BarrierCommandRequest request, IAccessDecisionService decisionService, IConfiguration config) =>
{
    var ok = await decisionService.SetBarrierStateAsync(request.LaneId, request.Command, request.Reason);

    // Si hay IoT Hub configurado, la orden también llega a la Raspberry real (direct method "comando").
    var accion = request.Command.ToUpperInvariant() switch
    {
        "OPEN" => "ABRIR",
        "CLOSE" => "CERRAR",
        "EMERGENCY_LOCK" => "EMERGENCIA",
        "DISARM" => "DESARMAR",
        _ => null,
    };
    object? raspberry = null;
    if (accion != null && !string.IsNullOrWhiteSpace(config["Iot:HubHost"]))
    {
        var objetivo = request.LaneId is "carril-02" or "salida" ? "salida" : "entrada";
        var (enviado, _, detalle) = await IotEndpoints.EnviarComandoAsync(config, accion, objetivo);
        raspberry = new { enviado, accion, objetivo, detalle };
    }
    return Results.Ok(new { success = ok, command = request.Command, raspberry });
});

// ==============================================================================
// 5. Endpoints de Simulación de 4 Cajones IoT (/api/v1/bays)
// ==============================================================================
var bayGroup = app.MapGroup("/api/v1/bays").WithTags("Parking Bays IoT");

bayGroup.MapGet("/", async (IParkingStore store) =>
{
    var bays = await store.GetAllBaysAsync();
    var dtos = bays.Select(b =>
    {
        var elapsed = b.OccupiedSince.HasValue
            ? (DateTime.UtcNow - b.OccupiedSince.Value).ToString(@"hh\:mm\:ss")
            : "00:00:00";

        return new ParkingBayDto(
            b.Id,
            b.BayNumber,
            b.Name,
            b.Status,
            b.CurrentPlate,
            b.CurrentVehicle,
            b.SensorDistance,
            elapsed,
            b.RatePerHour
        );
    });
    return Results.Ok(dtos);
});

bayGroup.MapPost("/{id}/toggle", async (string id, HttpContext context, IParkingStore store, IAzureServiceBusService bus) =>
{
    ToggleBayRequest? req = null;
    if (context.Request.ContentLength > 0 && context.Request.HasJsonContentType())
    {
        try { req = await context.Request.ReadFromJsonAsync<ToggleBayRequest>(); } catch { }
    }
    var bay = await store.GetBayByIdAsync(id);
    if (bay == null)
        return Results.NotFound(new { error = $"Cajón {id} no encontrado" });

    if (bay.Status == "free")
    {
        bay.Status = req?.NewStatus ?? "occupied";
        bay.CurrentPlate = req?.Plate ?? "NUE-901-B";
        bay.CurrentVehicle = req?.Vehicle ?? "BMW i4 M50";
        bay.SensorDistance = "19 cm";
        bay.OccupiedSince = DateTime.UtcNow;

        await store.LogAccessEventAsync(new AccessEvent
        {
            LaneId = "sim-bay-lane",
            LaneType = "OCCUPANCY",
            PlacaNormalizada = bay.CurrentPlate.Replace("-", ""),
            ConfianzaLpr = 1.0,
            Decision = "ALLOW",
            Motivo = $"Ocupación Sensor HC-SR04 en {bay.Name}",
            Timestamp = DateTime.UtcNow
        });

        _ = bus.PublishEventAsync("BAY_OCCUPIED", new
        {
            BayId = bay.Id,
            BayNumber = bay.BayNumber,
            Status = bay.Status,
            Plate = bay.CurrentPlate,
            Vehicle = bay.CurrentVehicle,
            Timestamp = DateTime.UtcNow
        });
    }
    else
    {
        var fee = 45.00m;
        await store.AddCashlessRevenueAsync(fee);
        await store.LogAccessEventAsync(new AccessEvent
        {
            LaneId = "sim-bay-lane",
            LaneType = "OCCUPANCY",
            PlacaNormalizada = bay.CurrentPlate.Replace("-", ""),
            ConfianzaLpr = 1.0,
            Decision = "ALLOW",
            Motivo = $"Salida de {bay.Name} · Cobro Apple Pay (${fee:F2} MXN)",
            Timestamp = DateTime.UtcNow
        });

        _ = bus.PublishEventAsync("BAY_VACATED", new
        {
            BayId = bay.Id,
            BayNumber = bay.BayNumber,
            Status = "free",
            PreviousPlate = bay.CurrentPlate,
            FeeCharged = fee,
            Timestamp = DateTime.UtcNow
        });

        bay.Status = "free";
        bay.CurrentPlate = "—";
        bay.CurrentVehicle = "Despejado";
        bay.SensorDistance = "> 150 cm";
        bay.OccupiedSince = null;
    }

    await store.UpdateBayAsync(bay);

    var elapsed = bay.OccupiedSince.HasValue
        ? (DateTime.UtcNow - bay.OccupiedSince.Value).ToString(@"hh\:mm\:ss")
        : "00:00:00";

    return Results.Ok(new ParkingBayDto(
        bay.Id,
        bay.BayNumber,
        bay.Name,
        bay.Status,
        bay.CurrentPlate,
        bay.CurrentVehicle,
        bay.SensorDistance,
        elapsed,
        bay.RatePerHour
    ));
}).RequireAdminOrDevice();

// ==============================================================================
// 6. Dashboard Administrativo y Telemetría (/api/v1/admin)
// ==============================================================================
var adminGroup = app.MapGroup("/api/v1/admin").WithTags("Admin & Operations").RequireAdmin();

adminGroup.MapGet("/dashboard", async (IParkingStore store) =>
{
    var bays = (await store.GetAllBaysAsync()).ToList();
    var freeCount = bays.Count(b => b.Status == "free");
    var occupiedCount = bays.Count(b => b.Status == "occupied");
    var evCount = bays.Count(b => b.Status == "ev");
    var revenue = await store.GetTodayCashlessRevenueAsync();
    var barrier = await store.GetBarrierStatusAsync();

    var bayDtos = bays.Select(b =>
    {
        var elapsed = b.OccupiedSince.HasValue
            ? (DateTime.UtcNow - b.OccupiedSince.Value).ToString(@"hh\:mm\:ss")
            : "00:00:00";

        return new ParkingBayDto(
            b.Id,
            b.BayNumber,
            b.Name,
            b.Status,
            b.CurrentPlate,
            b.CurrentVehicle,
            b.SensorDistance,
            elapsed,
            b.RatePerHour
        );
    }).ToList();

    var occupancyPercent = $"{Math.Round(((4 - freeCount) / 4.0) * 100)}%";

    return Results.Ok(new DashboardSummaryDto(
        TotalBays: 4,
        FreeBays: freeCount,
        OccupiedBays: occupiedCount,
        EvBays: evCount,
        OccupancyPercentage: occupancyPercent,
        TodayCashlessRevenue: revenue,
        BarrierStatus: barrier,
        Bays: bayDtos
    ));
});

adminGroup.MapGet("/events", async (IParkingStore store) =>
{
    var events = await store.GetRecentEventsAsync(20);
    return Results.Ok(events);
});

adminGroup.MapGet("/alerts", async (IParkingStore store) =>
{
    var alerts = await store.GetSecurityAlertsAsync();
    return Results.Ok(alerts);
});

// ==============================================================================
// 7. Endpoints de Servicios Cloud Azure (/api/v1/azure)
// ==============================================================================
var azureGroup = app.MapGroup("/api/v1/azure").WithTags("Azure Cloud Services");

azureGroup.MapGet("/status", async (
    IAzureVisionService vision,
    IAzureCommunicationService comms,
    IAzureServiceBusService bus,
    IAzureBlobService blob,
    AzureSettings settings) =>
{
    var visionOk = await vision.PingAsync();
    var commsOk = await comms.PingAsync();
    var busOk = await bus.PingAsync();
    var blobOk = await blob.PingAsync();

    return Results.Ok(new
    {
        timestamp = DateTime.UtcNow,
        status = (visionOk && commsOk && busOk) ? "ONLINE" : "PARTIAL",
        services = new
        {
            computerVision = new
            {
                status = visionOk ? "CONNECTED" : "UNREACHABLE",
                endpoint = settings.ComputerVision.Endpoint,
                region = settings.ComputerVision.Region
            },
            communicationServices = new
            {
                status = commsOk ? "CONNECTED" : "UNREACHABLE",
                endpoint = settings.CommunicationServices.Endpoint
            },
            serviceBus = new
            {
                status = busOk ? "CONNECTED" : "UNREACHABLE",
                @namespace = settings.ServiceBus.Namespace,
                queue = settings.ServiceBus.QueueName
            },
            blobStorage = new
            {
                status = blobOk ? "CONFIGURED" : "PENDING",
                account = settings.BlobStorage.AccountName,
                container = settings.BlobStorage.ContainerName
            }
        }
    });
});

azureGroup.MapPost("/vision/ocr", async (HttpRequest request, IAzureVisionService vision) =>
{
    if (request.ContentType?.StartsWith("application/json") == true)
    {
        var body = await request.ReadFromJsonAsync<VisionUrlRequest>();
        if (!string.IsNullOrEmpty(body?.ImageUrl))
        {
            var recognized = await vision.AnalyzePlateFromUrlAsync(body.ImageUrl);
            return Results.Ok(new { success = recognized != null, plate = recognized });
        }
    }

    using var ms = new MemoryStream();
    await request.Body.CopyToAsync(ms);
    var bytes = ms.ToArray();
    if (bytes.Length > 0)
    {
        var recognized = await vision.AnalyzePlateImageAsync(bytes);
        return Results.Ok(new { success = recognized != null, plate = recognized });
    }

    return Results.BadRequest(new { error = "Debe enviar imagen binaria en el body o un JSON con 'imageUrl'." });
}).RequireAdminOrDevice();

azureGroup.MapPost("/servicebus/test", async (AzureTestMessageRequest req, IAzureServiceBusService bus) =>
{
    var ok = await bus.PublishEventAsync("MANUAL_DIAGNOSTIC_TEST", new
    {
        message = req.Message ?? "Prueba de conectividad Azure Service Bus",
        dispatchedAt = DateTime.UtcNow
    });
    return Results.Ok(new { success = ok, queue = "estacionamiento-events" });
}).RequireAdminOrDevice();

azureGroup.MapPost("/communication/alert", async (AzureAlertRequest req, IAzureCommunicationService comms) =>
{
    var ok = await comms.SendSecurityAlertAsync(req.Message ?? "Alerta de Seguridad Aeropark", req.Recipient);
    return Results.Ok(new { success = ok });
}).RequireAdminOrDevice();

// Raspberry Pi vía Azure IoT Hub (Event Grid -> backend -> SQL) y estado para la app
app.MapIotEndpoints();

app.Run();

public record VisionUrlRequest(string? ImageUrl);
public record AzureTestMessageRequest(string? Message);
public record AzureAlertRequest(string? Message, string? Recipient);
