using System.Diagnostics;
using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.Tokens;
using Moq;
using SW.PC.API.Backend.Authorization;
using SW.PC.API.Backend.Controllers;
using SW.PC.API.Backend.Models;
using SW.PC.API.Backend.Models.Excel;
using SW.PC.API.Backend.Services;
using Xunit;

namespace SW.PC.API.Backend.Tests.Controllers;

/// <summary>
/// 🔒 Herramientas del sistema (cerrar la sesión de Windows, USB, TeamViewer, reinicio...).
/// Se prueban con un servidor de pruebas que monta la misma autenticación y autorización que
/// Program.cs, y con el lanzamiento de programas sustituido por <see cref="FakeCommandRunner"/>:
/// ninguna prueba ejecuta nada sobre la máquina.
/// </summary>
public class SystemToolsAuthorizationTests
{
    private static readonly SymmetricSecurityKey SigningKey =
        new(Encoding.UTF8.GetBytes("clave-solo-para-estas-pruebas-0123456789"));

    private sealed class FakeCommandRunner : ISystemCommandRunner
    {
        public List<string> Launched { get; } = new();
        public bool ExitRequested { get; private set; }

        public void Start(ProcessStartInfo startInfo) => Launched.Add(startInfo.FileName);

        public Task<string> RunAsync(ProcessStartInfo startInfo, TimeSpan? timeout = null)
        {
            Launched.Add(startInfo.FileName);
            return Task.FromResult(string.Empty);
        }

        public void ExitApplicationAfter(TimeSpan delay) => ExitRequested = true;
    }

    private sealed class OnlySystemController : ControllerFeatureProvider
    {
        protected override bool IsController(System.Reflection.TypeInfo typeInfo) =>
            typeInfo.AsType() == typeof(SystemController);
    }

    private sealed class TestServerHost : IAsyncDisposable
    {
        public required WebApplication App { get; init; }
        public required HttpClient Client { get; init; }
        public required FakeCommandRunner Commands { get; init; }
        public required Mock<IAuditLogService> Audit { get; init; }
        public ISupportSessionStore Sessions => App.Services.GetRequiredService<ISupportSessionStore>();

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await App.DisposeAsync();
        }
    }

    private static async Task<TestServerHost> StartAsync(Action<SystemConfiguration>? configure = null)
    {
        var systemConfig = new SystemConfiguration
        {
            AllowedSystemToolsRoles = "SuperAdmin,Administrator,Maintenance",
            WindowsLogoutEnabled = true,
            AppRestartEnabled = true,
            NetworkDiagnosticEnabled = true,
            UsbToggleEnabled = true,
            TeamViewerEnabled = true,
            CustomTool1Enabled = true
        };
        configure?.Invoke(systemConfig);

        var excel = new Mock<IExcelConfigService>();
        excel.Setup(e => e.LoadSystemConfigurationAsync(It.IsAny<string>())).ReturnsAsync(systemConfig);

        // SystemController guarda la configuración en una caché estática por proyecto:
        // cada servidor de pruebas usa un proyecto distinto.
        var project = new Mock<IRequestProjectContext>();
        project.SetupGet(p => p.ProjectId).Returns("test-" + Guid.NewGuid().ToString("N"));
        project.SetupGet(p => p.ExcelConfigPath).Returns("ProjectConfig.xlsm");

        var audit = new Mock<IAuditLogService>();
        var commands = new FakeCommandRunner();

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();

        builder.Services.AddSingleton<ISupportSessionStore>(new SupportSessionStore());
        builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
            .AddJwtBearer(options => options.TokenValidationParameters = new TokenValidationParameters
            {
                ValidateIssuer = false,
                ValidateAudience = false,
                ValidateLifetime = true,
                ValidateIssuerSigningKey = true,
                IssuerSigningKey = SigningKey
            })
            .AddScheme<AuthenticationSchemeOptions, SupportSessionAuthenticationHandler>(
                SupportSessionDefaults.AuthenticationScheme, null);
        builder.Services.AddAuthorization(ApiAuthorization.Configure);

        builder.Services.AddControllers()
            .ConfigureApplicationPartManager(manager =>
            {
                manager.ApplicationParts.Clear();
                manager.ApplicationParts.Add(new AssemblyPart(typeof(SystemController).Assembly));
                foreach (var provider in manager.FeatureProviders.OfType<ControllerFeatureProvider>().ToList())
                {
                    manager.FeatureProviders.Remove(provider);
                }
                manager.FeatureProviders.Add(new OnlySystemController());
            })
            .AddControllersAsServices();

        builder.Services.AddTransient(sp => new SystemController(
            sp.GetRequiredService<ILogger<SystemController>>(),
            sp.GetRequiredService<IConfiguration>(),
            excel.Object,
            sp.GetRequiredService<IWebHostEnvironment>(),
            project.Object,
            null!, // PlcPollingService: solo lo usa reload-plc-config, que aquí no se llama
            Mock.Of<ITwinCATService>(),
            audit.Object,
            commands));

        var app = builder.Build();
        app.UseRouting();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapControllers();
        await app.StartAsync();

        return new TestServerHost { App = app, Client = app.GetTestClient(), Commands = commands, Audit = audit };
    }

    private static string TokenFor(string userName, params string[] roles)
    {
        var claims = new List<Claim> { new(ClaimTypes.Name, userName) };
        claims.AddRange(roles.Select(role => new Claim(ClaimTypes.Role, role)));

        var handler = new JwtSecurityTokenHandler();
        return handler.WriteToken(handler.CreateToken(new SecurityTokenDescriptor
        {
            Subject = new ClaimsIdentity(claims),
            Expires = DateTime.UtcNow.AddMinutes(5),
            SigningCredentials = new SigningCredentials(SigningKey, SecurityAlgorithms.HmacSha256Signature)
        }));
    }

    /// <summary>Petición a una herramienta. El cuerpo dice ser otro usuario y otro rol: no debe contar.</summary>
    private static HttpRequestMessage ToolRequest(
        string tool, string? token = null, string? supportSession = null, string bodyRole = "SuperAdmin")
    {
        var request = new HttpRequestMessage(HttpMethod.Post, $"/api/system/{tool}")
        {
            Content = JsonContent.Create(new
            {
                username = "alguien-del-cuerpo",
                role = bodyRole,
                action = "start",
                toolId = "custom-tool-1"
            })
        };
        if (token != null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }
        if (supportSession != null)
        {
            request.Headers.Add(SupportSessionDefaults.HeaderName, supportSession);
        }
        return request;
    }

    [Theory]
    [InlineData("logout-windows")]
    [InlineData("launch-teamviewer")]
    [InlineData("teamviewer-service")]
    [InlineData("usb-toggle")]
    [InlineData("restart-app")]
    [InlineData("network-diagnostic")]
    [InlineData("launch-custom-tool")]
    public async Task WithoutSession_ToolIsRejected(string tool)
    {
        await using var host = await StartAsync();

        var response = await host.Client.SendAsync(ToolRequest(tool));

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Empty(host.Commands.Launched);
        Assert.False(host.Commands.ExitRequested);
    }

    [Theory]
    [InlineData("kiosk-config")]
    [InlineData("allowed-tools")]
    [InlineData("usb-status")]
    [InlineData("teamviewer-status")]
    public async Task WithoutSession_ToolInformationIsRejected(string path)
    {
        await using var host = await StartAsync();

        var response = await host.Client.GetAsync($"/api/system/{path}");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        // La pantalla reconoce por esta cabecera que lo rechazado es la sesión (y la termina),
        // a diferencia de un 401 "de negocio" como un código de soporte incorrecto.
        Assert.Contains(response.Headers.WwwAuthenticate, h => h.Scheme == "Bearer");
    }

    [Theory]
    [InlineData("logout-windows")]
    [InlineData("usb-toggle")]
    [InlineData("restart-app")]
    [InlineData("launch-custom-tool")]
    public async Task RoleNotAllowed_IsForbidden_EvenIfTheBodyClaimsAnAllowedRole(string tool)
    {
        await using var host = await StartAsync();

        var response = await host.Client.SendAsync(
            ToolRequest(tool, TokenFor("operario", "Operator"), bodyRole: "Administrator"));

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Empty(host.Commands.Launched);
        Assert.False(host.Commands.ExitRequested);
    }

    [Fact]
    public async Task AllowedRole_RunsTheTool_AndAuditsTheSessionUser()
    {
        await using var host = await StartAsync();

        var response = await host.Client.SendAsync(
            ToolRequest("logout-windows", TokenFor("ana", "Administrator"), bodyRole: "Operator"));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("query.exe", host.Commands.Launched);
        host.Audit.Verify(a => a.LogAsync(
            AuditCategory.System, It.IsAny<AuditAction>(), AuditResult.Success,
            It.Is<string?>(details => details!.Contains("ana") && !details.Contains("alguien-del-cuerpo")),
            "ana",
            It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<int?>(), It.IsAny<double?>(), It.IsAny<string?>()),
            Times.Once);
    }

    [Theory]
    [InlineData("logout-windows")]
    [InlineData("launch-teamviewer")]
    [InlineData("teamviewer-service")]
    [InlineData("usb-toggle")]
    [InlineData("restart-app")]
    [InlineData("network-diagnostic")]
    [InlineData("launch-custom-tool")]
    public async Task ToolDisabledInSystemConfig_IsRejected_AlsoWithTheAllowedRole(string tool)
    {
        await using var host = await StartAsync(config =>
        {
            config.WindowsLogoutEnabled = false;
            config.TeamViewerEnabled = false;
            config.UsbToggleEnabled = false;
            config.AppRestartEnabled = false;
            config.NetworkDiagnosticEnabled = false;
            config.CustomTool1Enabled = false;
        });

        var response = await host.Client.SendAsync(ToolRequest(tool, TokenFor("ana", "Administrator")));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Empty(host.Commands.Launched);
        Assert.False(host.Commands.ExitRequested);
    }

    [Fact]
    public async Task SupportSession_OpensOnlyTheToolsOfTheSupportDialog()
    {
        await using var host = await StartAsync();
        var session = host.Sessions.Create("INST-1", "127.0.0.1", TimeSpan.FromMinutes(30));

        var logout = await host.Client.SendAsync(ToolRequest("logout-windows", supportSession: session.SessionId));
        var restart = await host.Client.SendAsync(ToolRequest("restart-app", supportSession: session.SessionId));
        var usb = await host.Client.SendAsync(ToolRequest("usb-toggle", supportSession: session.SessionId));
        var customTool = await host.Client.SendAsync(ToolRequest("launch-custom-tool", supportSession: session.SessionId));
        var info = await host.Client.SendAsync(new HttpRequestMessage(HttpMethod.Get, "/api/system/kiosk-config")
        {
            Headers = { { SupportSessionDefaults.HeaderName, session.SessionId } }
        });

        Assert.Equal(HttpStatusCode.OK, logout.StatusCode);
        Assert.Equal(HttpStatusCode.OK, restart.StatusCode);
        Assert.True(host.Commands.ExitRequested);
        Assert.Equal(HttpStatusCode.Unauthorized, usb.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, customTool.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, info.StatusCode);
    }

    [Fact]
    public async Task UnknownOrEndedSupportSession_IsRejected()
    {
        await using var host = await StartAsync();
        var ended = host.Sessions.Create("INST-1", "127.0.0.1", TimeSpan.FromMinutes(30));
        host.Sessions.Remove(ended.SessionId);

        var invented = await host.Client.SendAsync(ToolRequest("logout-windows", supportSession: "INVENTADA0000001"));
        var afterEnd = await host.Client.SendAsync(ToolRequest("logout-windows", supportSession: ended.SessionId));

        Assert.Equal(HttpStatusCode.Unauthorized, invented.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, afterEnd.StatusCode);
        Assert.Empty(host.Commands.Launched);
    }
}
