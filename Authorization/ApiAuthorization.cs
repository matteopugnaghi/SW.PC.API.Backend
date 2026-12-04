// ============================================================================
// ApiAuthorization.cs — La API está cerrada por defecto
// ============================================================================
// Un endpoint sin atributo de autorización exige sesión (JWT válido).
// Lo que deba ser público se marca expresamente con [AllowAnonymous] y se
// declara en la lista de Tests/Authorization/ApiAuthorizationTests.cs, que
// falla si aparece un endpoint anónimo no declarado.
// ============================================================================

using Microsoft.AspNetCore.Authorization;

namespace SW.PC.API.Backend.Authorization;

public static class ApiAuthorization
{
    public static void Configure(AuthorizationOptions options)
    {
        options.FallbackPolicy = new AuthorizationPolicyBuilder()
            .RequireAuthenticatedUser()
            .Build();
    }
}
