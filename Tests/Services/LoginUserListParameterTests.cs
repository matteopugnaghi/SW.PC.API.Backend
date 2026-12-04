using ClosedXML.Excel;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using SW.PC.API.Backend.Services;
using Xunit;

namespace SW.PC.API.Backend.Tests.Services;

/// <summary>
/// Auth_ShowLoginUserList (System Config): permite que el servidor no entregue la lista de
/// usuarios en la pantalla de login. Sin el parámetro, el comportamiento es el de siempre.
/// </summary>
public class LoginUserListParameterTests
{
    [Theory]
    [InlineData(null, true)]      // el parámetro no está en el Excel
    [InlineData("", true)]        // celda sin rellenar
    [InlineData("TRUE", true)]
    [InlineData("1", true)]
    [InlineData("FALSE", false)]
    [InlineData("false", false)]
    [InlineData("0", false)]
    public async Task ShowLoginUserList_IsReadFromSystemConfig(string? cellValue, bool expected)
    {
        var path = Path.Combine(Path.GetTempPath(), $"login-list-{Guid.NewGuid():N}.xlsx");
        try
        {
            using (var workbook = new XLWorkbook())
            {
                var sheet = workbook.AddWorksheet("System Config");
                sheet.Cell("A1").Value = "Parameter";
                sheet.Cell("B1").Value = "Value";
                sheet.Cell("A2").Value = "Auth_ShowLoginBanner";
                sheet.Cell("B2").Value = "TRUE";
                if (cellValue != null)
                {
                    sheet.Cell("A3").Value = "Auth_ShowLoginUserList";
                    sheet.Cell("B3").Value = cellValue;
                }
                workbook.SaveAs(path);
            }

            var environment = new Mock<IWebHostEnvironment>();
            environment.SetupGet(e => e.ContentRootPath).Returns(Path.GetTempPath());
            environment.SetupGet(e => e.EnvironmentName).Returns("Production");
            var service = new ExcelConfigService(environment.Object, NullLogger<ExcelConfigService>.Instance, Mock.Of<IMetricsService>());

            var config = await service.LoadSystemConfigurationAsync(path);

            Assert.Equal(expected, config.AuthShowLoginUserList);
        }
        finally
        {
            File.Delete(path);
        }
    }
}
