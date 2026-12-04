// ============================================================================
// JwtSigningKeyProvider.cs — Clave que firma los tokens de sesión
// ============================================================================
// Cada instalación tiene su propia clave. Se genera al azar en el primer
// arranque y se guarda cifrada (protección de datos de ASP.NET, la misma que
// usa SecretProtector) en {ContentRoot}/Data/security/jwt-signing.key.
//
// Si el fichero falta o no se puede descifrar (otro equipo, otra cuenta del
// servicio, fichero dañado) se genera una clave nueva: la única consecuencia
// es que los tokens emitidos con la anterior dejan de valer y hay que volver
// a iniciar sesión. Si tampoco se puede guardar, la clave vive solo en memoria
// hasta el siguiente arranque.
//
// La clave no se configura en appsettings ni en el Excel, y no sale de aquí.
// ============================================================================

using System.Security.Cryptography;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.IdentityModel.Tokens;

namespace SW.PC.API.Backend.Services;

public interface IJwtSigningKeyProvider
{
    byte[] GetKey();

    /// <summary>True si en este arranque hubo que generar una clave nueva.</summary>
    bool WasGenerated { get; }
}

public sealed class JwtSigningKeyProvider : IJwtSigningKeyProvider
{
    private const string Purpose = "Aquafrisch.Auth.JwtSigningKey.v1";
    private const int KeySizeBytes = 64;
    private const int MinimumKeySizeBytes = 32;

    private readonly IDataProtector _protector;
    private readonly string _keyFilePath;
    private readonly ILogger<JwtSigningKeyProvider> _logger;
    private readonly Lazy<byte[]> _key;

    public JwtSigningKeyProvider(
        IDataProtectionProvider dataProtection,
        string keyFilePath,
        ILogger<JwtSigningKeyProvider> logger)
    {
        _protector = dataProtection.CreateProtector(Purpose);
        _keyFilePath = keyFilePath;
        _logger = logger;
        _key = new Lazy<byte[]>(LoadOrCreate);
    }

    public bool WasGenerated { get; private set; }

    public byte[] GetKey() => _key.Value;

    private byte[] LoadOrCreate()
    {
        if (File.Exists(_keyFilePath))
        {
            try
            {
                var key = _protector.Unprotect(File.ReadAllBytes(_keyFilePath));
                if (key.Length >= MinimumKeySizeBytes)
                {
                    return key;
                }
                _logger.LogWarning("🔑 La clave de firma de tokens guardada es demasiado corta: se genera una nueva");
            }
            catch (Exception ex) when (ex is CryptographicException or IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning("🔑 No se pudo leer la clave de firma de tokens ({Reason}): se genera una nueva", ex.GetType().Name);
            }
        }

        var newKey = RandomNumberGenerator.GetBytes(KeySizeBytes);
        WasGenerated = true;

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_keyFilePath)!);
            File.WriteAllBytes(_keyFilePath, _protector.Protect(newKey));
            _logger.LogWarning("🔑 Clave de firma de tokens generada para esta instalación");
        }
        catch (Exception ex) when (ex is CryptographicException or IOException or UnauthorizedAccessException)
        {
            _logger.LogError(ex, "🔑 No se pudo guardar la clave de firma de tokens: valdrá solo hasta el próximo arranque");
        }

        return newKey;
    }
}

public static class JwtSigningKeyExtensions
{
    /// <summary>
    /// Nombre de usuario de un token firmado por esta instalación, aunque haya caducado.
    /// null si no hay token o la firma no es la de esta instalación.
    /// </summary>
    public static string? ReadSignedUserName(this IJwtSigningKeyProvider signingKey, string? token)
    {
        if (string.IsNullOrEmpty(token)) return null;
        try
        {
            var principal = new System.IdentityModel.Tokens.Jwt.JwtSecurityTokenHandler().ValidateToken(
                token,
                new TokenValidationParameters
                {
                    ValidateIssuerSigningKey = true,
                    IssuerSigningKey = new SymmetricSecurityKey(signingKey.GetKey()),
                    ValidateIssuer = false,
                    ValidateAudience = false,
                    ValidateLifetime = false
                },
                out _);
            return principal.FindFirst(System.Security.Claims.ClaimTypes.Name)?.Value;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Registra la clave propia de la instalación y hace que la validación de tokens (JwtBearer) la use.
    /// </summary>
    public static IServiceCollection AddJwtSigningKey(this IServiceCollection services, string keyFilePath)
    {
        services.AddDataProtection();
        services.AddSingleton<IJwtSigningKeyProvider>(sp => new JwtSigningKeyProvider(
            sp.GetRequiredService<IDataProtectionProvider>(),
            keyFilePath,
            sp.GetRequiredService<ILogger<JwtSigningKeyProvider>>()));

        // PostConfigure: se aplica después de la configuración de AddJwtBearer, sea cual sea el orden de registro
        services.AddOptions<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme)
            .PostConfigure<IJwtSigningKeyProvider>((options, signingKey) =>
            {
                options.TokenValidationParameters.ValidateIssuerSigningKey = true;
                options.TokenValidationParameters.IssuerSigningKey = new SymmetricSecurityKey(signingKey.GetKey());
            });

        return services;
    }
}
