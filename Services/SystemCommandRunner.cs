// ============================================================================
// SystemCommandRunner.cs — Lanzamiento de programas y órdenes del sistema
// ============================================================================
// SystemController actúa sobre la máquina (cerrar la sesión de Windows,
// TeamViewer, USB, reinicio) a través de esta interfaz, para que las pruebas
// puedan sustituir la acción real por una de prueba.
// ============================================================================

using System.Diagnostics;

namespace SW.PC.API.Backend.Services;

public interface ISystemCommandRunner
{
    /// <summary>Lanza un proceso sin esperar a que termine.</summary>
    void Start(ProcessStartInfo startInfo);

    /// <summary>
    /// Lanza un proceso y espera a que termine (como mucho <paramref name="timeout"/> si se indica).
    /// Devuelve la salida estándar si se redirigió.
    /// </summary>
    Task<string> RunAsync(ProcessStartInfo startInfo, TimeSpan? timeout = null);

    /// <summary>Termina el backend pasado un tiempo; el servicio de Windows lo vuelve a arrancar.</summary>
    void ExitApplicationAfter(TimeSpan delay);
}

public sealed class SystemCommandRunner : ISystemCommandRunner
{
    private readonly ILogger<SystemCommandRunner> _logger;

    public SystemCommandRunner(ILogger<SystemCommandRunner> logger)
    {
        _logger = logger;
    }

    public void Start(ProcessStartInfo startInfo)
    {
        new Process { StartInfo = startInfo }.Start();
    }

    public async Task<string> RunAsync(ProcessStartInfo startInfo, TimeSpan? timeout = null)
    {
        var process = new Process { StartInfo = startInfo };
        process.Start();

        var output = startInfo.RedirectStandardOutput
            ? await process.StandardOutput.ReadToEndAsync()
            : string.Empty;

        if (timeout is { } limit)
        {
            using var cts = new CancellationTokenSource(limit);
            try
            {
                await process.WaitForExitAsync(cts.Token);
            }
            catch (OperationCanceledException)
            {
                // Tiempo máximo agotado: se sigue sin esperar más
            }
        }
        else
        {
            await process.WaitForExitAsync();
        }

        return output;
    }

    public void ExitApplicationAfter(TimeSpan delay)
    {
        _ = Task.Run(async () =>
        {
            await Task.Delay(delay);
            _logger.LogWarning("🔄 Backend terminando para reinicio...");
            Environment.Exit(0);
        });
    }
}
