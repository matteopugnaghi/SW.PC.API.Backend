// ============================================================================
// SupportSessionAuthenticationHandler.cs — Sesión de soporte como autenticación
// ============================================================================
// Esquema adicional (no es el esquema por defecto): solo se evalúa en las
// acciones que lo nombran en [Authorize(AuthenticationSchemes = ...)], que son
// las herramientas que ofrece el diálogo de soporte sin iniciar sesión.
// La identidad resultante no lleva nombre ni rol: solo la sesión de soporte.
// ============================================================================

using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.Extensions.Options;
using SW.PC.API.Backend.Services;

namespace SW.PC.API.Backend.Authorization;

public static class SupportSessionDefaults
{
    public const string AuthenticationScheme = "SupportSession";
    public const string HeaderName = "X-Support-Session";
    public const string SessionClaim = "support_session";

    /// <summary>Sesión de usuario (JWT) o sesión de soporte.</summary>
    public const string UserOrSupportSchemes =
        JwtBearerDefaults.AuthenticationScheme + "," + AuthenticationScheme;
}

public sealed class SupportSessionAuthenticationHandler : AuthenticationHandler<AuthenticationSchemeOptions>
{
    private readonly ISupportSessionStore _sessions;

    public SupportSessionAuthenticationHandler(
        IOptionsMonitor<AuthenticationSchemeOptions> options,
        ILoggerFactory logger,
        UrlEncoder encoder,
        ISupportSessionStore sessions)
        : base(options, logger, encoder)
    {
        _sessions = sessions;
    }

    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var sessionId = Request.Headers[SupportSessionDefaults.HeaderName].FirstOrDefault();
        if (string.IsNullOrEmpty(sessionId))
        {
            return Task.FromResult(AuthenticateResult.NoResult());
        }

        var session = _sessions.GetValid(sessionId);
        if (session == null)
        {
            return Task.FromResult(AuthenticateResult.Fail("Sesión de soporte no válida o caducada"));
        }

        var identity = new ClaimsIdentity(
            new[] { new Claim(SupportSessionDefaults.SessionClaim, session.SessionId) },
            Scheme.Name);
        var ticket = new AuthenticationTicket(new ClaimsPrincipal(identity), Scheme.Name);
        return Task.FromResult(AuthenticateResult.Success(ticket));
    }
}
