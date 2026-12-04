using System.Text.Json;
using SW.PC.API.Backend.Models.Excel;
using SW.PC.API.Backend.Services;
using Xunit;

namespace SW.PC.API.Backend.Tests.Services;

/// <summary>
/// 🔒 GET /api/config/system lo recibe cualquier usuario con sesión: los parámetros que
/// guardan un secreto no deben salir del servidor.
/// </summary>
public class SystemConfigurationRedactorTests
{
    private static readonly JsonSerializerOptions CamelCase = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    [Fact]
    public void SecretParameters_AreTheKnownOnes()
    {
        // Si esta lista cambia al añadir un parámetro a SystemConfiguration, revisa que el
        // nuevo sea de verdad un secreto (o que no se haya colado uno que no lo es).
        var secrets = SystemConfigurationRedactor.SecretProperties.Select(p => p.Name).OrderBy(n => n).ToArray();

        Assert.Equal(
            new[] { "AuthJwtSecretKey", "BackupRemoteApiKey", "OpcUaUserPassword", "SmtpPass", "VulnScanApiKey" },
            secrets);
    }

    [Fact]
    public void ToClientJson_OmitsSecrets_AndKeepsTheRest()
    {
        var config = new SystemConfiguration
        {
            AuthJwtSecretKey = "s1",
            OpcUaUserPassword = "s2",
            VulnScanApiKey = "s3",
            BackupRemoteApiKey = "s4",
            SmtpPass = "s5",
            WashRecipeEnabled = true,
            AuthInactivityTimeoutMinutes = 7,
            AuthPasswordMinLength = 14
        };

        var json = SystemConfigurationRedactor.ToClientJson(config, CamelCase);
        var text = json.ToJsonString();

        foreach (var secret in new[] { "s1", "s2", "s3", "s4", "s5" })
        {
            Assert.DoesNotContain($"\"{secret}\"", text);
        }
        Assert.False(json.ContainsKey("authJwtSecretKey"));
        Assert.True(json["washRecipeEnabled"]!.GetValue<bool>());
        Assert.Equal(7, json["authInactivityTimeoutMinutes"]!.GetValue<int>());
        Assert.Equal(14, json["authPasswordMinLength"]!.GetValue<int>());
    }
}
