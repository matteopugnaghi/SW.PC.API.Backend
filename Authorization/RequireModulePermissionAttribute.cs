// ============================================================================
// RequireModulePermissionAttribute.cs — Autorización por módulo/acción
// ============================================================================
// Filtro reutilizable que valida que el rol del usuario tenga el permiso
// (`view`, `create`, `edit`, `delete`, `export`, `execute`) sobre un módulo
// concreto del sistema persistido en RolePermissions.
//
// Reglas:
//   - El usuario debe estar autenticado (si no, 401).
//   - SuperAdmin: bypass automático (incluye restricciones por origen).
//   - El resto pasa por IRolePermissionsService.GetModulePermissionAsync
//     + evaluación de AllowedOrigins (restricción por IP/equipo, ver
//     OriginPermissionEvaluator). Denegación por origen → audit log (EU CRA).
//
// Uso:
//   [RequireModulePermission("ExportManager", "view")]
//   [RequireModulePermission("ExportManager", "edit")]
//   [RequireModulePermission(new[] { "InfoPanel_AuditLog", "OpcUaView" }, "view")]
//     → basta con tener el permiso en UNO de los módulos (un dato que usan varios
//       apartados de la pantalla).
// ============================================================================

using System.Security.Claims;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.DependencyInjection;
using SW.PC.API.Backend.Models;
using SW.PC.API.Backend.Services;

namespace SW.PC.API.Backend.Authorization;

[AttributeUsage(AttributeTargets.Method | AttributeTargets.Class, AllowMultiple = true)]
public sealed class RequireModulePermissionAttribute : Attribute, IAsyncAuthorizationFilter
{
    private readonly string[] _modules;
    private readonly string _action;

    /// <summary>Módulos admitidos, separados por '|' cuando hay más de uno.</summary>
    public string Module => string.Join("|", _modules);
    public IReadOnlyList<string> Modules => _modules;
    public string Action => _action;

    public RequireModulePermissionAttribute(string module, string action)
        : this(new[] { module }, action)
    {
    }

    public RequireModulePermissionAttribute(string[] modules, string action)
    {
        if (modules == null || modules.Length == 0)
            throw new ArgumentException("Hace falta al menos un módulo", nameof(modules));
        _modules = modules;
        _action = action;
    }

    public async Task OnAuthorizationAsync(AuthorizationFilterContext context)
    {
        // Una acción marcada [AllowAnonymous] (p. ej. una imagen) no se restringe aunque el
        // atributo esté puesto en la clase del controlador.
        if (context.ActionDescriptor.EndpointMetadata.OfType<Microsoft.AspNetCore.Authorization.IAllowAnonymous>().Any())
            return;

        var user = context.HttpContext.User;
        if (user?.Identity?.IsAuthenticated != true)
        {
            context.Result = new UnauthorizedResult();
            return;
        }

        var svc = context.HttpContext.RequestServices.GetService<IRolePermissionsService>();
        var origin = OriginContext.FromHttpContext(context.HttpContext);

        var result = await ModulePermissionEvaluator.EvaluateAsync(user, svc, origin, _action, _modules);
        if (result == ModulePermissionResult.Granted)
            return;

        // 🔒 EU CRA — Auditar denegación por restricción de origen (el rol tenía el
        // permiso, pero la fila está limitada a otros equipos/IPs).
        if (result == ModulePermissionResult.DeniedByOrigin)
        {
            try
            {
                var audit = context.HttpContext.RequestServices.GetService<IAuditLogService>();
                if (audit != null)
                {
                    var username = user.Identity?.Name ?? "unknown";
                    var roles = user.FindAll(ClaimTypes.Role).Select(c => c.Value);
                    await audit.LogAsync(
                        AuditCategory.Security,
                        AuditAction.PermissionDenied,
                        AuditResult.Warning,
                        details: $"Permiso '{Module}.{_action}' denegado por restricción de origen. " +
                                 $"IP={origin.RemoteIp ?? "?"}, Equipo={origin.MachineName ?? "(sin cert)"}, " +
                                 $"Roles={string.Join(",", roles)}",
                        userName: username,
                        ipAddress: origin.RemoteIp);
                }
            }
            catch { /* la auditoría nunca debe romper la respuesta */ }
        }

        context.Result = new ForbidResult();
    }
}
