// ============================================================================
// SupportSessionStore.cs — Sesiones temporales de soporte («Llamar a Aquafrisch»)
// ============================================================================
// Las crea SupportController al validar un código de respuesta y las consulta
// la autenticación de las herramientas del sistema. Viven en memoria, dentro
// del propio proceso: nunca se validan con una llamada HTTP.
// ============================================================================

namespace SW.PC.API.Backend.Services;

public sealed record SupportSessionInfo(
    string SessionId,
    string InstallationId,
    DateTime CreatedAt,
    DateTime ExpiresAt,
    string ClientIp);

public interface ISupportSessionStore
{
    SupportSessionInfo Create(string installationId, string clientIp, TimeSpan duration);

    /// <summary>Devuelve la sesión si existe y no ha caducado; si ha caducado, la elimina.</summary>
    SupportSessionInfo? GetValid(string? sessionId);

    bool Remove(string sessionId);
}

public sealed class SupportSessionStore : ISupportSessionStore
{
    private readonly Dictionary<string, SupportSessionInfo> _sessions = new();
    private readonly object _lock = new();
    private readonly Func<DateTime> _now;

    public SupportSessionStore(Func<DateTime>? now = null)
    {
        _now = now ?? (() => DateTime.Now);
    }

    public SupportSessionInfo Create(string installationId, string clientIp, TimeSpan duration)
    {
        var now = _now();
        var session = new SupportSessionInfo(
            Guid.NewGuid().ToString("N")[..16].ToUpper(),
            installationId,
            now,
            now.Add(duration),
            clientIp);

        lock (_lock)
        {
            foreach (var expired in _sessions.Where(s => s.Value.ExpiresAt < now).Select(s => s.Key).ToList())
            {
                _sessions.Remove(expired);
            }
            _sessions[session.SessionId] = session;
        }
        return session;
    }

    public SupportSessionInfo? GetValid(string? sessionId)
    {
        if (string.IsNullOrEmpty(sessionId)) return null;

        lock (_lock)
        {
            if (!_sessions.TryGetValue(sessionId, out var session)) return null;
            if (session.ExpiresAt > _now()) return session;

            _sessions.Remove(sessionId);
            return null;
        }
    }

    public bool Remove(string sessionId)
    {
        lock (_lock)
        {
            return _sessions.Remove(sessionId);
        }
    }
}
