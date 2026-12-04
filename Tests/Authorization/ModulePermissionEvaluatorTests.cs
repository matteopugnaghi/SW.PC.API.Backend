using System.Security.Claims;
using Moq;
using SW.PC.API.Backend.Authorization;
using SW.PC.API.Backend.Hubs;
using SW.PC.API.Backend.Models;
using SW.PC.API.Backend.Services;
using Xunit;

namespace SW.PC.API.Backend.Tests.Authorization;

/// <summary>
/// 🔒 Un solo criterio de permisos por módulo, compartido por los controladores y el hub.
/// </summary>
public class ModulePermissionEvaluatorTests
{
    private static readonly OriginContext AnyOrigin = new("192.168.2.50", null);

    private static ClaimsPrincipal UserWith(params string[] roles) =>
        new(new ClaimsIdentity(
            roles.Select(r => new Claim(ClaimTypes.Role, r)).Append(new Claim(ClaimTypes.Name, "ana")),
            "test"));

    /// <summary>Permisos del rol "Operator": los que se indiquen; el resto, sin acceso.</summary>
    private static IRolePermissionsService OperatorWith(params (string Module, ViewPermission Permission)[] granted)
    {
        var service = new Mock<IRolePermissionsService>();
        service.Setup(s => s.GetModulePermissionAsync(It.IsAny<string>(), It.IsAny<string>()))
            .ReturnsAsync(new ViewPermission());
        foreach (var (module, permission) in granted)
        {
            service.Setup(s => s.GetModulePermissionAsync("Operator", module)).ReturnsAsync(permission);
        }
        return service.Object;
    }

    [Fact]
    public async Task RoleWithTheViewPermission_IsGranted_AndWithoutIt_IsDenied()
    {
        var permissions = OperatorWith(("ManualModeView", new ViewPermission { CanView = true }));

        Assert.Equal(ModulePermissionResult.Granted,
            await ModulePermissionEvaluator.EvaluateAsync(UserWith("Operator"), permissions, AnyOrigin, "view", "ManualModeView"));
        Assert.Equal(ModulePermissionResult.Denied,
            await ModulePermissionEvaluator.EvaluateAsync(UserWith("Operator"), permissions, AnyOrigin, "view", "SettingsView"));
        Assert.Equal(ModulePermissionResult.Denied,
            await ModulePermissionEvaluator.EvaluateAsync(UserWith("Operator"), permissions, AnyOrigin, "edit", "ManualModeView"));
    }

    [Fact]
    public async Task SuperAdmin_IsAlwaysGranted_AndAUserWithoutRoles_Never()
    {
        var nothing = OperatorWith();

        Assert.Equal(ModulePermissionResult.Granted,
            await ModulePermissionEvaluator.EvaluateAsync(UserWith("SuperAdmin"), nothing, AnyOrigin, "view", "SettingsView"));
        Assert.Equal(ModulePermissionResult.Denied,
            await ModulePermissionEvaluator.EvaluateAsync(UserWith(), nothing, AnyOrigin, "view", "SettingsView"));
        Assert.Equal(ModulePermissionResult.Denied,
            await ModulePermissionEvaluator.EvaluateAsync(UserWith("Operator"), null, AnyOrigin, "view", "SettingsView"));
    }

    [Fact]
    public async Task PermissionLimitedToAnotherOrigin_IsDeniedByOrigin()
    {
        var onlyLocal = OperatorWith(("SettingsView",
            new ViewPermission { CanView = true, AllowedOrigins = new List<string> { "127.0.0.1" } }));

        Assert.Equal(ModulePermissionResult.DeniedByOrigin,
            await ModulePermissionEvaluator.EvaluateAsync(UserWith("Operator"), onlyLocal, AnyOrigin, "view", "SettingsView"));
        Assert.Equal(ModulePermissionResult.Granted,
            await ModulePermissionEvaluator.EvaluateAsync(UserWith("Operator"), onlyLocal, new OriginContext("127.0.0.1", null), "view", "SettingsView"));
    }

    /// <summary>
    /// Escritura de variables del PLC por el hub: la misma regla que la pantalla, que solo
    /// ofrece los botones a quien puede editar los paneles de la escena o el panel de detalle.
    /// </summary>
    [Theory]
    [InlineData("MainView_ScreenDisplay", true, true)]
    [InlineData("MainView_DisplayModelLabel", true, true)]
    [InlineData("MainView_ScreenDisplay", false, false)]   // solo ver los paneles no da derecho a escribir
    [InlineData("SettingsView", true, false)]              // editar otra vista tampoco
    public async Task HubPlcWrite_NeedsEditOnOneOfTheScenePanels(string module, bool canEdit, bool expected)
    {
        var permissions = OperatorWith((module, new ViewPermission { CanView = true, CanEdit = canEdit }));

        var result = await ModulePermissionEvaluator.EvaluateAsync(
            UserWith("Operator"), permissions, AnyOrigin, "edit", ScadaHub.PlcWriteModules);

        Assert.Equal(expected, result == ModulePermissionResult.Granted);
    }
}
