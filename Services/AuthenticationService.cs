// ============================================================================
// AuthenticationService.cs - Servicio de Autenticación
// ============================================================================
// Implementación completa de autenticación según EU CRA y CADRA/Alstom
// - Autenticación local con BCrypt
// - Active Directory preparado (deshabilitado por defecto)
// - JWT tokens con refresh
// - Bloqueo de cuenta por intentos fallidos
// - Auditoría completa de eventos
// ============================================================================

using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;
using SW.PC.API.Backend.Data;
using SW.PC.API.Backend.Models;

namespace SW.PC.API.Backend.Services;

/// <summary>
/// Interface del servicio de autenticación
/// </summary>
public interface IAuthenticationService
{
    /// <summary>Autenticar usuario</summary>
    /// <param name="projectId">ID del proyecto para audit log (null = proyecto activo)</param>
    /// <param name="origin">Equipo verificado desde el que se inicia sesión (HostName Interlocking). null = no se evalúa.</param>
    Task<LoginResponse> LoginAsync(LoginRequest request, string? ipAddress, string? userAgent, string? projectId = null, LoginOrigin? origin = null);

    /// <summary>
    /// 🔑 Login vía Entra ID (SSO): el token ya fue validado por IEntraIdService.
    /// Aprovisiona el usuario si no existe (JIT), sincroniza nombre/rol (Entra autoritativo)
    /// y emite la MISMA sesión + JWT local que el login normal (cero cambios downstream).
    /// Solo lo invoca EntraIdController cuando EntraIdEnabled=TRUE.
    /// </summary>
    Task<LoginResponse> LoginWithEntraAsync(Models.EntraId.EntraUserInfo entraUser, string? ipAddress, string? userAgent, string? projectId = null, LoginOrigin? origin = null, bool forceInterlock = false);
    
    /// <summary>Cerrar sesión</summary>
    Task<AuthOperationResponse> LogoutAsync(string token);
    
    /// <summary>Cerrar todas las sesiones del usuario</summary>
    Task<AuthOperationResponse> LogoutAllSessionsAsync(int userId, string reason);
    
    /// <summary>Validar token JWT</summary>
    Task<(bool IsValid, UserProfileDto? User)> ValidateTokenAsync(string token);
    
    /// <summary>Refrescar token</summary>
    Task<LoginResponse> RefreshTokenAsync(string refreshToken, string? ipAddress);
    
    /// <summary>Cambiar contraseña</summary>
    Task<ChangePasswordResponse> ChangePasswordAsync(int userId, ChangePasswordRequest request);
    
    /// <summary>Validar política de contraseñas</summary>
    PasswordValidationResult ValidatePassword(string password);
    
    /// <summary>Obtener perfil del usuario</summary>
    Task<UserProfileDto?> GetUserProfileAsync(int userId);
    
    /// <summary>Obtener estado del sistema de autenticación</summary>
    Task<AuthSystemStatus> GetSystemStatusAsync();
    
    /// <summary>Obtener configuración de autenticación</summary>
    AuthConfiguration GetConfiguration();
    
    // Gestión de usuarios
    Task<AuthOperationResponse> CreateUserAsync(CreateUserRequest request, string createdBy);
    Task<AuthOperationResponse> UpdateUserAsync(int userId, UpdateUserRequest request, string modifiedBy);
    Task<AuthOperationResponse> DeleteUserAsync(int userId, string deletedBy);
    Task<AuthOperationResponse> UnlockUserAsync(int userId, string unlockedBy);
    Task<AuthOperationResponse> ResetPasswordAsync(int userId, string newPassword, string resetBy);
    Task<List<UserListDto>> GetAllUsersAsync();
    Task<UserListDto?> GetUserByIdAsync(int userId);
    
    /// <summary>Obtiene usuarios filtrados según el rol del solicitante (EU CRA)</summary>
    Task<List<UserListDto>> GetUsersForRoleAsync(SystemRole requestingRole);
    
    /// <summary>Verifica si un usuario tiene un rol específico</summary>
    Task<bool> UserHasRoleAsync(int userId, SystemRole role);
    
    /// <summary>Obtiene el rol más alto (menor número) de un usuario</summary>
    Task<SystemRole?> GetHighestRoleAsync(int userId);
    
    // Gestión de sesiones (Phase 3)
    Task<List<SessionInfoDto>> GetUserSessionsAsync(int userId);
    Task<List<SessionInfoDto>> GetAllActiveSessionsAsync();
    Task<AuthOperationResponse> CloseSessionAsync(int sessionId, int requestingUserId, string requestingUsername);
    Task<AuthOperationResponse> AdminCloseSessionAsync(int sessionId, string adminUsername);
    
    /// <summary>
    /// Reset de contraseña usando código de recuperación Aquafrisch (EU CRA - Offline)
    /// </summary>
    Task<AuthOperationResponse> ResetPasswordWithRecoveryCodeAsync(string username, string newPassword);
    
    /// <summary>
    /// Obtiene lista de usuarios disponibles para login (pantalla táctil IPC)
    /// Solo devuelve información pública: username, nombre completo, rol
    /// </summary>
    Task<List<AvailableUserInfo>> GetAvailableUsersForLoginAsync();
    
    // Inicialización
    Task InitializeAsync();
    Task EnsureAdminUserExistsAsync();
}

/// <summary>
/// Implementación del servicio de autenticación
/// </summary>
public class AuthenticationService : IAuthenticationService, IDisposable
{
    private readonly IProjectDbContextFactory _dbContextFactory;
    private readonly IAuditLogService _auditLog;
    private readonly ILogger<AuthenticationService> _logger;
    private readonly IConfiguration _configuration;
    private readonly IJwtSigningKeyProvider _signingKey;
    private readonly AuthConfiguration _config;
    
    // BCrypt work factor (12 = ~250ms hash time, buen balance seguridad/rendimiento)
    private const int BCRYPT_WORK_FACTOR = 12;
    
    // DbContext creado por la factory para este request
    private AquafrischDbContext? _context;
    private AquafrischDbContext Context => _context ??= _dbContextFactory.CreateDbContext();
    
    public AuthenticationService(
        IProjectDbContextFactory dbContextFactory,
        IAuditLogService auditLog,
        ILogger<AuthenticationService> logger,
        IExcelConfigService excelConfig,
        IProjectContextService projectContext,
        IConfiguration configuration,
        IJwtSigningKeyProvider signingKey)
    {
        _dbContextFactory = dbContextFactory;
        _auditLog = auditLog;
        _logger = logger;
        _configuration = configuration;
        _signingKey = signingKey;
        
        // Cargar configuración desde Excel (usando proyecto activo)
        _config = LoadConfigFromExcel(excelConfig, projectContext);
        
        // 🔑 La clave que firma los tokens es propia de la instalación (IJwtSigningKeyProvider),
        // la misma con la que valida el middleware. No se toma de appsettings ni del Excel.
        _config.JwtSecretKey = string.Empty;
        _config.JwtIssuer = _configuration["Jwt:Issuer"] ?? "AquafrischSupervisor";
        _config.JwtAudience = _configuration["Jwt:Audience"] ?? "AquafrischClients";
    }
    
    #region Autenticación
    
    public async Task<LoginResponse> LoginAsync(LoginRequest request, string? ipAddress, string? userAgent, string? projectId = null, LoginOrigin? origin = null)
    {
        try
        {
            _logger.LogInformation("Intento de login para usuario: {Username} desde IP: {IP}", 
                request.Username, ipAddress ?? "unknown");
            
            // Buscar usuario
            var user = await Context.Users
                .Include(u => u.UserRoles)
                .ThenInclude(ur => ur.Role)
                .FirstOrDefaultAsync(u => u.Username.ToLower() == request.Username.ToLower());
            
            // Usuario no existe
            if (user == null)
            {
                await LogLoginAttemptAsync(request.Username, false, AuthEventType.LoginFailed, 
                    ipAddress, userAgent, "Usuario no encontrado", "Local");
                
                // 📝 Audit Log CRA - Login fallido (usuario no existe)
                await _auditLog.LogAsync(
                    AuditCategory.Authentication,
                    AuditAction.LoginFailed,
                    AuditResult.Warning,
                    $"Login fallido - usuario '{request.Username}' no encontrado",
                    null, request.Username, ipAddress,
                    projectId: projectId);
                
                // Respuesta genérica para no revelar si el usuario existe
                return new LoginResponse
                {
                    Success = false,
                    Message = "Credenciales inválidas"
                };
            }
            
            // Auto-desbloqueo: si el período de lockout ya expiró, reactivar la cuenta
            // (evita que Status == Locked persista indefinidamente tras vencer LockedUntil)
            if (user.Status == UserStatus.Locked &&
                user.LockedUntil.HasValue &&
                user.LockedUntil.Value <= DateTime.Now)
            {
                user.Status = UserStatus.Active;
                user.LockedUntil = null;
                user.FailedLoginAttempts = 0;
                await Context.SaveChangesAsync();

                await _auditLog.LogAsync(
                    AuditCategory.Authentication,
                    AuditAction.AccountUnlocked,
                    AuditResult.Success,
                    $"Cuenta '{user.Username}' desbloqueada automáticamente al expirar el período de lockout ({_config.LockoutMinutes} min)",
                    user.Id.ToString(), user.Username, ipAddress,
                    projectId: projectId);
            }

            // Verificar si cuenta está bloqueada
            if (user.Status == UserStatus.Locked ||
                (user.LockedUntil.HasValue && user.LockedUntil > DateTime.Now))
            {
                var remainingMinutes = user.LockedUntil.HasValue 
                    ? (int)(user.LockedUntil.Value - DateTime.Now).TotalMinutes + 1 
                    : _config.LockoutMinutes;
                
                await LogLoginAttemptAsync(request.Username, false, AuthEventType.LoginBlocked, 
                    ipAddress, userAgent, "Cuenta bloqueada", "Local");
                
                return new LoginResponse
                {
                    Success = false,
                    Message = $"Cuenta bloqueada. Intente nuevamente en {remainingMinutes} minutos.",
                    LockoutMinutes = remainingMinutes
                };
            }
            
            // Verificar si cuenta está deshabilitada
            if (user.Status == UserStatus.Disabled)
            {
                await LogLoginAttemptAsync(request.Username, false, AuthEventType.LoginFailed, 
                    ipAddress, userAgent, "Cuenta deshabilitada", "Local");
                
                // 📝 Audit Log CRA - Login fallido (cuenta deshabilitada)
                await _auditLog.LogAsync(
                    AuditCategory.Authentication,
                    AuditAction.LoginFailed,
                    AuditResult.Warning,
                    $"Login fallido - cuenta '{request.Username}' deshabilitada",
                    user.Id.ToString(), request.Username, ipAddress,
                    projectId: projectId);
                
                return new LoginResponse
                {
                    Success = false,
                    Message = "Cuenta deshabilitada. Contacte al administrador."
                };
            }
            
            // Autenticar según tipo de usuario
            bool authenticated = false;
            string authMethod = "Local";
            
            if (user.IsActiveDirectoryUser && _config.EnableActiveDirectory)
            {
                // Intentar autenticación AD
                authenticated = await AuthenticateWithActiveDirectoryAsync(request.Username, request.Password);
                authMethod = "ActiveDirectory";
                
                // Fallback a local si AD falla y está habilitado
                if (!authenticated && _config.FallbackToLocal && !string.IsNullOrEmpty(user.PasswordHash))
                {
                    authenticated = VerifyPassword(request.Password, user.PasswordHash);
                    authMethod = "LocalFallback";
                }
            }
            else
            {
                // Autenticación local
                if (!string.IsNullOrEmpty(user.PasswordHash))
                {
                    authenticated = VerifyPassword(request.Password, user.PasswordHash);
                }
            }
            
            if (!authenticated)
            {
                // Incrementar intentos fallidos
                user.FailedLoginAttempts++;
                user.LastFailedLoginAt = DateTime.Now;
                
                var remainingAttempts = _config.MaxLoginAttempts - user.FailedLoginAttempts;
                
                // Bloquear cuenta si excede intentos
                if (user.FailedLoginAttempts >= _config.MaxLoginAttempts)
                {
                    user.Status = UserStatus.Locked;
                    user.LockedUntil = DateTime.Now.AddMinutes(_config.LockoutMinutes);
                    
                    await LogLoginAttemptAsync(request.Username, false, AuthEventType.AccountLocked, 
                        ipAddress, userAgent, $"Cuenta bloqueada después de {user.FailedLoginAttempts} intentos", authMethod);
                    
                    await _auditLog.LogAsync(
                        AuditCategory.Authentication, 
                        AuditAction.AccountLocked, 
                        AuditResult.Warning,
                        $"Cuenta {request.Username} bloqueada por {user.FailedLoginAttempts} intentos fallidos",
                        request.Username, request.Username, ipAddress,
                        projectId: projectId);
                    
                    await Context.SaveChangesAsync();
                    
                    return new LoginResponse
                    {
                        Success = false,
                        Message = $"Cuenta bloqueada por {_config.LockoutMinutes} minutos debido a múltiples intentos fallidos.",
                        LockoutMinutes = _config.LockoutMinutes
                    };
                }
                
                await Context.SaveChangesAsync();
                
                await LogLoginAttemptAsync(request.Username, false, AuthEventType.LoginFailed, 
                    ipAddress, userAgent, "Contraseña incorrecta", authMethod);
                
                await _auditLog.LogAsync(
                    AuditCategory.Authentication, 
                    AuditAction.LoginFailed, 
                    AuditResult.Warning,
                    $"Login fallido para usuario {request.Username} - contraseña incorrecta",
                    request.Username, request.Username, ipAddress,
                    projectId: projectId);
                
                return new LoginResponse
                {
                    Success = false,
                    Message = "Credenciales inválidas",
                    RemainingAttempts = remainingAttempts > 0 ? remainingAttempts : 0
                };
            }
            
            // ===== HOSTNAME INTERLOCKING =====
            // Con las credenciales ya validadas y ANTES del control de sesiones: un login
            // bloqueado no debe expulsar a nadie ni contar como último acceso.
            var interlock = await HostInterlock.EvaluateLoginAsync(
                Context, origin, user.UserRoles.Any(ur => ur.Role?.Name == "SuperAdmin"), request.ForceInterlock);
            if (!interlock.IsAllowed)
            {
                return await RejectByInterlockAsync(interlock, user, origin, ipAddress, userAgent, authMethod, projectId);
            }
            
            // Login exitoso - resetear intentos fallidos
            user.FailedLoginAttempts = 0;
            user.LastFailedLoginAt = null;
            user.LockedUntil = null;
            user.LastLoginAt = DateTime.Now;
            user.LastLoginIp = ipAddress;
            
            if (user.Status == UserStatus.Locked)
            {
                user.Status = UserStatus.Active;
            }
            
            // ===== CONTROL DE SESIONES (Phase 3) =====
            var userRoles = user.UserRoles.Select(ur => ur.Role.Name).ToList();
            
            // 1. Verificar roles con sesión única
            foreach (var role in userRoles)
            {
                if (_config.SingleSessionRoles.Contains(role, StringComparer.OrdinalIgnoreCase))
                {
                    // Buscar si hay otro usuario con este rol activo
                    var existingRoleSession = await Context.UserSessions
                        .Include(s => s.User)
                            .ThenInclude(u => u.UserRoles)
                                .ThenInclude(ur => ur.Role)
                        .Where(s => !s.IsRevoked && s.ExpiresAt > DateTime.Now && s.UserId != user.Id)
                        .FirstOrDefaultAsync(s => s.User.UserRoles.Any(ur => ur.Role.Name == role));
                    
                    if (existingRoleSession != null)
                    {
                        if (_config.SingleSessionBehavior == "force")
                        {
                            // Expulsar sesión anterior
                            existingRoleSession.IsRevoked = true;
                            existingRoleSession.RevokedAt = DateTime.Now;
                            existingRoleSession.RevokedReason = $"Expulsado por nuevo login de {request.Username} (rol {role})";
                            
                            await _auditLog.LogAsync(
                                AuditCategory.Authentication, 
                                AuditAction.LogoutAllSessions, 
                                AuditResult.Warning,
                                $"Usuario {existingRoleSession.User.Username} expulsado por login de {request.Username} (rol único: {role})",
                                existingRoleSession.User.Id.ToString(), existingRoleSession.User.Username);
                            
                            _logger.LogWarning("🔐 Usuario {OldUser} expulsado por login de {NewUser} (rol: {Role})",
                                existingRoleSession.User.Username, request.Username, role);
                        }
                        else
                        {
                            // Rechazar nuevo login
                            await LogLoginAttemptAsync(request.Username, false, AuthEventType.LoginBlocked, 
                                ipAddress, userAgent, $"Rol {role} ya tiene sesión activa ({existingRoleSession.User.Username})", authMethod);
                            
                            return new LoginResponse
                            {
                                Success = false,
                                Message = $"Ya hay un {role} activo en el sistema ({existingRoleSession.User.Username}). Solo se permite una sesión por rol."
                            };
                        }
                    }
                }
            }
            
            // 2. Verificar máximo de sesiones concurrentes por usuario
            if (_config.MaxConcurrentSessions > 0)
            {
                var activeSessions = await Context.UserSessions
                    .Where(s => s.UserId == user.Id && !s.IsRevoked && s.ExpiresAt > DateTime.Now)
                    .OrderBy(s => s.CreatedAt)
                    .ToListAsync();
                
                if (activeSessions.Count >= _config.MaxConcurrentSessions)
                {
                    // Cerrar las sesiones más antiguas para hacer espacio
                    var sessionsToRevoke = activeSessions.Take(activeSessions.Count - _config.MaxConcurrentSessions + 1);
                    foreach (var oldSession in sessionsToRevoke)
                    {
                        oldSession.IsRevoked = true;
                        oldSession.RevokedAt = DateTime.Now;
                        oldSession.RevokedReason = "Exceso de sesiones concurrentes";
                    }
                    
                    _logger.LogInformation("🔐 Cerradas {Count} sesiones antiguas de {User} por límite de sesiones concurrentes",
                        sessionsToRevoke.Count(), request.Username);
                }
            }
            
            // Generar tokens
            var tokenExpiry = request.RememberMe 
                ? DateTime.Now.AddDays(7) 
                : DateTime.Now.AddMinutes(_config.SessionTimeoutMinutes);
            
            var token = GenerateJwtToken(user, tokenExpiry);
            var refreshToken = GenerateRefreshToken();
            
            // Crear sesión
            var session = new UserSession
            {
                UserId = user.Id,
                Token = token,
                RefreshToken = refreshToken,
                IpAddress = ipAddress,
                UserAgent = userAgent,
                MachineName = string.IsNullOrEmpty(origin?.MachineName) ? null : origin.MachineName,
                CreatedAt = DateTime.Now,
                ExpiresAt = tokenExpiry,
                LastActivityAt = DateTime.Now
            };
            
            // HostName Interlocking: cerrar las sesiones de los equipos expulsados en el mismo
            // guardado que crea la nueva sesión.
            var interlockTakeover = interlock.Apply(user.Username);
            
            Context.UserSessions.Add(session);
            await Context.SaveChangesAsync();
            
            await LogInterlockTakeoverAsync(interlockTakeover, user, ipAddress, projectId);
            
            // Log exitoso
            await LogLoginAttemptAsync(request.Username, true, AuthEventType.LoginSuccess, 
                ipAddress, userAgent, null, authMethod);
            
            await _auditLog.LogAsync(
                AuditCategory.Authentication, 
                AuditAction.Login, 
                AuditResult.Success,
                $"Usuario {request.Username} inició sesión exitosamente desde {ipAddress}",
                user.Id.ToString(), request.Username, ipAddress,
                projectId: projectId);
            
            _logger.LogInformation("Login exitoso para usuario: {Username}", request.Username);
            
            return new LoginResponse
            {
                Success = true,
                Token = token,
                RefreshToken = refreshToken,
                ExpiresAt = tokenExpiry,
                MustChangePassword = user.MustChangePassword,
                User = MapToUserProfile(user),
                InterlockTakeover = interlockTakeover,
                Message = user.MustChangePassword 
                    ? "Debe cambiar su contraseña antes de continuar" 
                    : "Login exitoso"
            };
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error durante login para usuario: {Username}", request.Username);
            
            await _auditLog.LogAsync(
                AuditCategory.Authentication, 
                AuditAction.LoginFailed, 
                AuditResult.Error,
                $"Error durante login de {request.Username}: {ex.Message}",
                null, request.Username, ipAddress,
                projectId: projectId);
            
            return new LoginResponse
            {
                Success = false,
                Message = "Error interno durante autenticación"
            };
        }
    }
    
    /// <summary>
    /// 🔑 Login vía Entra ID (SSO) — token ya validado por IEntraIdService (firma/issuer/
    /// audience/rol). Aprovisiona JIT, sincroniza datos y emite sesión + JWT local estándar.
    /// Reutiliza los campos IsActiveDirectoryUser/ActiveDirectoryDN (sin migración de BD):
    /// ActiveDirectoryDN = "entra:{objectId}" identifica al usuario Entra de forma inmutable.
    /// </summary>
    public async Task<LoginResponse> LoginWithEntraAsync(Models.EntraId.EntraUserInfo entraUser, string? ipAddress, string? userAgent, string? projectId = null, LoginOrigin? origin = null, bool forceInterlock = false)
    {
        try
        {
            var entraKey = $"entra:{entraUser.ObjectId}";
            _logger.LogInformation("🔑 Login Entra para {Username} (oid {Oid}) desde IP: {IP}",
                entraUser.Username, entraUser.ObjectId, ipAddress ?? "unknown");

            // Buscar por object ID inmutable (sobrevive a renames); fallback por username
            var user = await Context.Users
                .Include(u => u.UserRoles).ThenInclude(ur => ur.Role)
                .FirstOrDefaultAsync(u => u.ActiveDirectoryDN == entraKey);

            user ??= await Context.Users
                .Include(u => u.UserRoles).ThenInclude(ur => ur.Role)
                .FirstOrDefaultAsync(u => u.Username.ToLower() == entraUser.Username.ToLower() && u.IsActiveDirectoryUser);

            // Rol del sistema correspondiente (nunca SuperAdmin — garantizado por el mapeo)
            var role = await Context.Roles.FirstOrDefaultAsync(r => r.SystemRole == entraUser.Role);
            if (role == null)
            {
                _logger.LogError("🔑 Rol {Role} no existe en la BD del proyecto", entraUser.Role);
                return new LoginResponse { Success = false, Message = "Rol no disponible en esta instalación" };
            }

            if (user == null)
            {
                // ── JIT provisioning: crear usuario Entra (sin contraseña local) ──
                user = new User
                {
                    Username = entraUser.Username,
                    PasswordHash = null,                       // sin contraseña local — auth solo vía Entra
                    FullName = entraUser.FullName,
                    Email = entraUser.Email,
                    IsActiveDirectoryUser = true,              // reutilizado: usuario de directorio (Entra)
                    ActiveDirectoryDN = entraKey,              // object ID inmutable
                    Status = UserStatus.Active,
                    MustChangePassword = false,                // la contraseña la gobierna Entra
                    CreatedAt = DateTime.Now,
                    CreatedBy = "EntraID (JIT)",
                    Notes = "Usuario aprovisionado automáticamente vía Microsoft Entra ID (SSO)"
                };
                Context.Users.Add(user);
                await Context.SaveChangesAsync();

                Context.UserRoles.Add(new UserRole { UserId = user.Id, RoleId = role.Id, AssignedBy = "EntraID (JIT)" });
                await Context.SaveChangesAsync();

                await _auditLog.LogAsync(
                    AuditCategory.Authentication, AuditAction.UserCreated, AuditResult.Success,
                    $"Usuario Entra '{entraUser.Username}' aprovisionado automáticamente (JIT) con rol {role.Name}",
                    user.Id.ToString(), entraUser.Username, ipAddress, projectId: projectId);

                // Recargar con navegación
                user = await Context.Users
                    .Include(u => u.UserRoles).ThenInclude(ur => ur.Role)
                    .FirstAsync(u => u.Id == user.Id);
            }
            else
            {
                // Cuenta deshabilitada localmente ⇒ rechazo (control local prevalece)
                if (user.Status == UserStatus.Disabled)
                {
                    await _auditLog.LogAsync(
                        AuditCategory.Authentication, AuditAction.EntraIdLoginFailed, AuditResult.Warning,
                        $"Login Entra rechazado — cuenta '{user.Username}' deshabilitada localmente",
                        user.Id.ToString(), user.Username, ipAddress, projectId: projectId);
                    return new LoginResponse { Success = false, Message = "Cuenta deshabilitada. Contacte al administrador." };
                }

                // Sincronizar datos desde Entra (autoritativo): rename, nombre, email, rol
                user.Username = entraUser.Username;
                user.FullName = entraUser.FullName;
                user.Email = entraUser.Email;
                user.ActiveDirectoryDN = entraKey;
                user.IsActiveDirectoryUser = true;

                var currentRoleIds = user.UserRoles.Select(ur => ur.RoleId).ToList();
                if (!currentRoleIds.Contains(role.Id) || currentRoleIds.Count != 1)
                {
                    // El rol de Entra manda: reemplazar asignaciones locales del usuario Entra
                    Context.UserRoles.RemoveRange(user.UserRoles);
                    Context.UserRoles.Add(new UserRole { UserId = user.Id, RoleId = role.Id, AssignedBy = "EntraID (sync)" });

                    await _auditLog.LogAsync(
                        AuditCategory.Authentication, AuditAction.RoleChanged, AuditResult.Success,
                        $"Rol de '{user.Username}' sincronizado desde Entra → {role.Name}",
                        user.Id.ToString(), user.Username, ipAddress, projectId: projectId);
                }
                await Context.SaveChangesAsync();

                user = await Context.Users
                    .Include(u => u.UserRoles).ThenInclude(ur => ur.Role)
                    .FirstAsync(u => u.Id == user.Id);
            }

            // HostName Interlocking: misma regla que el login local (antes de dar por bueno el acceso).
            var interlock = await HostInterlock.EvaluateLoginAsync(
                Context, origin, user.UserRoles.Any(ur => ur.Role?.Name == "SuperAdmin"), forceInterlock);
            if (!interlock.IsAllowed)
            {
                return await RejectByInterlockAsync(interlock, user, origin, ipAddress, userAgent, "EntraID", projectId);
            }

            // Login OK — mismos pasos que el login local
            user.FailedLoginAttempts = 0;
            user.LastLoginAt = DateTime.Now;
            user.LastLoginIp = ipAddress;

            var tokenExpiry = DateTime.Now.AddMinutes(_config.SessionTimeoutMinutes);
            var token = GenerateJwtToken(user, tokenExpiry);
            var refreshToken = GenerateRefreshToken();

            var interlockTakeover = interlock.Apply(user.Username);

            Context.UserSessions.Add(new UserSession
            {
                UserId = user.Id,
                Token = token,
                RefreshToken = refreshToken,
                IpAddress = ipAddress,
                UserAgent = userAgent,
                MachineName = string.IsNullOrEmpty(origin?.MachineName) ? null : origin.MachineName,
                CreatedAt = DateTime.Now,
                ExpiresAt = tokenExpiry,
                LastActivityAt = DateTime.Now
            });
            await Context.SaveChangesAsync();

            await LogInterlockTakeoverAsync(interlockTakeover, user, ipAddress, projectId);

            await LogLoginAttemptAsync(user.Username, true, AuthEventType.LoginSuccess,
                ipAddress, userAgent, null, "EntraID");

            await _auditLog.LogAsync(
                AuditCategory.Authentication, AuditAction.EntraIdLogin, AuditResult.Success,
                $"Usuario {user.Username} inició sesión vía Entra ID (SSO) desde {ipAddress} — rol {role.Name}",
                user.Id.ToString(), user.Username, ipAddress, projectId: projectId);

            return new LoginResponse
            {
                Success = true,
                Token = token,
                RefreshToken = refreshToken,
                ExpiresAt = tokenExpiry,
                MustChangePassword = false,
                User = MapToUserProfile(user),
                InterlockTakeover = interlockTakeover,
                Message = "Login exitoso (Entra ID)"
            };
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "🔑 Error durante login Entra para {Username}", entraUser.Username);
            await _auditLog.LogAsync(
                AuditCategory.Authentication, AuditAction.EntraIdLoginFailed, AuditResult.Error,
                $"Error durante login Entra de {entraUser.Username}: {ex.Message}",
                null, entraUser.Username, ipAddress, projectId: projectId);
            return new LoginResponse { Success = false, Message = "Error interno durante autenticación Entra" };
        }
    }

    public async Task<AuthOperationResponse> LogoutAsync(string token)
    {
        try
        {
            var session = await Context.UserSessions
                .Include(s => s.User)
                .FirstOrDefaultAsync(s => s.Token == token && !s.IsRevoked);
            if (session == null)
            {
                return new AuthOperationResponse { Success = true, Message = "Sesión no encontrada o ya cerrada" };
            }
            
            session.IsRevoked = true;
            session.RevokedAt = DateTime.Now;
            session.RevokedReason = "Logout por usuario";
            
            await Context.SaveChangesAsync();
            
            await LogLoginAttemptAsync(session.User?.Username ?? "unknown", true, 
                AuthEventType.Logout, session.IpAddress, session.UserAgent, null, "Token");
            
            await _auditLog.LogAsync(
                AuditCategory.Authentication, 
                AuditAction.Logout, 
                AuditResult.Success,
                $"Usuario {session.User?.Username} cerró sesión",
                session.User?.Id.ToString(), session.User?.Username, session.IpAddress);
            
            return new AuthOperationResponse { Success = true, Message = "Sesión cerrada correctamente" };
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error durante logout");
            return new AuthOperationResponse { Success = false, Message = "Error al cerrar sesión" };
        }
    }
    
    public async Task<AuthOperationResponse> LogoutAllSessionsAsync(int userId, string reason)
    {
        try
        {
            var sessions = await Context.UserSessions
                .Where(s => s.UserId == userId && !s.IsRevoked)
                .ToListAsync();
            
            foreach (var session in sessions)
            {
                session.IsRevoked = true;
                session.RevokedAt = DateTime.Now;
                session.RevokedReason = reason;
            }
            
            await Context.SaveChangesAsync();
            
            var user = await Context.Users.FindAsync(userId);
            await _auditLog.LogAsync(
                AuditCategory.Authentication, 
                AuditAction.LogoutAllSessions, 
                AuditResult.Success,
                $"Todas las sesiones del usuario {user?.Username} fueron cerradas: {reason}",
                user?.Id.ToString(), user?.Username);
            
            return new AuthOperationResponse 
            { 
                Success = true, 
                Message = $"Se cerraron {sessions.Count} sesiones" 
            };
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error al cerrar todas las sesiones del usuario {UserId}", userId);
            return new AuthOperationResponse { Success = false, Message = "Error al cerrar sesiones" };
        }
    }
    
    public async Task<(bool IsValid, UserProfileDto? User)> ValidateTokenAsync(string token)
    {
        try
        {
            // Verificar si el token está revocado
            var session = await Context.UserSessions
                .Include(s => s.User)
                .ThenInclude(u => u.UserRoles)
                .ThenInclude(ur => ur.Role)
                .FirstOrDefaultAsync(s => s.Token == token);
            
            if (session == null || session.IsRevoked || session.ExpiresAt < DateTime.Now)
            {
                return (false, null);
            }
            
            // ===== VERIFICAR INACTIVIDAD (Phase 3) =====
            if (_config.InactivityTimeoutMinutes > 0)
            {
                var inactiveMinutes = (DateTime.Now - session.LastActivityAt).TotalMinutes;
                if (inactiveMinutes > _config.InactivityTimeoutMinutes)
                {
                    // Revocar sesión por inactividad
                    session.IsRevoked = true;
                    session.RevokedAt = DateTime.Now;
                    session.RevokedReason = $"Sesión expirada por inactividad ({(int)inactiveMinutes} minutos)";
                    await Context.SaveChangesAsync();
                    
                    await _auditLog.LogAsync(
                        AuditCategory.Authentication, 
                        AuditAction.Logout, 
                        AuditResult.Warning,
                        $"Sesión de {session.User?.Username} cerrada por inactividad ({(int)inactiveMinutes} min)",
                        session.User?.Id.ToString(), session.User?.Username);
                    
                    _logger.LogInformation("🔐 Sesión de {User} cerrada por inactividad ({Minutes} min)",
                        session.User?.Username, (int)inactiveMinutes);
                    
                    return (false, null);
                }
            }
            
            // Validar firma JWT
            var tokenHandler = new JwtSecurityTokenHandler();
            var key = _signingKey.GetKey();
            
            try
            {
                tokenHandler.ValidateToken(token, new TokenValidationParameters
                {
                    ValidateIssuerSigningKey = true,
                    IssuerSigningKey = new SymmetricSecurityKey(key),
                    ValidateIssuer = true,
                    ValidIssuer = _config.JwtIssuer,
                    ValidateAudience = true,
                    ValidAudience = _config.JwtAudience,
                    ValidateLifetime = true,
                    ClockSkew = TimeSpan.FromMinutes(5)
                }, out _);
            }
            catch
            {
                return (false, null);
            }
            
            // Actualizar última actividad (si está habilitado)
            if (_config.TrackLastActivity)
            {
                session.LastActivityAt = DateTime.Now;
                await Context.SaveChangesAsync();
            }
            
            return (true, MapToUserProfile(session.User!));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error validando token");
            return (false, null);
        }
    }
    
    public async Task<LoginResponse> RefreshTokenAsync(string refreshToken, string? ipAddress)
    {
        try
        {
            var session = await Context.UserSessions
                .Include(s => s.User)
                .ThenInclude(u => u.UserRoles)
                .ThenInclude(ur => ur.Role)
                .FirstOrDefaultAsync(s => s.RefreshToken == refreshToken && !s.IsRevoked);
            
            if (session == null || session.User == null)
            {
                return new LoginResponse { Success = false, Message = "Refresh token inválido" };
            }
            
            // Revocar sesión anterior
            session.IsRevoked = true;
            session.RevokedAt = DateTime.Now;
            session.RevokedReason = "Token refrescado";
            
            // Crear nueva sesión
            var tokenExpiry = DateTime.Now.AddMinutes(_config.SessionTimeoutMinutes);
            var newToken = GenerateJwtToken(session.User, tokenExpiry);
            var newRefreshToken = GenerateRefreshToken();
            
            var newSession = new UserSession
            {
                UserId = session.UserId,
                Token = newToken,
                RefreshToken = newRefreshToken,
                IpAddress = ipAddress ?? session.IpAddress,
                UserAgent = session.UserAgent,
                MachineName = session.MachineName,
                CreatedAt = DateTime.Now,
                ExpiresAt = tokenExpiry,
                LastActivityAt = DateTime.Now
            };
            
            Context.UserSessions.Add(newSession);
            await Context.SaveChangesAsync();
            
            await LogLoginAttemptAsync(session.User.Username, true, AuthEventType.SessionRefreshed, 
                ipAddress, session.UserAgent, null, "RefreshToken");
            
            return new LoginResponse
            {
                Success = true,
                Token = newToken,
                RefreshToken = newRefreshToken,
                ExpiresAt = tokenExpiry,
                User = MapToUserProfile(session.User),
                MustChangePassword = session.User.MustChangePassword
            };
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error refrescando token");
            return new LoginResponse { Success = false, Message = "Error al refrescar sesión" };
        }
    }
    
    #endregion
    
    #region Cambio de Contraseña
    
    public async Task<ChangePasswordResponse> ChangePasswordAsync(int userId, ChangePasswordRequest request)
    {
        try
        {
            var user = await Context.Users.FindAsync(userId);
            if (user == null)
            {
                return new ChangePasswordResponse 
                { 
                    Success = false, 
                    Message = "Usuario no encontrado" 
                };
            }
            
            // Usuarios AD no pueden cambiar contraseña aquí
            if (user.IsActiveDirectoryUser && !_config.FallbackToLocal)
            {
                return new ChangePasswordResponse 
                { 
                    Success = false, 
                    Message = "Los usuarios de Active Directory deben cambiar su contraseña en el dominio" 
                };
            }
            
            // Verificar contraseña actual
            if (string.IsNullOrEmpty(user.PasswordHash) || 
                !VerifyPassword(request.CurrentPassword, user.PasswordHash))
            {
                await _auditLog.LogAsync(
                    AuditCategory.Authentication, 
                    AuditAction.PasswordChangeFailed, 
                    AuditResult.Failure,
                    $"Intento fallido de cambio de contraseña para {user.Username}: contraseña actual incorrecta",
                    user.Id.ToString(), user.Username);
                
                return new ChangePasswordResponse 
                { 
                    Success = false, 
                    Message = "Contraseña actual incorrecta" 
                };
            }
            
            // Verificar que nueva contraseña y confirmación coinciden
            if (request.NewPassword != request.ConfirmPassword)
            {
                await _auditLog.LogAsync(
                    AuditCategory.Authentication, 
                    AuditAction.PasswordChangeFailed, 
                    AuditResult.Failure,
                    $"Cambio de contraseña fallido para {user.Username}: contraseñas no coinciden",
                    user.Id.ToString(), user.Username);
                
                return new ChangePasswordResponse 
                { 
                    Success = false, 
                    Message = "La nueva contraseña y la confirmación no coinciden" 
                };
            }
            
            // Validar política de contraseñas
            var validation = ValidatePassword(request.NewPassword);
            if (!validation.IsValid)
            {
                await _auditLog.LogAsync(
                    AuditCategory.Authentication, 
                    AuditAction.PasswordChangeFailed, 
                    AuditResult.Failure,
                    $"Cambio de contraseña fallido para {user.Username}: no cumple política ({string.Join(", ", validation.Errors)})",
                    user.Id.ToString(), user.Username);
                
                return new ChangePasswordResponse 
                { 
                    Success = false, 
                    Message = "La nueva contraseña no cumple los requisitos",
                    ValidationErrors = validation.Errors
                };
            }
            
            // Verificar que no sea igual a la anterior
            if (VerifyPassword(request.NewPassword, user.PasswordHash))
            {
                await _auditLog.LogAsync(
                    AuditCategory.Authentication, 
                    AuditAction.PasswordChangeFailed, 
                    AuditResult.Failure,
                    $"Cambio de contraseña fallido para {user.Username}: nueva contraseña igual a la anterior",
                    user.Id.ToString(), user.Username);
                
                return new ChangePasswordResponse 
                { 
                    Success = false, 
                    Message = "La nueva contraseña no puede ser igual a la anterior" 
                };
            }
            
            // Actualizar contraseña
            user.PasswordHash = HashPassword(request.NewPassword);
            user.PasswordChangedAt = DateTime.Now;
            user.MustChangePassword = false;
            user.ModifiedAt = DateTime.Now;
            
            await Context.SaveChangesAsync();
            
            // Revocar todas las sesiones anteriores por seguridad
            await LogoutAllSessionsAsync(userId, "Cambio de contraseña");
            
            await _auditLog.LogAsync(
                AuditCategory.Authentication, 
                AuditAction.PasswordChanged, 
                AuditResult.Success,
                $"Usuario {user.Username} cambió su contraseña exitosamente",
                user.Id.ToString(), user.Username);
            
            _logger.LogInformation("Contraseña cambiada exitosamente para usuario: {Username}", user.Username);
            
            return new ChangePasswordResponse 
            { 
                Success = true, 
                Message = "Contraseña cambiada exitosamente. Debe iniciar sesión nuevamente." 
            };
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error cambiando contraseña para usuario {UserId}", userId);
            return new ChangePasswordResponse 
            { 
                Success = false, 
                Message = "Error al cambiar contraseña" 
            };
        }
    }
    
    public PasswordValidationResult ValidatePassword(string password)
    {
        var result = new PasswordValidationResult { IsValid = true };
        
        if (string.IsNullOrEmpty(password))
        {
            result.IsValid = false;
            result.Errors.Add("La contraseña no puede estar vacía");
            result.ErrorCodes.Add("empty");
            return result;
        }
        
        if (password.Length < _config.PasswordMinLength)
        {
            result.IsValid = false;
            result.Errors.Add($"La contraseña debe tener al menos {_config.PasswordMinLength} caracteres");
            result.ErrorCodes.Add("min_length");
        }
        
        if (_config.RequireUppercase && !password.Any(char.IsUpper))
        {
            result.IsValid = false;
            result.Errors.Add("La contraseña debe contener al menos una letra mayúscula");
            result.ErrorCodes.Add("require_uppercase");
        }
        
        if (_config.RequireLowercase && !password.Any(char.IsLower))
        {
            result.IsValid = false;
            result.Errors.Add("La contraseña debe contener al menos una letra minúscula");
            result.ErrorCodes.Add("require_lowercase");
        }
        
        if (_config.RequireNumbers && !password.Any(char.IsDigit))
        {
            result.IsValid = false;
            result.Errors.Add("La contraseña debe contener al menos un número");
            result.ErrorCodes.Add("require_number");
        }
        
        if (_config.RequireSpecialChars && !password.Any(c => !char.IsLetterOrDigit(c)))
        {
            result.IsValid = false;
            result.Errors.Add("La contraseña debe contener al menos un carácter especial");
            result.ErrorCodes.Add("require_special");
        }
        
        // Verificar patrones comunes inseguros
        var commonPatterns = new[] { "123456", "password", "qwerty", "abc123", "admin" };
        if (commonPatterns.Any(p => password.ToLower().Contains(p)))
        {
            result.IsValid = false;
            result.Errors.Add("La contraseña contiene patrones comunes no permitidos");
            result.ErrorCodes.Add("common_pattern");
        }
        
        return result;
    }
    
    #endregion
    
    #region Gestión de Usuarios
    
    public async Task<UserProfileDto?> GetUserProfileAsync(int userId)
    {
        var user = await Context.Users
            .Include(u => u.UserRoles)
            .ThenInclude(ur => ur.Role)
            .FirstOrDefaultAsync(u => u.Id == userId);
        
        return user != null ? MapToUserProfile(user) : null;
    }
    
    public async Task<AuthOperationResponse> CreateUserAsync(CreateUserRequest request, string createdBy)
    {
        try
        {
            // Verificar si usuario ya existe
            if (await Context.Users.AnyAsync(u => u.Username.ToLower() == request.Username.ToLower()))
            {
                return new AuthOperationResponse 
                { 
                    Success = false, 
                    Message = "El nombre de usuario ya existe" 
                };
            }
            
            // Validar contraseña si es usuario local
            if (!request.IsActiveDirectoryUser)
            {
                if (string.IsNullOrEmpty(request.Password))
                {
                    return new AuthOperationResponse 
                    { 
                        Success = false, 
                        Message = "La contraseña es requerida para usuarios locales" 
                    };
                }
                
                var validation = ValidatePassword(request.Password);
                if (!validation.IsValid)
                {
                    return new AuthOperationResponse 
                    { 
                        Success = false, 
                        Message = "La contraseña no cumple los requisitos: " + string.Join(", ", validation.Errors) 
                    };
                }
            }
            
            var user = new User
            {
                Username = request.Username,
                PasswordHash = !string.IsNullOrEmpty(request.Password) ? HashPassword(request.Password) : null,
                FullName = request.FullName,
                Email = request.Email,
                IsActiveDirectoryUser = request.IsActiveDirectoryUser,
                ActiveDirectoryDN = request.ActiveDirectoryDN,
                Status = UserStatus.Active,
                MustChangePassword = _config.ForcePasswordChangeOnFirstLogin && !request.IsActiveDirectoryUser,
                CreatedAt = DateTime.Now,
                CreatedBy = createdBy,
                Notes = request.Notes
            };
            
            Context.Users.Add(user);
            await Context.SaveChangesAsync();
            
            // Asignar roles
            foreach (var roleName in request.Roles)
            {
                var role = await Context.Roles.FirstOrDefaultAsync(r => r.Name.ToLower() == roleName.ToLower());
                if (role != null)
                {
                    Context.UserRoles.Add(new UserRole
                    {
                        UserId = user.Id,
                        RoleId = role.Id,
                        AssignedAt = DateTime.Now,
                        AssignedBy = createdBy
                    });
                }
            }
            
            await Context.SaveChangesAsync();
            
            await _auditLog.LogAsync(
                AuditCategory.Authentication, 
                AuditAction.UserCreated, 
                AuditResult.Success,
                $"Usuario {request.Username} creado por {createdBy}",
                null, createdBy);
            
            _logger.LogInformation("Usuario {Username} creado por {CreatedBy}", request.Username, createdBy);
            
            return new AuthOperationResponse 
            { 
                Success = true, 
                Message = "Usuario creado exitosamente",
                Data = new { UserId = user.Id }
            };
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error creando usuario {Username}", request.Username);
            return new AuthOperationResponse { Success = false, Message = "Error al crear usuario" };
        }
    }
    
    public async Task<AuthOperationResponse> UpdateUserAsync(int userId, UpdateUserRequest request, string modifiedBy)
    {
        try
        {
            var user = await Context.Users
                .Include(u => u.UserRoles)
                .FirstOrDefaultAsync(u => u.Id == userId);
            
            if (user == null)
            {
                return new AuthOperationResponse { Success = false, Message = "Usuario no encontrado" };
            }
            
            // Actualizar campos
            if (request.FullName != null) user.FullName = request.FullName;
            if (request.Email != null) user.Email = request.Email;
            if (request.Status.HasValue) user.Status = request.Status.Value;
            if (request.MustChangePassword.HasValue) user.MustChangePassword = request.MustChangePassword.Value;
            if (request.Notes != null) user.Notes = request.Notes;
            
            user.ModifiedAt = DateTime.Now;
            user.ModifiedBy = modifiedBy;
            
            // Actualizar roles si se especificaron
            bool rolesChanged = false;
            string? oldRolesStr = null;
            string? newRolesStr = null;
            
            if (request.Roles != null)
            {
                // Guardar roles anteriores para audit
                var oldRoles = user.UserRoles.Select(ur => ur.Role?.Name ?? "Unknown").OrderBy(r => r).ToList();
                oldRolesStr = string.Join(", ", oldRoles);
                
                // Remover roles actuales
                Context.UserRoles.RemoveRange(user.UserRoles);
                
                // Asignar nuevos roles
                var newRolesList = new List<string>();
                foreach (var roleName in request.Roles)
                {
                    var role = await Context.Roles.FirstOrDefaultAsync(r => r.Name.ToLower() == roleName.ToLower());
                    if (role != null)
                    {
                        Context.UserRoles.Add(new UserRole
                        {
                            UserId = user.Id,
                            RoleId = role.Id,
                            AssignedAt = DateTime.Now,
                            AssignedBy = modifiedBy
                        });
                        newRolesList.Add(role.Name);
                    }
                }
                newRolesStr = string.Join(", ", newRolesList.OrderBy(r => r));
                rolesChanged = oldRolesStr != newRolesStr;
            }
            
            await Context.SaveChangesAsync();
            
            await _auditLog.LogAsync(
                AuditCategory.Authentication, 
                AuditAction.UserUpdated, 
                AuditResult.Success,
                $"Usuario {user.Username} modificado por {modifiedBy}",
                null, modifiedBy);
            
            // 📝 Audit Log CRA - Registrar cambio de roles específico
            if (rolesChanged)
            {
                await _auditLog.LogAsync(
                    AuditCategory.Authentication,
                    AuditAction.RoleChanged,
                    AuditResult.Success,
                    $"Roles de '{user.Username}' cambiados: [{oldRolesStr}] → [{newRolesStr}] por {modifiedBy}",
                    null, modifiedBy);
            }
            
            return new AuthOperationResponse { Success = true, Message = "Usuario actualizado exitosamente" };
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error actualizando usuario {UserId}", userId);
            return new AuthOperationResponse { Success = false, Message = "Error al actualizar usuario" };
        }
    }
    
    public async Task<AuthOperationResponse> DeleteUserAsync(int userId, string deletedBy)
    {
        try
        {
            var user = await Context.Users.FindAsync(userId);
            if (user == null)
            {
                return new AuthOperationResponse { Success = false, Message = "Usuario no encontrado" };
            }
            
            // No permitir eliminar el último administrador
            var adminRole = await Context.Roles.FirstOrDefaultAsync(r => r.SystemRole == SystemRole.Administrator);
            if (adminRole != null)
            {
                var isAdmin = await Context.UserRoles.AnyAsync(ur => ur.UserId == userId && ur.RoleId == adminRole.Id);
                if (isAdmin)
                {
                    var adminCount = await Context.UserRoles.CountAsync(ur => ur.RoleId == adminRole.Id);
                    if (adminCount <= 1)
                    {
                        return new AuthOperationResponse 
                        { 
                            Success = false, 
                            Message = "No se puede eliminar el último administrador del sistema" 
                        };
                    }
                }
            }
            
            var username = user.Username;
            
            // Revocar todas las sesiones
            await LogoutAllSessionsAsync(userId, "Usuario eliminado");
            
            Context.Users.Remove(user);
            await Context.SaveChangesAsync();
            
            await _auditLog.LogAsync(
                AuditCategory.Authentication, 
                AuditAction.UserDeleted, 
                AuditResult.Success,
                $"Usuario {username} eliminado por {deletedBy}",
                null, deletedBy);
            
            return new AuthOperationResponse { Success = true, Message = "Usuario eliminado exitosamente" };
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error eliminando usuario {UserId}", userId);
            return new AuthOperationResponse { Success = false, Message = "Error al eliminar usuario" };
        }
    }
    
    public async Task<AuthOperationResponse> UnlockUserAsync(int userId, string unlockedBy)
    {
        try
        {
            var user = await Context.Users.FindAsync(userId);
            if (user == null)
            {
                return new AuthOperationResponse { Success = false, Message = "Usuario no encontrado" };
            }
            
            user.Status = UserStatus.Active;
            user.LockedUntil = null;
            user.FailedLoginAttempts = 0;
            user.ModifiedAt = DateTime.Now;
            user.ModifiedBy = unlockedBy;
            
            await Context.SaveChangesAsync();
            
            await _auditLog.LogAsync(
                AuditCategory.Authentication, 
                AuditAction.AccountUnlocked, 
                AuditResult.Success,
                $"Usuario {user.Username} desbloqueado por {unlockedBy}",
                null, unlockedBy);
            
            return new AuthOperationResponse { Success = true, Message = "Usuario desbloqueado exitosamente" };
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error desbloqueando usuario {UserId}", userId);
            return new AuthOperationResponse { Success = false, Message = "Error al desbloquear usuario" };
        }
    }
    
    public async Task<AuthOperationResponse> ResetPasswordAsync(int userId, string newPassword, string resetBy)
    {
        try
        {
            var user = await Context.Users.FindAsync(userId);
            if (user == null)
            {
                return new AuthOperationResponse { Success = false, Message = "Usuario no encontrado" };
            }
            
            if (user.IsActiveDirectoryUser && !_config.FallbackToLocal)
            {
                return new AuthOperationResponse 
                { 
                    Success = false, 
                    Message = "No se puede resetear la contraseña de usuarios de Active Directory" 
                };
            }
            
            var validation = ValidatePassword(newPassword);
            if (!validation.IsValid)
            {
                return new AuthOperationResponse 
                { 
                    Success = false, 
                    Message = "La contraseña no cumple los requisitos: " + string.Join(", ", validation.Errors) 
                };
            }
            
            user.PasswordHash = HashPassword(newPassword);
            user.MustChangePassword = true;
            user.PasswordChangedAt = DateTime.Now;
            user.ModifiedAt = DateTime.Now;
            user.ModifiedBy = resetBy;
            // v1.7.6: el reset administrativo también desbloquea la cuenta
            // (antes solo cambiaba la contraseña, dejando al usuario bloqueado y oculto
            // del listado de login que filtra por Status==Active && LockedUntil==null)
            user.FailedLoginAttempts = 0;
            user.LockedUntil = null;
            if (user.Status == UserStatus.Locked)
            {
                user.Status = UserStatus.Active;
            }
            
            await Context.SaveChangesAsync();
            
            // Revocar todas las sesiones
            await LogoutAllSessionsAsync(userId, "Reset de contraseña");
            
            await _auditLog.LogAsync(
                AuditCategory.Authentication, 
                AuditAction.PasswordReset, 
                AuditResult.Success,
                $"Contraseña de {user.Username} reseteada por {resetBy}",
                user.Id.ToString(), resetBy);
            
            return new AuthOperationResponse { Success = true, Message = "Contraseña reseteada exitosamente" };
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error reseteando contraseña para usuario {UserId}", userId);
            return new AuthOperationResponse { Success = false, Message = "Error al resetear contraseña" };
        }
    }
    
    /// <summary>
    /// 🔐 EU CRA - Reset de contraseña usando código de recuperación Aquafrisch
    /// Funciona SIN INTERNET usando código generado por teléfono
    /// </summary>
    public async Task<AuthOperationResponse> ResetPasswordWithRecoveryCodeAsync(string username, string newPassword)
    {
        try
        {
            var user = await Context.Users
                .Include(u => u.UserRoles)
                .ThenInclude(ur => ur.Role)
                .FirstOrDefaultAsync(u => u.Username.ToLower() == username.ToLower());
            
            if (user == null)
            {
                return new AuthOperationResponse { Success = false, Message = "Usuario no encontrado" };
            }
            
            // Validar nueva contraseña
            var validation = ValidatePassword(newPassword);
            if (!validation.IsValid)
            {
                return new AuthOperationResponse 
                { 
                    Success = false, 
                    Message = "La contraseña no cumple los requisitos: " + string.Join(", ", validation.Errors) 
                };
            }
            
            // Actualizar contraseña
            user.PasswordHash = HashPassword(newPassword);
            user.MustChangePassword = false; // Ya la acaba de elegir
            user.PasswordChangedAt = DateTime.Now;
            user.ModifiedAt = DateTime.Now;
            user.ModifiedBy = "RECOVERY_SYSTEM";
            user.FailedLoginAttempts = 0; // Desbloquear si estaba bloqueado
            user.LockedUntil = null;
            user.Status = UserStatus.Active; // Reactivar si estaba bloqueado
            
            await Context.SaveChangesAsync();
            
            // Revocar todas las sesiones existentes por seguridad
            await LogoutAllSessionsAsync(user.Id, "Reset de contraseña vía código Aquafrisch");
            
            await _auditLog.LogAsync(
                AuditCategory.Authentication, 
                AuditAction.PasswordReset, 
                AuditResult.Success,
                $"Contraseña de {user.Username} reseteada usando código de recuperación Aquafrisch",
                user.Id.ToString(), 
                "RECOVERY_SYSTEM");
            
            _logger.LogInformation("✅ Contraseña reseteada para {Username} usando código Aquafrisch", username);
            
            return new AuthOperationResponse 
            { 
                Success = true, 
                Message = "Contraseña actualizada correctamente" 
            };
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error reseteando contraseña con código de recuperación para {Username}", username);
            return new AuthOperationResponse { Success = false, Message = "Error al resetear contraseña" };
        }
    }
    
    /// <summary>
    /// Obtiene lista de usuarios disponibles para login (pantalla táctil IPC)
    /// Solo devuelve información pública: username, nombre completo, rol principal
    /// Excluye usuarios inactivos y bloqueados
    /// </summary>
    public async Task<List<AvailableUserInfo>> GetAvailableUsersForLoginAsync()
    {
        try
        {
            // 🔓 Auto-reaparición: incluir usuarios cuyo lockout ya expiró (Status==Locked + LockedUntil<=Now).
            // El registro DB se normaliza (Status=Active, LockedUntil=null) en el siguiente intento de login
            // mediante el bloque de auto-desbloqueo de AuthenticateAsync.
            var now = DateTime.Now;
            var users = await Context.Users
                .Include(u => u.UserRoles)
                .ThenInclude(ur => ur.Role)
                .Where(u =>
                    !u.IsActiveDirectoryUser && // 🔑 Excluir usuarios Entra (JIT, sin contraseña local) — solo entran vía SSO
                    ((u.Status == UserStatus.Active && u.LockedUntil == null) ||
                     (u.Status == UserStatus.Locked && u.LockedUntil != null && u.LockedUntil <= now)))
                .OrderBy(u => u.UserRoles.Min(ur => (int)ur.Role!.SystemRole)) // Ordenar por rol (SuperAdmin primero)
                .ThenBy(u => u.Username)
                .Select(u => new AvailableUserInfo
                {
                    Username = u.Username,
                    FullName = u.FullName,
                    Role = u.UserRoles.OrderBy(ur => (int)ur.Role!.SystemRole).Select(ur => ur.Role!.Name).FirstOrDefault() ?? "Usuario",
                    IsActive = true
                })
                .ToListAsync();
            
            return users;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error obteniendo usuarios disponibles para login");
            return new List<AvailableUserInfo>();
        }
    }
    
    public async Task<List<UserListDto>> GetAllUsersAsync()
    {
        return await Context.Users
            .Include(u => u.UserRoles)
            .ThenInclude(ur => ur.Role)
            .Select(u => new UserListDto
            {
                Id = u.Id,
                Username = u.Username,
                FullName = u.FullName,
                Email = u.Email,
                Roles = u.UserRoles.Select(ur => ur.Role!.Name).ToList(),
                Status = u.Status,
                IsActiveDirectoryUser = u.IsActiveDirectoryUser,
                LastLoginAt = u.LastLoginAt,
                CreatedAt = u.CreatedAt
            })
            .ToListAsync();
    }
    
    /// <summary>
    /// Obtiene usuarios filtrados según el rol del solicitante.
    /// Administrator NO puede ver usuarios SuperAdmin.
    /// SuperAdmin puede ver TODOS los usuarios.
    /// </summary>
    public async Task<List<UserListDto>> GetUsersForRoleAsync(SystemRole requestingRole)
    {
        var query = Context.Users
            .Include(u => u.UserRoles)
            .ThenInclude(ur => ur.Role)
            .AsQueryable();
        
        // Si el solicitante es Administrator (no SuperAdmin), excluir SuperAdmins
        if (requestingRole == SystemRole.Administrator)
        {
            query = query.Where(u => !u.UserRoles.Any(ur => ur.Role!.SystemRole == SystemRole.SuperAdmin));
        }
        
        return await query
            .Select(u => new UserListDto
            {
                Id = u.Id,
                Username = u.Username,
                FullName = u.FullName,
                Email = u.Email,
                Roles = u.UserRoles.Select(ur => ur.Role!.Name).ToList(),
                Status = u.Status,
                IsActiveDirectoryUser = u.IsActiveDirectoryUser,
                LastLoginAt = u.LastLoginAt,
                CreatedAt = u.CreatedAt
            })
            .ToListAsync();
    }
    
    /// <summary>
    /// Verifica si un usuario tiene un rol específico
    /// </summary>
    public async Task<bool> UserHasRoleAsync(int userId, SystemRole role)
    {
        return await Context.UserRoles
            .Include(ur => ur.Role)
            .AnyAsync(ur => ur.UserId == userId && ur.Role!.SystemRole == role);
    }
    
    /// <summary>
    /// Obtiene el rol más alto de un usuario
    /// </summary>
    public async Task<SystemRole?> GetHighestRoleAsync(int userId)
    {
        var roles = await Context.UserRoles
            .Include(ur => ur.Role)
            .Where(ur => ur.UserId == userId)
            .Select(ur => ur.Role!.SystemRole)
            .ToListAsync();
        
        return roles.Count > 0 ? roles.Min() : null; // Menor número = mayor privilegio
    }
    
    public async Task<UserListDto?> GetUserByIdAsync(int userId)
    {
        return await Context.Users
            .Include(u => u.UserRoles)
            .ThenInclude(ur => ur.Role)
            .Where(u => u.Id == userId)
            .Select(u => new UserListDto
            {
                Id = u.Id,
                Username = u.Username,
                FullName = u.FullName,
                Email = u.Email,
                Roles = u.UserRoles.Select(ur => ur.Role!.Name).ToList(),
                Status = u.Status,
                IsActiveDirectoryUser = u.IsActiveDirectoryUser,
                LastLoginAt = u.LastLoginAt,
                CreatedAt = u.CreatedAt
            })
            .FirstOrDefaultAsync();
    }
    
    #endregion
    
    #region Estado del Sistema
    
    public async Task<AuthSystemStatus> GetSystemStatusAsync()
    {
        var totalUsers = await Context.Users.CountAsync();
        var activeSessions = await Context.UserSessions
            .CountAsync(s => !s.IsRevoked && s.ExpiresAt > DateTime.Now);
        var lockedAccounts = await Context.Users
            .CountAsync(u => u.Status == UserStatus.Locked || 
                            (u.LockedUntil.HasValue && u.LockedUntil > DateTime.Now));
        var lastLoginAttempt = await Context.LoginAttempts
            .OrderByDescending(l => l.Timestamp)
            .Select(l => l.Timestamp)
            .FirstOrDefaultAsync();
        
        return new AuthSystemStatus
        {
            Mode = _config.Mode,
            ActiveDirectoryEnabled = _config.EnableActiveDirectory,
            ActiveDirectoryConnected = false, // TODO: Verificar conexión AD si está habilitado
            ActiveDirectoryServer = _config.ADServer,
            ActiveDirectoryDomain = _config.ADDomain,
            TotalUsers = totalUsers,
            ActiveSessions = activeSessions,
            LockedAccounts = lockedAccounts,
            LastLoginAttempt = lastLoginAttempt == default ? null : lastLoginAttempt,
            PasswordPolicy = new PasswordPolicyInfo
            {
                MinLength = _config.PasswordMinLength,
                RequireUppercase = _config.RequireUppercase,
                RequireLowercase = _config.RequireLowercase,
                RequireNumbers = _config.RequireNumbers,
                RequireSpecialChars = _config.RequireSpecialChars,
                MaxLoginAttempts = _config.MaxLoginAttempts,
                LockoutMinutes = _config.LockoutMinutes,
                SessionTimeoutMinutes = _config.SessionTimeoutMinutes
            }
        };
    }
    
    public AuthConfiguration GetConfiguration() => _config;
    
    #endregion
    
    #region Inicialización
    
    public async Task InitializeAsync()
    {
        _logger.LogInformation("Inicializando servicio de autenticación...");
        
        // Asegurar que la base de datos existe (usa la factory multi-proyecto)
        await _dbContextFactory.EnsureDatabaseExistsAsync();
        
        // Asegurar que existe rol SuperAdmin en la base de datos
        await EnsureSuperAdminRoleExistsAsync();
        
        // Asegurar que existe usuario superadmin (fabricante)
        await EnsureSuperAdminUserExistsAsync();
        
        // Asegurar que existe usuario admin (cliente)
        await EnsureAdminUserExistsAsync();
        
        // Limpiar sesiones expiradas
        await CleanupExpiredSessionsAsync();
        
        _logger.LogInformation("Servicio de autenticación inicializado correctamente");
    }
    
    /// <summary>
    /// Asegura que el rol SuperAdmin existe en la base de datos
    /// </summary>
    private async Task EnsureSuperAdminRoleExistsAsync()
    {
        var superAdminRole = await Context.Roles.FirstOrDefaultAsync(r => r.SystemRole == SystemRole.SuperAdmin);
        if (superAdminRole == null)
        {
            _logger.LogWarning("Rol SuperAdmin no encontrado. Creando...");
            
            var newRole = new Role
            {
                Name = "SuperAdmin",
                Description = "Super Administrador (Solo Fabricante Aquafrisch) - Acceso TOTAL incluyendo PLC, TwinCAT, firmware y código fuente. NO se entrega al cliente.",
                SystemRole = SystemRole.SuperAdmin,
                IsSystemRole = true,
                PermissionsJson = """
                {
                    "users": ["create", "read", "update", "delete", "manage_all"],
                    "roles": ["create", "read", "update", "delete", "assign_superadmin"],
                    "audit": ["read", "export", "purge"],
                    "config": ["read", "update", "system"],
                    "plc": ["read", "write", "config", "program", "twincat"],
                    "alarms": ["read", "acknowledge", "config", "system"],
                    "recipes": ["create", "read", "update", "delete", "execute", "import", "export"],
                    "reports": ["read", "create", "export", "system"],
                    "security": ["read", "update", "system"],
                    "backup": ["create", "restore", "system"],
                    "firmware": ["read", "update"],
                    "system": ["read", "update", "restart", "maintenance"],
                    "license": ["read", "update"]
                }
                """
            };
            
            Context.Roles.Add(newRole);
            await Context.SaveChangesAsync();
            
            _logger.LogInformation("Rol SuperAdmin creado exitosamente");
        }
    }
    
    /// <summary>
    /// Asegura que existe el usuario SuperAdmin del fabricante
    /// Credenciales internas de Aquafrisch - NO se entregan al cliente
    /// </summary>
    private async Task EnsureSuperAdminUserExistsAsync()
    {
        var superAdminExists = await Context.Users
            .Include(u => u.UserRoles)
            .ThenInclude(ur => ur.Role)
            .AnyAsync(u => u.UserRoles.Any(ur => ur.Role!.SystemRole == SystemRole.SuperAdmin));
        
        if (!superAdminExists)
        {
            _logger.LogWarning("No se encontró usuario SuperAdmin. Creando usuario superadmin del fabricante...");
            
            // Contraseña segura para el fabricante - DEBE cambiarse en producción
            var superAdminPassword = "Aquafrisch@SuperAdmin2024!";
            
            var superAdminUser = new User
            {
                Username = "superadmin",
                PasswordHash = HashPassword(superAdminPassword),
                FullName = "Super Administrador Aquafrisch",
                Email = "superadmin@aquafrisch.com",
                Status = UserStatus.Active,
                MustChangePassword = false, // El fabricante gestiona esto internamente
                CreatedAt = DateTime.Now,
                CreatedBy = "SYSTEM",
                Notes = "Usuario del fabricante Aquafrisch. NO compartir credenciales con el cliente."
            };
            
            Context.Users.Add(superAdminUser);
            await Context.SaveChangesAsync();
            
            // Asignar rol SuperAdmin
            var superAdminRole = await Context.Roles
                .FirstOrDefaultAsync(r => r.SystemRole == SystemRole.SuperAdmin);
            
            if (superAdminRole != null)
            {
                Context.UserRoles.Add(new UserRole
                {
                    UserId = superAdminUser.Id,
                    RoleId = superAdminRole.Id,
                    AssignedAt = DateTime.Now,
                    AssignedBy = "SYSTEM"
                });
                
                await Context.SaveChangesAsync();
            }
            
            await _auditLog.LogAsync(
                AuditCategory.Authentication, 
                AuditAction.AdminCreated, 
                AuditResult.Warning,
                "Usuario SuperAdmin del fabricante creado. Credenciales internas de Aquafrisch.",
                superAdminUser.Id.ToString(), "SYSTEM");
            
            _logger.LogWarning("🔐 Usuario SuperAdmin (fabricante) creado: superadmin (credenciales internas Aquafrisch — NO se registran en log)");
            _logger.LogWarning("⚠️ IMPORTANTE: Este usuario es INTERNO de Aquafrisch. NO compartir con el cliente.");
        }
    }
    
    public async Task EnsureAdminUserExistsAsync()
    {
        var adminExists = await Context.Users
            .Include(u => u.UserRoles)
            .ThenInclude(ur => ur.Role)
            .AnyAsync(u => u.UserRoles.Any(ur => ur.Role!.SystemRole == SystemRole.Administrator));
        
        if (!adminExists)
        {
            _logger.LogWarning("No se encontró usuario administrador. Creando usuario admin por defecto...");
            
            // Contraseña temporal que cumple política
            var tempPassword = "Admin@Aquafrisch2024!";
            
            var adminUser = new User
            {
                Username = "admin",
                PasswordHash = HashPassword(tempPassword),
                FullName = "Administrador del Sistema",
                Email = "admin@aquafrisch.local",
                Status = UserStatus.Active,
                MustChangePassword = true, // ✅ PRODUCCIÓN: Forzar cambio de contraseña en primer acceso
                CreatedAt = DateTime.Now,
                CreatedBy = "SYSTEM"
            };
            
            Context.Users.Add(adminUser);
            await Context.SaveChangesAsync();
            
            // Asignar rol Administrator
            var adminRole = await Context.Roles
                .FirstOrDefaultAsync(r => r.SystemRole == SystemRole.Administrator);
            
            if (adminRole != null)
            {
                Context.UserRoles.Add(new UserRole
                {
                    UserId = adminUser.Id,
                    RoleId = adminRole.Id,
                    AssignedAt = DateTime.Now,
                    AssignedBy = "SYSTEM"
                });
                
                await Context.SaveChangesAsync();
            }
            
            await _auditLog.LogAsync(
                AuditCategory.Authentication, 
                AuditAction.AdminCreated, 
                AuditResult.Warning,
                "Usuario administrador por defecto creado. IMPORTANTE: Cambiar contraseña inmediatamente.",
                adminUser.Id.ToString(), "SYSTEM");
            
            _logger.LogWarning("Usuario admin creado con contraseña temporal (no se registra en log). DEBE CAMBIARLA EN EL PRIMER LOGIN.");
        }
    }
    
    private async Task CleanupExpiredSessionsAsync()
    {
        var expiredSessions = await Context.UserSessions
            .Where(s => !s.IsRevoked && s.ExpiresAt < DateTime.Now)
            .ToListAsync();
        
        foreach (var session in expiredSessions)
        {
            session.IsRevoked = true;
            session.RevokedAt = DateTime.Now;
            session.RevokedReason = "Sesión expirada";
        }
        
        if (expiredSessions.Count > 0)
        {
            await Context.SaveChangesAsync();
            _logger.LogInformation("Se limpiaron {Count} sesiones expiradas", expiredSessions.Count);
        }
    }
    
    #endregion
    
    #region Métodos Privados - Criptografía
    
    private static string HashPassword(string password)
    {
        return BCrypt.Net.BCrypt.HashPassword(password, BCRYPT_WORK_FACTOR);
    }
    
    private static bool VerifyPassword(string password, string hash)
    {
        try
        {
            return BCrypt.Net.BCrypt.Verify(password, hash);
        }
        catch
        {
            return false;
        }
    }
    
    private string GenerateJwtToken(User user, DateTime expiry)
    {
        var tokenHandler = new JwtSecurityTokenHandler();
        var key = _signingKey.GetKey();
        
        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, user.Id.ToString()),
            new(ClaimTypes.Name, user.Username),
            new(JwtRegisteredClaimNames.Jti, Guid.NewGuid().ToString()),
            new("full_name", user.FullName ?? user.Username),
            new("must_change_password", user.MustChangePassword.ToString().ToLower())
        };
        
        // Agregar roles
        foreach (var userRole in user.UserRoles)
        {
            if (userRole.Role != null)
            {
                claims.Add(new Claim(ClaimTypes.Role, userRole.Role.Name));
            }
        }
        
        var tokenDescriptor = new SecurityTokenDescriptor
        {
            Subject = new ClaimsIdentity(claims),
            Expires = expiry,
            Issuer = _config.JwtIssuer,
            Audience = _config.JwtAudience,
            SigningCredentials = new SigningCredentials(
                new SymmetricSecurityKey(key), 
                SecurityAlgorithms.HmacSha256Signature)
        };
        
        var token = tokenHandler.CreateToken(tokenDescriptor);
        return tokenHandler.WriteToken(token);
    }
    
    private static string GenerateRefreshToken()
    {
        var randomBytes = new byte[64];
        using var rng = RandomNumberGenerator.Create();
        rng.GetBytes(randomBytes);
        return Convert.ToBase64String(randomBytes);
    }
    
    private static string GenerateSecureKey(int length)
    {
        var randomBytes = new byte[length];
        using var rng = RandomNumberGenerator.Create();
        rng.GetBytes(randomBytes);
        return Convert.ToBase64String(randomBytes);
    }
    
    #endregion
    
    #region Métodos Privados - Active Directory
    
    /// <summary>
    /// Autenticación contra Active Directory (preparado pero deshabilitado por defecto)
    /// </summary>
    private async Task<bool> AuthenticateWithActiveDirectoryAsync(string username, string password)
    {
        if (!_config.EnableActiveDirectory || string.IsNullOrEmpty(_config.ADServer))
        {
            return false;
        }
        
        try
        {
            // Active Directory authentication — requires System.DirectoryServices.Protocols NuGet package
            // and a real AD server. Enable via Excel SystemConfig: AuthEnableActiveDirectory = true
            // 
            // Implementation when AD is available:
            // using var connection = new LdapConnection(new LdapDirectoryIdentifier(_config.ADServer));
            // connection.Timeout = TimeSpan.FromSeconds(_config.ADTimeoutSeconds);
            // connection.Credential = new NetworkCredential(username, password, _config.ADDomain);
            // connection.AuthType = AuthType.Negotiate;
            // connection.Bind();
            // return true;
            
            _logger.LogWarning("Autenticación Active Directory no implementada. Usando fallback local si está habilitado.");
            await Task.CompletedTask;
            return false;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error en autenticación Active Directory para usuario: {Username}", username);
            return false;
        }
    }
    
    #endregion
    
    #region Métodos Privados - Helpers
    
    private async Task LogLoginAttemptAsync(string username, bool success, AuthEventType eventType, 
        string? ipAddress, string? userAgent, string? failureReason, string? authMethod)
    {
        var attempt = new LoginAttempt
        {
            Username = username,
            Success = success,
            EventType = eventType,
            IpAddress = ipAddress,
            UserAgent = userAgent,
            FailureReason = failureReason,
            AuthMethod = authMethod,
            Timestamp = DateTime.Now
        };
        
        Context.LoginAttempts.Add(attempt);
        await Context.SaveChangesAsync();
    }

    /// <summary>
    /// HostName Interlocking: respuesta de login rechazado porque hay un equipo con interlocking
    /// conectado. El frontend traduce por ErrorCode; Message queda como texto de respaldo.
    /// Solo el bloqueo real se registra: OverrideAvailable es la pregunta previa al forzado.
    /// </summary>
    private async Task<LoginResponse> RejectByInterlockAsync(HostInterlockLoginCheck interlock, User user,
        LoginOrigin? origin, string? ipAddress, string? userAgent, string authMethod, string? projectId)
    {
        var blocking = interlock.BlockingHostsText;
        var canForce = interlock.Decision == HostInterlockDecision.OverrideAvailable;

        if (!canForce)
        {
            var fromHost = origin != null ? HostInterlock.DisplayName(origin) : (ipAddress ?? "");

            await LogLoginAttemptAsync(user.Username, false, AuthEventType.LoginBlocked,
                ipAddress, userAgent, $"Interlocking: equipo {blocking} conectado", authMethod);

            await _auditLog.LogAsync(
                AuditCategory.Security,
                AuditAction.PermissionDenied,
                AuditResult.Warning,
                $"Login de '{user.Username}' desde el equipo '{fromHost}' BLOQUEADO por interlocking: equipo '{blocking}' conectado",
                user.Id.ToString(), user.Username, ipAddress,
                projectId: projectId);

            _logger.LogWarning("🔒 Login de {User} desde {Host} bloqueado por interlocking (equipo {Blocking} conectado)",
                user.Username, fromHost, blocking);
        }

        return new LoginResponse
        {
            Success = false,
            ErrorCode = interlock.ErrorCode,
            InterlockHost = blocking,
            Message = canForce
                ? $"El equipo {blocking} está conectado. Este equipo puede forzar la toma de control."
                : $"No se puede iniciar sesión: el equipo {blocking} está conectado."
        };
    }

    /// <summary>HostName Interlocking: audita las sesiones cerradas por una toma de control.</summary>
    private async Task LogInterlockTakeoverAsync(HostInterlockTakeover? takeover, User user, string? ipAddress, string? projectId)
    {
        if (takeover == null) return;

        var hosts = string.Join(", ", takeover.ExpelledHosts.Select(h => string.IsNullOrEmpty(h) ? "(sin identificar)" : h));
        var users = string.Join(", ", takeover.ExpelledUsers);

        await _auditLog.LogAsync(
            AuditCategory.Authentication,
            AuditAction.LogoutAllSessions,
            AuditResult.Warning,
            $"Interlocking: sesiones de [{users}] en los equipos [{hosts}] cerradas por login de {user.Username} desde '{takeover.ByHost}'"
                + (takeover.Forced ? " (toma de control FORZADA)" : ""),
            user.Id.ToString(), user.Username, ipAddress,
            projectId: projectId);

        _logger.LogWarning("🔒 Interlocking: {User} desde {Host} toma el control; expulsados [{Hosts}] (forzado: {Forced})",
            user.Username, takeover.ByHost, hosts, takeover.Forced);
    }
    
    private static UserProfileDto MapToUserProfile(User user)
    {
        return new UserProfileDto
        {
            Id = user.Id,
            Username = user.Username,
            FullName = user.FullName,
            Email = user.Email,
            Roles = user.UserRoles.Select(ur => ur.Role?.Name ?? "Unknown").ToList(),
            Permissions = user.UserRoles
                .Where(ur => ur.Role?.PermissionsJson != null)
                .SelectMany(ur => ExtractPermissions(ur.Role!.PermissionsJson!))
                .Distinct()
                .ToList(),
            LastLoginAt = user.LastLoginAt,
            MustChangePassword = user.MustChangePassword,
            IsActiveDirectoryUser = user.IsActiveDirectoryUser
        };
    }
    
    private static List<string> ExtractPermissions(string permissionsJson)
    {
        try
        {
            var permissions = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, List<string>>>(permissionsJson);
            if (permissions == null) return new List<string>();
            
            return permissions.SelectMany(kvp => kvp.Value.Select(v => $"{kvp.Key}:{v}")).ToList();
        }
        catch
        {
            return new List<string>();
        }
    }
    
    #region Session Management (Phase 3)
    
    public async Task<List<SessionInfoDto>> GetUserSessionsAsync(int userId)
    {
        var sessions = await Context.UserSessions
            .Include(s => s.User)
                .ThenInclude(u => u.UserRoles)
                    .ThenInclude(ur => ur.Role)
            .Where(s => s.UserId == userId && !s.IsRevoked && s.ExpiresAt > DateTime.Now)
            .OrderByDescending(s => s.LastActivityAt)
            .ToListAsync();
        
        return sessions.Select(s => new SessionInfoDto
        {
            SessionId = s.Id,
            UserId = s.UserId,
            Username = s.User?.Username ?? "unknown",
            IpAddress = s.IpAddress,
            UserAgent = s.UserAgent,
            CreatedAt = s.CreatedAt,
            ExpiresAt = s.ExpiresAt,
            LastActivityAt = s.LastActivityAt,
            IsCurrentSession = false, // Se marca en el controller comparando con token actual
            Roles = s.User?.UserRoles.Select(ur => ur.Role.Name).ToList() ?? new List<string>()
        }).ToList();
    }
    
    public async Task<List<SessionInfoDto>> GetAllActiveSessionsAsync()
    {
        var sessions = await Context.UserSessions
            .Include(s => s.User)
                .ThenInclude(u => u.UserRoles)
                    .ThenInclude(ur => ur.Role)
            .Where(s => !s.IsRevoked && s.ExpiresAt > DateTime.Now)
            .OrderByDescending(s => s.LastActivityAt)
            .ToListAsync();
        
        return sessions.Select(s => new SessionInfoDto
        {
            SessionId = s.Id,
            UserId = s.UserId,
            Username = s.User?.Username ?? "unknown",
            IpAddress = s.IpAddress,
            UserAgent = s.UserAgent,
            CreatedAt = s.CreatedAt,
            ExpiresAt = s.ExpiresAt,
            LastActivityAt = s.LastActivityAt,
            IsCurrentSession = false,
            Roles = s.User?.UserRoles.Select(ur => ur.Role.Name).ToList() ?? new List<string>()
        }).ToList();
    }
    
    public async Task<AuthOperationResponse> CloseSessionAsync(int sessionId, int requestingUserId, string requestingUsername)
    {
        try
        {
            var session = await Context.UserSessions
                .Include(s => s.User)
                .FirstOrDefaultAsync(s => s.Id == sessionId);
            
            if (session == null)
            {
                return new AuthOperationResponse { Success = false, Message = "Sesión no encontrada" };
            }
            
            // Verificar que el usuario solo puede cerrar sus propias sesiones
            if (session.UserId != requestingUserId)
            {
                return new AuthOperationResponse { Success = false, Message = "No tiene permiso para cerrar esta sesión" };
            }
            
            session.IsRevoked = true;
            session.RevokedAt = DateTime.Now;
            session.RevokedReason = $"Cerrada por el usuario desde otra sesión";
            
            await Context.SaveChangesAsync();
            
            await _auditLog.LogAsync(
                AuditCategory.Authentication, 
                AuditAction.Logout, 
                AuditResult.Success,
                $"Sesión {sessionId} cerrada remotamente por {requestingUsername}",
                requestingUserId.ToString(), requestingUsername);
            
            return new AuthOperationResponse { Success = true, Message = "Sesión cerrada correctamente" };
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error cerrando sesión {SessionId}", sessionId);
            return new AuthOperationResponse { Success = false, Message = "Error al cerrar sesión" };
        }
    }
    
    public async Task<AuthOperationResponse> AdminCloseSessionAsync(int sessionId, string adminUsername)
    {
        try
        {
            var session = await Context.UserSessions
                .Include(s => s.User)
                .FirstOrDefaultAsync(s => s.Id == sessionId);
            
            if (session == null)
            {
                return new AuthOperationResponse { Success = false, Message = "Sesión no encontrada" };
            }
            
            var targetUsername = session.User?.Username ?? "unknown";
            
            session.IsRevoked = true;
            session.RevokedAt = DateTime.Now;
            session.RevokedReason = $"Cerrada por administrador {adminUsername}";
            
            await Context.SaveChangesAsync();
            
            await _auditLog.LogAsync(
                AuditCategory.Authentication, 
                AuditAction.LogoutAllSessions, 
                AuditResult.Warning,
                $"Sesión de {targetUsername} cerrada por administrador {adminUsername}",
                null, adminUsername);
            
            _logger.LogWarning("🔐 Admin {Admin} cerró sesión de {User} (SessionId: {SessionId})",
                adminUsername, targetUsername, sessionId);
            
            return new AuthOperationResponse { Success = true, Message = $"Sesión de {targetUsername} cerrada correctamente" };
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error cerrando sesión {SessionId} como admin", sessionId);
            return new AuthOperationResponse { Success = false, Message = "Error al cerrar sesión" };
        }
    }
    
    #endregion
    
    private AuthConfiguration LoadConfigFromExcel(IExcelConfigService excelConfig, IProjectContextService projectContext)
    {
        var config = new AuthConfiguration();
        
        try
        {
            // Use project context to find Excel (supports multi-project mode)
            var projectExcelPath = projectContext.ExcelConfigPath;
            var excelPath = !string.IsNullOrEmpty(projectExcelPath) && File.Exists(projectExcelPath)
                ? projectExcelPath
                : null;
            
            if (excelPath != null)
            {
                var systemConfig = excelConfig.LoadSystemConfigurationAsync(excelPath).GetAwaiter().GetResult();
                
                // Mapear AuthMode
                if (Enum.TryParse<AuthenticationMode>(systemConfig.AuthMode, true, out var mode))
                {
                    config.Mode = mode;
                }
                
                // Active Directory
                config.EnableActiveDirectory = systemConfig.AuthEnableActiveDirectory;
                config.ADServer = systemConfig.AuthADServer;
                config.ADDomain = systemConfig.AuthADDomain;
                config.ADBaseDN = systemConfig.AuthADBaseDN;
                config.ADTimeoutSeconds = systemConfig.AuthADTimeoutSeconds;
                config.FallbackToLocal = systemConfig.AuthFallbackToLocal;
                
                // Base de datos
                config.DatabasePath = systemConfig.AuthDatabasePath;
                
                // Política de contraseñas
                config.PasswordMinLength = systemConfig.AuthPasswordMinLength;
                config.RequireUppercase = systemConfig.AuthRequireUppercase;
                config.RequireLowercase = systemConfig.AuthRequireLowercase;
                config.RequireNumbers = systemConfig.AuthRequireNumbers;
                config.RequireSpecialChars = systemConfig.AuthRequireSpecialChars;
                
                // Bloqueo de cuenta
                config.MaxLoginAttempts = systemConfig.AuthMaxLoginAttempts;
                config.LockoutMinutes = systemConfig.AuthLockoutMinutes;
                
                // Sesión
                config.SessionTimeoutMinutes = systemConfig.AuthSessionTimeoutMinutes;
                config.ForcePasswordChangeOnFirstLogin = systemConfig.AuthForcePasswordChangeOnFirstLogin;
                

                // Banner de login
                config.ShowLoginBanner = systemConfig.AuthShowLoginBanner;
                config.ShowLoginUserList = systemConfig.AuthShowLoginUserList;
                
                // JWT
                config.JwtSecretKey = systemConfig.AuthJwtSecretKey;
                config.JwtIssuer = systemConfig.AuthJwtIssuer;
                config.JwtAudience = systemConfig.AuthJwtAudience;
                
                // ===== Gestión de Sesiones (Phase 3) =====
                config.MaxConcurrentSessions = systemConfig.AuthMaxConcurrentSessions;
                config.SingleSessionRoles = !string.IsNullOrEmpty(systemConfig.AuthSingleSessionRoles) 
                    ? systemConfig.AuthSingleSessionRoles.Split(',', StringSplitOptions.RemoveEmptyEntries)
                        .Select(r => r.Trim())
                        .ToList()
                    : new List<string> { "Operator" };
                config.InactivityTimeoutMinutes = systemConfig.AuthInactivityTimeoutMinutes;
                config.TrackLastActivity = systemConfig.AuthTrackLastActivity;
                config.SingleSessionBehavior = systemConfig.AuthSingleSessionBehavior;
                
                // ===== RBAC - Role Based Access Control (Phase 4) =====
                config.DefaultRole = systemConfig.AuthDefaultRole;
                config.EnableGuestRole = systemConfig.AuthEnableGuestRole;
                config.GuestPermissions = !string.IsNullOrEmpty(systemConfig.AuthGuestPermissions)
                    ? systemConfig.AuthGuestPermissions.Split(',', StringSplitOptions.RemoveEmptyEntries)
                        .Select(p => p.Trim())
                        .ToList()
                    : new List<string> { "plc:read" };
                config.RequireUserApproval = systemConfig.AuthRequireUserApproval;
                config.NotifyAdminOnNewUser = systemConfig.AuthNotifyAdminOnNewUser;
                config.OperatorExtraPermissions = !string.IsNullOrEmpty(systemConfig.AuthOperatorExtraPermissions)
                    ? systemConfig.AuthOperatorExtraPermissions.Split(',', StringSplitOptions.RemoveEmptyEntries)
                        .Select(p => p.Trim())
                        .ToList()
                    : new List<string>();
                config.MaintenanceExtraPermissions = !string.IsNullOrEmpty(systemConfig.AuthMaintenanceExtraPermissions)
                    ? systemConfig.AuthMaintenanceExtraPermissions.Split(',', StringSplitOptions.RemoveEmptyEntries)
                        .Select(p => p.Trim())
                        .ToList()
                    : new List<string>();
                config.RestrictedPermissions = !string.IsNullOrEmpty(systemConfig.AuthRestrictedPermissions)
                    ? systemConfig.AuthRestrictedPermissions.Split(',', StringSplitOptions.RemoveEmptyEntries)
                        .Select(p => p.Trim())
                        .ToList()
                    : new List<string> { "backup:restore", "security:update" };
                config.EnableRoleHierarchy = systemConfig.AuthEnableRoleHierarchy;
                
                _logger.LogInformation("🔐 Configuración de autenticación cargada desde Excel:");
                _logger.LogInformation("  - Mode: {Mode}, AD: {AD}, Fallback: {Fallback}", 
                    config.Mode, config.EnableActiveDirectory, config.FallbackToLocal);
                _logger.LogInformation("  - Password: MinLen={Min}, Upper={U}, Lower={L}, Num={N}, Special={S}",
                    config.PasswordMinLength, config.RequireUppercase, config.RequireLowercase, 
                    config.RequireNumbers, config.RequireSpecialChars);
                _logger.LogInformation("  - Lockout: {Attempts} attempts, {Minutes} min", 
                    config.MaxLoginAttempts, config.LockoutMinutes);
                _logger.LogInformation("  - Sessions: MaxConcurrent={Max}, SingleRoles=[{Roles}], Inactivity={Inact}min",
                    config.MaxConcurrentSessions, string.Join(",", config.SingleSessionRoles), config.InactivityTimeoutMinutes);
                _logger.LogInformation("  - RBAC: DefaultRole={Role}, GuestEnabled={Guest}, ApprovalRequired={Approval}",
                    config.DefaultRole, config.EnableGuestRole, config.RequireUserApproval);
            }
            else
            {
                _logger.LogWarning("🔐 Excel no encontrado. Usando configuración de autenticación por defecto.");
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "🔐 Error cargando configuración de autenticación desde Excel. Usando valores por defecto.");
        }
        
        return config;
    }
    
    #endregion
    
    #region IDisposable
    
    public void Dispose()
    {
        _context?.Dispose();
    }
    
    #endregion
}
