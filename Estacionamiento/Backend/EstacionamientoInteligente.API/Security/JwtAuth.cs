using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace AirportParking.API.Security;

/// <summary>
/// JWT HS256 mínimo, sin paquetes NuGet extra (solo BCL).
/// La clave se lee de la configuración "Jwt:Key" (en Azure App Service: variable Jwt__Key).
/// </summary>
public sealed class JwtTokenService
{
    private readonly byte[] _key;
    private readonly string _issuer;
    private readonly TimeSpan _lifetime;

    public const string ClaimCustomerId = "sub";
    public const string ClaimEmail = "email";
    public const string ClaimRole = "role";

    public JwtTokenService(IConfiguration config, ILogger<JwtTokenService> logger)
    {
        var key = config["Jwt:Key"];
        if (string.IsNullOrWhiteSpace(key) || key.Length < 32)
        {
            // Sin clave configurada: se genera una aleatoria. Los tokens dejan de servir al reiniciar.
            logger.LogWarning("Jwt:Key no configurada (o < 32 caracteres). Se usa una clave temporal; configura Jwt__Key en Azure.");
            _key = RandomNumberGenerator.GetBytes(48);
        }
        else
        {
            _key = Encoding.UTF8.GetBytes(key);
        }

        _issuer = config["Jwt:Issuer"] ?? "aeropark-api";
        var hours = int.TryParse(config["Jwt:Hours"], out var h) && h > 0 ? h : 12;
        _lifetime = TimeSpan.FromHours(hours);
    }

    public string CreateToken(string customerId, string email, string role)
    {
        var now = DateTimeOffset.UtcNow;
        var header = new Dictionary<string, object> { ["alg"] = "HS256", ["typ"] = "JWT" };
        var payload = new Dictionary<string, object>
        {
            [ClaimCustomerId] = customerId,
            [ClaimEmail] = email,
            [ClaimRole] = role.ToUpperInvariant(),
            ["iss"] = _issuer,
            ["iat"] = now.ToUnixTimeSeconds(),
            ["exp"] = now.Add(_lifetime).ToUnixTimeSeconds(),
        };

        var unsigned = $"{B64(JsonSerializer.SerializeToUtf8Bytes(header))}.{B64(JsonSerializer.SerializeToUtf8Bytes(payload))}";
        return $"{unsigned}.{B64(Sign(unsigned))}";
    }

    public ClaimsPrincipal? Validate(string token)
    {
        var parts = token.Split('.');
        if (parts.Length != 3) return null;

        byte[] signature;
        try { signature = FromB64(parts[2]); } catch { return null; }
        var expected = Sign($"{parts[0]}.{parts[1]}");
        if (!CryptographicOperations.FixedTimeEquals(signature, expected)) return null;

        try
        {
            using var header = JsonDocument.Parse(FromB64(parts[0]));
            if (header.RootElement.GetProperty("alg").GetString() != "HS256") return null;

            using var doc = JsonDocument.Parse(FromB64(parts[1]));
            var root = doc.RootElement;
            if (root.GetProperty("iss").GetString() != _issuer) return null;
            if (DateTimeOffset.UtcNow.ToUnixTimeSeconds() >= root.GetProperty("exp").GetInt64()) return null;

            var claims = new List<Claim>
            {
                new(ClaimCustomerId, root.GetProperty(ClaimCustomerId).GetString() ?? ""),
                new(ClaimEmail, root.GetProperty(ClaimEmail).GetString() ?? ""),
                new(ClaimRole, root.GetProperty(ClaimRole).GetString() ?? "CUSTOMER"),
            };
            return new ClaimsPrincipal(new ClaimsIdentity(claims, "Bearer", ClaimCustomerId, ClaimRole));
        }
        catch
        {
            return null;
        }
    }

    private byte[] Sign(string data) => HMACSHA256.HashData(_key, Encoding.ASCII.GetBytes(data));

    private static string B64(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static byte[] FromB64(string s)
    {
        s = s.Replace('-', '+').Replace('_', '/');
        return Convert.FromBase64String(s.PadRight(s.Length + (4 - s.Length % 4) % 4, '='));
    }
}

public static class JwtAuthExtensions
{
    private static readonly string[] AdminRoles = ["ADMIN", "SUPERVISOR"];

    /// <summary>Lee "Authorization: Bearer ..." y llena HttpContext.User si el token es válido.</summary>
    public static IApplicationBuilder UseJwtAuth(this IApplicationBuilder app) =>
        app.Use(async (context, next) =>
        {
            var header = context.Request.Headers.Authorization.ToString();
            if (header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            {
                var jwt = context.RequestServices.GetRequiredService<JwtTokenService>();
                var principal = jwt.Validate(header["Bearer ".Length..].Trim());
                if (principal != null) context.User = principal;
            }
            await next();
        });

    public static bool IsAuthenticatedUser(this HttpContext ctx) => ctx.User.Identity?.IsAuthenticated == true;

    public static bool IsAdmin(this HttpContext ctx) =>
        ctx.IsAuthenticatedUser() && AdminRoles.Contains(ctx.User.FindFirst(JwtTokenService.ClaimRole)?.Value);

    public static string? CustomerId(this HttpContext ctx) =>
        ctx.IsAuthenticatedUser() ? ctx.User.FindFirst(JwtTokenService.ClaimCustomerId)?.Value : null;

    /// <summary>
    /// La Raspberry se identifica con el encabezado X-Device-Key = Edge:DeviceKey (variable Edge__DeviceKey).
    /// Si no hay clave configurada, se acepta (modo compatibilidad para no romper la Raspberry).
    /// </summary>
    public static bool IsTrustedDevice(this HttpContext ctx)
    {
        var expected = ctx.RequestServices.GetRequiredService<IConfiguration>()["Edge:DeviceKey"];
        if (string.IsNullOrWhiteSpace(expected)) return true;
        var provided = ctx.Request.Headers["X-Device-Key"].ToString();
        return CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(provided), Encoding.UTF8.GetBytes(expected));
    }

    /// <summary>Requiere un JWT válido (cliente o admin).</summary>
    public static TBuilder RequireUser<TBuilder>(this TBuilder builder) where TBuilder : IEndpointConventionBuilder =>
        builder.AddEndpointFilter(async (ctx, next) =>
            ctx.HttpContext.IsAuthenticatedUser()
                ? await next(ctx)
                : Results.Json(new { error = "Sesión requerida. Inicia sesión de nuevo." }, statusCode: 401));

    /// <summary>Requiere JWT con rol ADMIN/SUPERVISOR.</summary>
    public static TBuilder RequireAdmin<TBuilder>(this TBuilder builder) where TBuilder : IEndpointConventionBuilder =>
        builder.AddEndpointFilter(async (ctx, next) =>
        {
            if (!ctx.HttpContext.IsAuthenticatedUser())
                return Results.Json(new { error = "Sesión requerida." }, statusCode: 401);
            return ctx.HttpContext.IsAdmin()
                ? await next(ctx)
                : Results.Json(new { error = "Solo personal de operación." }, statusCode: 403);
        });

    /// <summary>Acepta un admin con JWT o la Raspberry con X-Device-Key.</summary>
    public static TBuilder RequireAdminOrDevice<TBuilder>(this TBuilder builder) where TBuilder : IEndpointConventionBuilder =>
        builder.AddEndpointFilter(async (ctx, next) =>
        {
            var http = ctx.HttpContext;
            if (http.IsAdmin() || http.IsTrustedDevice())
                return await next(ctx);
            return Results.Json(new { error = "No autorizado." }, statusCode: http.IsAuthenticatedUser() ? 403 : 401);
        });
}
