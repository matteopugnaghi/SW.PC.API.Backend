using Microsoft.AspNetCore.Mvc;
using Moq;
using SW.PC.API.Backend.Controllers;
using SW.PC.API.Backend.Services;
using Xunit;

namespace SW.PC.API.Backend.Tests.Controllers;

/// <summary>
/// 🔒 El simulador de demos lo puede usar cualquier rol con sesión, así que su única barrera es
/// el modo: con un PLC real (UseSimulatedPlc=FALSE) ninguna de sus acciones debe hacer nada.
/// </summary>
public class SimulationControllerTests
{
    [Fact]
    public async Task WithARealPlc_NoSimulationActionDoesAnything()
    {
        var sim = new Mock<ISimulationDriverService>(MockBehavior.Strict);
        sim.SetupGet(s => s.IsSimulated).Returns(false);
        var controller = new SimulationController(sim.Object);

        var results = new[]
        {
            await controller.Toggle(new SimulationToggleRequest { Key = "bomba1", Kind = "state", Enabled = true }),
            controller.UpdateSettings(new SimulationSettingsRequest { StateIntervalMs = 500 }),
            await controller.UpdateElementConfig(new SimulationElementConfigRequest { Key = "bomba1", Min = 0, Max = 10 }),
            await controller.DisableAll()
        };

        // MockBehavior.Strict: cualquier llamada al simulador distinta de IsSimulated haría fallar la prueba
        Assert.All(results, r => Assert.IsType<ConflictObjectResult>(r));
    }
}
