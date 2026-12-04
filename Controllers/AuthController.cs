// ============================================================================
// AuthController.cs - API de Autenticación
// ============================================================================
// Endpoints REST para autenticación, gestión de usuarios y sesiones
// Compatible con EU CRA y requisitos CADRA/Alstom
// ============================================================================

using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using SW.PC.API.Backend.Data;
using SW.PC.API.Backend.Models;
using SW.PC.API.Backend.Services;

namespace SW.PC.API.Backend.Controllers;

/// <summary>
/// Controller de autenticación y gestión de usuarios
/// </summary>
[ApiController]
[Route("api/[controller]")]
[Produces("application/json")]
// 🔒 EU CRA — brute-force protection: la política "auth" (10 req/min sliding por IP) se aplica
// SOLO a endpoints sensibles a fuerza bruta (login, change-password). El resto del controller
// queda protegido por el GlobalLimiter "api" (300 req/min sliding) + lockout por usuario.
// v1.7.1 — fix UX: logout+relogin rápido ya no consume permits del límite estricto.
public class AuthController : ControllerBase
{
    private readonly IAuthenticationService _authService;
    private readonly IAuditLogService _auditLog;
    private readonly IRequestProjectContext _projectContext;
    private readonly ILogger<AuthController> _logger;
    // 📁 BD POR PROYECTO: misma factory que CertificateController — los registros
    // de equipos mTLS viven en Projects/{id}/data/project.db
    private readonly IProjectDbContextFactory _dbFactory;

    public AuthController(
        IAuthenticationService authService,
        IAuditLogService auditLog,
        IRequestProjectContext projectContext,
        ILogger<AuthController> logger,
        IProjectDbContextFactory dbFactory)
    {
        _authService = authService;
        _auditLog = auditLog;
        _projectContext = projectContext;
        _logger = logger;
        _dbFactory = dbFactory;
    }

    #region Autenticación

    /// <summary>
    /// Iniciar sesión
    /// </summary>
    /// <param name="request">Credenciales de login</param>
    /// <returns>Token JWT y información del usuario</returns>
    [HttpPost("login")]
    [AllowAnonymous]
    [EnableRateLimiting("auth")] // 🔒 EU CRA — brute-force protection (10/min sliding por IP)
    [ProducesResponseType(typeof(LoginResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(LoginResponse), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(LoginResponse), StatusCodes.Status403Forbidden)]
    public async Task<ActionResult<LoginResponse>> Login([FromBody] LoginRequest request)
    {
        var ipAddress = GetClientIpAddress();
        var userAgent = Request.Headers.UserAgent.ToString();
        
        // Pasar el projectId del request context para que el log vaya al proyecto correcto
        var response = await _authService.LoginAsync(request, ipAddress, userAgent, _projectContext.ProjectId,
            HostInterlock.GetLoginOrigin(HttpContext));
        
        if (!response.Success)
        {
            // 🔒 HostName Interlocking: hay un equipo con interlocking conectado (409, no es
            // un problema de credenciales). El frontend traduce por errorCode.
            if (HostInterlock.IsInterlockError(response.ErrorCode))
            {
                return Conflict(response);
            }
            return Unauthorized(response);
        }

        // 🔐 mTLS ESTRICTO (MtlsRequireRegisteredMachine): rechazar login desde equipos
        // remotos sin certificado de máquina válido. Loopback (kiosco) y SuperAdmin exentos.
        // Se evalúa tras credenciales OK para poder eximir a SuperAdmin (break-glass).
        if (MtlsState.ShouldBlockLogin(HttpContext, response.User?.Roles))
        {
            if (!string.IsNullOrEmpty(response.Token))
            {
                try { await _authService.LogoutAsync(response.Token); } catch { /* best-effort */ }
            }
            await _auditLog.LogAsync(
                AuditCategory.Security,
                AuditAction.PermissionDenied,
                AuditResult.Warning,
                $"Login de '{request.Username}' RECHAZADO: equipo no registrado (mTLS estricto) desde {ipAddress}",
                userName: request.Username,
                ipAddress: ipAddress,
                projectId: _projectContext.ProjectId);
            _logger.LogWarning("🔐 Login de {User} rechazado: equipo no registrado (mTLS estricto) desde {Ip}",
                request.Username, ipAddress);
            return StatusCode(StatusCodes.Status403Forbidden, new LoginResponse
            {
                Success = false,
                Message = "Este equipo no está registrado en el sistema. Solicite al administrador un código de registro de equipo o use el puesto local."
            });
        }

        // 🔐 mTLS REVOCACIÓN: si RequireRegisteredMachine está activo y el equipo tiene
        // cert válido pero su registro fue revocado en la BD, bloquear el login.
        // Solo aplica a identidad por CERTIFICADO (el cert sigue siendo válido a nivel TLS
        // tras revocarlo en BD). La identidad por TOKEN ya se valida contra el registry vivo:
        // token revocado → Resolve devuelve null → lo bloquea ShouldBlockLogin arriba.
        if (MtlsState.Enabled && MtlsState.RequireRegisteredMachine
            && HttpContext.Connection.ClientCertificate != null
            && response.User?.Roles?.Contains("SuperAdmin") != true)
        {
            var origin = SW.PC.API.Backend.Services.OriginContext.FromHttpContext(HttpContext);
            if (!string.IsNullOrEmpty(origin.MachineName) && origin.RemoteIp != "127.0.0.1")
            {
                await using var db = _dbFactory.CreateDbContext();
                var isRegistered = await db.MachineRegistrationCodes
                    .AnyAsync(c => c.MachineName == origin.MachineName && c.UsedAt != null);
                if (!isRegistered)
                {
                    if (!string.IsNullOrEmpty(response.Token))
                        try { await _authService.LogoutAsync(response.Token); } catch { }
                    await _auditLog.LogAsync(AuditCategory.Security, AuditAction.PermissionDenied, AuditResult.Warning,
                        $"Login de '{request.Username}' RECHAZADO: equipo '{origin.MachineName}' revocado desde {ipAddress}",
                        userName: request.Username, ipAddress: ipAddress, projectId: _projectContext.ProjectId);
                    _logger.LogWarning("🔐 Login de {User} rechazado: equipo '{Machine}' revocado", request.Username, origin.MachineName);
                    return StatusCode(StatusCodes.Status403Forbidden, new LoginResponse
                    {
                        Success = false,
                        Message = "Este equipo no está registrado en el sistema. Solicite al administrador un código de registro de equipo o use el puesto local."
                    });
                }
            }
        }
        
        // 🔒 HostName Interlocking: avisar a los equipos cuya sesión se ha cerrado
        await HostInterlock.NotifyTakeoverAsync(HttpContext.RequestServices, response.InterlockTakeover, _logger);
        
        return Ok(response);
    }

    /// <summary>
    /// Cerrar sesión actual
    /// </summary>
    [HttpPost("logout")]
    [Authorize]
    [ProducesResponseType(typeof(AuthOperationResponse), StatusCodes.Status200OK)]
    public async Task<ActionResult<AuthOperationResponse>> Logout()
    {
        var token = GetBearerToken();
        if (string.IsNullOrEmpty(token))
        {
            return Ok(new AuthOperationResponse { Success = true, Message = "No hay sesión activa" });
        }
        
        var username = User.FindFirst(ClaimTypes.Name)?.Value ?? "unknown";
        var ipAddress = GetClientIpAddress();
        
        var response = await _authService.LogoutAsync(token);
        
        await _auditLog.LogAsync(
            AuditCategory.Authentication,
            AuditAction.Logout,
            AuditResult.Success,
            $"Usuario {username} cerró sesión voluntariamente",
            userName: username,
            ipAddress: ipAddress,
            projectId: _projectContext.ProjectId);
        
        return Ok(response);
    }

    /// <summary>
    /// Notificar logout por inactividad desde el frontend
    /// Este endpoint se llama cuando el frontend detecta inactividad
    /// No requiere autorización porque el token puede estar expirado
    /// </summary>
    [HttpPost("logout-inactivity")]
    [AllowAnonymous]
    [ProducesResponseType(typeof(AuthOperationResponse), StatusCodes.Status200OK)]
    public async Task<ActionResult<AuthOperationResponse>> LogoutByInactivity([FromBody] InactivityLogoutRequest? request)
    {
        var ipAddress = GetClientIpAddress();
        var token = GetBearerToken();
        var inactivityMinutes = request?.InactivityMinutes ?? 0;

        // 🔒 El usuario sale del token (aunque ya haya caducado), nunca del cuerpo de la petición.
        // Sin un token firmado por esta instalación no se cierra ninguna sesión ni se anota nada:
        // el endpoint es público y cualquiera podría escribir en la auditoría con otro nombre.
        var username = GetUserNameFromSignedToken(token);
        if (username == null)
        {
            return Ok(new AuthOperationResponse { Success = true, Message = "Sin sesión que cerrar" });
        }
        
        // Si hay token, intentar invalidar la sesión en DB
        if (!string.IsNullOrEmpty(token))
        {
            try
            {
                await _authService.LogoutAsync(token);
            }
            catch
            {
                // Ignorar errores - el token puede ya estar expirado
            }
        }
        
        // Registrar en audit log (en el proyecto correcto)
        await _auditLog.LogAsync(
            AuditCategory.Authentication,
            AuditAction.Logout,
            AuditResult.Success,
            $"Sesión cerrada por inactividad del frontend ({inactivityMinutes} min sin actividad)",
            userName: username,
            ipAddress: ipAddress,
            projectId: _projectContext.ProjectId);
        
        _logger.LogInformation("🔐 Logout por inactividad: Usuario {Username} desde {IP} ({Minutes} min sin actividad)",
            username, ipAddress, inactivityMinutes);
        
        return Ok(new AuthOperationResponse 
        { 
            Success = true, 
            Message = $"Sesión cerrada por inactividad ({inactivityMinutes} minutos)" 
        });
    }

    /// <summary>
    /// Cerrar todas las sesiones del usuario actual
    /// </summary>
    [HttpPost("logout-all")]
    [Authorize]
    [ProducesResponseType(typeof(AuthOperationResponse), StatusCodes.Status200OK)]
    public async Task<ActionResult<AuthOperationResponse>> LogoutAll()
    {
        var userId = GetCurrentUserId();
        if (userId == 0)
        {
            return Unauthorized(new AuthOperationResponse { Success = false, Message = "No autorizado" });
        }
        
        var response = await _authService.LogoutAllSessionsAsync(userId, "Cierre de todas las sesiones por usuario");
        return Ok(response);
    }

    /// <summary>
    /// Refrescar token JWT
    /// </summary>
    /// <param name="refreshToken">Refresh token</param>
    [HttpPost("refresh")]
    [AllowAnonymous]
    [ProducesResponseType(typeof(LoginResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(LoginResponse), StatusCodes.Status401Unauthorized)]
    public async Task<ActionResult<LoginResponse>> RefreshToken([FromBody] RefreshTokenRequest request)
    {
        var ipAddress = GetClientIpAddress();
        var response = await _authService.RefreshTokenAsync(request.RefreshToken, ipAddress);
        
        if (!response.Success)
        {
            return Unauthorized(response);
        }
        
        return Ok(response);
    }

    /// <summary>
    /// Validar token actual
    /// </summary>
    [HttpGet("validate")]
    [Authorize]
    [ProducesResponseType(typeof(UserProfileDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public async Task<ActionResult<UserProfileDto>> ValidateToken()
    {
        var token = GetBearerToken();
        if (string.IsNullOrEmpty(token))
        {
            return Unauthorized();
        }
        
        var (isValid, user) = await _authService.ValidateTokenAsync(token);
        
        if (!isValid || user == null)
        {
            return Unauthorized();
        }
        
        return Ok(user);
    }

    #endregion

    #region Perfil de Usuario

    /// <summary>
    /// Obtener perfil del usuario actual
    /// </summary>
    [HttpGet("profile")]
    [Authorize]
    [ProducesResponseType(typeof(UserProfileDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<UserProfileDto>> GetProfile()
    {
        var userId = GetCurrentUserId();
        var profile = await _authService.GetUserProfileAsync(userId);
        
        if (profile == null)
        {
            return NotFound(new { message = "Usuario no encontrado" });
        }
        
        return Ok(profile);
    }

    /// <summary>
    /// Cambiar contraseña del usuario actual
    /// </summary>
    [HttpPost("change-password")]
    [Authorize]
    [EnableRateLimiting("auth")] // 🔒 EU CRA — brute-force protection (10/min sliding por IP)
    [ProducesResponseType(typeof(ChangePasswordResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ChangePasswordResponse), StatusCodes.Status400BadRequest)]
    public async Task<ActionResult<ChangePasswordResponse>> ChangePassword([FromBody] ChangePasswordRequest request)
    {
        var userId = GetCurrentUserId();
        var response = await _authService.ChangePasswordAsync(userId, request);
        
        if (!response.Success)
        {
            return BadRequest(response);
        }
        
        return Ok(response);
    }

    /// <summary>
    /// Obtener política de contraseñas
    /// </summary>
    [HttpGet("password-policy")]
    [AllowAnonymous]
    [ProducesResponseType(typeof(PasswordPolicyInfo), StatusCodes.Status200OK)]
    public ActionResult<PasswordPolicyInfo> GetPasswordPolicy()
    {
        var config = _authService.GetConfiguration();
        return Ok(new PasswordPolicyInfo
        {
            MinLength = config.PasswordMinLength,
            RequireUppercase = config.RequireUppercase,
            RequireLowercase = config.RequireLowercase,
            RequireNumbers = config.RequireNumbers,
            RequireSpecialChars = config.RequireSpecialChars,
            MaxLoginAttempts = config.MaxLoginAttempts,
            LockoutMinutes = config.LockoutMinutes,
            SessionTimeoutMinutes = config.SessionTimeoutMinutes
        });
    }

    /// <summary>
    /// Obtener banner de login (para mostrar en UI)
    /// </summary>
    [HttpGet("login-banner")]
    [AllowAnonymous]
    [ProducesResponseType(typeof(LoginBannerResponse), StatusCodes.Status200OK)]
    public ActionResult<LoginBannerResponse> GetLoginBanner()
    {
        var config = _authService.GetConfiguration();
        return Ok(new LoginBannerResponse
        {
            ShowBanner = config.ShowLoginBanner
        });
    }

    /// <summary>
    /// Obtener lista de usuarios disponibles para login (solo nombres, sin contraseñas)
    /// Optimizado para pantallas táctiles IPC
    /// </summary>
    [HttpGet("available-users")]
    [AllowAnonymous]
    [ProducesResponseType(typeof(IEnumerable<AvailableUserInfo>), StatusCodes.Status200OK)]
    public async Task<ActionResult<IEnumerable<AvailableUserInfo>>> GetAvailableUsers()
    {
        try
        {
            // 🔒 Auth_ShowLoginUserList = FALSE: sin sesión no se entregan nombres de usuario
            if (!_authService.GetConfiguration().ShowLoginUserList)
            {
                return Ok(Array.Empty<AvailableUserInfo>());
            }

            var users = await _authService.GetAvailableUsersForLoginAsync();
            return Ok(users);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error obteniendo usuarios disponibles");
            return Ok(Array.Empty<AvailableUserInfo>()); // Devolver lista vacía en caso de error
        }
    }

    #endregion

    #region Gestión de Usuarios (Solo Administradores)

    /// <summary>
    /// Listar todos los usuarios
    /// </summary>
    [HttpGet("users")]
    [Authorize(Roles = "Administrator,Auditor")]
    [ProducesResponseType(typeof(List<UserListDto>), StatusCodes.Status200OK)]
    public async Task<ActionResult<List<UserListDto>>> GetAllUsers()
    {
        var users = await _authService.GetAllUsersAsync();
        return Ok(users);
    }

    /// <summary>
    /// Obtener usuario por ID
    /// </summary>
    [HttpGet("users/{id}")]
    [Authorize(Roles = "Administrator,Auditor")]
    [ProducesResponseType(typeof(UserListDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<UserListDto>> GetUserById(int id)
    {
        var user = await _authService.GetUserByIdAsync(id);
        
        if (user == null)
        {
            return NotFound(new { message = "Usuario no encontrado" });
        }
        
        return Ok(user);
    }

    /// <summary>
    /// Crear nuevo usuario
    /// </summary>
    [HttpPost("users")]
    [Authorize(Roles = "Administrator")]
    [ProducesResponseType(typeof(AuthOperationResponse), StatusCodes.Status201Created)]
    [ProducesResponseType(typeof(AuthOperationResponse), StatusCodes.Status400BadRequest)]
    public async Task<ActionResult<AuthOperationResponse>> CreateUser([FromBody] CreateUserRequest request)
    {
        var currentUser = GetCurrentUsername();
        var response = await _authService.CreateUserAsync(request, currentUser);
        
        if (!response.Success)
        {
            return BadRequest(response);
        }
        
        return CreatedAtAction(nameof(GetUserById), new { id = ((dynamic)response.Data!).UserId }, response);
    }

    /// <summary>
    /// Actualizar usuario existente
    /// </summary>
    [HttpPut("users/{id}")]
    [Authorize(Roles = "Administrator")]
    [ProducesResponseType(typeof(AuthOperationResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(AuthOperationResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<AuthOperationResponse>> UpdateUser(int id, [FromBody] UpdateUserRequest request)
    {
        var currentUser = GetCurrentUsername();
        var response = await _authService.UpdateUserAsync(id, request, currentUser);
        
        if (!response.Success)
        {
            if (response.Message == "Usuario no encontrado")
            {
                return NotFound(response);
            }
            return BadRequest(response);
        }
        
        return Ok(response);
    }

    /// <summary>
    /// Eliminar usuario
    /// </summary>
    [HttpDelete("users/{id}")]
    [Authorize(Roles = "Administrator")]
    [ProducesResponseType(typeof(AuthOperationResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(AuthOperationResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<AuthOperationResponse>> DeleteUser(int id)
    {
        var currentUser = GetCurrentUsername();
        
        // No permitir auto-eliminación
        var currentUserId = GetCurrentUserId();
        if (currentUserId == id)
        {
            return BadRequest(new AuthOperationResponse 
            { 
                Success = false, 
                Message = "No puede eliminar su propio usuario" 
            });
        }
        
        var response = await _authService.DeleteUserAsync(id, currentUser);
        
        if (!response.Success)
        {
            if (response.Message == "Usuario no encontrado")
            {
                return NotFound(response);
            }
            return BadRequest(response);
        }
        
        return Ok(response);
    }

    /// <summary>
    /// Desbloquear usuario
    /// </summary>
    [HttpPost("users/{id}/unlock")]
    [Authorize(Roles = "Administrator")]
    [ProducesResponseType(typeof(AuthOperationResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<AuthOperationResponse>> UnlockUser(int id)
    {
        var currentUser = GetCurrentUsername();
        var response = await _authService.UnlockUserAsync(id, currentUser);
        
        if (!response.Success)
        {
            if (response.Message == "Usuario no encontrado")
            {
                return NotFound(response);
            }
            return BadRequest(response);
        }
        
        return Ok(response);
    }

    /// <summary>
    /// Resetear contraseña de usuario
    /// </summary>
    [HttpPost("users/{id}/reset-password")]
    [Authorize(Roles = "Administrator")]
    [ProducesResponseType(typeof(AuthOperationResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(AuthOperationResponse), StatusCodes.Status400BadRequest)]
    public async Task<ActionResult<AuthOperationResponse>> ResetPassword(int id, [FromBody] ResetPasswordRequest request)
    {
        var currentUser = GetCurrentUsername();
        var response = await _authService.ResetPasswordAsync(id, request.NewPassword, currentUser);
        
        if (!response.Success)
        {
            return BadRequest(response);
        }
        
        return Ok(response);
    }

    /// <summary>
    /// Cerrar todas las sesiones de un usuario específico
    /// </summary>
    [HttpPost("users/{id}/logout-all")]
    [Authorize(Roles = "Administrator")]
    [ProducesResponseType(typeof(AuthOperationResponse), StatusCodes.Status200OK)]
    public async Task<ActionResult<AuthOperationResponse>> LogoutUserSessions(int id)
    {
        var currentUser = GetCurrentUsername();
        var response = await _authService.LogoutAllSessionsAsync(id, $"Forzado por administrador {currentUser}");
        return Ok(response);
    }

    #endregion

    #region Estado del Sistema

    /// <summary>
    /// Obtener estado del sistema de autenticación
    /// </summary>
    [HttpGet("status")]
    [Authorize(Roles = "Administrator,Auditor")]
    [ProducesResponseType(typeof(AuthSystemStatus), StatusCodes.Status200OK)]
    public async Task<ActionResult<AuthSystemStatus>> GetSystemStatus()
    {
        var status = await _authService.GetSystemStatusAsync();
        return Ok(status);
    }

    /// <summary>
    /// Obtener roles disponibles en el sistema
    /// </summary>
    [HttpGet("roles")]
    [Authorize(Roles = "Administrator")]
    [ProducesResponseType(typeof(List<RoleDto>), StatusCodes.Status200OK)]
    public ActionResult<List<RoleDto>> GetRoles()
    {
        // Roles predefinidos del sistema
        var roles = new List<RoleDto>
        {
            new() { Name = "Administrator", Description = "Administrador del sistema - Acceso total" },
            new() { Name = "Operator", Description = "Operador de proceso - Control de operaciones" },
            new() { Name = "Maintenance", Description = "Personal de mantenimiento - Configuración técnica" },
            new() { Name = "Viewer", Description = "Solo visualización - Acceso de solo lectura" },
            new() { Name = "Auditor", Description = "Auditor de seguridad - Acceso a logs y reportes" }
        };
        
        return Ok(roles);
    }

    #endregion

    #region Session Management (Phase 3)

    /// <summary>
    /// Obtener sesiones activas del usuario actual
    /// </summary>
    [HttpGet("sessions")]
    [Authorize]
    [ProducesResponseType(typeof(List<SessionInfoDto>), StatusCodes.Status200OK)]
    public async Task<ActionResult<List<SessionInfoDto>>> GetMySessions()
    {
        var userId = GetCurrentUserId();
        var sessions = await _authService.GetUserSessionsAsync(userId);
        return Ok(sessions);
    }

    /// <summary>
    /// Obtener todas las sesiones activas (solo administradores)
    /// </summary>
    [HttpGet("sessions/all")]
    [Authorize(Roles = "Administrator")]
    [ProducesResponseType(typeof(List<SessionInfoDto>), StatusCodes.Status200OK)]
    public async Task<ActionResult<List<SessionInfoDto>>> GetAllActiveSessions()
    {
        var sessions = await _authService.GetAllActiveSessionsAsync();
        return Ok(sessions);
    }

    /// <summary>
    /// Cerrar una sesión específica del usuario actual
    /// </summary>
    /// <param name="sessionId">ID de la sesión a cerrar</param>
    [HttpDelete("sessions/{sessionId}")]
    [Authorize]
    [ProducesResponseType(typeof(AuthOperationResponse), StatusCodes.Status200OK)]
    public async Task<ActionResult<AuthOperationResponse>> CloseSession(int sessionId)
    {
        var userId = GetCurrentUserId();
        var result = await _authService.CloseSessionAsync(sessionId, userId, GetCurrentUsername());
        return Ok(result);
    }

    /// <summary>
    /// Cerrar sesión de otro usuario (solo administradores)
    /// </summary>
    /// <param name="sessionId">ID de la sesión a cerrar</param>
    [HttpDelete("sessions/admin/{sessionId}")]
    [Authorize(Roles = "Administrator")]
    [ProducesResponseType(typeof(AuthOperationResponse), StatusCodes.Status200OK)]
    public async Task<ActionResult<AuthOperationResponse>> AdminCloseSession(int sessionId)
    {
        var result = await _authService.AdminCloseSessionAsync(sessionId, GetCurrentUsername());
        return Ok(result);
    }

    /// <summary>
    /// Obtener configuración de sesiones (para frontend)
    /// </summary>
    [HttpGet("sessions/config")]
    [Authorize]
    [ProducesResponseType(typeof(SessionConfigDto), StatusCodes.Status200OK)]
    public ActionResult<SessionConfigDto> GetSessionConfig()
    {
        var config = _authService.GetConfiguration();
        return Ok(new SessionConfigDto
        {
            MaxConcurrentSessions = config.MaxConcurrentSessions,
            SingleSessionRoles = config.SingleSessionRoles,
            InactivityTimeoutMinutes = config.InactivityTimeoutMinutes,
            SessionTimeoutMinutes = config.SessionTimeoutMinutes
        });
    }

    #endregion

    #region RBAC Configuration (Phase 4)

    /// <summary>
    /// Obtener configuración RBAC completa (para frontend)
    /// </summary>
    [HttpGet("rbac/config")]
    [Authorize]
    [ProducesResponseType(typeof(RbacConfigDto), StatusCodes.Status200OK)]
    public ActionResult<RbacConfigDto> GetRbacConfig()
    {
        var config = _authService.GetConfiguration();
        return Ok(new RbacConfigDto
        {
            DefaultRole = config.DefaultRole,
            EnableGuestRole = config.EnableGuestRole,
            GuestPermissions = config.GuestPermissions,
            RequireUserApproval = config.RequireUserApproval,
            NotifyAdminOnNewUser = config.NotifyAdminOnNewUser,
            OperatorExtraPermissions = config.OperatorExtraPermissions,
            MaintenanceExtraPermissions = config.MaintenanceExtraPermissions,
            RestrictedPermissions = config.RestrictedPermissions,
            EnableRoleHierarchy = config.EnableRoleHierarchy
        });
    }

    /// <summary>
    /// Obtener todos los permisos disponibles en el sistema
    /// </summary>
    [HttpGet("rbac/permissions")]
    [Authorize(Roles = "Administrator,Auditor")]
    [ProducesResponseType(typeof(List<PermissionGroupDto>), StatusCodes.Status200OK)]
    public ActionResult<List<PermissionGroupDto>> GetAllPermissions()
    {
        var permissions = new List<PermissionGroupDto>
        {
            new() { 
                Area = "users", 
                Description = "Gestión de usuarios",
                Permissions = new() { "create", "read", "update", "delete" }
            },
            new() { 
                Area = "roles", 
                Description = "Gestión de roles",
                Permissions = new() { "create", "read", "update", "delete" }
            },
            new() { 
                Area = "audit", 
                Description = "Auditoría y logs",
                Permissions = new() { "read", "export" }
            },
            new() { 
                Area = "config", 
                Description = "Configuración del sistema",
                Permissions = new() { "read", "update" }
            },
            new() { 
                Area = "plc", 
                Description = "Control de PLC",
                Permissions = new() { "read", "write", "config" }
            },
            new() { 
                Area = "alarms", 
                Description = "Gestión de alarmas",
                Permissions = new() { "read", "acknowledge", "config" }
            },
            new() { 
                Area = "recipes", 
                Description = "Gestión de recetas",
                Permissions = new() { "create", "read", "update", "delete", "execute" }
            },
            new() { 
                Area = "reports", 
                Description = "Reportes",
                Permissions = new() { "read", "create", "export" }
            },
            new() { 
                Area = "security", 
                Description = "Seguridad del sistema",
                Permissions = new() { "read", "update" }
            },
            new() { 
                Area = "backup", 
                Description = "Copias de seguridad",
                Permissions = new() { "create", "restore" }
            }
        };
        
        return Ok(permissions);
    }

    /// <summary>
    /// Obtener matriz de permisos por rol
    /// </summary>
    [HttpGet("rbac/matrix")]
    [Authorize(Roles = "Administrator,Auditor")]
    [ProducesResponseType(typeof(RbacMatrixDto), StatusCodes.Status200OK)]
    public ActionResult<RbacMatrixDto> GetRbacMatrix()
    {
        var config = _authService.GetConfiguration();
        
        return Ok(new RbacMatrixDto
        {
            Roles = new List<RolePermissionsDto>
            {
                new() {
                    Role = "Administrator",
                    Description = "Acceso total al sistema",
                    Permissions = new() { 
                        "users:create", "users:read", "users:update", "users:delete",
                        "roles:create", "roles:read", "roles:update", "roles:delete",
                        "audit:read", "audit:export",
                        "config:read", "config:update",
                        "plc:read", "plc:write", "plc:config",
                        "alarms:read", "alarms:acknowledge", "alarms:config",
                        "recipes:create", "recipes:read", "recipes:update", "recipes:delete", "recipes:execute",
                        "reports:read", "reports:create", "reports:export",
                        "security:read", "security:update",
                        "backup:create", "backup:restore"
                    }
                },
                new() {
                    Role = "Operator",
                    Description = "Control de proceso",
                    Permissions = new List<string> { 
                        "plc:read", "plc:write",
                        "alarms:read", "alarms:acknowledge",
                        "recipes:read", "recipes:execute",
                        "reports:read"
                    }.Concat(config.OperatorExtraPermissions).ToList()
                },
                new() {
                    Role = "Maintenance",
                    Description = "Mantenimiento técnico",
                    Permissions = new List<string> { 
                        "plc:read", "plc:write", "plc:config",
                        "alarms:read", "alarms:acknowledge", "alarms:config",
                        "recipes:create", "recipes:read", "recipes:update", "recipes:execute",
                        "reports:read", "reports:create",
                        "config:read", "config:update"
                    }.Concat(config.MaintenanceExtraPermissions).ToList()
                },
                new() {
                    Role = "Viewer",
                    Description = "Solo lectura",
                    Permissions = new() { 
                        "plc:read", "alarms:read", "recipes:read", "reports:read"
                    }
                },
                new() {
                    Role = "Auditor",
                    Description = "Auditoría de seguridad",
                    Permissions = new() { 
                        "audit:read", "audit:export",
                        "reports:read", "reports:export",
                        "security:read",
                        "users:read"
                    }
                }
            },
            RestrictedPermissions = config.RestrictedPermissions,
            EnableRoleHierarchy = config.EnableRoleHierarchy
        });
    }

    #endregion

    #region Helpers

    private string? GetBearerToken()
    {
        var authHeader = Request.Headers.Authorization.ToString();
        if (string.IsNullOrEmpty(authHeader) || !authHeader.StartsWith("Bearer "))
        {
            return null;
        }
        return authHeader.Substring(7);
    }

    /// <summary>
    /// Nombre de usuario de un token firmado por esta instalación, aunque haya caducado.
    /// null si no hay token o la firma no es la nuestra.
    /// </summary>
    private string? GetUserNameFromSignedToken(string? token) =>
        HttpContext.RequestServices.GetRequiredService<IJwtSigningKeyProvider>().ReadSignedUserName(token);

    private int GetCurrentUserId()
    {
        var claim = User.FindFirst(ClaimTypes.NameIdentifier);
        return claim != null ? int.Parse(claim.Value) : 0;
    }

    private string GetCurrentUsername()
    {
        return User.FindFirst(ClaimTypes.Name)?.Value ?? "unknown";
    }

    private string? GetClientIpAddress()
    {
        // Intentar obtener IP real detrás de proxy
        var forwardedFor = Request.Headers["X-Forwarded-For"].FirstOrDefault();
        if (!string.IsNullOrEmpty(forwardedFor))
        {
            return forwardedFor.Split(',')[0].Trim();
        }
        
        var realIp = Request.Headers["X-Real-IP"].FirstOrDefault();
        if (!string.IsNullOrEmpty(realIp))
        {
            return realIp;
        }
        
        return HttpContext.Connection.RemoteIpAddress?.ToString();
    }

    #endregion
}

#region DTOs Adicionales

/// <summary>
/// Request para refresh token
/// </summary>
public class RefreshTokenRequest
{
    public string RefreshToken { get; set; } = string.Empty;
}

/// <summary>
/// Request para logout por inactividad (desde frontend)
/// </summary>
public class InactivityLogoutRequest
{
    /// <summary>Nombre de usuario que estaba logueado</summary>
    public string? Username { get; set; }
    
    /// <summary>Minutos de inactividad antes del logout</summary>
    public int InactivityMinutes { get; set; }
}

/// <summary>
/// Request para reset de contraseña
/// </summary>
public class ResetPasswordRequest
{
    public string NewPassword { get; set; } = string.Empty;
}

/// <summary>
/// Response del banner de login
/// </summary>
public class LoginBannerResponse
{
    public bool ShowBanner { get; set; }
}

/// <summary>
/// DTO de rol para listado
/// </summary>
public class RoleDto
{
    public string Name { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
}

// SessionInfoDto y SessionConfigDto están definidos en AuthModels.cs

#endregion

#region RBAC DTOs (Phase 4)

/// <summary>
/// Configuración RBAC para frontend
/// </summary>
public class RbacConfigDto
{
    public string DefaultRole { get; set; } = "Viewer";
    public bool EnableGuestRole { get; set; }
    public List<string> GuestPermissions { get; set; } = new();
    public bool RequireUserApproval { get; set; }
    public bool NotifyAdminOnNewUser { get; set; }
    public List<string> OperatorExtraPermissions { get; set; } = new();
    public List<string> MaintenanceExtraPermissions { get; set; } = new();
    public List<string> RestrictedPermissions { get; set; } = new();
    public bool EnableRoleHierarchy { get; set; }
}

/// <summary>
/// Grupo de permisos por área
/// </summary>
public class PermissionGroupDto
{
    public string Area { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public List<string> Permissions { get; set; } = new();
}

/// <summary>
/// Permisos de un rol específico
/// </summary>
public class RolePermissionsDto
{
    public string Role { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public List<string> Permissions { get; set; } = new();
}

/// <summary>
/// Matriz completa de RBAC
/// </summary>
public class RbacMatrixDto
{
    public List<RolePermissionsDto> Roles { get; set; } = new();
    public List<string> RestrictedPermissions { get; set; } = new();
    public bool EnableRoleHierarchy { get; set; }
}

#endregion
