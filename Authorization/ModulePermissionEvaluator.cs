// ============================================================================
// ModulePermissionEvaluator.cs — Un solo criterio de permisos por módulo
// ============================================================================
// Decide si un usuario tiene un permiso de módulo (los que el administrador
// configura en la página de usuarios y la pantalla usa con canView/canEdit).
// Lo comparten el filtro [RequireModulePermission] de los controladores y el
// hub SignalR, para que servidor y pantalla apliquen la misma regla.
//
//   - SuperAdmin: siempre concedido.
//   - Resto: basta con que uno de sus roles conceda la acción en alguno de los
//     módulos indicados y la restricción por origen de esa fila lo permita.
// ============================================================================

using System.Security.Claims;
using SW.PC.API.Backend.Services;

namespace SW.PC.API.Backend.Authorization;

public enum ModulePermissionResult
{
    Granted,
    Denied,
    /// <summary>El rol tiene el permiso, pero la fila está limitada a otros equipos/IPs.</summary>
    DeniedByOrigin
}

public static class ModulePermissionEvaluator
{
    public static async Task<ModulePermissionResult> EvaluateAsync(
        ClaimsPrincipal user,
        IRolePermissionsService? permissions,
        OriginContext origin,
        string action,
        params string[] modules)
    {
        if (user.IsInRole("SuperAdmin"))
            return ModulePermissionResult.Granted;

        if (permissions == null)
            return ModulePermissionResult.Denied;

        var grantedButBlockedByOrigin = false;

        foreach (var role in user.FindAll(ClaimTypes.Role).Select(c => c.Value))
        {
            foreach (var module in modules)
            {
                var vp = await permissions.GetModulePermissionAsync(role, module);
                if (vp == null) continue;
                if (!OriginPermissionEvaluator.GrantsAction(vp, action)) continue;

                if (OriginPermissionEvaluator.IsAllowed(vp.AllowedOrigins, origin))
                    return ModulePermissionResult.Granted;

                grantedButBlockedByOrigin = true;
            }
        }

        return grantedButBlockedByOrigin
            ? ModulePermissionResult.DeniedByOrigin
            : ModulePermissionResult.Denied;
    }
}
