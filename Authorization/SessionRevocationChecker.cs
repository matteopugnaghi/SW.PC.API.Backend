// ============================================================================
// SessionRevocationChecker.cs — Una sesión cerrada deja de valer en la API
// ============================================================================
// El token JWT sigue siendo válido por firma y fecha aunque la sesión se haya
// cerrado (logout, cierre por el administrador, inactividad, otra sesión que
// toma el control). Aquí se consulta la sesión en la base de datos para que
// la API rechace ese token.
//
//   - Se recuerda el resultado unos segundos para no ir a la base de datos en
//     cada petición (la pantalla hace muchas por segundo).
//   - Si la sesión no está en la base de datos del proyecto de la petición, no
//     se considera cerrada (en Development, con varios proyectos, la sesión
//     vive en la base de datos de uno solo).
//   - Si la consulta falla, no se bloquea: un fallo de la base de datos no debe
//     dejar la máquina sin pantalla.
//   - Excepción: POST /api/manual-mode/deactivate-all. Al terminar una sesión,
//     la pantalla manda parar los elementos del modo manual con el token de
//     esa sesión, que para entonces puede estar ya cerrada. Esa orden solo
//     apaga y tiene que llegar al PLC.
// ============================================================================

using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using SW.PC.API.Backend.Data;

namespace SW.PC.API.Backend.Authorization;

public interface ISessionRevocationChecker
{
    /// <summary>True si la petición trae el token de una sesión que consta como cerrada.</summary>
    Task<bool> IsSessionClosedAsync(HttpContext http);
}

public sealed class SessionRevocationChecker : ISessionRevocationChecker
{
    public const string SafeStopPath = "/api/manual-mode/deactivate-all";

    private static readonly TimeSpan OpenSessionMemory = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan ClosedSessionMemory = TimeSpan.FromMinutes(10);
    private const int MaxRemembered = 2000;

    private readonly ConcurrentDictionary<string, (bool Closed, DateTime CheckedAt)> _remembered = new();
    private readonly ILogger<SessionRevocationChecker> _logger;
    private readonly Func<DateTime> _now;

    public SessionRevocationChecker(ILogger<SessionRevocationChecker> logger, Func<DateTime>? now = null)
    {
        _logger = logger;
        _now = now ?? (() => DateTime.UtcNow);
    }

    public async Task<bool> IsSessionClosedAsync(HttpContext http)
    {
        var token = GetToken(http);
        if (string.IsNullOrEmpty(token)) return false;

        if (HttpMethods.IsPost(http.Request.Method)
            && http.Request.Path.Equals(SafeStopPath, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        try
        {
            var factory = http.RequestServices.GetRequiredService<IProjectDbContextFactory>();
            var key = factory.GetCurrentDatabasePath() + "|" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));
            var now = _now();

            if (_remembered.TryGetValue(key, out var known)
                && now - known.CheckedAt < (known.Closed ? ClosedSessionMemory : OpenSessionMemory))
            {
                return known.Closed;
            }

            await using var db = factory.CreateDbContext();
            var closed = await db.UserSessions.AsNoTracking()
                .Where(s => s.Token == token)
                .Select(s => (bool?)s.IsRevoked)
                .FirstOrDefaultAsync() == true;

            if (_remembered.Count >= MaxRemembered)
            {
                foreach (var old in _remembered.Where(e => now - e.Value.CheckedAt > OpenSessionMemory).Select(e => e.Key).ToList())
                {
                    _remembered.TryRemove(old, out _);
                }
            }
            _remembered[key] = (closed, now);
            return closed;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "⚠️ No se pudo comprobar si la sesión está cerrada; la petición se acepta");
            return false;
        }
    }

    private static string? GetToken(HttpContext http)
    {
        var header = http.Request.Headers.Authorization.FirstOrDefault();
        if (header != null && header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            return header["Bearer ".Length..].Trim();
        }
        // SignalR: el navegador no puede enviar cabeceras en el WebSocket
        return http.Request.Path.StartsWithSegments("/hubs")
            ? http.Request.Query["access_token"].FirstOrDefault()
            : null;
    }
}
