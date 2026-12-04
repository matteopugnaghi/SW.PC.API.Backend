using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.IdentityModel.Tokens;
using SW.PC.API.Backend.Authorization;
using SW.PC.API.Backend.Services;
using Xunit;

namespace SW.PC.API.Backend.Tests.Services;

/// <summary>
/// 🔑 La clave que firma los tokens de sesión es propia de cada instalación y se guarda cifrada.
/// </summary>
public sealed class JwtSigningKeyProviderTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "aqf-jwt-" + Guid.NewGuid().ToString("N"));
    private string KeyFile => Path.Combine(_folder, "security", "jwt-signing.key");

    public void Dispose()
    {
        if (Directory.Exists(_folder)) Directory.Delete(_folder, recursive: true);
    }

    private JwtSigningKeyProvider Create(IDataProtectionProvider protection) =>
        new(protection, KeyFile, NullLogger<JwtSigningKeyProvider>.Instance);

    [Fact]
    public void FirstStart_GeneratesAKey_AndStoresItEncrypted()
    {
        var provider = Create(new EphemeralDataProtectionProvider());

        var key = provider.GetKey();

        Assert.True(provider.WasGenerated);
        Assert.Equal(64, key.Length);
        Assert.Contains(key, b => b != 0);
        var stored = File.ReadAllBytes(KeyFile);
        Assert.NotEqual(Convert.ToBase64String(key), Convert.ToBase64String(stored));
        Assert.DoesNotContain(Convert.ToHexString(key), Convert.ToHexString(stored));
    }

    [Fact]
    public void NextStart_ReusesTheStoredKey()
    {
        var protection = new EphemeralDataProtectionProvider();
        var first = Create(protection).GetKey();

        var second = Create(protection);

        Assert.Equal(first, second.GetKey());
        Assert.False(second.WasGenerated);
    }

    [Fact]
    public void KeyStoredOnAnotherMachine_CannotBeRead_AndANewOneIsGenerated()
    {
        var first = Create(new EphemeralDataProtectionProvider()).GetKey();

        // Otro proveedor de protección = otras claves de cifrado, como en otro equipo
        var other = Create(new EphemeralDataProtectionProvider());

        Assert.NotEqual(first, other.GetKey());
        Assert.True(other.WasGenerated);
    }

    [Fact]
    public void DamagedKeyFile_IsReplacedByANewKey()
    {
        var protection = new EphemeralDataProtectionProvider();
        Directory.CreateDirectory(Path.GetDirectoryName(KeyFile)!);
        File.WriteAllText(KeyFile, "esto no es una clave");

        var provider = Create(protection);
        var key = provider.GetKey();

        Assert.True(provider.WasGenerated);
        Assert.Equal(key, Create(protection).GetKey());
    }

    [Fact]
    public void TwoInstallations_GetDifferentKeys()
    {
        var one = new JwtSigningKeyProvider(new EphemeralDataProtectionProvider(),
            Path.Combine(_folder, "a", "jwt-signing.key"), NullLogger<JwtSigningKeyProvider>.Instance);
        var two = new JwtSigningKeyProvider(new EphemeralDataProtectionProvider(),
            Path.Combine(_folder, "b", "jwt-signing.key"), NullLogger<JwtSigningKeyProvider>.Instance);

        Assert.NotEqual(one.GetKey(), two.GetKey());
    }

    [Fact]
    public async Task OnlyTokensSignedWithTheInstallationKey_AreAccepted()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton<IDataProtectionProvider>(new EphemeralDataProtectionProvider());
        builder.Services.AddJwtSigningKey(KeyFile);
        builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
            .AddJwtBearer(options => options.TokenValidationParameters = new TokenValidationParameters
            {
                ValidateIssuer = false,
                ValidateAudience = false,
                ValidateLifetime = true,
                ValidateIssuerSigningKey = true
            });
        builder.Services.AddAuthorization(ApiAuthorization.Configure);

        await using var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapGet("/protegido", (HttpContext http) => http.User.Identity!.Name);
        await app.StartAsync();
        using var client = app.GetTestClient();

        var installationKey = app.Services.GetRequiredService<IJwtSigningKeyProvider>().GetKey();
        var keyKnownToEveryone = System.Text.Encoding.UTF8.GetBytes("una-clave-comun-a-todas-las-instalaciones-0123");

        var accepted = await client.SendAsync(Request(TokenSignedWith(installationKey)));
        var rejected = await client.SendAsync(Request(TokenSignedWith(keyKnownToEveryone)));

        Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, rejected.StatusCode);
    }

    [Fact]
    public void UserNameOfAToken_IsTrustedOnlyIfThisInstallationSignedIt()
    {
        var provider = Create(new EphemeralDataProtectionProvider());
        var expired = new JwtSecurityTokenHandler().WriteToken(new JwtSecurityTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Subject = new ClaimsIdentity(new[] { new Claim(ClaimTypes.Name, "ana") }),
            NotBefore = DateTime.UtcNow.AddHours(-2),
            Expires = DateTime.UtcNow.AddHours(-1),
            SigningCredentials = new SigningCredentials(new SymmetricSecurityKey(provider.GetKey()), SecurityAlgorithms.HmacSha256Signature)
        }));

        Assert.Equal("ana", provider.ReadSignedUserName(TokenSignedWith(provider.GetKey())));
        Assert.Equal("ana", provider.ReadSignedUserName(expired)); // el cierre por inactividad llega con el token ya caducado
        Assert.Null(provider.ReadSignedUserName(TokenSignedWith(new byte[64])));
        Assert.Null(provider.ReadSignedUserName("esto-no-es-un-token"));
        Assert.Null(provider.ReadSignedUserName(null));
    }

    [Fact]
    public void VersionedSettings_DoNotContainASigningKey()
    {
        var folder = new DirectoryInfo(AppContext.BaseDirectory);
        while (folder != null && !File.Exists(Path.Combine(folder.FullName, "SW.PC.API.Backend.csproj")))
        {
            folder = folder.Parent;
        }
        Assert.NotNull(folder);

        foreach (var file in folder!.GetFiles("appsettings*.json"))
        {
            using var json = JsonDocument.Parse(File.ReadAllText(file.FullName),
                new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });

            if (json.RootElement.TryGetProperty("Jwt", out var jwt))
            {
                Assert.False(jwt.TryGetProperty("Key", out _), $"{file.Name} contiene Jwt:Key");
            }
        }
    }

    private static HttpRequestMessage Request(string token)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, "/protegido");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return request;
    }

    private static string TokenSignedWith(byte[] key)
    {
        var handler = new JwtSecurityTokenHandler();
        return handler.WriteToken(handler.CreateToken(new SecurityTokenDescriptor
        {
            Subject = new ClaimsIdentity(new[] { new Claim(ClaimTypes.Name, "ana") }),
            Expires = DateTime.UtcNow.AddMinutes(5),
            SigningCredentials = new SigningCredentials(new SymmetricSecurityKey(key), SecurityAlgorithms.HmacSha256Signature)
        }));
    }
}
