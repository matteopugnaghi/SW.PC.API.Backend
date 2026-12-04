using System.Reflection;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Routing;
using SW.PC.API.Backend.Authorization;
using SW.PC.API.Backend.Controllers;
using Xunit;

namespace SW.PC.API.Backend.Tests.Authorization;

/// <summary>
/// 🔒 La API está cerrada por defecto. Estas pruebas recorren todos los controladores y fallan
/// si aparece un endpoint que se pueda llamar sin sesión y no está declarado aquí a propósito.
/// Añadir un endpoint público obliga a añadirlo a <see cref="PublicActions"/> con su motivo.
/// </summary>
public class ApiAuthorizationTests
{
    /// <summary>Lista completa de acciones que se pueden llamar sin sesión, y por qué.</summary>
    private static readonly Dictionary<string, string> PublicActions = new()
    {
        // Inicio de sesión
        ["Auth.Login"] = "inicio de sesión",
        ["Auth.RefreshToken"] = "renueva la sesión con el refresh token",
        ["Auth.LogoutByInactivity"] = "el token puede haber caducado ya",
        ["Auth.GetPasswordPolicy"] = "pantalla de login",
        ["Auth.GetLoginBanner"] = "pantalla de login",
        ["Auth.GetAvailableUsers"] = "lista de usuarios de la pantalla de login",
        ["EntraId.GetLoginConfig"] = "pantalla de login con Entra ID",
        ["EntraId.LoginWithEntra"] = "inicio de sesión con Entra ID",
        ["Config.GetInstallationId"] = "la pantalla de login muestra el identificador de instalación",
        ["Translations.GetAllTranslations"] = "textos de la pantalla de login",
        ["Translations.GetPageTranslations"] = "textos de la pantalla de login",
        ["Translations.GetI18nConfig"] = "idiomas de la pantalla de login",
        ["Translations.GetLabelTranslation"] = "textos de la pantalla de login",
        ["SystemFeatures.GetFeaturesAsync"] = "funciones activadas, para montar la pantalla",
        ["OpcUa.IsEnabled"] = "solo dice si OPC UA está activado",
        ["Projects.GetActiveProject"] = "login y comprobación de arranque del despliegue; sin rutas de disco",
        ["Projects.GetProjects"] = "selector de proyecto del login; sin sesión solo responde en Development",
        ["Projects.ActivateProject"] = "selector de proyecto del login; solo responde en Development",

        // Recuperación de contraseña y soporte del fabricante (sin sesión por definición)
        ["Recovery.ResetPasswordWithCode"] = "contraseña olvidada",
        ["Recovery.GetRecoveryInfo"] = "contraseña olvidada",
        ["Recovery.ValidateCode"] = "contraseña olvidada",
        ["Support.GetSupportInfo"] = "diálogo de soporte de la pantalla de login",
        ["Support.VerifyCode"] = "diálogo de soporte de la pantalla de login",
        ["Support.CheckSession"] = "diálogo de soporte de la pantalla de login",
        ["Support.EndSession"] = "diálogo de soporte de la pantalla de login",

        // Instalador de equipos cliente (Tools/ClientSetup)
        ["Certificate.DownloadPublicCertificate"] = "instalador de equipos cliente; solo el certificado público",
        ["Certificate.GetCertificateInfo"] = "instalador de equipos cliente y auditoría de hardening",
        ["Certificate.GetInstallInstructions"] = "instalador de equipos cliente",
        ["Certificate.GetInstallScript"] = "instalador de equipos cliente",
        ["Certificate.GetMtlsInfo"] = "instalador de equipos cliente y aviso de equipo no registrado",
        ["Certificate.DownloadMachineCa"] = "certificado público de la autoridad de máquinas",
        ["Certificate.EnrollMachine"] = "protegido por un código de registro de un solo uso",

        // Imágenes, modelos 3D y manual: la pantalla los carga sin cabeceras (<img>, visor 3D, marco)
        ["TrainRecipe.GetParameterImage"] = "imagen",
        ["WashRecipe.GetStationImage"] = "imagen",
        ["FastConfiguration.GetImage"] = "imagen",
        ["MachineSettings.GetSettingImagePreflight"] = "imagen (preflight CORS)",
        ["MachineSettings.GetSettingImage"] = "imagen",
        ["MachineSettings.GetSettingImageByName"] = "imagen",
        ["ManualMode.GetElementImage"] = "imagen",
        ["Smm.GetElementPhotoAsync"] = "imagen",
        ["Smm.GetElementModel3DAsync"] = "modelo 3D",
        ["Models.DownloadModel"] = "modelo 3D",
        ["Models.GetModelFile"] = "modelo 3D",
        ["Models.GetModelThumbnail"] = "imagen",
        ["ModelsStatic.GetFile"] = "modelo 3D",
        ["Manual.Exists"] = "manual de usuario",
        ["Manual.GetFile"] = "manual de usuario",
    };

    private sealed record ActionInfo(Type Controller, MethodInfo Method)
    {
        public string Key => $"{Controller.Name[..^"Controller".Length]}.{Method.Name}";

        public bool IsAnonymous =>
            Method.IsDefined(typeof(AllowAnonymousAttribute), inherit: true)
            || Controller.IsDefined(typeof(AllowAnonymousAttribute), inherit: true);

        public IEnumerable<string> Routes => Method.GetCustomAttributes<HttpMethodAttribute>()
            .Select(a => $"{Controller.GetCustomAttribute<RouteAttribute>()?.Template}/{a.Template}".ToLowerInvariant());
    }

    private static List<ActionInfo> AllActions() =>
        typeof(SystemController).Assembly.GetTypes()
            .Where(t => !t.IsAbstract && typeof(ControllerBase).IsAssignableFrom(t))
            .SelectMany(t => t
                .GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
                .Where(m => m.GetCustomAttributes<HttpMethodAttribute>().Any())
                .Select(m => new ActionInfo(t, m)))
            .ToList();

    [Fact]
    public void EndpointsWithoutAttribute_RequireSession()
    {
        var options = new AuthorizationOptions();
        ApiAuthorization.Configure(options);

        Assert.NotNull(options.FallbackPolicy);
        Assert.Contains(options.FallbackPolicy!.Requirements,
            r => r is Microsoft.AspNetCore.Authorization.Infrastructure.DenyAnonymousAuthorizationRequirement);
    }

    [Fact]
    public void OnlyDeclaredActions_CanBeCalledWithoutSession()
    {
        var anonymous = AllActions().Where(a => a.IsAnonymous).Select(a => a.Key).OrderBy(k => k).ToArray();
        var declared = PublicActions.Keys.OrderBy(k => k).ToArray();

        Assert.Equal(declared, anonymous);
    }

    [Theory]
    [InlineData(typeof(GitController), null, "SuperAdmin")]
    [InlineData(typeof(BackupController), null, "Administrator,SuperAdmin")]
    [InlineData(typeof(ProjectsController), nameof(ProjectsController.CreateProject), "Administrator,SuperAdmin")]
    [InlineData(typeof(ProjectsController), nameof(ProjectsController.ReloadProjectContext), "Administrator,SuperAdmin")]
    [InlineData(typeof(ProjectsController), nameof(ProjectsController.CreateBackup), "Administrator,SuperAdmin")]
    [InlineData(typeof(ProjectsController), nameof(ProjectsController.DownloadBackup), "Administrator,SuperAdmin")]
    [InlineData(typeof(ConfigController), nameof(ConfigController.UpdateConfiguration), "Administrator,SuperAdmin")]
    [InlineData(typeof(ConfigController), nameof(ConfigController.UpdateColorConfiguration), "Administrator,SuperAdmin")]
    [InlineData(typeof(PumpElementsController), nameof(PumpElementsController.SavePumpElements), "Administrator,SuperAdmin")]
    [InlineData(typeof(TranslationsController), nameof(TranslationsController.ClearCache), "Administrator,SuperAdmin")]
    [InlineData(typeof(TranslationsController), nameof(TranslationsController.InvalidateCache), "Administrator,SuperAdmin")]
    [InlineData(typeof(SystemController), nameof(SystemController.ReloadPlcConfiguration), "Administrator,SuperAdmin")]
    // Ventana EtherCAT: verla es del apartado Hardware; borrar contadores y refrescar, solo SuperAdmin
    [InlineData(typeof(EtherCATController), nameof(EtherCATController.ClearCRCErrors), "SuperAdmin")]
    [InlineData(typeof(EtherCATController), nameof(EtherCATController.ClearFrameErrors), "SuperAdmin")]
    [InlineData(typeof(EtherCATController), nameof(EtherCATController.RefreshTopology), "SuperAdmin")]
    [InlineData(typeof(EtherCATController), nameof(EtherCATController.RefreshESICache), "SuperAdmin")]
    // El registro de operaciones lo borran Administrator y SuperAdmin
    [InlineData(typeof(OperationLogsController), nameof(OperationLogsController.ClearAllLogs), "Administrator,SuperAdmin")]
    [InlineData(typeof(OperationLogsController), nameof(OperationLogsController.CleanupOldLogs), "Administrator,SuperAdmin")]
    // Certificado de integridad: solo lo usa el panel Git
    [InlineData(typeof(IntegrityController), nameof(IntegrityController.GenerateCertificate), "SuperAdmin")]
    [InlineData(typeof(IntegrityController), nameof(IntegrityController.DownloadCertificate), "SuperAdmin")]
    [InlineData(typeof(IntegrityController), nameof(IntegrityController.VerifyCertificate), "SuperAdmin")]
    [InlineData(typeof(IntegrityController), nameof(IntegrityController.RegisterAdminVerification), "Administrator,SuperAdmin")]
    [InlineData(typeof(IntegrityController), nameof(IntegrityController.GetRepoPaths), "Administrator,SuperAdmin")]
    [InlineData(typeof(IntegrityController), nameof(IntegrityController.GetDiagnostic), "Administrator,SuperAdmin")]
    [InlineData(typeof(ProjectsController), nameof(ProjectsController.GetBackups), "Administrator,SuperAdmin")]
    public void AdministrationActions_RequireTheirRoles(Type controller, string? action, string expectedRoles)
    {
        MemberInfo target = action == null ? controller : controller.GetMethod(action)!;

        var roles = target.GetCustomAttributes<AuthorizeAttribute>(inherit: true).Select(a => a.Roles).ToArray();

        Assert.Contains(expectedRoles, roles);
    }

    [Theory]
    [InlineData(nameof(SystemController.LogoutWindows))]
    [InlineData(nameof(SystemController.LaunchTeamViewer))]
    [InlineData(nameof(SystemController.RestartApp))]
    public void SupportSession_IsAcceptedOnlyWhereDeclared(string supportTool)
    {
        var withSupportScheme = AllActions()
            .Where(a => a.Method.GetCustomAttributes<AuthorizeAttribute>()
                .Any(x => x.AuthenticationSchemes?.Contains(SupportSessionDefaults.AuthenticationScheme) == true))
            .Select(a => a.Key)
            .ToArray();

        Assert.Equal(3, withSupportScheme.Length);
        Assert.Contains($"System.{supportTool}", withSupportScheme);
    }

    /// <summary>
    /// Lo que la pantalla condiciona a un permiso de módulo, el servidor lo exige con el mismo
    /// permiso (quien puede abrir una vista puede usar lo que hay en ella).
    /// </summary>
    [Theory]
    [InlineData(typeof(ManualModeController), nameof(ManualModeController.ToggleElement), "ManualModeView")]
    [InlineData(typeof(ManualModeController), nameof(ManualModeController.DeactivateAll), "ManualModeView")]
    [InlineData(typeof(MachineSettingsController), nameof(MachineSettingsController.WriteToPlc), "SettingsView")]
    [InlineData(typeof(MachineSettingsController), nameof(MachineSettingsController.WriteToDatabase), "SettingsView")]
    [InlineData(typeof(FastConfigurationController), nameof(FastConfigurationController.WriteToPlc), "MainView_FastConfig")]
    [InlineData(typeof(ConfigController), nameof(ConfigController.ToggleSemiautomaticElement), "MainView_SemiAuto")]
    [InlineData(typeof(TrainTypesController), nameof(TrainTypesController.UpdateTrainType), "TrainTypes_Editor")]
    [InlineData(typeof(TrainTypesController), nameof(TrainTypesController.SaveFromPlc), "TrainTypes_Save")]
    [InlineData(typeof(TrainTypesController), nameof(TrainTypesController.WriteTrainTypeToPlc), "TrainTypes_WritePLC1")]
    [InlineData(typeof(TrainTypesController), nameof(TrainTypesController.WriteTrainTypeToPlcAlternate), "TrainTypes_WritePLC2")]
    [InlineData(typeof(TrainRecipeController), nameof(TrainRecipeController.WriteToPlc), "TrainTypes_Editor")]
    [InlineData(typeof(TrainRecipeController), nameof(TrainRecipeController.WriteInterpolationTable), "TrainTypes_Editor")]
    [InlineData(typeof(WashTypesController), nameof(WashTypesController.UpdateWashType), "WashTypes_Editor")]
    [InlineData(typeof(WashTypesController), nameof(WashTypesController.SaveFromPlc), "WashTypes_Save")]
    [InlineData(typeof(WashTypesController), nameof(WashTypesController.WriteSpecificToPlc), "WashTypes_WritePLC1")]
    [InlineData(typeof(WashTypesController), nameof(WashTypesController.WriteSpecificToPlcAlternate), "WashTypes_WritePLC2")]
    [InlineData(typeof(WashRecipeController), nameof(WashRecipeController.WriteToPlc), "WashTypes_Editor")]
    [InlineData(typeof(SmmController), nameof(SmmController.CreateInterventionAsync), "StatisticsView")]
    [InlineData(typeof(DocumentsController), nameof(DocumentsController.SyncFromFilesystem), "DocumentsView")]
    [InlineData(typeof(SbomController), nameof(SbomController.GenerateSbom), "InfoPanel_SBOM")]
    [InlineData(typeof(VulnerabilitiesController), nameof(VulnerabilitiesController.Scan), "InfoPanel_VulnScanner")]
    // Panel de información: cada dato, con el permiso del apartado que lo muestra (varios = basta uno)
    [InlineData(typeof(IpcInfoController), nameof(IpcInfoController.GetSystemInfo), "InfoPanel_HardwareInfo|InfoPanel_InternalServices")]
    [InlineData(typeof(IpcInfoController), nameof(IpcInfoController.GetNetworkPorts), "InfoPanel_HardwareInfo")]
    [InlineData(typeof(EtherCATController), nameof(EtherCATController.GetOptimizedTopology), "InfoPanel_HardwareInfo")]
    [InlineData(typeof(SbomController), nameof(SbomController.GetStatus), "InfoPanel_SBOM|InfoPanel_ComplianceCompact")]
    [InlineData(typeof(VulnerabilitiesController), nameof(VulnerabilitiesController.GetReport), "InfoPanel_VulnScanner|InfoPanel_VulnReport")]
    [InlineData(typeof(AuditController), nameof(AuditController.GetLogs), "InfoPanel_AuditLog")]
    [InlineData(typeof(AuditController), nameof(AuditController.GetLogsByCategory), "InfoPanel_AuditLog|ModbusView|OpcUaView")]
    [InlineData(typeof(OperationLogsController), nameof(OperationLogsController.GetLogs), "InfoPanel_OperationLog|AlarmsView|ModbusView|OpcUaView")]
    [InlineData(typeof(OperationLogsController), nameof(OperationLogsController.AcknowledgeLog), "InfoPanel_OperationLog")]
    [InlineData(typeof(SystemLogsController), nameof(SystemLogsController.GetLogs), "InfoPanel_SessionLog")]
    [InlineData(typeof(IntegrityController), nameof(IntegrityController.GetIntegrityStatus), "InfoPanel_IntegrityExpanded|InfoPanel_IntegrityCompact")]
    [InlineData(typeof(DocumentsController), nameof(DocumentsController.DmsPublishNotify), "DocumentsView")]
    public void ActionsOfAView_RequireThePermissionOfThatView(Type controller, string action, string module)
    {
        var required = controller.GetMethod(action)!
            .GetCustomAttributes<RequireModulePermissionAttribute>()
            .Select(a => $"{a.Module}.{a.Action}")
            .ToArray();

        Assert.Equal(new[] { $"{module}.view" }, required);
    }

    /// <summary>
    /// Acciones que cambian algo y solo exigen sesión, a propósito. Cualquier otra acción que no
    /// sea de lectura tiene que llevar un rol, un permiso de módulo o ser pública declarada.
    /// </summary>
    private static readonly Dictionary<string, string> SessionOnlyChanges = new()
    {
        // La propia cuenta y la propia sesión
        ["Auth.Logout"] = "la propia sesión",
        ["Auth.LogoutAll"] = "las sesiones del propio usuario",
        ["Auth.ChangePassword"] = "la propia contraseña",
        ["Auth.CloseSession"] = "una sesión del propio usuario",
        ["SystemLogs.PostClientLog"] = "registro de errores de la pantalla, de cualquier usuario",
        ["Alarms.InvalidateCache"] = "lo llama la pantalla de cualquier rol al recargar las alarmas",

        // Herramientas del sistema: el rol se comprueba dentro contra AllowedSystemToolsRoles
        ["System.LogoutWindows"] = "rol comprobado contra AllowedSystemToolsRoles",
        ["System.LaunchTeamViewer"] = "rol comprobado contra AllowedSystemToolsRoles",
        ["System.ToggleTeamViewerService"] = "rol comprobado contra AllowedSystemToolsRoles",
        ["System.ToggleUsb"] = "rol comprobado contra AllowedSystemToolsRoles",
        ["System.RestartApp"] = "rol comprobado contra AllowedSystemToolsRoles",
        ["System.NetworkDiagnostic"] = "rol comprobado contra AllowedSystemToolsRoles",
        ["System.LaunchCustomTool"] = "rol comprobado contra AllowedSystemToolsRoles",

        // Pendiente: se corrige en la fase 2B (certificados OPC UA)
        ["OpcUaCertificate.ImportTrustedCertificate"] = "fase 2B",
        ["OpcUaCertificate.ApproveCertificate"] = "fase 2B",
        ["OpcUaCertificate.RemoveCertificate"] = "fase 2B",
        ["OpcUaSftp.TestConnection"] = "fase 2B",
        ["OpcUaSftp.UploadOwnCertificate"] = "fase 2B",
        ["OpcUaSftp.DownloadFile"] = "fase 2B",

        // Simulador de demos: para cualquier rol (decisión de Matteo, 04/12/2026). Solo actúa con el PLC
        // simulado; con un PLC real todas sus acciones devuelven 409 (ver SimulationControllerTests).
        ["Simulation.Toggle"] = "simulador: cualquier rol, solo con PLC simulado",
        ["Simulation.UpdateSettings"] = "simulador: cualquier rol, solo con PLC simulado",
        ["Simulation.UpdateElementConfig"] = "simulador: cualquier rol, solo con PLC simulado",
        ["Simulation.DisableAll"] = "simulador: cualquier rol, solo con PLC simulado",
        ["TestRunner.RunTests"] = "solo responde en Development",
    };

    [Fact]
    public void ActionsThatChangeSomething_NeedMoreThanASession_UnlessDeclared()
    {
        static bool IsRead(ActionInfo a) => a.Method.GetCustomAttributes<HttpMethodAttribute>()
            .All(h => h.HttpMethods.All(m => m is "GET" or "HEAD" or "OPTIONS"));

        static bool HasRoleOrPermission(ActionInfo a) =>
            a.Method.GetCustomAttributes<RequireModulePermissionAttribute>().Any()
            || a.Controller.GetCustomAttributes<RequireModulePermissionAttribute>().Any()
            || a.Method.GetCustomAttributes<AuthorizeAttribute>().Concat(a.Controller.GetCustomAttributes<AuthorizeAttribute>())
                .Any(x => !string.IsNullOrEmpty(x.Roles));

        var sessionOnly = AllActions()
            .Where(a => !IsRead(a) && !a.IsAnonymous && !HasRoleOrPermission(a))
            .Select(a => a.Key)
            // Una lectura hecha con POST no cambia nada
            .Where(k => k != "TrainRecipe.ReadInterpolationTable")
            .OrderBy(k => k)
            .ToArray();

        var expected = SessionOnlyChanges.Keys.ToList();
#if DEBUG
        // Solo existen en la compilación de depuración (ver DebugEndpoints_DoNotExistInThePublishedBuild)
        expected.AddRange(new[]
        {
            "Alarms.SimulateAlarm", "Excel.CreateTemplate", "PumpExcel.CreatePumpTemplate", "OperationLogs.SeedTestData"
        });
#endif

        Assert.Equal(expected.OrderBy(k => k).ToArray(), sessionOnly);
    }

    /// <summary>
    /// Los datos del panel de información (auditoría, registros, hardware, EtherCAT, SBOM,
    /// vulnerabilidades, integridad) no se entregan a cualquier usuario con sesión: cada acción,
    /// también las de lectura, lleva el permiso del apartado que la muestra o un rol.
    /// </summary>
    [Fact]
    public void InfoPanelControllers_HaveNoSessionOnlyActions()
    {
        var controllers = new[]
        {
            typeof(AuditController), typeof(OperationLogsController), typeof(SystemLogsController),
            typeof(IpcInfoController), typeof(EtherCATController), typeof(SbomController),
            typeof(VulnerabilitiesController), typeof(IntegrityController)
        };

        var sessionOnly = AllActions()
            .Where(a => controllers.Contains(a.Controller) && !a.IsAnonymous)
            .Where(a => !a.Method.GetCustomAttributes<RequireModulePermissionAttribute>().Any()
                        && !a.Method.GetCustomAttributes<AuthorizeAttribute>().Any(x => !string.IsNullOrEmpty(x.Roles)))
            .Select(a => a.Key)
            .OrderBy(k => k)
            .ToArray();

        // El registro de errores de la pantalla lo escribe cualquier usuario
        var allowed = new[] { "SystemLogs.PostClientLog" };
#if DEBUG
        // Solo existen en la compilación de depuración (ver DebugEndpoints_DoNotExistInThePublishedBuild)
        allowed = allowed
            .Concat(new[] { "OperationLogs.SeedTestData", "EtherCAT.ScanIndexGroups", "EtherCAT.ScanSymbols27905", "EtherCAT.ReadSymbolsSample06" })
            .OrderBy(k => k)
            .ToArray();
#endif

        Assert.Equal(allowed, sessionOnly);
    }

    [Fact]
    public void RolesInAuthorizeAttributes_Exist()
    {
        var known = Enum.GetNames<SW.PC.API.Backend.Models.SystemRole>();

        var unknown = AllActions()
            .SelectMany(a => a.Method.GetCustomAttributes<AuthorizeAttribute>()
                .Concat(a.Controller.GetCustomAttributes<AuthorizeAttribute>())
                .SelectMany(x => (x.Roles ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                .Where(role => !known.Contains(role))
                .Select(role => $"{a.Key}: {role}"))
            .ToArray();

        Assert.Empty(unknown);
    }

#if !DEBUG
    [Theory]
    [InlineData("api/recovery/debug-generate")]
    [InlineData("api/support/generate-response")]
    [InlineData("plc-debug/")]
    [InlineData("api/alarms/simulate")]
    [InlineData("api/excel/create-template")]
    [InlineData("api/pumpexcel/create-template")]
    [InlineData("api/ethercat/scan-index-groups")]
    [InlineData("api/ethercat/scan-symbols-27905")]
    [InlineData("api/ethercat/symbols-sample06")]
    [InlineData("api/operationlogs/seed-test-data")]
    [InlineData("api/system/notify-screen")]
    public void DebugEndpoints_DoNotExistInThePublishedBuild(string routeFragment)
    {
        var routes = AllActions()
            .SelectMany(a => a.Routes.Select(r => r.Replace("[controller]", a.Key.Split('.')[0].ToLowerInvariant())))
            .ToArray();

        Assert.DoesNotContain(routes, r => r.Contains(routeFragment));
    }
#endif
}
