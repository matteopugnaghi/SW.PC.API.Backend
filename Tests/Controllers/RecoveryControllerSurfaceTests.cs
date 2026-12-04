using System.Globalization;
using System.Reflection;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using SW.PC.API.Backend.Controllers;
using SW.PC.API.Backend.Models;
using SW.PC.API.Backend.Models.Excel;
using SW.PC.API.Backend.Services;
using Xunit;

namespace SW.PC.API.Backend.Tests.Controllers;

/// <summary>
/// 🔒 RecoveryController es anónimo en toda la clase (el usuario ha olvidado su contraseña),
/// así que cualquier acción que se le añada queda pública. Esta prueba fija la lista de
/// acciones admitidas: añadir una obliga a declararla aquí a propósito.
/// Los códigos de recuperación solo los genera Aquafrisch con su herramienta interna;
/// ninguna acción del servidor debe devolverlos.
/// </summary>
public class RecoveryControllerSurfaceTests
{
    [Fact]
    public void RecoveryController_ExposesOnlyTheRecoveryActions()
    {
        var actions = typeof(RecoveryController)
            .GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            .SelectMany(m => m.GetCustomAttributes<HttpMethodAttribute>()
                .Select(a => $"{string.Join(",", a.HttpMethods)} {a.Template}"))
            .OrderBy(s => s, StringComparer.Ordinal)
            .ToArray();

        Assert.Equal(
            new[] { "GET info", "POST reset-with-code", "POST validate-code" },
            actions);
    }

    [Fact]
    public async Task RecoveryInfo_TakesSupportContactFromSystemConfig()
    {
        var recovery = new Mock<IRecoveryCodeService>();
        recovery.Setup(r => r.GetInstallationId()).Returns("INST-1");

        var excel = new Mock<IExcelConfigService>();
        excel.Setup(e => e.LoadSystemConfigurationAsync("ProjectConfig.xlsm")).ReturnsAsync(new SystemConfiguration
        {
            SupportPhoneNumber = "+00 111",
            SupportEmail = "contacto@example.com"
        });

        var project = new Mock<IRequestProjectContext>();
        project.SetupGet(p => p.ExcelConfigPath).Returns("ProjectConfig.xlsm");

        var controller = new RecoveryController(
            recovery.Object,
            new Mock<IAuthenticationService>().Object,
            new Mock<IAuditLogService>().Object,
            excel.Object,
            project.Object,
            NullLogger<RecoveryController>.Instance);

        var result = await controller.GetRecoveryInfo();

        var info = Assert.IsType<RecoveryInfoResponse>(Assert.IsType<OkObjectResult>(result.Result).Value);
        Assert.Equal("INST-1", info.InstallationId);
        Assert.Equal("+00 111", info.SupportPhone);
        Assert.Equal("contacto@example.com", info.SupportEmail);
    }

    [Fact]
    public async Task ResetWithValidCode_WhenThePasswordIsRejected_SaysWhyAndDoesNotChangeIt()
    {
        var recovery = new Mock<IRecoveryCodeService>();
        recovery.Setup(r => r.GetInstallationId()).Returns("INST-1");
        recovery.Setup(r => r.ValidateRecoveryCode("INST-1", "ana", "AQFR-CODE")).Returns(true);

        var auth = new Mock<IAuthenticationService>();
        auth.Setup(a => a.ValidatePassword("admin2026")).Returns(new PasswordValidationResult
        {
            IsValid = false,
            Errors = { "La contraseña contiene patrones comunes no permitidos" },
            ErrorCodes = { "common_pattern" }
        });
        auth.Setup(a => a.GetConfiguration()).Returns(new AuthConfiguration { PasswordMinLength = 6 });

        var controller = new RecoveryController(
            recovery.Object,
            auth.Object,
            new Mock<IAuditLogService>().Object,
            new Mock<IExcelConfigService>().Object,
            new Mock<IRequestProjectContext>().Object,
            NullLogger<RecoveryController>.Instance);

        var result = await controller.ResetPasswordWithCode(new RecoveryCodeRequest
        {
            Username = "ana",
            RecoveryCode = "AQFR-CODE",
            NewPassword = "admin2026"
        });

        var response = Assert.IsType<RecoveryCodeResponse>(Assert.IsType<BadRequestObjectResult>(result.Result).Value);
        Assert.Equal("password_policy", response.ErrorCode);
        Assert.Equal(new[] { "common_pattern" }, response.PasswordErrors);
        Assert.Equal(6, response.PasswordMinLength);
        auth.Verify(a => a.ResetPasswordWithRecoveryCodeAsync(It.IsAny<string>(), It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public void RecoveryCode_DoesNotDependOnTheRegionalCalendarOfTheMachine()
    {
        var service = new RecoveryCodeService(
            NullLogger<RecoveryCodeService>.Instance,
            new Mock<IConfiguration>().Object,
            new Mock<IExcelConfigService>().Object);
        var date = new DateTime(2026, 12, 3);

        var previous = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
            var expected = service.GenerateRecoveryCode("INST-1", "ana", date);

            // Tailandia: calendario budista (año 2569); Arabia Saudí: Um al-Qura (año 1448).
            foreach (var culture in new[] { "th-TH", "ar-SA" })
            {
                CultureInfo.CurrentCulture = new CultureInfo(culture);
                Assert.Equal(expected, service.GenerateRecoveryCode("INST-1", "ana", date));
            }
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }
}
