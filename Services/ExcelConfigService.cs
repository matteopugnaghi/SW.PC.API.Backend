using ClosedXML.Excel;
using SW.PC.API.Backend.Models.Excel;
using SW.PC.API.Backend.Models;

namespace SW.PC.API.Backend.Services
{
    public interface IExcelConfigService
    {
        Task<ProjectConfiguration> LoadProjectConfigurationAsync(string filePath);
        Task<bool> SaveProjectConfigurationAsync(ProjectConfiguration config, string filePath);
        Task<List<PlcVariable>> LoadPlcVariablesAsync(string filePath);
        Task<List<HMIScreen>> LoadHMIScreensAsync(string filePath);
        Task<List<StateColorConfig>> LoadStateColorsAsync(string filePath);
        Task<List<string>> GetMonitoredVariableNamesAsync(string filePath);
        Task<SystemConfiguration> LoadSystemConfigurationAsync(string filePath);
        void InvalidateCache(string? filePath = null); // ✅ MÉTODO PARA FORZAR RECARGA (opcional: por archivo)
        Task<List<Model3DConfig>> Load3DModelsAsync(string filePath);
        
        // 🔔 Sistema de Alarmas Multilenguaje
        Task<AlarmConfiguration> LoadAlarmsAsync(string filePath);
        
        // ⚙️ Sistema de Settings de Máquina
        Task<SettingsPageConfiguration> LoadSettingsPageAsync(string filePath);
        
        // 🚿 Sistema de Recetas de Lavado
        Task<WashRecipeEditorConfiguration> LoadWashRecipeConfigAsync(string filePath);
        
        // 🚂 Sistema de Tipos de Tren
        Task<TrainRecipeConfiguration> LoadTrainRecipeConfigAsync(string filePath);
        
        // � Sistema de Modo Manual/Mantenimiento
        Task<ManualPageExcelConfiguration> LoadManualPageAsync(string filePath);
        
        // �📁 Soporte Multi-Proyecto
        void SetProjectContext(IProjectContextService projectContext);
        string GetExcelConfigPath();

        // 📋 EU CRA - Inyección opcional del audit log (setter evita circular dependency)
        void SetAuditLogService(IAuditLogService auditLogService);

        // 🎯 Sistema de filtrado de variables por vista
        Task<List<VariableViewMapping>> LoadVariableViewsAsync(string filePath);
        List<string> GetViewsForVariable(string variableName, List<VariableViewMapping> mappings);
        List<string> FilterVariablesForView(IEnumerable<string> allVariables, string currentView, List<VariableViewMapping> mappings);
        
        /// <summary>
        /// Filtra variables para múltiples vistas activas (vista principal + vistas adicionales)
        /// </summary>
        List<string> FilterVariablesForMultipleViews(IEnumerable<string> allVariables, IEnumerable<string> activeViews, List<VariableViewMapping> mappings);
        
        /// <summary>
        /// Filtra variables y devuelve advertencias de configuración para enviar al frontend
        /// </summary>
        ViewFilterResult FilterVariablesForViewWithWarnings(IEnumerable<string> allVariables, string currentView, List<VariableViewMapping> mappings);
        
        // 🎛️ Configuración de visualización de info en elementos 3D
        Task<List<ElementInfoSettingConfig>> Load3DElementsInfoSettingAsync(string filePath);
        
        // ⚡ Sistema de Modo Semiautomático
        Task<SemiautomaticConfiguration> LoadSemiautomaticConfigAsync(string filePath);
        
        // ⚡ Sistema de Configuración Rápida (Fast Configuration)
        Task<FastConfigurationPageConfiguration> LoadFastConfigurationAsync(string filePath);
        
        // 📟 Sistema de PLC Info Panel (Variables WSTRING desde PLC)
        Task<PlcInfoPanelConfig> LoadPlcInfoPanelAsync(string filePath);
        
        // 🏭 Componentes OT para SBOM (EU CRA)
        Task<List<OtComponent>> LoadOtComponentsAsync(string filePath);
        
        // 🌐 OPC/UA Variables y Alarmas
        Task<List<Models.OpcUa.OpcUaVariable>> LoadOpcUaVariablesAsync(string filePath);
        Task<List<Models.OpcUa.OpcUaAlarm>> LoadOpcUaAlarmsAsync(string filePath);
    }

    /// <summary>
    /// Resultado del filtrado de variables con advertencias para el frontend
    /// </summary>
    public class ViewFilterResult
    {
        public List<string> ActiveVariables { get; set; } = new();
        public List<string> ExcludedVariables { get; set; } = new();
        public List<string> UnmatchedVariables { get; set; } = new();
        public bool HasWarnings => UnmatchedVariables.Count > 0;
        
        /// <summary>Genera un SystemWarning para enviar al frontend si hay problemas</summary>
        public object? ToSystemWarning()
        {
            if (!HasWarnings) return null;
            
            return new
            {
                type = "warning",
                title = "Variable_Views: Configuración incompleta",
                message = $"{UnmatchedVariables.Count} variables no tienen patrón configurado en Excel",
                details = UnmatchedVariables.Take(10).Select(v => $"Sin patrón: {v}").ToList(),
                suggestion = "Revise la hoja 'Variable_Views' del Excel y agregue patrones para estas variables"
            };
        }
    }
    
    public class ExcelConfigService : IExcelConfigService
    {
        private readonly ILogger<ExcelConfigService> _logger;
        private readonly IMetricsService _metricsService;
        private readonly IWebHostEnvironment _environment;
        private string _configFolder;
        
        // ✅ CACHÉ por archivo/proyecto para evitar recargar Excel constantemente
        // Diccionarios keyed por filePath absoluto normalizado
        private readonly Dictionary<string, (SystemConfiguration Config, DateTime Timestamp)> _systemConfigCache = new();
        private readonly Dictionary<string, (List<StateColorConfig> Colors, DateTime Timestamp)> _stateColorsCache = new();
        private readonly TimeSpan _cacheExpiration = TimeSpan.FromMinutes(5); // Cache válido por 5 minutos
        private readonly object _cacheLock = new(); // Thread-safety

        // 📋 EU CRA - Snapshot persistente del último SystemConfiguration leído desde disco
        // (sobrevive a InvalidateCache para poder detectar diffs de valores en la próxima carga).
        private readonly Dictionary<string, SystemConfiguration> _lastKnownSystemConfig = new();
        
        // 📁 Soporte Multi-Proyecto
        private IProjectContextService? _projectContext;

        // 📋 EU CRA - Audit log opcional (inyectado vía setter para evitar circular dependency)
        private IAuditLogService? _auditLogService;

        // ╔══════════════════════════════════════════════════════════════════════════╗
        // ║  📊 EXCEL SCHEMA ANALYSIS                                                ║
        // ║  ─────────────────────────────────────────────────────────────────────── ║
        // ║  No hay número de versión que mantener. El sistema detecta              ║
        // ║  automáticamente qué hojas/columnas faltan en el Excel del cliente      ║
        // ║  comparando con lo que el código intenta leer (helpers TryGet*).        ║
        // ║                                                                          ║
        // ║  Cuando hay carencias:                                                   ║
        // ║    - L3: warning en logs del backend (visor de logs frontend)            ║
        // ║    - L1: entrada en audit log (EU CRA, retención 30+ días, firma SHA256) ║
        // ║                                                                          ║
        // ║  Caché por (filePath + LastWriteTime) evita re-loggear si el Excel      ║
        // ║  no cambió. Editar el Excel regenera el análisis automáticamente.       ║
        // ╚══════════════════════════════════════════════════════════════════════════╝
        private readonly Dictionary<string, (DateTime Timestamp, SchemaAnalysisResult Result)> _schemaAnalysisCache = new();
        private readonly object _schemaCacheLock = new();

        public ExcelConfigService(
            IWebHostEnvironment environment, 
            ILogger<ExcelConfigService> logger,
            IMetricsService metricsService)
        {
            _logger = logger;
            _metricsService = metricsService;
            _environment = environment;
            _configFolder = Path.Combine(environment.ContentRootPath, "ExcelConfigs");
            
            // Solo crear carpeta ExcelConfigs en desarrollo - en producción debe ya existir
            // o el proyecto usa multi-proyecto con Projects/{id}/config/
            if (environment.IsDevelopment() && !Directory.Exists(_configFolder))
            {
                Directory.CreateDirectory(_configFolder);
                _logger.LogInformation("📁 ExcelConfigService: Created ExcelConfigs folder (development mode)");
            }
        }
        
        /// <summary>
        /// Helper: Get worksheet by name, returns null if not found (ClosedXML compatibility)
        /// </summary>
        private static IXLWorksheet? FindWorksheet(XLWorkbook workbook, string name)
            => workbook.TryGetWorksheet(name, out var ws) ? ws : null;

        // ═══════════════════════════════════════════════════════════════════════════
        // 🛡️  HELPERS DEFENSIVOS DE LECTURA EXCEL
        // ───────────────────────────────────────────────────────────────────────────
        // Para columnas/hojas NUEVAS añadidas al Excel a futuro:
        //   - Usar TryGetStr / TryGetInt / TryGetBool / TryGetDouble con default seguro.
        //   - Si la celda no existe, está vacía o mal formateada → devuelve el default.
        //   - NUNCA crashea, NUNCA bloquea el arranque.
        //
        // Esto permite desplegar backend nuevo a clientes con Excel viejo: las
        // features nuevas quedan inactivas (default=false/0/"") hasta que el
        // técnico edite el Excel del cliente para activarlas.
        // ═══════════════════════════════════════════════════════════════════════════

        /// <summary>Lee una celda como string. Devuelve default si vacía/no existe.</summary>
        protected static string TryGetStr(IXLWorksheet sheet, string cellRef, string @default = "")
        {
            try
            {
                var v = sheet.Cell(cellRef).GetString();
                return string.IsNullOrWhiteSpace(v) ? @default : v;
            }
            catch { return @default; }
        }

        /// <summary>Lee una celda como int. Devuelve default si vacía/no parseable.</summary>
        protected static int TryGetInt(IXLWorksheet sheet, string cellRef, int @default = 0)
            => int.TryParse(TryGetStr(sheet, cellRef), out var v) ? v : @default;

        /// <summary>Lee una celda como bool. Acepta true/1/yes/si/sí/x. Devuelve default si vacía.</summary>
        protected static bool TryGetBool(IXLWorksheet sheet, string cellRef, bool @default = false)
        {
            var s = TryGetStr(sheet, cellRef).Trim().ToLowerInvariant();
            if (s is "true" or "1" or "yes" or "si" or "sí" or "x") return true;
            if (s is "false" or "0" or "no") return false;
            return @default;
        }

        /// <summary>Lee una celda como double (cultura invariante). Devuelve default si vacía/no parseable.</summary>
        protected static double TryGetDouble(IXLWorksheet sheet, string cellRef, double @default = 0)
            => double.TryParse(TryGetStr(sheet, cellRef),
                   System.Globalization.NumberStyles.Any,
                   System.Globalization.CultureInfo.InvariantCulture, out var v) ? v : @default;

        // ═══════════════════════════════════════════════════════════════════════════
        // 📊  ANÁLISIS DE SCHEMA (qué hay y qué falta en el Excel)
        // ═══════════════════════════════════════════════════════════════════════════

        /// <summary>
        /// Hojas obligatorias para el funcionamiento básico del sistema.
        /// Si falta alguna, el backend NO crashea pero loggea warning crítico.
        /// (Basado en las hojas reales del Excel de Aquafrisch.)
        /// </summary>
        private static readonly string[] RequiredSheets =
        {
            "System Config",
            "3D Elements",
            "Alarms",
            "Setting page",
            "Manual"
        };

        /// <summary>
        /// Hojas opcionales conocidas. Si faltan, las features asociadas quedan inactivas.
        /// Añadir aquí solo para tener un análisis más rico en el log.
        /// (No es obligatorio mantener esta lista — sirve solo para mejor diagnóstico.)
        /// </summary>
        private static readonly (string Sheet, string FeatureDescription)[] OptionalSheets =
        {
            ("Variable_Views",            "Filtrado de variables por vista"),
            ("3D_Elements_Info_Setting",  "Info contextual en elementos 3D"),
            ("WashRecipe",                "Recetas de lavado"),
            ("TrainRecipe",               "Tipos de tren"),
            ("Semiautomatic_Mode",        "Modo semiautomático"),
            ("Fast_Configuration",        "Configuración rápida"),
            ("Plc_InfoPanel",             "Panel de info PLC (WSTRING)"),
            ("OT_Components",             "Componentes OT (SBOM EU CRA)"),
            ("OPC_UA_Variables",          "Variables OPC/UA"),
            ("OPC_UA_Alarms",             "Alarmas OPC/UA")
        };

        /// <summary>
        /// Analiza el Excel y devuelve qué hojas obligatorias/opcionales están presentes o faltan.
        /// Resultado se cachea por (filePath + LastWriteTime) — solo re-analiza si el Excel cambió.
        /// </summary>
        private SchemaAnalysisResult AnalyzeSchema(XLWorkbook workbook, string filePath)
        {
            var result = new SchemaAnalysisResult { FilePath = filePath };

            // Hojas obligatorias
            foreach (var sheet in RequiredSheets)
            {
                if (FindWorksheet(workbook, sheet) != null)
                    result.RequiredPresent.Add(sheet);
                else
                    result.RequiredMissing.Add(sheet);
            }

            // Hojas opcionales conocidas
            foreach (var (sheet, desc) in OptionalSheets)
            {
                if (FindWorksheet(workbook, sheet) != null)
                    result.OptionalPresent.Add(sheet);
                else
                    result.OptionalMissing.Add($"{sheet} → {desc}");
            }

            return result;
        }

        /// <summary>
        /// Ejecuta análisis de schema con caché por timestamp + escribe logs (L3 + L1) si hay cambios o warnings.
        /// Llamar una vez por cada apertura de workbook para configuración principal del proyecto.
        /// </summary>
        private void AnalyzeAndLogSchemaIfChanged(XLWorkbook workbook, string filePath)
        {
            try
            {
                if (!File.Exists(filePath)) return;

                // Solo analizar el Excel del proyecto activo. Evita ruido por lecturas
                // tempranas de archivos legacy o de otros proyectos antes de propagarse el contexto.
                if (_projectContext != null && _projectContext.IsMultiProjectMode)
                {
                    var activeExcel = _projectContext.ExcelConfigPath;
                    if (!string.IsNullOrEmpty(activeExcel) &&
                        !string.Equals(Path.GetFullPath(filePath), Path.GetFullPath(activeExcel), StringComparison.OrdinalIgnoreCase))
                    {
                        return;
                    }
                }

                var fileTimestamp = File.GetLastWriteTimeUtc(filePath);

                // Caché: si el Excel no ha cambiado desde el último análisis, no re-loggear
                lock (_schemaCacheLock)
                {
                    if (_schemaAnalysisCache.TryGetValue(filePath, out var cached) &&
                        cached.Timestamp == fileTimestamp)
                    {
                        return; // Ya analizado, no hacer nada (evita spam en logs)
                    }
                }

                var analysis = AnalyzeSchema(workbook, filePath);

                // === L3: log estructurado para visor del frontend ===
                LogSchemaAnalysisToConsole(analysis);

                // === L1: audit log persistente (solo si hay warnings) ===
                _ = LogSchemaAnalysisToAuditAsync(analysis);

                // Actualizar caché
                lock (_schemaCacheLock)
                {
                    _schemaAnalysisCache[filePath] = (fileTimestamp, analysis);
                }
            }
            catch (Exception ex)
            {
                // Análisis nunca debe romper la carga del Excel
                _logger.LogError(ex, "Error during schema analysis (non-fatal)");
            }
        }

        private void LogSchemaAnalysisToConsole(SchemaAnalysisResult a)
        {
            var fileName = Path.GetFileName(a.FilePath);

            _logger.LogInformation("═══════════════════════════════════════════════════════════════");
            _logger.LogInformation("📋 EXCEL SCHEMA ANALYSIS — {File}", fileName);
            _logger.LogInformation("   Required sheets: {Present}/{Total} present",
                a.RequiredPresent.Count, RequiredSheets.Length);
            _logger.LogInformation("   Optional sheets: {Present}/{Total} present",
                a.OptionalPresent.Count, OptionalSheets.Length);

            if (a.RequiredMissing.Count > 0)
            {
                _logger.LogError("❌ REQUIRED sheets MISSING ({Count}):", a.RequiredMissing.Count);
                foreach (var s in a.RequiredMissing)
                    _logger.LogError("    - {Sheet}", s);
                _logger.LogError("    → Backend uses safe defaults but functionality is degraded.");
            }

            if (a.OptionalMissing.Count > 0)
            {
                _logger.LogWarning("⚠️  Optional sheets missing ({Count}) — related features inactive:",
                    a.OptionalMissing.Count);
                foreach (var s in a.OptionalMissing)
                    _logger.LogWarning("    - {Sheet}", s);
            }

            if (a.RequiredMissing.Count == 0 && a.OptionalMissing.Count == 0)
                _logger.LogInformation("✅ Schema complete — no warnings.");

            _logger.LogInformation("═══════════════════════════════════════════════════════════════");
        }

        private async Task LogSchemaAnalysisToAuditAsync(SchemaAnalysisResult a)
        {
            // Solo escribir audit log si hay warnings que merezca la pena registrar
            if (_auditLogService == null) return;
            if (a.RequiredMissing.Count == 0 && a.OptionalMissing.Count == 0) return;

            try
            {
                var result = a.RequiredMissing.Count > 0
                    ? AuditResult.Warning  // Falta hoja crítica
                    : AuditResult.Success; // Solo opcionales (informativo)

                var summary = $"Excel schema analysis: " +
                              $"{a.RequiredMissing.Count} required missing, " +
                              $"{a.OptionalMissing.Count} optional missing";

                var details = new
                {
                    file = Path.GetFileName(a.FilePath),
                    requiredPresent = a.RequiredPresent,
                    requiredMissing = a.RequiredMissing,
                    optionalPresent = a.OptionalPresent,
                    optionalMissing = a.OptionalMissing,
                    timestamp = DateTime.UtcNow
                };

                await _auditLogService.LogAsync(
                    category: AuditCategory.System,
                    action: AuditAction.ConfigChange,
                    result: result,
                    details: $"{summary}. {System.Text.Json.JsonSerializer.Serialize(details)}",
                    userName: "system",
                    projectId: _projectContext?.ActiveProjectId
                );
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not write schema analysis to audit log (non-fatal)");
            }
        }

        /// <summary>
        /// 📋 EU CRA - Compara dos SystemConfiguration y emite un audit log L1 si hay diferencias
        /// en campos sensibles (auth, sesiones, OPC UA, rate limits). Fire-and-forget.
        /// </summary>
        private async Task LogSystemConfigDiffAsync(SystemConfiguration before, SystemConfiguration after, string filePath)
        {
            if (_auditLogService == null) return;

            try
            {
                var diffs = new List<object>();

                // Reflection: comparamos TODAS las propiedades públicas para cumplir
                // EU CRA Art. 13 — cualquier cambio de configuración debe quedar trazado.
                var properties = typeof(SystemConfiguration).GetProperties(
                    System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance);

                // Campos sensibles cuyo valor NO debe ir en claro al audit: los mismos que
                // nunca salen por GET /api/config/system (ver SystemConfigurationRedactor)
                var sensitiveFields = new HashSet<string>(
                    SystemConfigurationRedactor.SecretProperties.Select(p => p.Name),
                    StringComparer.OrdinalIgnoreCase);

                foreach (var prop in properties)
                {
                    if (!prop.CanRead) continue;

                    var beforeVal = prop.GetValue(before);
                    var afterVal = prop.GetValue(after);

                    bool changed;
                    if (beforeVal == null && afterVal == null) changed = false;
                    else if (beforeVal == null || afterVal == null) changed = true;
                    else changed = !beforeVal.Equals(afterVal);

                    if (!changed) continue;

                    if (sensitiveFields.Contains(prop.Name))
                    {
                        // Solo registramos que cambió, no los valores
                        diffs.Add(new { field = prop.Name, before = "***", after = "***" });
                    }
                    else
                    {
                        diffs.Add(new { field = prop.Name, before = beforeVal ?? "", after = afterVal ?? "" });
                    }
                }

                if (diffs.Count == 0) return; // Sin cambios sensibles, no auditar.

                var summary = $"System Config changed in {Path.GetFileName(filePath)}: {diffs.Count} field(s) modified";
                var payload = new
                {
                    file = Path.GetFileName(filePath),
                    changedFields = diffs,
                    timestamp = DateTime.UtcNow
                };

                await _auditLogService.LogAsync(
                    category: AuditCategory.System,
                    action: AuditAction.ConfigChange,
                    result: AuditResult.Success,
                    details: $"{summary}. {System.Text.Json.JsonSerializer.Serialize(payload)}",
                    userName: "system",
                    projectId: _projectContext?.ActiveProjectId
                );

                _logger.LogInformation("📋 SystemConfig diff audited: {Count} field(s) changed in {File}",
                    diffs.Count, Path.GetFileName(filePath));
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not write SystemConfig diff to audit log (non-fatal)");
            }
        }

        /// <summary>
        /// Resultado del análisis de schema — qué hay y qué falta.
        /// </summary>
        private class SchemaAnalysisResult
        {
            public string FilePath { get; set; } = "";
            public List<string> RequiredPresent { get; } = new();
            public List<string> RequiredMissing { get; } = new();
            public List<string> OptionalPresent { get; } = new();
            public List<string> OptionalMissing { get; } = new();
        }

        /// <summary>
        /// 📋 EU CRA - Inyecta el servicio de audit log (setter pattern para evitar circular dependency).
        /// Llamado desde Program.cs después de construir ambos servicios.
        /// </summary>
        public void SetAuditLogService(IAuditLogService auditLogService)
        {
            _auditLogService = auditLogService;
            _logger.LogInformation("📋 ExcelConfigService: Audit log service connected (L1 logging enabled)");
        }

        
        /// <summary>
        /// Configura el servicio de contexto de proyecto para soporte multi-proyecto.
        /// Debe llamarse después de la inicialización del DI container.
        /// </summary>
        public void SetProjectContext(IProjectContextService projectContext)
        {
            _projectContext = projectContext;
            
            // Actualizar carpeta de configuración según el proyecto activo
            if (_projectContext != null && _projectContext.IsMultiProjectMode)
            {
                _configFolder = _projectContext.ConfigPath;
                _logger.LogInformation("📁 ExcelConfigService: Config folder updated to {Path}", _configFolder);
                
                // Asegurar que existe la carpeta
                if (!Directory.Exists(_configFolder))
                {
                    Directory.CreateDirectory(_configFolder);
                }
                
                // Invalidar caché para forzar recarga desde nueva ubicación
                InvalidateCache();
            }
        }
        
        /// <summary>
        /// Obtiene la ruta completa al archivo Excel de configuración.
        /// Usa el contexto de proyecto si está disponible.
        /// </summary>
        public string GetExcelConfigPath()
        {
            if (_projectContext != null && _projectContext.IsMultiProjectMode)
            {
                return _projectContext.ExcelConfigPath;
            }
            
            // Legacy: try .xlsm first, then .xls
            var xlsmPath = Path.Combine(_configFolder, "ProjectConfig.xlsm");
            if (File.Exists(xlsmPath)) return xlsmPath;
            var xlsPath = Path.Combine(_configFolder, "ProjectConfig.xls");
            if (File.Exists(xlsPath)) return xlsPath;
            return xlsmPath; // Default to .xlsm (will show file-not-found error)
        }
        
        /// <summary>
        /// 🔄 Abre un archivo Excel con reintentos automáticos.
        /// Cuando Excel está guardando el archivo, puede bloquearlo momentáneamente.
        /// Este método reintenta la apertura hasta 3 veces con delays progresivos.
        /// </summary>
        /// <param name="fullPath">Ruta completa al archivo Excel</param>
        /// <param name="maxRetries">Número máximo de reintentos (default: 3)</param>
        /// <param name="initialDelayMs">Delay inicial en milisegundos (default: 100)</param>
        /// <returns>FileStream abierto en modo lectura con FileShare.ReadWrite</returns>
        private Stream OpenExcelFileWithRetry(string fullPath, int maxRetries = 3, int initialDelayMs = 100)
        {
            int attempt = 0;
            int delayMs = initialDelayMs;
            
            while (true)
            {
                try
                {
                    // Read all bytes into memory to avoid holding the file lock
                    // This prevents issues when Excel has the file open
                    using var fs = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                    var ms = new MemoryStream();
                    fs.CopyTo(ms);
                    ms.Position = 0;
                    return ms;
                }
                catch (IOException ex) when (attempt < maxRetries)
                {
                    attempt++;
                    _logger.LogWarning("⏳ Excel file locked (attempt {Attempt}/{MaxRetries}), waiting {Delay}ms: {Path}", 
                        attempt, maxRetries, delayMs, fullPath);
                    
                    Thread.Sleep(delayMs);
                    delayMs *= 2; // Exponential backoff: 100ms, 200ms, 400ms
                }
            }
        }

        public async Task<ProjectConfiguration> LoadProjectConfigurationAsync(string filePath)
        {
            try
            {
                var fullPath = Path.IsPathFullyQualified(filePath) ? filePath : Path.Combine(_configFolder, filePath);
                
                if (!File.Exists(fullPath))
                {
                    throw new FileNotFoundException($"Excel file not found: {fullPath}");
                }
                
                var config = new ProjectConfiguration();
                
                // 🔄 Usar método con reintentos para manejar bloqueos temporales de Excel
                using (var stream = OpenExcelFileWithRetry(fullPath))
                using (var package = new XLWorkbook(stream))
                {
                    // Leer hoja de información general (con guard defensivo)
                    var generalSheet = FindWorksheet(package, "General");
                    if (generalSheet != null)
                    {
                        config.ProjectName = generalSheet.Cell("B1").GetString();
                        config.ProjectCode = generalSheet.Cell("B2").GetString();
                        config.Customer = generalSheet.Cell("B3").GetString();
                        
                        if (DateTime.TryParse(generalSheet.Cell("B4").GetString(), out var date))
                        {
                            config.CreatedDate = date;
                        }
                    }
                    else
                    {
                        _logger.LogWarning("⚠️ Hoja 'General' no encontrada en {Path} — usando valores por defecto", fullPath);
                        config.ProjectName = "Sin configuración";
                        config.ProjectCode = "UNKNOWN";
                        config.Customer = "";
                        config.CreatedDate = DateTime.UtcNow;
                    }
                    
                    // Leer variables PLC
                    config.PlcVariables = await LoadPlcVariablesFromSheetAsync(package);
                    
                    // Leer pantallas HMI
                    config.Screens = await LoadHMIScreensFromSheetAsync(package);
                    
                    // Leer modelos 3D desde Excel
                    config.Models3D = await LoadModels3DFromSheetAsync(package);
                }
                
                _logger.LogInformation("Project configuration loaded successfully from {FilePath}", fullPath);
                return config;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error loading project configuration from {FilePath}", filePath);
                throw;
            }
        }
        
        public async Task<bool> SaveProjectConfigurationAsync(ProjectConfiguration config, string filePath)
        {
            try
            {
                var fullPath = Path.IsPathFullyQualified(filePath) ? filePath : Path.Combine(_configFolder, filePath);
                
                using (var package = new XLWorkbook())
                {
                    // Crear hoja General
                    var generalSheet = package.Worksheets.Add("General");
                    generalSheet.Cell("A1").Value = "Project Name:";
                    generalSheet.Cell("B1").Value = config.ProjectName;
                    generalSheet.Cell("A2").Value = "Project Code:";
                    generalSheet.Cell("B2").Value = config.ProjectCode;
                    generalSheet.Cell("A3").Value = "Customer:";
                    generalSheet.Cell("B3").Value = config.Customer;
                    generalSheet.Cell("A4").Value = "Created Date:";
                    generalSheet.Cell("B4").Value = config.CreatedDate;
                    
                    // Crear hoja de Variables PLC
                    var plcSheet = package.Worksheets.Add("PLC_Variables");
                    plcSheet.Cell("A1").Value = "Variable Name";
                    plcSheet.Cell("B1").Value = "Symbol Path";
                    plcSheet.Cell("C1").Value = "Data Type";
                    plcSheet.Cell("D1").Value = "Access Mode";
                    plcSheet.Cell("E1").Value = "Update Rate (ms)";
                    plcSheet.Cell("F1").Value = "Description";
                    
                    int row = 2;
                    foreach (var variable in config.PlcVariables)
                    {
                        plcSheet.Cell($"A{row}").Value = variable.VariableName;
                        plcSheet.Cell($"B{row}").Value = variable.SymbolPath;
                        plcSheet.Cell($"C{row}").Value = variable.DataType;
                        plcSheet.Cell($"D{row}").Value = variable.AccessMode;
                        plcSheet.Cell($"E{row}").Value = variable.UpdateRateMs;
                        plcSheet.Cell($"F{row}").Value = variable.Description;
                        row++;
                    }
                    
                    // Crear hoja de Pantallas HMI
                    var hmiSheet = package.Worksheets.Add("HMI_Screens");
                    hmiSheet.Cell("A1").Value = "Screen ID";
                    hmiSheet.Cell("B1").Value = "Screen Name";
                    hmiSheet.Cell("C1").Value = "Title";
                    hmiSheet.Cell("D1").Value = "Display Order";
                    hmiSheet.Cell("E1").Value = "Is Enabled";
                    hmiSheet.Cell("F1").Value = "Icon Name";
                    
                    row = 2;
                    foreach (var screen in config.Screens)
                    {
                        hmiSheet.Cell($"A{row}").Value = screen.ScreenId;
                        hmiSheet.Cell($"B{row}").Value = screen.ScreenName;
                        hmiSheet.Cell($"C{row}").Value = screen.Title;
                        hmiSheet.Cell($"D{row}").Value = screen.DisplayOrder;
                        hmiSheet.Cell($"E{row}").Value = screen.IsEnabled;
                        hmiSheet.Cell($"F{row}").Value = screen.IconName;
                        row++;
                    }
                    
                    // Crear hoja de Modelos 3D
                    var modelsSheet = package.Worksheets.Add("3D_Models");
                    modelsSheet.Cell("A1").Value = "Model ID";
                    modelsSheet.Cell("B1").Value = "Model Name";
                    modelsSheet.Cell("C1").Value = "File Name";
                    modelsSheet.Cell("D1").Value = "File Type";
                    modelsSheet.Cell("E1").Value = "Description";
                    modelsSheet.Cell("F1").Value = "Category";
                    modelsSheet.Cell("G1").Value = "Associated Screen";
                    modelsSheet.Cell("H1").Value = "Is Enabled";
                    modelsSheet.Cell("I1").Value = "Display Order";
                    
                    row = 2;
                    foreach (var model in config.Models3D)
                    {
                        modelsSheet.Cell($"A{row}").Value = model.ModelId;
                        modelsSheet.Cell($"B{row}").Value = model.ModelName;
                        modelsSheet.Cell($"C{row}").Value = model.FileName;
                        modelsSheet.Cell($"D{row}").Value = model.FileType;
                        modelsSheet.Cell($"E{row}").Value = model.Description;
                        modelsSheet.Cell($"F{row}").Value = model.Category;
                        modelsSheet.Cell($"G{row}").Value = model.AssociatedScreen;
                        modelsSheet.Cell($"H{row}").Value = model.IsEnabled;
                        modelsSheet.Cell($"I{row}").Value = model.DisplayOrder;
                        row++;
                    }
                    
                    // Guardar archivo
                    package.SaveAs(fullPath);
                }
                
                _logger.LogInformation("Project configuration saved successfully to {FilePath}", fullPath);
                return true;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error saving project configuration to {FilePath}", filePath);
                return false;
            }
        }
        
        public async Task<List<PlcVariable>> LoadPlcVariablesAsync(string filePath)
        {
            var fullPath = Path.IsPathFullyQualified(filePath) ? filePath : Path.Combine(_configFolder, filePath);
            
            // 🔄 Usar método con reintentos para manejar bloqueos temporales de Excel
            using (var stream = OpenExcelFileWithRetry(fullPath))
            using (var package = new XLWorkbook(stream))
            {
                return await LoadPlcVariablesFromSheetAsync(package);
            }
        }
        
        public async Task<List<HMIScreen>> LoadHMIScreensAsync(string filePath)
        {
            var fullPath = Path.IsPathFullyQualified(filePath) ? filePath : Path.Combine(_configFolder, filePath);
            
            // 🔄 Usar método con reintentos para manejar bloqueos temporales de Excel
            using (var stream = OpenExcelFileWithRetry(fullPath))
            using (var package = new XLWorkbook(stream))
            {
                return await LoadHMIScreensFromSheetAsync(package);
            }
        }
        
        /*public async Task<List<Model3DConfig>> LoadModels3DAsync(string filePath)
        {
            var fullPath = Path.IsPathFullyQualified(filePath) ? filePath : Path.Combine(_configFolder, filePath);
            
            using (var package = new XLWorkbook(fullPath))
            {
                return await LoadModels3DFromSheetAsync(package);
            }
        }*/
        
        private async Task<List<PlcVariable>> LoadPlcVariablesFromSheetAsync(XLWorkbook package)
        {
            var variables = new List<PlcVariable>();
            var sheet = FindWorksheet(package, "PLC_Variables");
            
            if (sheet == null)
            {
                _logger.LogWarning("PLC_Variables sheet not found in Excel file");
                return variables;
            }
            
            // Leer desde la fila 2 (la 1 es encabezado)
            int row = 2;
            while (!string.IsNullOrEmpty(sheet.Cell($"A{row}").GetString()))
            {
                var variable = new PlcVariable
                {
                    VariableName = sheet.Cell($"A{row}").GetString(),
                    SymbolPath = sheet.Cell($"B{row}").GetString(),
                    DataType = sheet.Cell($"C{row}").GetString(),
                    AccessMode = sheet.Cell($"D{row}").GetString(),
                    UpdateRateMs = int.TryParse(sheet.Cell($"E{row}").GetString(), out var rate) ? rate : 1000,
                    Description = sheet.Cell($"F{row}").GetString(),
                    Unit = sheet.Cell($"G{row}").GetString(),
                    LogToDatabase = sheet.Cell($"H{row}").GetString().ToLower() == "true" || sheet.Cell($"H{row}").GetString() == "1"
                };
                
                variables.Add(variable);
                row++;
            }
            
            _logger.LogInformation("Loaded {Count} PLC variables from Excel", variables.Count);
            return await Task.FromResult(variables);
        }
        
        private async Task<List<HMIScreen>> LoadHMIScreensFromSheetAsync(XLWorkbook package)
        {
            var screens = new List<HMIScreen>();
            var sheet = FindWorksheet(package, "HMI_Screens");
            
            if (sheet == null)
            {
                _logger.LogWarning("HMI_Screens sheet not found in Excel file");
                return screens;
            }
            
            // Leer desde la fila 2
            int row = 2;
            while (!string.IsNullOrEmpty(sheet.Cell($"A{row}").GetString()))
            {
                var screen = new HMIScreen
                {
                    ScreenId = sheet.Cell($"A{row}").GetString(),
                    ScreenName = sheet.Cell($"B{row}").GetString(),
                    Title = sheet.Cell($"C{row}").GetString(),
                    DisplayOrder = int.TryParse(sheet.Cell($"D{row}").GetString(), out var order) ? order : 0,
                    IsEnabled = sheet.Cell($"E{row}").GetString().ToLower() != "false" && sheet.Cell($"E{row}").GetString() != "0",
                    IconName = sheet.Cell($"F{row}").GetString()
                };
                
                screens.Add(screen);
                row++;
            }
            
            _logger.LogInformation("Loaded {Count} HMI screens from Excel", screens.Count);
            return await Task.FromResult(screens);
        }
        
        private async Task<List<Model3DConfig>> LoadModels3DFromSheetAsync(XLWorkbook package)
        {
            var models = new List<Model3DConfig>();
            var sheet = FindWorksheet(package, "3D_Models");
            
            if (sheet == null)
            {
                _logger.LogWarning("3D_Models sheet not found in Excel file");
                return models;
            }
            
            // Leer desde la fila 2 (la 1 es encabezado)
            // Columnas: Model ID | Model Name | File Name | File Type | Description | Category | Associated Screen | Is Enabled | Display Order
            int row = 2;
            while (!string.IsNullOrEmpty(sheet.Cell($"A{row}").GetString()))
            {
                var model = new Model3DConfig
                {
                    ModelId = sheet.Cell($"A{row}").GetString(),
                    ModelName = sheet.Cell($"B{row}").GetString(),
                    FileName = sheet.Cell($"C{row}").GetString(),
                    FileType = sheet.Cell($"D{row}").GetString(),
                    Description = sheet.Cell($"E{row}").GetString(),
                    Category = sheet.Cell($"F{row}").GetString(),
                    AssociatedScreen = sheet.Cell($"G{row}").GetString(),
                    IsEnabled = sheet.Cell($"H{row}").GetString().ToLower() != "false" && sheet.Cell($"H{row}").GetString() != "0",
                    DisplayOrder = int.TryParse(sheet.Cell($"I{row}").GetString(), out var order) ? order : 0,
                    // Columna T: EnableSwap - Condición PLC para hot-swap (ej: "MAIN.var=1")
                    EnableSwap = sheet.Cell($"T{row}").GetString()?.Trim() ?? string.Empty,
                    // Campos de animación del padre
                    AnimationType = sheet.Cell($"U{row}").GetString(),
                    AnimationSpeed = double.TryParse(sheet.Cell($"V{row}").GetString(), out var animSpeed) ? animSpeed : 1.0,
                    AnimateOnlyWhenOn = sheet.Cell($"W{row}").GetString().ToLower() == "true" || sheet.Cell($"W{row}").GetString() == "1",
                    AnimationPlcVariable = sheet.Cell($"AD{row}").GetString(),
                    AnimationMinValue = double.TryParse(sheet.Cell($"AE{row}").GetString(), out var animMin) ? animMin : 0.0,
                    AnimationMaxValue = double.TryParse(sheet.Cell($"AF{row}").GetString(), out var animMax) ? animMax : 1000.0,
                    AnimationAxis = sheet.Cell($"AG{row}").GetString(),
                    AnimationScaleFactor = double.TryParse(sheet.Cell($"AH{row}").GetString(), out var animScale) ? animScale : 0.1
                };
                
                // ✅ LEER CHILDREN (5 hijos posibles, 21 columnas cada uno)
                model.Children = LoadChildrenForModel(sheet, row, model.ModelName);
                
                models.Add(model);
                row++;
            }
            
            _logger.LogInformation("Loaded {Count} 3D models from Excel", models.Count);
            return await Task.FromResult(models);
        }
        
        /// <summary>
        /// Lee las 21 columnas × 5 hijos (Child1-Child5) desde columnas AI-EI del Excel
        /// </summary>
        private List<ChildModel3DConfig> LoadChildrenForModel(IXLWorksheet sheet, int row, string parentName)
        {
            var children = new List<ChildModel3DConfig>();
            
            // Child1: AI-BC (columnas 35-55)
            // Child2: BD-BX (columnas 56-76)
            // Child3: BY-CS (columnas 77-97)
            // Child4: CT-DN (columnas 98-118)
            // Child5: DO-EI (columnas 119-139)
            
            var childColumns = new[]
            {
                ("Child1", 35),  // AI = columna 35
                ("Child2", 56),  // BD = columna 56
                ("Child3", 77),  // BY = columna 77
                ("Child4", 98),  // CT = columna 98
                ("Child5", 119)  // DO = columna 119
            };
            
            foreach (var (childLabel, startCol) in childColumns)
            {
                // Leer Name (columna 0)
                var name = sheet.Cell(row, startCol).GetString()?.Trim();
                
                // Si no hay nombre, este hijo no está definido
                if (string.IsNullOrWhiteSpace(name))
                {
                    _logger.LogDebug("  ⏭️ {Label} vacío para modelo {Parent} (fila {Row})", childLabel, parentName, row);
                    continue;
                }
                
                var child = new ChildModel3DConfig
                {
                    Name = name,
                    ParentName = sheet.Cell(row, startCol + 1).GetString()?.Trim() ?? string.Empty,
                    FileName = sheet.Cell(row, startCol + 2).GetString()?.Trim() ?? string.Empty,
                    AnimationType = sheet.Cell(row, startCol + 3).GetString()?.Trim() ?? string.Empty,
                    AnimationSpeed = double.TryParse(sheet.Cell(row, startCol + 4).GetString(), out var speed) ? speed : 1.0,
                    AnimateOnlyWhenOn = sheet.Cell(row, startCol + 5).GetString()?.Trim().ToLower() != "false",
                    PlcVariable = sheet.Cell(row, startCol + 6).GetString()?.Trim() ?? string.Empty,
                    Axis = sheet.Cell(row, startCol + 7).GetString()?.Trim() ?? "Y",
                    MinValue = double.TryParse(sheet.Cell(row, startCol + 8).GetString(), out var min) ? min : 0.0,
                    MaxValue = double.TryParse(sheet.Cell(row, startCol + 9).GetString(), out var max) ? max : 1000.0,
                    ScaleFactor = double.TryParse(sheet.Cell(row, startCol + 10).GetString(), out var scale) ? scale : 0.1,
                    ScaleX = double.TryParse(sheet.Cell(row, startCol + 11).GetString(), out var sx) ? (double?)sx : null,
                    ScaleY = double.TryParse(sheet.Cell(row, startCol + 12).GetString(), out var sy) ? (double?)sy : null,
                    ScaleZ = double.TryParse(sheet.Cell(row, startCol + 13).GetString(), out var sz) ? (double?)sz : null,
                    ColorOn = sheet.Cell(row, startCol + 14).GetString()?.Trim() ?? string.Empty,
                    ColorOff = sheet.Cell(row, startCol + 15).GetString()?.Trim() ?? string.Empty,
                    ColorDisabled = sheet.Cell(row, startCol + 16).GetString()?.Trim() ?? string.Empty,
                    ColorAlarm = sheet.Cell(row, startCol + 17).GetString()?.Trim() ?? string.Empty,
                    OffsetX = double.TryParse(sheet.Cell(row, startCol + 18).GetString(), out var ox) ? ox : 0.0,
                    OffsetY = double.TryParse(sheet.Cell(row, startCol + 19).GetString(), out var oy) ? oy : 0.0,
                    OffsetZ = double.TryParse(sheet.Cell(row, startCol + 20).GetString(), out var oz) ? oz : 0.0
                };
                
                children.Add(child);
                _logger.LogInformation("  ✅ {Label} cargado: {Name} (parent: {Parent}, file: {File}, anim: {AnimType}, plc: {Plc})", 
                    childLabel, child.Name, child.ParentName, child.FileName, child.AnimationType, child.PlcVariable);
            }
            
            return children;
        }

        #region Variable Views Mapping

        /// <summary>
        /// Caché para Variable Views mappings por archivo Excel
        /// </summary>
        private readonly Dictionary<string, (List<VariableViewMapping> Mappings, DateTime Timestamp)> _variableViewsCache = new();

        /// <summary>
        /// Carga los mappings de Variable_Views desde la hoja del Excel.
        /// Define qué variables se leen en cada vista del frontend.
        /// </summary>
        public async Task<List<VariableViewMapping>> LoadVariableViewsAsync(string filePath)
        {
            var fullPath = Path.IsPathFullyQualified(filePath) ? filePath : Path.Combine(_configFolder, filePath);
            var cacheKey = fullPath.ToLowerInvariant();

            // Verificar caché
            lock (_cacheLock)
            {
                if (_variableViewsCache.TryGetValue(cacheKey, out var cached))
                {
                    var cacheAge = DateTime.Now - cached.Timestamp;
                    if (cacheAge < _cacheExpiration)
                    {
                        _logger.LogDebug("📦 Usando Variable_Views desde CACHÉ ({Count} mappings)", cached.Mappings.Count);
                        return cached.Mappings;
                    }
                }
            }

            try
            {
                if (!File.Exists(fullPath))
                {
                    _logger.LogWarning("Excel file not found: {Path}. Variable_Views no disponible.", fullPath);
                    return new List<VariableViewMapping>();
                }

                // 🔄 Usar método con reintentos para manejar bloqueos temporales de Excel
                using var stream = OpenExcelFileWithRetry(fullPath);
                using var package = new XLWorkbook(stream);
                
                var mappings = await LoadVariableViewsFromSheetAsync(package);

                // Guardar en caché
                lock (_cacheLock)
                {
                    _variableViewsCache[cacheKey] = (mappings, DateTime.Now);
                }

                _logger.LogInformation("✅ Cargados {Count} mappings de Variable_Views desde Excel", mappings.Count);
                return mappings;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error cargando Variable_Views: {Message}", ex.Message);
                return new List<VariableViewMapping>();
            }
        }

        /// <summary>
        /// Lee la hoja Variable_Views del Excel y compila los patrones regex
        /// </summary>
        private async Task<List<VariableViewMapping>> LoadVariableViewsFromSheetAsync(XLWorkbook package)
        {
            var mappings = new List<VariableViewMapping>();
            var sheet = FindWorksheet(package, "Variable_Views");

            if (sheet == null)
            {
                _logger.LogWarning("⚠️ Hoja 'Variable_Views' no encontrada en Excel. Todas las variables serán GLOBAL.");
                return mappings;
            }

            // Leer desde fila 2 (fila 1 = encabezados)
            int row = 2;
            while (!string.IsNullOrWhiteSpace(sheet.Cell($"A{row}").GetString()))
            {
                var pattern = sheet.Cell($"A{row}").GetString()?.Trim();
                var viewsText = sheet.Cell($"B{row}").GetString()?.Trim();
                var description = sheet.Cell($"C{row}").GetString()?.Trim();

                if (!string.IsNullOrEmpty(pattern) && !string.IsNullOrEmpty(viewsText))
                {
                    // Parsear vistas (separadas por coma) - usar AllViewsIncludingAdditional para incluir MODEL_DETAIL, SCREEN_PANEL
                    var views = viewsText.Split(',', StringSplitOptions.RemoveEmptyEntries)
                        .Select(v => v.Trim().ToUpper())
                        .Where(v => PlcViewIds.AllViewsIncludingAdditional.Contains(v))
                        .ToList();

                    if (views.Count > 0)
                    {
                        var mapping = new VariableViewMapping
                        {
                            VariablePattern = pattern,
                            Views = views,
                            Description = description,
                            CompiledPattern = CompileWildcardPattern(pattern)
                        };
                        mappings.Add(mapping);
                        _logger.LogDebug("📋 Variable mapping: {Pattern} → [{Views}]", pattern, string.Join(", ", views));
                    }
                    else
                    {
                        _logger.LogWarning("⚠️ Fila {Row}: vistas inválidas '{ViewsText}'", row, viewsText);
                    }
                }
                row++;
            }

            // Ordenar por especificidad (más específicos primero)
            mappings = mappings.OrderByDescending(m => m.Specificity).ToList();

            // Log detallado de los mappings cargados
            _logger.LogInformation("════════════════════════════════════════════════════════════════════");
            _logger.LogInformation("📊 Variable_Views: {Count} mappings cargados desde Excel", mappings.Count);
            _logger.LogInformation("────────────────────────────────────────────────────────────────────");
            foreach (var m in mappings)
            {
                var example = GetPatternMatchExample(m.VariablePattern);
                _logger.LogInformation("   📋 '{Pattern}' → [{Views}]", m.VariablePattern, string.Join(", ", m.Views));
                _logger.LogInformation("      Coincidiría con: {Example}", example);
            }
            _logger.LogInformation("════════════════════════════════════════════════════════════════════");
            
            return await Task.FromResult(mappings);
        }

        /// <summary>
        /// Genera un ejemplo de qué coincidiría con un patrón dado
        /// </summary>
        private string GetPatternMatchExample(string pattern)
        {
            // Reemplazar * con ejemplos concretos para ayudar a entender
            if (pattern.EndsWith("[*]"))
            {
                // st_XXX[*] → "st_XXX[1]", "st_XXX[2]", etc.
                var baseName = pattern.Substring(0, pattern.Length - 3);
                return $"'{baseName}[1]', '{baseName}[2]', etc.";
            }
            else if (pattern.EndsWith(".*"))
            {
                // st_XXX.* → "st_XXX.propiedad", "st_XXX.otra[1]", etc.
                var baseName = pattern.Substring(0, pattern.Length - 2);
                return $"'{baseName}.cualquier_propiedad', '{baseName}.i_State[1]', etc.";
            }
            else if (pattern.EndsWith("*"))
            {
                // st_XXX* → "st_XXX", "st_XXX[1]", "st_XXX.algo", etc.
                var baseName = pattern.Substring(0, pattern.Length - 1);
                return $"'{baseName}', '{baseName}[1]', '{baseName}.algo', etc.";
            }
            else if (!pattern.Contains("*"))
            {
                // Patrón exacto
                return $"SOLO '{pattern}' (match exacto)";
            }
            else
            {
                return $"Variables que coincidan con el patrón";
            }
        }

        /// <summary>
        /// Convierte un patrón con wildcards (*) a una expresión regular
        /// </summary>
        private System.Text.RegularExpressions.Regex CompileWildcardPattern(string pattern)
        {
            // Escapar caracteres especiales de regex excepto *
            var regexPattern = System.Text.RegularExpressions.Regex.Escape(pattern)
                .Replace(@"\*", ".*")  // * → .*
                .Replace(@"\?", ".");  // ? → . (opcional, si quieres soportar ?)

            return new System.Text.RegularExpressions.Regex(
                $"^{regexPattern}$",
                System.Text.RegularExpressions.RegexOptions.Compiled | 
                System.Text.RegularExpressions.RegexOptions.IgnoreCase
            );
        }

        /// <summary>
        /// Determina a qué vistas pertenece una variable según los mappings.
        /// Si no hay match, devuelve GLOBAL (comportamiento seguro por defecto).
        /// </summary>
        public List<string> GetViewsForVariable(string variableName, List<VariableViewMapping> mappings)
        {
            return GetViewsForVariable(variableName, mappings, out _);
        }

        /// <summary>
        /// Determina a qué vistas pertenece una variable según los mappings.
        /// Si no hay match, devuelve GLOBAL (comportamiento seguro por defecto).
        /// 
        /// LÓGICA DE MATCHING:
        /// 1. Busca TODOS los patrones que coinciden (exactos y wildcards)
        /// 2. Prioriza patrones EXACTOS sobre wildcards
        /// 3. Si hay un patrón exacto, usa sus vistas
        /// 4. Si solo hay wildcards, usa el más específico (más caracteres antes del *)
        /// 5. Importante: patrones exactos con GLOBAL tienen prioridad absoluta
        /// </summary>
        private List<string> GetViewsForVariable(string variableName, List<VariableViewMapping> mappings, out bool hadMatch, out string matchedPattern)
        {
            hadMatch = false;
            matchedPattern = string.Empty;
            
            if (mappings == null || mappings.Count == 0)
            {
                return new List<string> { PlcViewIds.GLOBAL };
            }
            
            // Recopilar TODOS los matches
            var allMatches = new List<(VariableViewMapping Mapping, bool IsExact)>();
            
            foreach (var mapping in mappings)
            {
                if (mapping.CompiledPattern?.IsMatch(variableName) == true)
                {
                    var isExact = mapping.IsExactMatch;
                    allMatches.Add((mapping, isExact));
                }
            }
            
            if (allMatches.Count == 0)
            {
                // Sin match = GLOBAL (siempre se lee)
                return new List<string> { PlcViewIds.GLOBAL };
            }
            
            hadMatch = true;
            
            // Buscar si hay un patrón EXACTO que coincida
            var exactMatches = allMatches.Where(m => m.IsExact).ToList();
            if (exactMatches.Count > 0)
            {
                // Usar el patrón exacto (debería haber solo uno)
                var exactMatch = exactMatches.First();
                matchedPattern = exactMatch.Mapping.VariablePattern;
                return exactMatch.Mapping.Views;
            }
            
            // Solo tenemos wildcards - usar el más específico
            // (el primero ya que están ordenados por especificidad)
            var wildcardMatches = allMatches.Where(m => !m.IsExact)
                .OrderByDescending(m => m.Mapping.Specificity)
                .ToList();
            
            if (wildcardMatches.Count > 0)
            {
                var bestMatch = wildcardMatches.First();
                matchedPattern = bestMatch.Mapping.VariablePattern;
                
                // Si el mejor wildcard no incluye GLOBAL, verificar si algún otro wildcard más general sí lo tiene
                // Esto permite: st_TrainRecipe[1].i_lineRecipeNumber=GLOBAL,TRAIN (exacto) + st_TrainRecipe*=TRAIN (wildcard)
                // Donde el exacto añade GLOBAL pero el wildcard general lo quita
                
                // Combinar vistas de todos los wildcards que coinciden (union)
                var combinedViews = new HashSet<string>(bestMatch.Mapping.Views);
                
                // Buscar si hay algún wildcard más específico que incluya GLOBAL
                foreach (var wm in wildcardMatches.Skip(1))
                {
                    if (wm.Mapping.Views.Contains(PlcViewIds.GLOBAL))
                    {
                        combinedViews.Add(PlcViewIds.GLOBAL);
                        _logger.LogDebug("🔀 '{Variable}': wildcard '{Pattern}' añade GLOBAL desde '{OtherPattern}'",
                            variableName, bestMatch.Mapping.VariablePattern, wm.Mapping.VariablePattern);
                    }
                }
                
                return combinedViews.ToList();
            }
            
            // Fallback
            return new List<string> { PlcViewIds.GLOBAL };
        }
        
        // Overload para mantener compatibilidad
        private List<string> GetViewsForVariable(string variableName, List<VariableViewMapping> mappings, out bool hadMatch)
        {
            return GetViewsForVariable(variableName, mappings, out hadMatch, out _);
        }

        /// <summary>
        /// Sugiere un patrón correcto para una variable que no tiene match.
        /// Ayuda a los usuarios a corregir el Excel.
        /// </summary>
        private string SuggestPatternForVariable(string variableName)
        {
            // Extraer el prefijo de la estructura (ej: "MAIN.fbMachine.st_MainForm")
            // y sugerir agregar ".*" o "*" al final
            
            // Buscar el último componente que parece ser una estructura
            var parts = variableName.Split('.');
            if (parts.Length < 2) return string.Empty;

            // Caso: MAIN.fbMachine.st_MainForm.i_StateGantry[1]
            // Sugerir: MAIN.fbMachine.st_MainForm.*
            
            // Buscar el patrón "st_" que indica estructura
            for (int i = parts.Length - 1; i >= 0; i--)
            {
                if (parts[i].StartsWith("st_", StringComparison.OrdinalIgnoreCase))
                {
                    // Si tiene algo después (propiedad o índice), sugerir wildcard
                    if (i < parts.Length - 1)
                    {
                        var basePath = string.Join(".", parts.Take(i + 1));
                        return $"{basePath}.*";
                    }
                    else if (parts[i].Contains('['))
                    {
                        // st_XXX[1] → st_XXX*
                        var baseStruct = parts[i].Substring(0, parts[i].IndexOf('['));
                        var basePath = string.Join(".", parts.Take(i)) + "." + baseStruct;
                        return $"{basePath}*";
                    }
                }
            }

            // Fallback: sugerir el prefijo con wildcard
            if (parts.Length >= 3)
            {
                return string.Join(".", parts.Take(3)) + "*";
            }

            return string.Empty;
        }

        /// <summary>
        /// Filtra una lista de variables para obtener solo las que deben leerse en la vista actual.
        /// Siempre incluye las variables GLOBAL.
        /// </summary>
        public List<string> FilterVariablesForView(
            IEnumerable<string> allVariables, 
            string currentView, 
            List<VariableViewMapping> mappings)
        {
            var targetView = PlcViewIds.FromFrontendView(currentView);
            var result = new List<string>();
            var excluded = new List<string>();
            var globalByDefault = new List<string>(); // Variables sin match (tratadas como GLOBAL)
            var matchedByPattern = new Dictionary<string, List<string>>(); // Patrón → variables que coinciden

            _logger.LogInformation("🔍 FilterVariablesForView: vista={View} → targetView={Target}, {MappingCount} mappings, {VarCount} variables",
                currentView, targetView, mappings?.Count ?? 0, allVariables.Count());

            foreach (var varName in allVariables)
            {
                var views = GetViewsForVariable(varName, mappings, out bool hadMatch, out string matchedPattern);
                
                // Registrar qué patrón coincidió
                if (hadMatch)
                {
                    if (!matchedByPattern.ContainsKey(matchedPattern))
                        matchedByPattern[matchedPattern] = new List<string>();
                    matchedByPattern[matchedPattern].Add(varName);
                }
                
                // Incluir si es GLOBAL o pertenece a la vista actual
                if (views.Contains(PlcViewIds.GLOBAL) || views.Contains(targetView))
                {
                    result.Add(varName);
                    if (!hadMatch)
                    {
                        globalByDefault.Add(varName);
                    }
                }
                else
                {
                    excluded.Add(varName);
                }
            }

            // SIEMPRE mostrar diagnóstico de patrones
            _logger.LogInformation("════════════════════════════════════════════════════════════════════");
            _logger.LogInformation("📊 DIAGNÓSTICO DE FILTRADO - Vista: {View}", targetView);
            _logger.LogInformation("────────────────────────────────────────────────────────────────────");
            if (matchedByPattern.Count > 0)
            {
                _logger.LogInformation("📋 Patrones que coincidieron:");
                foreach (var kvp in matchedByPattern.OrderByDescending(x => x.Value.Count))
                {
                    var mapping = mappings?.FirstOrDefault(m => m.VariablePattern == kvp.Key);
                    var viewsList = mapping != null ? string.Join(",", mapping.Views) : "?";
                    _logger.LogInformation("   - '{Pattern}' → [{Views}] = {Count} variables", 
                        kvp.Key, viewsList, kvp.Value.Count);
                }
            }
            
            // Log de diagnóstico DETALLADO para variables sin match
            if (globalByDefault.Count > 0)
            {
                _logger.LogWarning("────────────────────────────────────────────────────────────────────");
                _logger.LogWarning("⚠️ PROBLEMA: {Count} variables NO COINCIDEN con ningún patrón", globalByDefault.Count);
                _logger.LogWarning("   Estas variables serán tratadas como GLOBAL (se leen en TODAS las vistas)");
                _logger.LogWarning("❌ Variables sin match (primeras 10):");
                foreach (var v in globalByDefault.Take(10))
                {
                    _logger.LogWarning("   - {Variable}", v);
                    var suggested = SuggestPatternForVariable(v);
                    if (!string.IsNullOrEmpty(suggested))
                    {
                        _logger.LogWarning("     💡 Sugerencia: usar patrón '{Suggested}'", suggested);
                    }
                }
                if (globalByDefault.Count > 10)
                {
                    _logger.LogWarning("   ... y {More} variables más sin match", globalByDefault.Count - 10);
                }
            }
            _logger.LogInformation("────────────────────────────────────────────────────────────────────");
            _logger.LogInformation("📈 RESUMEN: {Active} incluidas, {Excluded} excluidas, {NoMatch} sin patrón",
                result.Count, excluded.Count, globalByDefault.Count);
            _logger.LogInformation("════════════════════════════════════════════════════════════════════");

            return result;
        }

        /// <summary>
        /// 🎯 Filtra variables para múltiples vistas activas simultáneas.
        /// Usado cuando hay vistas adicionales activas (MODEL_DETAIL, SCREEN_PANEL, etc.)
        /// junto con la vista principal.
        /// </summary>
        public List<string> FilterVariablesForMultipleViews(
            IEnumerable<string> allVariables, 
            IEnumerable<string> activeViews, 
            List<VariableViewMapping> mappings)
        {
            // Convertir nombres de vistas frontend a IDs internos
            var targetViews = activeViews
                .Where(v => !string.IsNullOrEmpty(v))
                .Select(v => PlcViewIds.FromFrontendView(v))
                .Distinct()
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            
            // Siempre incluir GLOBAL
            targetViews.Add(PlcViewIds.GLOBAL);
            
            var result = new List<string>();
            
            _logger.LogInformation("🎯 FilterVariablesForMultipleViews: vistas activas=[{Views}], {VarCount} variables totales",
                string.Join(", ", targetViews), allVariables.Count());

            foreach (var varName in allVariables)
            {
                var variableViews = GetViewsForVariable(varName, mappings, out bool hadMatch, out _);
                
                // Incluir si la variable pertenece a CUALQUIERA de las vistas activas
                // O si no tuvo match (se trata como GLOBAL)
                if (!hadMatch || variableViews.Any(v => targetViews.Contains(v)))
                {
                    result.Add(varName);
                }
            }
            
            _logger.LogInformation("📊 Filtrado múltiple: {Active}/{Total} variables activas para vistas [{Views}]",
                result.Count, allVariables.Count(), string.Join(", ", targetViews.Where(v => v != PlcViewIds.GLOBAL)));

            return result;
        }

        /// <summary>
        /// Filtra variables y devuelve advertencias para enviar al frontend vía SignalR
        /// </summary>
        public ViewFilterResult FilterVariablesForViewWithWarnings(
            IEnumerable<string> allVariables, 
            string currentView, 
            List<VariableViewMapping> mappings)
        {
            var targetView = PlcViewIds.FromFrontendView(currentView);
            var result = new ViewFilterResult();

            foreach (var varName in allVariables)
            {
                var views = GetViewsForVariable(varName, mappings, out bool hadMatch);
                
                if (views.Contains(PlcViewIds.GLOBAL) || views.Contains(targetView))
                {
                    result.ActiveVariables.Add(varName);
                    if (!hadMatch)
                    {
                        result.UnmatchedVariables.Add(varName);
                    }
                }
                else
                {
                    result.ExcludedVariables.Add(varName);
                }
            }

            // Logging (más compacto, el detallado ya está en FilterVariablesForView)
            if (result.HasWarnings)
            {
                _logger.LogWarning("⚠️ Variable_Views: {Unmatched} variables sin patrón (de {Total} total)",
                    result.UnmatchedVariables.Count, allVariables.Count());
            }

            return result;
        }

        #endregion

        #region 3D Elements Info Setting

        /// <summary>
        /// Caché para configuración de visualización de elementos 3D
        /// </summary>
        private readonly Dictionary<string, (List<ElementInfoSettingConfig> Configs, DateTime Timestamp)> _elementsInfoSettingCache = new();

        /// <summary>
        /// Carga la configuración de visualización de información en elementos 3D.
        /// Hoja: "3D_Elements_Info_Setting"
        /// Estructura: ModelName, DisplayType, ScreenPosition, ModelPosition, OffsetX, OffsetY, ModelIcon
        ///             + 5 botones (PlcVar, Desc, Icon) 
        ///             + 10 slots (Type, PlcVar, Desc, Unit, Format, Min, Max, Warning, Critical, History, TextOn, TextOff, Icon)
        /// </summary>
        public async Task<List<ElementInfoSettingConfig>> Load3DElementsInfoSettingAsync(string filePath)
        {
            var fullPath = Path.IsPathFullyQualified(filePath) ? filePath : Path.Combine(_configFolder, filePath);
            var cacheKey = fullPath.ToLowerInvariant();

            // Verificar caché
            lock (_cacheLock)
            {
                if (_elementsInfoSettingCache.TryGetValue(cacheKey, out var cached))
                {
                    var cacheAge = DateTime.Now - cached.Timestamp;
                    if (cacheAge < _cacheExpiration)
                    {
                        _logger.LogDebug("📦 Usando 3D_Elements_Info_Setting desde CACHÉ ({Count} configuraciones)", cached.Configs.Count);
                        return cached.Configs;
                    }
                }
            }

            try
            {
                if (!File.Exists(fullPath))
                {
                    _logger.LogWarning("Excel file not found: {Path}. 3D_Elements_Info_Setting no disponible.", fullPath);
                    return new List<ElementInfoSettingConfig>();
                }

                // 🔄 Usar método con reintentos para manejar bloqueos temporales de Excel
                using var stream = OpenExcelFileWithRetry(fullPath);
                using var package = new XLWorkbook(stream);
                
                var configs = await LoadElementsInfoSettingFromSheetAsync(package);

                // Guardar en caché
                lock (_cacheLock)
                {
                    _elementsInfoSettingCache[cacheKey] = (configs, DateTime.Now);
                }

                _logger.LogInformation("✅ Cargadas {Count} configuraciones de 3D_Elements_Info_Setting desde Excel", configs.Count);
                return configs;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error cargando 3D_Elements_Info_Setting: {Message}", ex.Message);
                return new List<ElementInfoSettingConfig>();
            }
        }

        /// <summary>
        /// Lee la hoja 3D_Elements_Info_Setting del Excel
        /// </summary>
        private async Task<List<ElementInfoSettingConfig>> LoadElementsInfoSettingFromSheetAsync(XLWorkbook package)
        {
            var configs = new List<ElementInfoSettingConfig>();
            var sheet = FindWorksheet(package, "3D_Elements_Info_Setting");

            if (sheet == null)
            {
                _logger.LogWarning("⚠️ Hoja '3D_Elements_Info_Setting' no encontrada en Excel. Sin configuración de info para elementos 3D.");
                return configs;
            }

            _logger.LogInformation("🎛️ Cargando configuración de info para elementos 3D...");

            // Columnas base: A-L (12 columnas)
            // Botones: M en adelante (5 botones × 3 columnas = 15 columnas)
            // Slots: AB (col 28) en adelante, 13 columnas por slot. El número de slots
            // se deduce dinámicamente de la última columna usada de la hoja.
            
            // 🔍 DEBUG: Mostrar dimensiones reales de la hoja
            int lastUsedCol = sheet.LastColumnUsed()?.ColumnNumber() ?? 0;
            _logger.LogInformation("📐 Dimensiones de hoja '3D_Elements_Info_Setting': Rows={Rows}, Cols={Cols}",
                sheet.LastRowUsed()?.RowNumber() ?? 0, lastUsedCol);

            // Slots disponibles según columnas de la hoja (redondeo hacia arriba por si el último slot está incompleto)
            int maxSlots = Math.Max(1, (lastUsedCol - 27 + 12) / 13);
            _logger.LogInformation("🎰 Capacidad de slots detectada: {MaxSlots} slots (última columna usada: {LastCol})", maxSlots, lastUsedCol);
            
            // 🔍 DEBUG: Leer directamente la celda AC2 para verificar
            var directAC2 = sheet.Cell("AC2").GetString();
            var directAC3 = sheet.Cell("AC3").GetString();
            _logger.LogInformation("📌 LECTURA DIRECTA - AC2='{AC2}', AC3='{AC3}'", directAC2, directAC3);
            
            // Leer desde fila 2 (fila 1 = encabezados)
            // ⚠️ NO usar while con columna A vacía - puede haber filas con datos en otras columnas
            int row = 2;
            int emptyRowCount = 0;
            int maxRows = sheet.LastRowUsed()?.RowNumber() ?? 100;
            
            while (row <= maxRows && emptyRowCount < 5)
            {
                try
                {
                    // Leer nombre del modelo desde columna A
                    var modelName = sheet.Cell($"A{row}").GetString()?.Trim() ?? string.Empty;
                    
                    // Si la fila no tiene nombre de modelo, saltar pero continuar buscando
                    if (string.IsNullOrWhiteSpace(modelName))
                    {
                        emptyRowCount++;
                        row++;
                        continue;
                    }
                    
                    // Reset contador de filas vacías al encontrar una con datos
                    emptyRowCount = 0;
                    
                    // Parsear DisplayType con posible sufijo :N para CompactSlots
                    var (displayType, compactSlots) = ElementDisplayTypeParser.ParseWithCompact(sheet.Cell($"B{row}").GetString());
                    
                    var config = new ElementInfoSettingConfig
                    {
                        ExcelRowIndex = row,
                        
                        // Columnas base (A-L)
                        ModelName = modelName,  // Ya lo leímos arriba
                        DisplayType = displayType,
                        CompactSlots = compactSlots,
                        ScreenPosition = GetCellText(sheet, $"C{row}"),
                        ModelPosition = GetCellText(sheet, $"D{row}") ?? "top",
                        OffsetX = GetCellDouble(sheet, $"E{row}"),
                        OffsetY = GetCellDouble(sheet, $"F{row}"),
                        OffsetZ = GetCellDouble(sheet, $"G{row}"),
                        ModelIcon = GetCellText(sheet, $"H{row}"),
                        LabelWidth = GetCellDoubleWithDefault(sheet, $"I{row}", 0.6),
                        LabelHeight = GetCellDoubleWithDefault(sheet, $"J{row}", 0.2),
                        LabelScale = GetCellDoubleWithDefault(sheet, $"K{row}", 1.0),
                        ShortName = GetCellText(sheet, $"L{row}")
                    };

                    // Cargar 5 controles (columnas M en adelante, 3 columnas por control)
                    // FORMATO NUEVO (3 columnas por control):
                    //   M=13: Ctrl_1_Var (Variable PLC)
                    //   N=14: Ctrl_1_Config (formato: icon|behaviorType|dataType|enableVar o solo icon.png)
                    //   O=15: Ctrl_1_Text (Descripción)
                    // COMPATIBILIDAD: Si Config contiene solo nombre de archivo (sin |), se trata como icono simple
                    int buttonCol = 13; // Columna M
                    for (int btn = 1; btn <= 5; btn++)
                    {
                        var plcVariable = GetCellText(sheet, row, buttonCol);
                        var configString = GetCellText(sheet, row, buttonCol + 1);
                        var description = GetCellText(sheet, row, buttonCol + 2);
                        
                        // Parsear formato compuesto: icon|behaviorType|dataType|enableVar
                        // Si no contiene |, se trata como icono simple (formato antiguo compatible)
                        var (icon, buttonType, dataType, enableVar) = ControlConfigParser.Parse(configString);
                        
                        var button = new InfoSettingButton
                        {
                            Index = btn,
                            PlcVariable = plcVariable,
                            Description = description,
                            Icon = icon,
                            ButtonType = buttonType,
                            DataType = dataType,
                            EnableVariable = enableVar
                        };
                        
                        if (button.IsConfigured)
                        {
                            config.Buttons.Add(button);
                            // 🔍 DEBUG: Log del botón parseado
                            _logger.LogInformation("   🔘 Botón {Btn} parseado: PlcVar={PlcVar}, Type={Type}, DataType={DataType}, Config='{Config}'",
                                btn, plcVariable, buttonType, dataType, configString);
                        }
                        
                        buttonCol += 3; // 3 columnas por control (mantiene compatibilidad M-AA)
                    }

                    // Cargar slots dinámicamente (columnas AB en adelante, 13 columnas por slot)
                    // AB=28: Slot_1_Type, AC=29: Slot_1_PlcVar, etc.
                    // maxSlots se calcula arriba según la última columna usada de la hoja
                    int slotCol = 28; // Columna AB
                    
                    for (int slot = 1; slot <= maxSlots; slot++)
                    {
                        var slotTypeText = GetCellText(sheet, row, slotCol);
                        var plcVar = GetCellText(sheet, row, slotCol + 1);
                        
                        // 🔍 DEBUG: Mostrar qué hay en las columnas del slot
                        if (!string.IsNullOrWhiteSpace(plcVar) || !string.IsNullOrWhiteSpace(slotTypeText))
                        {
                            _logger.LogInformation("   🔍 Row {Row}, Slot {Slot}: Type='{Type}' (col {TypeCol}), PlcVar='{PlcVar}' (col {VarCol})", 
                                row, slot, slotTypeText, slotCol, plcVar, slotCol + 1);
                        }
                        
                        // Slot sin variable PLC nunca es configurable: saltar sin leer las 11 columnas restantes
                        if (string.IsNullOrWhiteSpace(plcVar))
                        {
                            slotCol += 13;
                            continue;
                        }
                        
                        var slotConfig = new InfoSettingSlot
                        {
                            Index = slot,
                            Type = SlotDisplayTypeParser.Parse(slotTypeText),
                            PlcVariable = plcVar,
                            Description = GetCellText(sheet, row, slotCol + 2),
                            Unit = GetCellText(sheet, row, slotCol + 3),
                            Format = GetCellText(sheet, row, slotCol + 4),
                            Min = GetCellNullableDouble(sheet, row, slotCol + 5),
                            Max = GetCellNullableDouble(sheet, row, slotCol + 6),
                            WarningThreshold = GetCellNullableDouble(sheet, row, slotCol + 7),
                            CriticalThreshold = GetCellNullableDouble(sheet, row, slotCol + 8),
                            HistorySize = GetCellNullableInt(sheet, row, slotCol + 9),
                            TextOn = GetCellText(sheet, row, slotCol + 10),
                            TextOff = GetCellText(sheet, row, slotCol + 11),
                            Icon = GetCellText(sheet, row, slotCol + 12)
                        };
                        
                        if (slotConfig.IsConfigured)
                        {
                            config.Slots.Add(slotConfig);
                        }
                        
                        slotCol += 13;
                    }

                    // Solo añadir si tiene nombre de modelo válido (ya validado arriba)
                    configs.Add(config);
                    
                    // Log detallado (usando Information para debug)
                    _logger.LogInformation("   📋 {Model}: {DisplayType}, {ButtonCount} botones, {SlotCount} slots",
                        config.ModelName, config.DisplayType, config.Buttons.Count, config.Slots.Count);
                    
                    // Si no hay slots ni botones, es normal para ciertos displayType (attached-label, etc.)
                    if (config.Slots.Count == 0 && config.Buttons.Count == 0)
                    {
                        _logger.LogDebug("   ℹ️ {Model}: Sin botones ni slots configurados (displayType: {DisplayType})", config.ModelName, config.DisplayType);
                    }
                    
                    // Listar variables PLC para integración con Variable_Views
                    var plcVars = config.GetAllPlcVariables();
                    if (plcVars.Count > 0)
                    {
                        _logger.LogDebug("      Variables PLC: [{Variables}]", string.Join(", ", plcVars));
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogWarning("⚠️ Error parseando fila {Row} de 3D_Elements_Info_Setting: {Error}", row, ex.Message);
                }
                
                row++;
            }

            // 🏷️ Cargar categorías desde hoja 3D_Models y asignar a cada config
            var modelCategories = LoadModelCategoriesFromSheet(package);
            foreach (var config in configs)
            {
                if (modelCategories.TryGetValue(config.ModelName, out var category))
                {
                    config.Category = category;
                }
                else
                {
                    // Si no se encuentra, asignar categoría por defecto
                    config.Category = "Other";
                }
            }

            // Resumen
            _logger.LogInformation("════════════════════════════════════════════════════════════════════");
            _logger.LogInformation("📊 3D_Elements_Info_Setting: {Count} elementos configurados", configs.Count);
            _logger.LogInformation("────────────────────────────────────────────────────────────────────");
            
            var byDisplayType = configs.GroupBy(c => c.DisplayType);
            foreach (var group in byDisplayType)
            {
                _logger.LogInformation("   {DisplayType}: {Count} elementos", group.Key, group.Count());
            }
            
            // Resumen por categoría
            var byCategory = configs.GroupBy(c => c.Category ?? "Other");
            _logger.LogInformation("   Por categoría:");
            foreach (var group in byCategory.OrderBy(g => g.Key))
            {
                _logger.LogInformation("      {Category}: {Count} elementos", group.Key, group.Count());
            }
            
            var totalButtons = configs.Sum(c => c.Buttons.Count);
            var totalSlots = configs.Sum(c => c.Slots.Count);
            var totalVars = configs.SelectMany(c => c.GetAllPlcVariables()).Distinct().Count();
            
            _logger.LogInformation("────────────────────────────────────────────────────────────────────");
            _logger.LogInformation("   Total botones: {Buttons}, Total slots: {Slots}, Variables únicas: {Vars}", 
                totalButtons, totalSlots, totalVars);
            _logger.LogInformation("════════════════════════════════════════════════════════════════════");
            
            return await Task.FromResult(configs);
        }

        /// <summary>
        /// Carga un diccionario de ModelName -> Category desde la hoja 3D_Models o 3D Elements
        /// </summary>
        private Dictionary<string, string> LoadModelCategoriesFromSheet(XLWorkbook package)
        {
            var categories = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            
            // Buscar en hoja "3D Elements" - Columna B = ModelName, Columna Y = Category
            var sheet = FindWorksheet(package, "3D Elements");
            if (sheet != null)
            {
                int row = 2;
                int emptyCount = 0;
                int maxRows = sheet.LastRowUsed()?.RowNumber() ?? 500;
                
                while (row <= maxRows && emptyCount < 10)
                {
                    var modelName = sheet.Cell($"B{row}").GetString()?.Trim(); // Columna B = nombre del modelo
                    var category = sheet.Cell($"Y{row}").GetString()?.Trim();  // Columna Y = categoría
                    
                    if (string.IsNullOrWhiteSpace(modelName))
                    {
                        emptyCount++;
                        row++;
                        continue;
                    }
                    
                    emptyCount = 0;
                    categories[modelName] = string.IsNullOrWhiteSpace(category) ? "Other" : category;
                    _logger.LogDebug("🏷️ Modelo '{Model}' -> Categoría '{Category}'", modelName, categories[modelName]);
                    row++;
                }
                _logger.LogInformation("🏷️ Cargadas {Count} categorías desde hoja '3D Elements' (columna Y)", categories.Count);
                return categories;
            }
            
            _logger.LogWarning("⚠️ Hoja '3D Elements' no encontrada. Las categorías no estarán disponibles.");
            return categories;
        }

        // Helpers para lectura de celdas por índice de columna
        private string? GetCellText(IXLWorksheet sheet, int row, int col)
        {
            var text = sheet.Cell(row, col).GetString()?.Trim();
            return string.IsNullOrWhiteSpace(text) ? null : text;
        }

        private string? GetCellText(IXLWorksheet sheet, string address)
        {
            var text = sheet.Cell(address).GetString()?.Trim();
            return string.IsNullOrWhiteSpace(text) ? null : text;
        }

        private int GetDecimalPlaces(IXLCell cell)
        {
            var text = cell.GetString().Trim();
            if (string.IsNullOrEmpty(text) || text.Equals("null", StringComparison.OrdinalIgnoreCase))
                return 0;

            if (text == "#0")
            {
                _logger.LogWarning("Legacy decimal format #0 in {Sheet}!{Cell}: using 0 decimal places. Replace the cell content with the number 0.",
                    cell.Worksheet.Name, cell.Address);
                return 0;
            }

            if (int.TryParse(text, out var places) && places >= 0 && places <= 100)
                return places;

            _logger.LogError("Invalid decimal count in {Sheet}!{Cell}: {Value}. Expected an integer from 0 to 100.",
                cell.Worksheet.Name, cell.Address, text);
            throw new FormatException($"Invalid decimal count in {cell.Worksheet.Name}!{cell.Address}: '{text}'. Expected 0-100.");
        }

        private double GetCellDouble(IXLWorksheet sheet, string address)
        {
            var cell = sheet.Cell(address);
            if (cell.IsEmpty()) return 0;
            // Solo confiar en TryGetValue<double> si la celda es realmente numérica.
            // En celdas de TEXTO usa la cultura del hilo y puede malinterpretar el
            // separador decimal (ej: "5,5" o "5.5" → 55). Para texto, parsear el string.
            if (cell.DataType == XLDataType.Number && cell.TryGetValue<double>(out var d)) return d;
            var text = cell.GetString()?.Trim().Replace(",", ".");
            if (double.TryParse(text, 
                System.Globalization.NumberStyles.Any, 
                System.Globalization.CultureInfo.InvariantCulture, out var result))
            {
                return result;
            }
            return 0;
        }

        private double GetCellDoubleWithDefault(IXLWorksheet sheet, string address, double defaultValue)
        {
            var cell = sheet.Cell(address);
            if (cell.IsEmpty()) return defaultValue;
            // Solo confiar en TryGetValue<double> si la celda es realmente numérica.
            // En celdas de TEXTO usa la cultura del hilo y puede malinterpretar el
            // separador decimal (ej: "5,5" o "5.5" → 55). Para texto, parsear el string.
            if (cell.DataType == XLDataType.Number && cell.TryGetValue<double>(out var d)) return d;
            var text = cell.GetString()?.Trim().Replace(",", ".");
            if (double.TryParse(text, 
                System.Globalization.NumberStyles.Any, 
                System.Globalization.CultureInfo.InvariantCulture, out var result))
            {
                return result;
            }
            return defaultValue;
        }

        private double? GetCellNullableDouble(IXLWorksheet sheet, int row, int col)
        {
            var cell = sheet.Cell(row, col);
            if (cell.IsEmpty()) return null;
            // Solo confiar en TryGetValue<double> si la celda es realmente numérica.
            // En celdas de TEXTO usa la cultura del hilo y puede malinterpretar el
            // separador decimal (ej: "5,5" o "5.5" → 55). Para texto, parsear el string.
            if (cell.DataType == XLDataType.Number && cell.TryGetValue<double>(out var d)) return d;
            var text = cell.GetString()?.Trim().Replace(",", ".");
            if (double.TryParse(text, 
                System.Globalization.NumberStyles.Any, 
                System.Globalization.CultureInfo.InvariantCulture, out var result))
            {
                return result;
            }
            return null;
        }

        private int? GetCellNullableInt(IXLWorksheet sheet, int row, int col)
        {
            var cell = sheet.Cell(row, col);
            if (cell.IsEmpty()) return null;
            if (cell.TryGetValue<double>(out var d)) return (int)d;
            if (int.TryParse(cell.GetString(), out var result))
            {
                return result;
            }
            return null;
        }

        #endregion
        
        #region ⚡ Semiautomatic Mode
        
        /// <summary>
        /// Carga la configuración del modo semiautomático desde la hoja "Semiautomatic_Mode"
        /// Columnas: A=MainVar(solo A2), B=Descripción, C=Variable PLC, D=Modo Visibilidad (0/1/2)
        /// </summary>
        public async Task<SemiautomaticConfiguration> LoadSemiautomaticConfigAsync(string filePath)
        {
            var fullPath = Path.IsPathFullyQualified(filePath) ? filePath : Path.Combine(_configFolder, filePath);
            
            try
            {
                if (!File.Exists(fullPath))
                {
                    _logger.LogWarning("Excel file not found: {Path}. Semiautomatic_Mode no disponible.", fullPath);
                    return new SemiautomaticConfiguration();
                }

                // 🔄 Usar método con reintentos para manejar bloqueos temporales de Excel
                using var stream = OpenExcelFileWithRetry(fullPath);
                using var package = new XLWorkbook(stream);
                
                var sheet = FindWorksheet(package, "Semiautomatic_Mode");
                
                if (sheet == null)
                {
                    _logger.LogWarning("⚠️ Hoja 'Semiautomatic_Mode' no encontrada en Excel.");
                    
                    // En desarrollo, devolver datos de prueba
                    if (_environment.IsDevelopment())
                    {
                        _logger.LogInformation("🔧 [DEV] Usando datos de prueba para Semiautomatic_Mode");
                        return new SemiautomaticConfiguration
                        {
                            MainPlcVariable = "GVL.bSemiMode",
                            Elements = new List<SemiautomaticElement>
                            {
                                new SemiautomaticElement { Description = "Bomba Test 1", PlcVariable = "GVL.bPump1", VisibilityMode = 1 },
                                new SemiautomaticElement { Description = "Bomba Test 2", PlcVariable = "GVL.bPump2", VisibilityMode = 1 },
                                new SemiautomaticElement { Description = "Motor Solo Semi", PlcVariable = "GVL.bMotor1", VisibilityMode = 2 }
                            }
                        };
                    }
                    
                    return new SemiautomaticConfiguration();
                }

                _logger.LogInformation("⚡ Cargando configuración de Modo Semiautomático...");

                var config = new SemiautomaticConfiguration();
                
                // A2 = Variable PLC principal para activar modo semiautomático
                config.MainPlcVariable = sheet.Cell("A2").GetString()?.Trim() ?? string.Empty;
                
                if (string.IsNullOrWhiteSpace(config.MainPlcVariable))
                {
                    _logger.LogWarning("⚠️ Semiautomatic_Mode: No se encontró variable principal en A2");
                }
                else
                {
                    _logger.LogInformation("⚡ Variable principal semiautomático: {Var}", config.MainPlcVariable);
                }

                // Leer elementos desde fila 2 (fila 1 = encabezados)
                int row = 2;
                int emptyRowCount = 0;
                int maxRows = sheet.LastRowUsed()?.RowNumber() ?? 100;
                
                while (row <= maxRows && emptyRowCount < 5)
                {
                    try
                    {
                        var description = sheet.Cell($"B{row}").GetString()?.Trim() ?? string.Empty;
                        var plcVariable = sheet.Cell($"C{row}").GetString()?.Trim() ?? string.Empty;
                        var visibilityText = sheet.Cell($"D{row}").GetString()?.Trim() ?? "1";
                        
                        // Si no hay descripción y variable PLC, saltar
                        if (string.IsNullOrWhiteSpace(description) && string.IsNullOrWhiteSpace(plcVariable))
                        {
                            emptyRowCount++;
                            row++;
                            continue;
                        }
                        
                        // Reset contador de filas vacías
                        emptyRowCount = 0;
                        
                        // Parsear modo de visibilidad
                        int visibilityMode = 1; // Default: siempre visible
                        if (int.TryParse(visibilityText, out var parsedVis))
                        {
                            visibilityMode = Math.Max(0, Math.Min(parsedVis, 2)); // Clamp 0-2
                        }
                        
                        // Solo añadir si tiene variable PLC
                        if (!string.IsNullOrWhiteSpace(plcVariable))
                        {
                            config.Elements.Add(new SemiautomaticElement
                            {
                                Description = description,
                                PlcVariable = plcVariable,
                                VisibilityMode = visibilityMode
                            });
                            
                            _logger.LogDebug("   ⚡ Fila {Row}: '{Desc}' -> {Var} (vis:{Vis})", 
                                row, description, plcVariable, visibilityMode);
                        }
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning("⚠️ Error parseando fila {Row} de Semiautomatic_Mode: {Error}", row, ex.Message);
                    }
                    
                    row++;
                }

                _logger.LogInformation("✅ Semiautomatic_Mode: {Count} elementos cargados", config.Elements.Count);
                
                // Resumen por tipo de visibilidad
                var vis0 = config.Elements.Count(e => e.VisibilityMode == 0);
                var vis1 = config.Elements.Count(e => e.VisibilityMode == 1);
                var vis2 = config.Elements.Count(e => e.VisibilityMode == 2);
                _logger.LogInformation("   Visibilidad: 0(oculto)={V0}, 1(siempre)={V1}, 2(solo semi)={V2}", vis0, vis1, vis2);
                
                return await Task.FromResult(config);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error cargando Semiautomatic_Mode: {Message}", ex.Message);
                return new SemiautomaticConfiguration();
            }
        }
        
        #endregion
        
        /// <summary>
        /// Carga la configuración de colores por estado desde la hoja PLC_State_Colors
        /// </summary>
        public async Task<List<StateColorConfig>> LoadStateColorsAsync(string filePath)
        {
            var fullPath = Path.IsPathFullyQualified(filePath) ? filePath : Path.Combine(_configFolder, filePath);
            var cacheKey = fullPath.ToLowerInvariant(); // Normalizar para comparación
            
            // ✅ VERIFICAR CACHÉ POR ARCHIVO
            lock (_cacheLock)
            {
                if (_stateColorsCache.TryGetValue(cacheKey, out var cached))
                {
                    var cacheAge = DateTime.Now - cached.Timestamp;
                    if (cacheAge < _cacheExpiration)
                    {
                        _logger.LogInformation("📦 Usando state colors desde CACHÉ para {Path} (edad: {Age:F1}s, {Count} configs)", 
                            Path.GetFileName(fullPath), cacheAge.TotalSeconds, cached.Colors.Count);
                        _metricsService.RecordExcelLoadTime(0.1); // ✅ Cache hit = casi 0ms
                        return cached.Colors;
                    }
                    else
                    {
                        _logger.LogInformation("⏰ Caché de state colors expirado para {Path}, recargando", Path.GetFileName(fullPath));
                    }
                }
                else
                {
                    _logger.LogInformation("🔍 No hay caché de state colors para {Path}, cargando desde Excel", Path.GetFileName(fullPath));
                }
            }
            
            try
            {
                if (!File.Exists(fullPath))
                {
                    _logger.LogWarning("Excel file not found: {Path}. Returning empty state colors.", fullPath);
                    var emptyList = new List<StateColorConfig>();
                    
                    // ✅ CACHEAR LISTA VACÍA TAMBIÉN
                    lock (_cacheLock)
                    {
                        _stateColorsCache[cacheKey] = (emptyList, DateTime.Now);
                    }
                    
                    return emptyList;
                }
                
                // 🔄 Usar método con reintentos para manejar bloqueos temporales de Excel
                using (var stream = OpenExcelFileWithRetry(fullPath))
                using (var package = new XLWorkbook(stream))
                {
                    var stateColors = await LoadStateColorsFromSheetAsync(package);
                    
                    // ✅ GUARDAR EN CACHÉ POR ARCHIVO
                    lock (_cacheLock)
                    {
                        _stateColorsCache[cacheKey] = (stateColors, DateTime.Now);
                    }
                    _logger.LogDebug("💾 State colors guardados en caché para {Path} ({Count} configs)", Path.GetFileName(fullPath), stateColors.Count);
                    
                    return stateColors;
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error loading state colors from Excel: {Message}", ex.Message);
                var errorList = new List<StateColorConfig>();
                
                // ✅ CACHEAR LISTA VACÍA EN ERROR
                lock (_cacheLock)
                {
                    _stateColorsCache[cacheKey] = (errorList, DateTime.Now);
                }
                
                return errorList;
            }
        }
        
        private async Task<List<StateColorConfig>> LoadStateColorsFromSheetAsync(XLWorkbook package)
        {
            var stateColors = new List<StateColorConfig>();
            
            // Buscar hoja con colores (orden de prioridad - actualizado para nueva estructura)
            var sheet = FindWorksheet(package, "3D Elements")      // ← Nueva estructura
                     ?? FindWorksheet(package, "1) Pumps")         // ← Fallback legacy
                     ?? FindWorksheet(package, "Pumps")
                     ?? FindWorksheet(package, "PLC_State_Colors") 
                     ?? FindWorksheet(package, "PumpElements")
                     ?? FindWorksheet(package, "3D_Models")
                     ?? package.Worksheets.FirstOrDefault();
            
            if (sheet == null)
            {
                _logger.LogWarning("❌ No worksheets found in Excel file");
                return stateColors;
            }
            
            _logger.LogInformation("📊 Reading state colors from sheet: '{SheetName}'", sheet.Name);
            _logger.LogInformation("📋 Estructura: J=On(2), K=Off(1), L=Disabled(0), M=Alarm(3)");
            
            // Leer desde la fila 2 (la 1 es encabezado)
            // ESTRUCTURA REAL:
            // Columna J = Color para estado ON (2)
            // Columna K = Color para estado OFF (1)
            // Columna L = Color para estado DISABLED (0)
            // Columna M = Color para estado ALARM (3)
            int row = 2;
            int loadedCount = 0;
            int emptyRowCount = 0;
            
            _logger.LogInformation("🔍 Iniciando lectura de filas desde row 2...");
            
            while (row < 1000) // Límite de seguridad
            {
                // LEER NOMBRE COMPLETO DE LA VARIABLE DESDE COLUMNA G
                // (La columna A solo tiene el número total en A2, las demás filas A3,A4,... están vacías)
                var fullVariableName = sheet.Cell($"G{row}").GetString();
                
                _logger.LogInformation($"📋 Fila {row}: G='{fullVariableName}'");
                
                // Verificar si la columna G tiene datos (esto indica que la fila tiene configuración)
                if (string.IsNullOrWhiteSpace(fullVariableName))
                {
                    emptyRowCount++;
                    _logger.LogDebug($"⚠️ Fila {row} vacía en columna G (contador: {emptyRowCount})");
                    
                    // Si encontramos 10 filas vacías consecutivas en columna G, terminar
                    if (emptyRowCount >= 10)
                    {
                        _logger.LogInformation($"🛑 Terminando lectura: {emptyRowCount} filas vacías consecutivas en columna G");
                        break;
                    }
                    row++;
                    continue;
                }
                
                emptyRowCount = 0; // Reset contador al encontrar fila con datos en columna G
                
                try
                {
                    // Usar el nombre completo de la variable (ej: "MAIN.fbMachine.st_MainForm.i_StatePumps[1]")
                    string variablePattern = fullVariableName.Trim();
                    _logger.LogDebug("✅ Variable encontrada en fila {Row}: {Variable}", row, variablePattern);
                    
                    // Leer colores de las 4 columnas (pueden estar en diferentes formatos)
                    var colorOn = sheet.Cell($"H{row}").GetString();       // Estado 2 (On)
                    var colorOff = sheet.Cell($"I{row}").GetString();      // Estado 1 (Off)
                    var colorDisabled = sheet.Cell($"J{row}").GetString(); // Estado 0 (Disabled)
                    var colorAlarm = sheet.Cell($"K{row}").GetString();    // Estado 3 (Alarm)
                    
                    // ✅ LEER COLORES DE LOS 5 HIJOS (si existen)
                    // Child1: AW/AX/AY/AZ, Child2: BR/BS/BT/BU, Child3: CM/CN/CO/CP, Child4: DH/DI/DJ/DK, Child5: EC/ED/EE/EF
                    var child1ColorOn = sheet.Cell($"AW{row}").GetString();
                    var child1ColorOff = sheet.Cell($"AX{row}").GetString();
                    var child1ColorDisabled = sheet.Cell($"AY{row}").GetString();
                    var child1ColorAlarm = sheet.Cell($"AZ{row}").GetString();
                    
                    var child2ColorOn = sheet.Cell($"BR{row}").GetString();
                    var child2ColorOff = sheet.Cell($"BS{row}").GetString();
                    var child2ColorDisabled = sheet.Cell($"BT{row}").GetString();
                    var child2ColorAlarm = sheet.Cell($"BU{row}").GetString();
                    
                    var child3ColorOn = sheet.Cell($"CM{row}").GetString();
                    var child3ColorOff = sheet.Cell($"CN{row}").GetString();
                    var child3ColorDisabled = sheet.Cell($"CO{row}").GetString();
                    var child3ColorAlarm = sheet.Cell($"CP{row}").GetString();
                    
                    var child4ColorOn = sheet.Cell($"DH{row}").GetString();
                    var child4ColorOff = sheet.Cell($"DI{row}").GetString();
                    var child4ColorDisabled = sheet.Cell($"DJ{row}").GetString();
                    var child4ColorAlarm = sheet.Cell($"DK{row}").GetString();
                    
                    var child5ColorOn = sheet.Cell($"EC{row}").GetString();
                    var child5ColorOff = sheet.Cell($"ED{row}").GetString();
                    var child5ColorDisabled = sheet.Cell($"EE{row}").GetString();
                    var child5ColorAlarm = sheet.Cell($"EF{row}").GetString();
                    
                    // ✅ TODOS (padre + hijos) usan la MISMA variable de columna C (variablePattern)
                    // pero cada uno tiene sus propias columnas de colores
                    var colorConfigs = new[]
                    {
                        // PADRE (Parent model colors - columnas H/I/J/K)
                        new { State = 2, Name = "On", Color = colorOn, Column = "H", VariablePattern = variablePattern },
                        new { State = 1, Name = "Off", Color = colorOff, Column = "I", VariablePattern = variablePattern },
                        new { State = 0, Name = "Disabled", Color = colorDisabled, Column = "J", VariablePattern = variablePattern },
                        new { State = 3, Name = "Alarm", Color = colorAlarm, Column = "K", VariablePattern = variablePattern },
                        
                        // CHILD 1 (usa MISMA variable C, colores AW/AX/AY/AZ)
                        new { State = 2, Name = "On", Color = child1ColorOn, Column = "AW", VariablePattern = variablePattern },
                        new { State = 1, Name = "Off", Color = child1ColorOff, Column = "AX", VariablePattern = variablePattern },
                        new { State = 0, Name = "Disabled", Color = child1ColorDisabled, Column = "AY", VariablePattern = variablePattern },
                        new { State = 3, Name = "Alarm", Color = child1ColorAlarm, Column = "AZ", VariablePattern = variablePattern },
                        
                        // CHILD 2 (usa MISMA variable C, colores BR/BS/BT/BU)
                        new { State = 2, Name = "On", Color = child2ColorOn, Column = "BR", VariablePattern = variablePattern },
                        new { State = 1, Name = "Off", Color = child2ColorOff, Column = "BS", VariablePattern = variablePattern },
                        new { State = 0, Name = "Disabled", Color = child2ColorDisabled, Column = "BT", VariablePattern = variablePattern },
                        new { State = 3, Name = "Alarm", Color = child2ColorAlarm, Column = "BU", VariablePattern = variablePattern },
                        
                        // CHILD 3 (usa MISMA variable C, colores CM/CN/CO/CP)
                        new { State = 2, Name = "On", Color = child3ColorOn, Column = "CM", VariablePattern = variablePattern },
                        new { State = 1, Name = "Off", Color = child3ColorOff, Column = "CN", VariablePattern = variablePattern },
                        new { State = 0, Name = "Disabled", Color = child3ColorDisabled, Column = "CO", VariablePattern = variablePattern },
                        new { State = 3, Name = "Alarm", Color = child3ColorAlarm, Column = "CP", VariablePattern = variablePattern },
                        
                        // CHILD 4 (usa MISMA variable C, colores DH/DI/DJ/DK)
                        new { State = 2, Name = "On", Color = child4ColorOn, Column = "DH", VariablePattern = variablePattern },
                        new { State = 1, Name = "Off", Color = child4ColorOff, Column = "DI", VariablePattern = variablePattern },
                        new { State = 0, Name = "Disabled", Color = child4ColorDisabled, Column = "DJ", VariablePattern = variablePattern },
                        new { State = 3, Name = "Alarm", Color = child4ColorAlarm, Column = "DK", VariablePattern = variablePattern },
                        
                        // CHILD 5 (usa MISMA variable C, colores EC/ED/EE/EF)
                        new { State = 2, Name = "On", Color = child5ColorOn, Column = "EC", VariablePattern = variablePattern },
                        new { State = 1, Name = "Off", Color = child5ColorOff, Column = "ED", VariablePattern = variablePattern },
                        new { State = 0, Name = "Disabled", Color = child5ColorDisabled, Column = "EE", VariablePattern = variablePattern },
                        new { State = 3, Name = "Alarm", Color = child5ColorAlarm, Column = "EF", VariablePattern = variablePattern }
                    };
                    
                    foreach (var config in colorConfigs)
                    {
                        // ✅ Saltar si el color o la variable están vacíos
                        if (string.IsNullOrWhiteSpace(config.Color) || string.IsNullOrWhiteSpace(config.VariablePattern)) continue;
                        
                        // Parsear color (puede ser hex #RRGGBB o RGB separado)
                        var rgb = ParseColorValue(config.Color);
                        
                        if (rgb.HasValue)
                        {
                            var stateColor = new StateColorConfig
                            {
                                VariablePattern = config.VariablePattern,  // ✅ Usar la variable específica (padre o hijo)
                                StateValue = config.State,
                                StateName = config.Name,
                                ColorR = rgb.Value.R,
                                ColorG = rgb.Value.G,
                                ColorB = rgb.Value.B,
                                Description = $"{config.VariablePattern} - {config.Name} (Fila {row}, Col {config.Column})"
                            };
                            
                            stateColors.Add(stateColor);
                            loadedCount++;
                            _logger.LogDebug("✅ Row {Row}, Col {Col}: {Pattern} state={State}({Name}) RGB=({R},{G},{B}) Hex={Hex}", 
                                row, config.Column, stateColor.VariablePattern, config.State, config.Name,
                                rgb.Value.R, rgb.Value.G, rgb.Value.B, stateColor.ColorHex);
                        }
                        else
                        {
                            _logger.LogWarning("⚠️ No se pudo parsear color en fila {Row}, columna {Col}: '{Color}'", 
                                row, config.Column, config.Color);
                        }
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "❌ Error parsing row {Row}: {Message}", row, ex.Message);
                }
                
                row++;
            }
            
            _logger.LogInformation("✅ Loaded {Count} state color configurations from Excel (sheet: {SheetName})", 
                stateColors.Count, sheet.Name);
            
            // Mostrar resumen por estado
            var summary = stateColors.GroupBy(c => c.StateValue).Select(g => new { State = g.Key, Count = g.Count() });
            foreach (var s in summary)
            {
                var stateName = s.State switch { 0 => "Disabled", 1 => "Off", 2 => "On", 3 => "Alarm", _ => "Unknown" };
                _logger.LogInformation("   Estado {State} ({Name}): {Count} configuraciones", s.State, stateName, s.Count);
            }
            
            return await Task.FromResult(stateColors);
        }
        
        /// <summary>
        /// Parsea un valor de color desde Excel (soporta nombres CSS, hex #RRGGBB o RGB separado)
        /// </summary>
        private (int R, int G, int B)? ParseColorValue(string colorValue)
        {
            if (string.IsNullOrWhiteSpace(colorValue)) return null;
            
            colorValue = colorValue.Trim();
            
            // 1. Intentar parsear como nombre de color CSS/HTML
            var namedColor = ConvertNamedColorToRgb(colorValue);
            if (namedColor.HasValue) return namedColor;
            
            // 2. Formato hexadecimal: #RRGGBB o RRGGBB
            if (colorValue.StartsWith("#"))
            {
                colorValue = colorValue.Substring(1);
            }
            
            if (colorValue.Length == 6 && colorValue.All(c => "0123456789ABCDEFabcdef".Contains(c)))
            {
                try
                {
                    int r = Convert.ToInt32(colorValue.Substring(0, 2), 16);
                    int g = Convert.ToInt32(colorValue.Substring(2, 2), 16);
                    int b = Convert.ToInt32(colorValue.Substring(4, 2), 16);
                    return (r, g, b);
                }
                catch
                {
                    return null;
                }
            }
            
            // 3. Formato RGB separado: "255,0,0" o "255 0 0"
            var parts = colorValue.Split(new[] { ',', ' ', ';' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 3)
            {
                if (int.TryParse(parts[0], out int r) && 
                    int.TryParse(parts[1], out int g) && 
                    int.TryParse(parts[2], out int b))
                {
                    return (Math.Clamp(r, 0, 255), Math.Clamp(g, 0, 255), Math.Clamp(b, 0, 255));
                }
            }
            
            // 4. Intentar parsear como número decimal (valor RGB único para todos)
            if (int.TryParse(colorValue, out int grayValue))
            {
                grayValue = Math.Clamp(grayValue, 0, 255);
                return (grayValue, grayValue, grayValue);
            }
            
            return null;
        }
        
        /// <summary>
        /// Convierte nombres de colores CSS/HTML a valores RGB
        /// </summary>
        private (int R, int G, int B)? ConvertNamedColorToRgb(string colorName)
        {
            var colors = new Dictionary<string, (int R, int G, int B)>(StringComparer.OrdinalIgnoreCase)
            {
                { "AliceBlue", (240, 248, 255) }, { "AntiqueWhite", (250, 235, 215) }, { "Aqua", (0, 255, 255) },
                { "Aquamarine", (127, 255, 212) }, { "Azure", (240, 255, 255) }, { "Beige", (245, 245, 220) },
                { "Bisque", (255, 228, 196) }, { "Black", (0, 0, 0) }, { "BlanchedAlmond", (255, 235, 205) },
                { "Blue", (0, 0, 255) }, { "BlueViolet", (138, 43, 226) }, { "Brown", (165, 42, 42) },
                { "BurlyWood", (222, 184, 135) }, { "CadetBlue", (95, 158, 160) }, { "Chartreuse", (127, 255, 0) },
                { "Chocolate", (210, 105, 30) }, { "Coral", (255, 127, 80) }, { "CornflowerBlue", (100, 149, 237) },
                { "Cornsilk", (255, 248, 220) }, { "Crimson", (220, 20, 60) }, { "Cyan", (0, 255, 255) },
                { "DarkBlue", (0, 0, 139) }, { "DarkCyan", (0, 139, 139) }, { "DarkGoldenrod", (184, 134, 11) },
                { "DarkGray", (169, 169, 169) }, { "DarkGreen", (0, 100, 0) }, { "DarkKhaki", (189, 183, 107) },
                { "DarkMagenta", (139, 0, 139) }, { "DarkMagena", (139, 0, 139) }, { "DarkOliveGreen", (85, 107, 47) },
                { "DarkOrange", (255, 140, 0) }, { "DarkOrchid", (153, 50, 204) }, { "DarkRed", (139, 0, 0) },
                { "DarkSalmon", (233, 150, 122) }, { "DarkSeaGreen", (143, 188, 143) }, { "DarkSlateBlue", (72, 61, 139) },
                { "DarkSlateGray", (47, 79, 79) }, { "DarkTurquoise", (0, 206, 209) }, { "DarkViolet", (148, 0, 211) },
                { "DeepPink", (255, 20, 147) }, { "DeepSkyBlue", (0, 191, 255) }, { "DimGray", (105, 105, 105) },
                { "DodgerBlue", (30, 144, 255) }, { "Firebrick", (178, 34, 34) }, { "FloralWhite", (255, 250, 240) },
                { "ForestGreen", (34, 139, 34) }, { "Fuchsia", (255, 0, 255) }, { "Fuschia", (255, 0, 255) },
                { "Gainsboro", (220, 220, 220) }, { "GhostWhite", (248, 248, 255) }, { "Gold", (255, 215, 0) },
                { "Goldenrod", (218, 165, 32) }, { "Gray", (128, 128, 128) }, { "Green", (0, 128, 0) },
                { "GreenYellow", (173, 255, 47) }, { "Honeydew", (240, 255, 240) }, { "HotPink", (255, 105, 180) },
                { "IndianRed", (205, 92, 92) }, { "Indigo", (75, 0, 130) }, { "Ivory", (255, 255, 240) },
                { "Khaki", (240, 230, 140) }, { "Lavender", (230, 230, 250) }, { "LavenderBlush", (255, 240, 245) },
                { "LawnGreen", (124, 252, 0) }, { "LemonChiffon", (255, 250, 205) }, { "LightBlue", (173, 216, 230) },
                { "LightCoral", (240, 128, 128) }, { "LightCyan", (224, 255, 255) }, { "LightGoldenrodYellow", (250, 250, 210) },
                { "LightGreen", (144, 238, 144) }, { "LightGray", (211, 211, 211) }, { "LightPink", (255, 182, 193) },
                { "LightSalmon", (255, 160, 122) }, { "LightSeaGreen", (32, 178, 170) }, { "LightSkyBlue", (135, 206, 250) },
                { "LightSlateGray", (119, 136, 153) }, { "LightSteelBlue", (176, 196, 222) }, { "LightYellow", (255, 255, 224) },
                { "Lime", (0, 255, 0) }, { "LimeGreen", (50, 205, 50) }, { "Linen", (250, 240, 230) },
                { "Magenta", (255, 0, 255) }, { "Maroon", (128, 0, 0) }, { "MediumAquamarine", (102, 205, 170) },
                { "MediumBlue", (0, 0, 205) }, { "MediumOrchid", (186, 85, 211) }, { "MediumPurple", (147, 112, 219) },
                { "MediumSeaGreen", (60, 179, 113) }, { "MediumSlateBlue", (123, 104, 238) }, { "MediumSpringGreen", (0, 250, 154) },
                { "MediumTurquoise", (72, 209, 204) }, { "MediumVioletRed", (199, 21, 133) }, { "MidnightBlue", (25, 25, 112) },
                { "MintCream", (245, 255, 250) }, { "MistyRose", (255, 228, 225) }, { "Moccasin", (255, 228, 181) },
                { "NavajoWhite", (255, 222, 173) }, { "Navy", (0, 0, 128) }, { "OldLace", (253, 245, 230) },
                { "Olive", (128, 128, 0) }, { "OliveDrab", (107, 142, 35) }, { "Orange", (255, 165, 0) },
                { "OrangeRed", (255, 69, 0) }, { "Orchid", (218, 112, 214) }, { "PaleGoldenrod", (238, 232, 170) },
                { "PaleGreen", (152, 251, 152) }, { "PaleTurquoise", (175, 238, 238) }, { "PaleVioletRed", (219, 112, 147) },
                { "PapayaWhip", (255, 239, 213) }, { "PeachPuff", (255, 218, 185) }, { "Peru", (205, 133, 63) },
                { "Pink", (255, 192, 203) }, { "Plum", (221, 160, 221) }, { "PowderBlue", (176, 224, 230) },
                { "Purple", (128, 0, 128) }, { "Red", (255, 0, 0) }, { "RosyBrown", (188, 143, 143) },
                { "RoyalBlue", (65, 105, 225) }, { "SaddleBrown", (139, 69, 19) }, { "Salmon", (250, 128, 114) },
                { "SandyBrown", (244, 164, 96) }, { "SeaGreen", (46, 139, 87) }, { "Seashell", (255, 245, 238) },
                { "Sienna", (160, 82, 45) }, { "Silver", (192, 192, 192) }, { "SkyBlue", (135, 206, 235) },
                { "SlateBlue", (106, 90, 205) }, { "SlateGray", (112, 128, 144) }, { "Snow", (255, 250, 250) },
                { "SpringGreen", (0, 255, 127) }, { "SteelBlue", (70, 130, 180) }, { "Tan", (210, 180, 140) },
                { "Teal", (0, 128, 128) }, { "Thistle", (216, 191, 216) }, { "Tomato", (255, 99, 71) },
                { "Turquoise", (64, 224, 208) }, { "Violet", (238, 130, 238) }, { "Wheat", (245, 222, 179) },
                { "White", (255, 255, 255) }, { "WhiteSmoke", (245, 245, 245) }, { "Yellow", (255, 255, 0) },
                { "YellowGreen", (154, 205, 50) }
            };
            
            if (colors.TryGetValue(colorName, out var rgb))
            {
                return rgb;
            }
            
            return null;
        }

        /// <summary>
        /// Obtiene la lista de nombres de variables PLC únicas que deben ser monitoreadas
        /// desde la configuración de StateColors en el Excel
        /// </summary>
        /// <summary>
        /// 🔍 ESCANEO AUTOMÁTICO: Busca TODAS las variables PLC en TODAS las hojas del Excel.
        /// Cualquier celda que contenga "MAIN.fbMachine" se considera una variable PLC.
        /// NO requiere código específico para nuevas hojas - es completamente automático.
        /// </summary>
        public async Task<List<string>> GetMonitoredVariableNamesAsync(string filePath)
        {
            try
            {
                var fullPath = Path.IsPathFullyQualified(filePath) ? filePath : Path.Combine(_configFolder, filePath);

                if (!File.Exists(fullPath))
                {
                    _logger.LogWarning("Excel file not found: {FilePath}", fullPath);
                    return new List<string>();
                }

                // 🔄 Usar método con reintentos para manejar bloqueos temporales de Excel
                using var stream = OpenExcelFileWithRetry(fullPath);
                using (var package = new XLWorkbook(stream))
                {
                    var variableNames = new HashSet<string>(); // Usar HashSet para evitar duplicados
                    var variablesBySheet = new Dictionary<string, int>(); // Para logging
                    
                    // 🎯 Cargar SystemConfig para saber qué features están habilitadas
                    // Si una feature está deshabilitada, no leemos su hoja → no genera warnings falsos
                    var skippedSheets = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                    {
                        "Variable_Views" // Siempre excluir: contiene patrones, no variables reales
                    };
                    
                    try
                    {
                        var systemConfig = await LoadSystemConfigurationAsync(filePath);
                        if (systemConfig != null)
                        {
                            if (!systemConfig.SemiautomaticEnabled)
                            {
                                skippedSheets.Add("Semiautomatic_Mode");
                                _logger.LogInformation("   ⏭️ Semiautomatic_Mode deshabilitado en SystemConfig → hoja excluida del escaneo");
                            }
                            if (!systemConfig.FastConfigurationEnabled)
                            {
                                skippedSheets.Add("Fast_Configuration");
                                _logger.LogInformation("   ⏭️ Fast_Configuration deshabilitado en SystemConfig → hoja excluida del escaneo");
                            }
                            if (!systemConfig.WashRecipeEnabled)
                            {
                                skippedSheets.Add("WashRecipe");
                                _logger.LogInformation("   ⏭️ WashRecipe deshabilitado en SystemConfig → hoja excluida del escaneo");
                            }
                            if (!systemConfig.TrainRecipeEnabled)
                            {
                                skippedSheets.Add("TrainRecipe");
                                _logger.LogInformation("   ⏭️ TrainRecipe deshabilitado en SystemConfig → hoja excluida del escaneo");
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "   ⚠️ No se pudo cargar SystemConfig para determinar features habilitadas, escaneando todas las hojas");
                    }
                    
                    _logger.LogInformation("════════════════════════════════════════════════════════════════════");
                    _logger.LogInformation("🔍 ESCANEO AUTOMÁTICO DE VARIABLES PLC");
                    _logger.LogInformation("   Buscando 'MAIN.fbMachine' en TODAS las hojas del Excel...");
                    if (skippedSheets.Count > 1) // > 1 because Variable_Views is always there
                    {
                        _logger.LogInformation("   ⏭️ Hojas excluidas por features deshabilitadas: {Sheets}", 
                            string.Join(", ", skippedSheets.Where(s => !s.Equals("Variable_Views", StringComparison.OrdinalIgnoreCase))));
                    }
                    _logger.LogInformation("────────────────────────────────────────────────────────────────────");

                    // 🔄 Escanear TODAS las hojas del Excel (excepto las excluidas)
                    foreach (var worksheet in package.Worksheets)
                    {
                        if (worksheet.LastRowUsed() == null) continue;
                        
                        // ⚠️ EXCLUIR hojas deshabilitadas o que no contienen variables reales
                        if (skippedSheets.Contains(worksheet.Name))
                        {
                            _logger.LogDebug("   ⏭️ Saltando hoja '{SheetName}' (excluida)", worksheet.Name);
                            continue;
                        }
                        
                        int sheetVarCount = 0;
                        int rowCount = worksheet.LastRowUsed()?.RowNumber() ?? 0;
                        // ⚠️ worksheet.LastColumnUsed()?.ColumnNumber() ?? 0 puede no incluir columnas lejanas si hay vacías intermedias
                        // Usar un rango fijo amplio para asegurar que llegamos hasta AC (col 29) y más allá
                        int colCount = Math.Max(worksheet.LastColumnUsed()?.ColumnNumber() ?? 0, 200); // Al menos 200 columnas (hasta columna GR)
                        
                        _logger.LogDebug("   🔍 Escaneando hoja '{SheetName}': {Rows} filas x {Cols} columnas", 
                            worksheet.Name, rowCount, colCount);
                        
                        // Escanear todas las celdas de la hoja
                        for (int row = 1; row <= rowCount; row++)
                        {
                            for (int col = 1; col <= colCount; col++)
                            {
                                var cellValue = worksheet.Cell(row, col).GetString()?.Trim();
                                
                                // Si la celda contiene una variable PLC (empieza con MAIN.fbMachine)
                                if (!string.IsNullOrWhiteSpace(cellValue) && 
                                    cellValue.StartsWith("MAIN.fbMachine", StringComparison.OrdinalIgnoreCase))
                                {
                                    // Limpiar la variable (quitar espacios, comillas, etc.)
                                    var cleanVar = cellValue.Trim().Trim('"').Trim('\'');
                                    
                                    // ⚠️ EXCLUIR patrones con wildcards (* o ?) - son para filtrado, no variables reales
                                    if (cleanVar.Contains('*') || cleanVar.Contains('?'))
                                    {
                                        continue; // Es un patrón, no una variable
                                    }
                                    
                                    // Verificar que sea una variable válida (no contiene espacios ni caracteres raros)
                                    if (!cleanVar.Contains(' ') && !cleanVar.Contains('\n') && cleanVar.Length < 200)
                                    {
                                        if (variableNames.Add(cleanVar))
                                        {
                                            sheetVarCount++;
                                        }
                                    }
                                }
                            }
                        }
                        
                        if (sheetVarCount > 0)
                        {
                            variablesBySheet[worksheet.Name] = sheetVarCount;
                            _logger.LogInformation("   📋 {SheetName}: {Count} variables encontradas", 
                                worksheet.Name, sheetVarCount);
                        }
                    }
                    
                    // 🔔 CASO ESPECIAL: Variables de historial de alarmas (st_alarmHistPc)
                    // Por cada st_alarmPc[x] añadir automáticamente st_alarmHistPc[x]
                    var alarmVars = variableNames.Where(v => v.Contains("st_alarmPc[")).ToList();
                    int histVarsAdded = 0;
                    foreach (var alarmVar in alarmVars)
                    {
                        var histVar = alarmVar.Replace("st_alarmPc[", "st_alarmHistPc[");
                        if (variableNames.Add(histVar))
                        {
                            histVarsAdded++;
                        }
                    }
                    if (histVarsAdded > 0)
                    {
                        _logger.LogInformation("   🔔 Alarmas historial: +{Count} variables (st_alarmHistPc)", histVarsAdded);
                    }
                    
                    // 🎯 CASO ESPECIAL: Variables de 3D_Elements_Info_Setting (paneles de información 3D)
                    // Estas variables están en columnas específicas de slots y pueden no detectarse con el escaneo general
                    try
                    {
                        var infoSettingConfigs = await LoadElementsInfoSettingFromSheetAsync(package);
                        int infoVarsAdded = 0;
                        foreach (var config in infoSettingConfigs)
                        {
                            // Variables de slots
                            if (config.Slots != null)
                            {
                                foreach (var slot in config.Slots)
                                {
                                    if (!string.IsNullOrWhiteSpace(slot.PlcVariable) && 
                                        slot.PlcVariable.StartsWith("MAIN.fbMachine", StringComparison.OrdinalIgnoreCase))
                                    {
                                        if (variableNames.Add(slot.PlcVariable))
                                        {
                                            infoVarsAdded++;
                                        }
                                    }
                                }
                            }
                            // Variables de botones (si existen)
                            if (config.Buttons != null)
                            {
                                foreach (var btn in config.Buttons)
                                {
                                    // Variable principal del botón
                                    if (!string.IsNullOrWhiteSpace(btn.PlcVariable) && 
                                        btn.PlcVariable.StartsWith("MAIN.fbMachine", StringComparison.OrdinalIgnoreCase))
                                    {
                                        if (variableNames.Add(btn.PlcVariable))
                                        {
                                            infoVarsAdded++;
                                        }
                                    }
                                    // 🔑 TAMBIÉN añadir EnableVariable para monitoreo (habilita/deshabilita botón)
                                    if (!string.IsNullOrWhiteSpace(btn.EnableVariable) && 
                                        btn.EnableVariable.StartsWith("MAIN.fbMachine", StringComparison.OrdinalIgnoreCase))
                                    {
                                        if (variableNames.Add(btn.EnableVariable))
                                        {
                                            infoVarsAdded++;
                                            _logger.LogDebug("   🔑 EnableVariable añadida: {Var}", btn.EnableVariable);
                                        }
                                    }
                                }
                            }
                        }
                        if (infoVarsAdded > 0)
                        {
                            _logger.LogInformation("   🎯 3D_Elements_Info_Setting: +{Count} variables (slots/buttons)", infoVarsAdded);
                        }
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning("⚠️ Error extrayendo variables de 3D_Elements_Info_Setting: {Message}", ex.Message);
                    }
                    
                    // 📟 CASO ESPECIAL: Variables del PLC Info Panel (WSTRING)
                    // Estas variables se leen desde la hoja Plc_InfoPanel y deben monitorearse
                    try
                    {
                        var plcInfoPanelConfig = await LoadPlcInfoPanelAsync(filePath);
                        int infoPanelVarsAdded = 0;
                        foreach (var plcVar in plcInfoPanelConfig.AllVariables)
                        {
                            if (!string.IsNullOrWhiteSpace(plcVar) && 
                                plcVar.StartsWith("MAIN.fbMachine", StringComparison.OrdinalIgnoreCase))
                            {
                                if (variableNames.Add(plcVar))
                                {
                                    infoPanelVarsAdded++;
                                }
                            }
                        }
                        if (infoPanelVarsAdded > 0)
                        {
                            _logger.LogInformation("   📟 Plc_InfoPanel: +{Count} variables añadidas explícitamente", infoPanelVarsAdded);
                        }
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning("⚠️ Error extrayendo variables de Plc_InfoPanel: {Message}", ex.Message);
                    }
                    
                    // 🔔 CASO ESPECIAL: Variables de ALARMAS desde hoja "Alarms"
                    // Estas variables NO se detectan automáticamente porque la hoja tiene formato especial
                    // Necesitamos agregarlas explícitamente para que el polling las monitoree
                    try
                    {
                        var alarmConfig = await LoadAlarmsAsync(filePath);
                        int alarmVarsAdded = 0;
                        
                        // Agregar variables de Alarm
                        foreach (var alarm in alarmConfig.Alarms)
                        {
                            if (!string.IsNullOrWhiteSpace(alarm.PlcVariable))
                            {
                                if (variableNames.Add(alarm.PlcVariable))
                                {
                                    alarmVarsAdded++;
                                }
                            }
                        }
                        
                        // Agregar variables de Notification
                        foreach (var notification in alarmConfig.Notifications)
                        {
                            if (!string.IsNullOrWhiteSpace(notification.PlcVariable))
                            {
                                if (variableNames.Add(notification.PlcVariable))
                                {
                                    alarmVarsAdded++;
                                }
                            }
                        }
                        
                        // Agregar variables de Info
                        foreach (var info in alarmConfig.Infos)
                        {
                            if (!string.IsNullOrWhiteSpace(info.PlcVariable))
                            {
                                if (variableNames.Add(info.PlcVariable))
                                {
                                    alarmVarsAdded++;
                                }
                            }
                        }
                        
                        if (alarmVarsAdded > 0)
                        {
                            _logger.LogInformation("   🔔 Alarms: +{Count} variables de alarma añadidas (st_alarmPc[x].Alarm/Notification/Info)", alarmVarsAdded);
                        }
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning("⚠️ Error extrayendo variables de Alarms: {Message}", ex.Message);
                    }
                    
                    // 🔔 REGENERAR variables de historial de alarmas (st_alarmHistPc)
                    // Ahora que tenemos TODAS las variables st_alarmPc (incluyendo las de hoja Alarms),
                    // generamos las correspondientes st_alarmHistPc
                    var allAlarmVars = variableNames.Where(v => v.Contains("st_alarmPc[")).ToList();
                    int histVarsAddedFinal = 0;
                    foreach (var alarmVar in allAlarmVars)
                    {
                        var histVar = alarmVar.Replace("st_alarmPc[", "st_alarmHistPc[");
                        if (variableNames.Add(histVar))
                        {
                            histVarsAddedFinal++;
                        }
                    }
                    if (histVarsAddedFinal > 0)
                    {
                        _logger.LogInformation("   🔔 Alarmas historial: +{Count} variables (st_alarmHistPc) generadas desde st_alarmPc", histVarsAddedFinal);
                    }
                    
                    _logger.LogInformation("────────────────────────────────────────────────────────────────────");
                    _logger.LogInformation("✅ TOTAL: {Count} variables PLC únicas encontradas en {SheetCount} hojas",
                        variableNames.Count, variablesBySheet.Count);
                    _logger.LogInformation("════════════════════════════════════════════════════════════════════");

                    var variableList = variableNames.ToList();
                    return variableList;
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error obteniendo variables monitoreadas desde Excel");
                return new List<string>();
            }
        }

        /// <summary>
        /// Carga la configuración del sistema desde la hoja "System Config" del Excel
        /// </summary>
        public async Task<SystemConfiguration> LoadSystemConfigurationAsync(string filePath)
        {
            var fullPath = Path.IsPathFullyQualified(filePath) ? filePath : Path.Combine(_configFolder, filePath);
            var cacheKey = fullPath.ToLowerInvariant(); // Normalizar para comparación
            
            // ✅ VERIFICAR CACHÉ POR ARCHIVO
            lock (_cacheLock)
            {
                if (_systemConfigCache.TryGetValue(cacheKey, out var cached))
                {
                    var cacheAge = DateTime.Now - cached.Timestamp;
                    if (cacheAge < _cacheExpiration)
                    {
                        _logger.LogInformation("📦 Usando configuración del sistema desde CACHÉ para {Path} (edad: {Age:F1}s)", 
                            Path.GetFileName(fullPath), cacheAge.TotalSeconds);
                        _metricsService.RecordExcelLoadTime(0.1); // ✅ Cache hit = casi 0ms
                        return cached.Config;
                    }
                    else
                    {
                        _logger.LogInformation("⏰ Caché expirado para {Path} (edad: {Age:F1}min), recargando desde Excel", 
                            Path.GetFileName(fullPath), cacheAge.TotalMinutes);
                    }
                }
            }
            
            var stopwatch = System.Diagnostics.Stopwatch.StartNew();
            
            try
            {
                if (!File.Exists(fullPath))
                {
                    _logger.LogWarning("Excel file not found: {Path}. Returning default system configuration.", fullPath);
                    var defaultConfig = new SystemConfiguration();
                    
                    // ✅ CACHEAR CONFIG POR DEFECTO TAMBIÉN
                    lock (_cacheLock)
                    {
                        _systemConfigCache[cacheKey] = (defaultConfig, DateTime.Now);
                    }
                    
                    return defaultConfig;
                }
                
                // 🔄 Usar método con reintentos para manejar bloqueos temporales de Excel
                using (var stream = OpenExcelFileWithRetry(fullPath))
                using (var package = new XLWorkbook(stream))
                {
                    // 📊 Analizar schema y loggear (L3 + L1 si hay warnings).
                    // Solo se ejecuta si el Excel cambió desde el último análisis (caché por timestamp).
                    AnalyzeAndLogSchemaIfChanged(package, fullPath);

                    // Buscar hoja "System Config" (varios nombres posibles)
                    var sheet = FindWorksheet(package, "System Config")
                             ?? FindWorksheet(package, "SystemConfig")
                             ?? FindWorksheet(package, "Config")
                             ?? FindWorksheet(package, "Settings");
                    
                    if (sheet == null)
                    {
                        _logger.LogWarning("⚠️ No se encontró hoja 'System Config' en Excel. Usando configuración por defecto.");
                        
                        // En desarrollo, activar funcionalidades para testing
                        if (_environment.IsDevelopment())
                        {
                            _logger.LogInformation("🔧 [DEV] Activando SemiautomaticEnabled para testing");
                            return new SystemConfiguration { SemiautomaticEnabled = true };
                        }
                        
                        return new SystemConfiguration();
                    }

                    _logger.LogInformation("📊 Leyendo configuración del sistema desde hoja: '{SheetName}'", sheet.Name);

                    var config = new SystemConfiguration();

                    // Leer configuración en formato Clave-Valor
                    // Columna A = Nombre del parámetro
                    // Columna B = Valor
                    // Formato esperado:
                    // Row 1: Encabezados (Parameter | Value)
                    // Row 2+: Datos

                    int row = 2; // Empezar desde fila 2 (1 es encabezado)
                    while (row < 1000)
                    {
                        var paramName = sheet.Cell($"A{row}").GetString().Trim();
                        var paramValue = sheet.Cell($"B{row}").GetString().Trim();

                        if (string.IsNullOrWhiteSpace(paramName))
                        {
                            row++;
                            continue; // Fila vacía
                        }

                        // Mapear parámetros a propiedades de SystemConfiguration
                        switch (paramName.ToLowerInvariant())
                        {
                            // SERVICIOS
                            case "enableplcpolling":
                            case "enable_plc_polling":
                                config.EnablePlcPolling = ParseBool(paramValue, true);
                                break;
                            
                            case "plcpollinginterval":
                            case "plc_polling_interval":
                                config.PlcPollingInterval = ParseInt(paramValue, 1000);
                                break;
                            
                            case "enablesignalr":
                            case "enable_signalr":
                                config.EnableSignalR = ParseBool(paramValue, true);
                                break;
                            
                            // TWINCAT/PLC
                            case "usesimulatedplc":
                            case "use_simulated_plc":
                                config.UseSimulatedPlc = ParseBool(paramValue, true);
                                break;
                            
                            case "plcamsnetid":
                            case "plc_ams_net_id":
                                if (!string.IsNullOrWhiteSpace(paramValue))
                                    config.PlcAmsNetId = paramValue;
                                break;
                            
                            case "plcadsport":
                            case "plc_ads_port":
                                config.PlcAdsPort = ParseInt(paramValue, 851);
                                break;
                            
                            case "currentscreenplcvariable":
                            case "current_screen_plc_variable":
                            case "hmicurrentscreenvariable":
                                if (!string.IsNullOrWhiteSpace(paramValue))
                                    config.CurrentScreenPlcVariable = paramValue;
                                break;

                            case "userlogged":
                            case "user_logged":
                            case "userloggedvariable":
                            case "user_logged_variable":
                                if (!string.IsNullOrWhiteSpace(paramValue))
                                    config.UserLogged = paramValue;
                                break;
                            
                            case "countercyclelive":
                            case "counter_cycle_live":
                            case "countercyclelivevariable":
                            case "counter_cycle_live_variable":
                                if (!string.IsNullOrWhiteSpace(paramValue))
                                    config.CounterCycleLive = paramValue;
                                break;
                            
                            case "clientsidconnected":
                            case "clients_id_connected":
                            case "clientsidconnectedvariable":
                            case "clients_id_connected_variable":
                            case "connectedclientsvariable":
                            case "connected_clients_variable":
                                if (!string.IsNullOrWhiteSpace(paramValue))
                                    config.ClientsIdConnected = paramValue;
                                break;
                            
                            case "clientshostname":
                            case "clients_host_name":
                            case "clientshostnamevariable":
                            case "clients_host_name_variable":
                                if (!string.IsNullOrWhiteSpace(paramValue))
                                    config.ClientsHostName = paramValue;
                                break;
                            
                            // 📋 LOG FROM TWINCAT (PLC → Operation Log)
                            case "logfromtwincat":
                            case "log_from_twincat":
                            case "logfromtwincatplcvariable":
                            case "log_from_twincat_plc_variable":
                            case "logfromtwincat_plc_variable":
                            case "plclogvariable":
                            case "plc_log_variable":
                                if (!string.IsNullOrWhiteSpace(paramValue))
                                    config.LogFromTwincatPlcVariable = paramValue;
                                break;

                            // BASE DE DATOS SQLite
                            case "enabledatabase":
                            case "enable_database":
                                config.EnableDatabase = ParseBool(paramValue, true); // Default true para SQLite
                                break;
                            
                            case "configfolder":
                            case "config_folder":
                                if (!string.IsNullOrWhiteSpace(paramValue))
                                    config.ConfigFolder = paramValue;
                                break;
                            
                            // 🔐 GIT REPOSITORIES (Cybersecurity)
                            case "gitrepobackend":
                            case "git_repo_backend":
                                if (!string.IsNullOrWhiteSpace(paramValue))
                                    config.GitRepoBackend = paramValue;
                                break;
                            
                            case "gitrepofrontend":
                            case "git_repo_frontend":
                                if (!string.IsNullOrWhiteSpace(paramValue))
                                    config.GitRepoFrontend = paramValue;
                                break;
                            
                            case "gitrepotwincatplc":
                            case "git_repo_twincat_plc":
                                if (!string.IsNullOrWhiteSpace(paramValue))
                                    config.GitRepoTwinCatPlc = paramValue;
                                break;

                            // 🔐 MODO DE ENTORNO (EU CRA Compliance)
                            case "environmentmode":
                            case "environment_mode":
                                if (!string.IsNullOrWhiteSpace(paramValue))
                                    config.EnvironmentMode = paramValue.ToLower();
                                break;

                            // 🛡️ VULNERABILITY SCANNER (EU CRA Compliance)
                            case "vulnscan_apiurl":
                            case "vulnscanapiurl":
                                config.VulnScanApiUrl = paramValue ?? "";
                                break;
                            case "vulnscan_apitype":
                            case "vulnscanapitype":
                                config.VulnScanApiType = paramValue ?? "OSV";
                                break;
                            case "vulnscan_autoscanintervalhours":
                            case "vulnscanautoscanintervalhours":
                            case "vulnscan_intervalhours":
                            case "vulnscanintervalhours":
                                if (int.TryParse(paramValue, out var vulnInterval))
                                    config.VulnScanIntervalHours = vulnInterval;
                                break;
                            case "vulnscan_alertoncritical":
                            case "vulnscanalertoncritical":
                                config.VulnScanAlertOnCritical = paramValue?.ToLower() == "true" || paramValue == "1";
                                break;
                            case "vulnscan_apikey":
                            case "vulnscanapikey":
                                config.VulnScanApiKey = paramValue ?? "";
                                break;

                            // ═══════════════════════════════════════════════════════════════
                            // 📤 VULNERABILITY REPORT - EU CRA Art. 14
                            // ═══════════════════════════════════════════════════════════════
                            case "vulnreportenabled":
                            case "vulnreport_enabled":
                                config.VulnReportEnabled = paramValue?.ToLower() == "true" || paramValue == "1";
                                break;
                            case "vulnreportapiurl":
                            case "vulnreport_apiurl":
                            case "vulnreport_api_url":
                                config.VulnReportApiUrl = paramValue ?? "";
                                break;
                            case "vulnreportapitype":
                            case "vulnreport_apitype":
                            case "vulnreport_api_type":
                                config.VulnReportApiType = paramValue ?? "SOC_SIEM";
                                break;
                            case "vulnreportautosendoncritical":
                            case "vulnreport_autosendoncritical":
                            case "vulnreport_autosend_on_critical":
                                config.VulnReportAutoSendOnCritical = paramValue?.ToLower() == "true" || paramValue == "1";
                                break;

                            // ═══════════════════════════════════════════════════════════════
                            // 💻 IPC HARDWARE INFO - EU CRA Compliance
                            // ═══════════════════════════════════════════════════════════════
                            case "ipcinfoenabled":
                            case "ipcinfo_enabled":
                                config.IpcInfoEnabled = paramValue?.ToLower() == "true" || paramValue == "1";
                                break;
                            case "ipcinfoquickpollseconds":
                            case "ipcinfo_quickpollseconds":
                            case "ipcinfo_quickpoll_seconds":
                                if (int.TryParse(paramValue, out int quickPoll))
                                    config.IpcInfoQuickPollSeconds = quickPoll;
                                break;
                            case "ipcinfofullpollminutes":
                            case "ipcinfo_fullpollminutes":
                            case "ipcinfo_fullpoll_minutes":
                                if (int.TryParse(paramValue, out int fullPoll))
                                    config.IpcInfoFullPollMinutes = fullPoll;
                                break;

                            // ═══════════════════════════════════════════════════════════════
                            // � FEATURE FLAGS GLOBALES (export ficheros + envío email)
                            // ═══════════════════════════════════════════════════════════════
                            case "enablefileexport":
                            case "enable_file_export":
                            case "enablefileexports":
                                config.EnableFileExport = paramValue?.ToLower() == "true" || paramValue == "1";
                                break;
                            case "enableemailsending":
                            case "enable_email_sending":
                            case "enableemail":
                            case "enable_email":
                                config.EnableEmailSending = paramValue?.ToLower() == "true" || paramValue == "1";
                                break;

                            // ═══════════════════════════════════════════════════════════════
                            // 📤 EXPORT MANAGER WIZARD — Carpetas autorizadas
                            // ═══════════════════════════════════════════════════════════════
                            case "allowedexportfolders":
                            case "allowed_export_folders":
                            case "exportallowedfolders":
                                if (!string.IsNullOrWhiteSpace(paramValue))
                                {
                                    config.AllowedExportFolders = paramValue
                                        .Split(new[] { ';', '|', '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries)
                                        .Select(s => s.Trim().Trim('"'))
                                        .Where(s => !string.IsNullOrWhiteSpace(s))
                                        .Distinct(StringComparer.OrdinalIgnoreCase)
                                        .ToList();
                                }
                                break;

                            // ═══════════════════════════════════════════════════════════════
                            // 📧 SMTP — Export Manager (envío de email)
                            // ═══════════════════════════════════════════════════════════════
                            case "smtp:host":
                            case "smtphost":
                            case "smtp_host":
                                if (!string.IsNullOrWhiteSpace(paramValue))
                                    config.SmtpHost = paramValue;
                                break;
                            case "smtp:port":
                            case "smtpport":
                            case "smtp_port":
                                if (int.TryParse(paramValue, out var smtpPort) && smtpPort > 0)
                                    config.SmtpPort = smtpPort;
                                break;
                            case "smtp:user":
                            case "smtpuser":
                            case "smtp_user":
                            case "smtpusername":
                                config.SmtpUser = paramValue ?? "";
                                break;
                            case "smtp:pass":
                            case "smtppass":
                            case "smtp_pass":
                            case "smtppassword":
                                config.SmtpPass = paramValue ?? "";
                                break;
                            case "smtp:from":
                            case "smtpfrom":
                            case "smtp_from":
                                if (!string.IsNullOrWhiteSpace(paramValue))
                                    config.SmtpFrom = paramValue;
                                break;
                            case "smtp:enablessl":
                            case "smtpenablessl":
                            case "smtp_enable_ssl":
                            case "smtpssl":
                                config.SmtpEnableSsl = paramValue?.ToLower() == "true" || paramValue == "1";
                                break;

                            // ═══════════════════════════════════════════════════════════════
                            // �📋 AUDIT LOG - EU CRA Compliance (CADRA/Alstom)
                            // ═══════════════════════════════════════════════════════════════
                            case "auditlogenabled":
                            case "auditlog_enabled":
                                config.AuditLogEnabled = paramValue?.ToLower() == "true" || paramValue == "1";
                                break;                            case "auditlogretentiondays":
                            case "auditlog_retentiondays":
                            case "auditlog_retention_days":
                                if (int.TryParse(paramValue, out int retDays))
                                    config.AuditLogRetentionDays = Math.Max(7, retDays); // Mínimo 7 días
                                break;
                            case "auditlogexternalurl":
                            case "auditlog_externalurl":
                            case "auditlog_external_url":
                                config.AuditLogExternalUrl = paramValue ?? "";
                                break;
                            case "auditlogexternalenabled":
                            case "auditlog_externalenabled":
                            case "auditlog_external_enabled":
                                config.AuditLogExternalEnabled = paramValue?.ToLower() == "true" || paramValue == "1";
                                break;
                            case "auditlogsignatureenabled":
                            case "auditlog_signatureenabled":
                            case "auditlog_signature_enabled":
                                config.AuditLogSignatureEnabled = paramValue?.ToLower() == "true" || paramValue == "1";
                                break;
                            case "auditlogmaxentriesperfile":
                            case "auditlog_maxentriesperfile":
                            case "auditlog_max_entries_per_file":
                                if (int.TryParse(paramValue, out int maxEntries))
                                    config.AuditLogMaxEntriesPerFile = Math.Max(100, maxEntries);
                                break;

                            // ═══════════════════════════════════════════════════════════════
                            // 🔐 AUTHENTICATION - EU CRA Compliance (CADRA/Alstom Phase 2)
                            // ═══════════════════════════════════════════════════════════════
                            case "authmode":
                            case "auth_mode":
                                config.AuthMode = paramValue ?? "Local";
                                break;
                            case "authenableactivedirectory":
                            case "auth_enableactivedirectory":
                            case "auth_enable_active_directory":
                                config.AuthEnableActiveDirectory = paramValue?.ToLower() == "true" || paramValue == "1";
                                break;
                            case "authadserver":
                            case "auth_adserver":
                            case "auth_ad_server":
                                config.AuthADServer = paramValue ?? "";
                                break;
                            case "authaddomain":
                            case "auth_addomain":
                            case "auth_ad_domain":
                                config.AuthADDomain = paramValue ?? "";
                                break;
                            case "authadbasedn":
                            case "auth_adbasedn":
                            case "auth_ad_basedn":
                                config.AuthADBaseDN = paramValue ?? "";
                                break;
                            case "authadtimeoutseconds":
                            case "auth_adtimeoutseconds":
                            case "auth_ad_timeout_seconds":
                                if (int.TryParse(paramValue, out int adTimeout))
                                    config.AuthADTimeoutSeconds = Math.Max(5, adTimeout);
                                break;
                            case "authfallbacktolocal":
                            case "auth_fallbacktolocal":
                            case "auth_fallback_to_local":
                                config.AuthFallbackToLocal = paramValue?.ToLower() == "true" || paramValue == "1";
                                break;
                            case "authdatabasepath":
                            case "auth_databasepath":
                            case "auth_database_path":
                                config.AuthDatabasePath = paramValue ?? "Data/Aquafrisch.db";
                                break;
                            case "authpasswordminlength":
                            case "auth_passwordminlength":
                            case "auth_password_min_length":
                                if (int.TryParse(paramValue, out int minLen))
                                    config.AuthPasswordMinLength = Math.Max(4, minLen); // Mínimo 4 para desarrollo
                                break;
                            case "authrequireuppercase":
                            case "auth_requireuppercase":
                            case "auth_require_uppercase":
                                config.AuthRequireUppercase = paramValue?.ToLower() == "true" || paramValue == "1";
                                break;
                            case "authrequirelowercase":
                            case "auth_requirelowercase":
                            case "auth_require_lowercase":
                                config.AuthRequireLowercase = paramValue?.ToLower() == "true" || paramValue == "1";
                                break;
                            case "authrequirenumbers":
                            case "auth_requirenumbers":
                            case "auth_require_numbers":
                                config.AuthRequireNumbers = paramValue?.ToLower() == "true" || paramValue == "1";
                                break;
                            case "authrequirespecialchars":
                            case "auth_requirespecialchars":
                            case "auth_require_special_chars":
                                config.AuthRequireSpecialChars = paramValue?.ToLower() == "true" || paramValue == "1";
                                break;
                            case "authmaxloginattempts":
                            case "auth_maxloginattempts":
                            case "auth_max_login_attempts":
                                if (int.TryParse(paramValue, out int maxAttempts))
                                    config.AuthMaxLoginAttempts = Math.Max(3, maxAttempts);
                                break;
                            case "authlockoutminutes":
                            case "auth_lockoutminutes":
                            case "auth_lockout_minutes":
                                if (int.TryParse(paramValue, out int lockoutMin))
                                    config.AuthLockoutMinutes = Math.Max(5, lockoutMin);
                                break;
                            case "authsessiontimeoutminutes":
                            case "auth_sessiontimeoutminutes":
                            case "auth_session_timeout_minutes":
                                if (int.TryParse(paramValue, out int sessionTimeout))
                                    config.AuthSessionTimeoutMinutes = Math.Max(5, sessionTimeout);
                                break;
                            case "authforcepasswordchangeonfirstlogin":
                            case "auth_forcepasswordchangeonfirstlogin":
                            case "auth_force_password_change_on_first_login":
                                config.AuthForcePasswordChangeOnFirstLogin = paramValue?.ToLower() == "true" || paramValue == "1";
                                break;
                            case "authshowloginbanner":
                            case "auth_showloginbanner":
                            case "auth_show_login_banner":
                                config.AuthShowLoginBanner = paramValue?.ToLower() == "true" || paramValue == "1";
                                break;
                            case "authshowloginuserlist":
                            case "auth_showloginuserlist":
                            case "auth_show_login_user_list":
                                // Vacío = valor por defecto (TRUE): no se oculta la lista por una celda sin rellenar
                                if (!string.IsNullOrWhiteSpace(paramValue))
                                    config.AuthShowLoginUserList = paramValue.Trim().ToLower() == "true" || paramValue.Trim() == "1";
                                break;
                            case "authjwtsecretkey":
                            case "auth_jwtsecretkey":
                            case "auth_jwt_secret_key":
                                config.AuthJwtSecretKey = paramValue ?? "";
                                break;
                            case "authjwtissuer":
                            case "auth_jwtissuer":
                            case "auth_jwt_issuer":
                                config.AuthJwtIssuer = paramValue ?? "AquafrischSupervisor";
                                break;
                            case "authjwtaudience":
                            case "auth_jwtaudience":
                            case "auth_jwt_audience":
                                config.AuthJwtAudience = paramValue ?? "AquafrischClients";
                                break;

                            // ===== 🔐 SESSION MANAGEMENT (Phase 3) =====
                            case "authmaxconcurrentsessions":
                            case "auth_maxconcurrentsessions":
                            case "auth_max_concurrent_sessions":
                                config.AuthMaxConcurrentSessions = int.TryParse(paramValue, out var maxSessions) ? maxSessions : 2;
                                break;
                            case "authsinglesessionroles":
                            case "auth_singlesessionroles":
                            case "auth_single_session_roles":
                                config.AuthSingleSessionRoles = paramValue ?? "Operator";
                                break;
                            case "authinactivitytimeoutminutes":
                            case "auth_inactivitytimeoutminutes":
                            case "auth_inactivity_timeout_minutes":
                                config.AuthInactivityTimeoutMinutes = int.TryParse(paramValue, out var inactivity) ? inactivity : 15;
                                break;
                            case "authtracklastactivity":
                            case "auth_tracklastactivity":
                            case "auth_track_last_activity":
                                config.AuthTrackLastActivity = paramValue?.ToLower() == "true" || paramValue == "1";
                                break;
                            case "authsinglesessionbehavior":
                            case "auth_singlesessionbehavior":
                            case "auth_single_session_behavior":
                                config.AuthSingleSessionBehavior = paramValue?.ToLower() == "force" ? "force" : "reject";
                                break;

                            // ===== 🔐 RBAC - Role Based Access Control (Phase 4) =====
                            case "authdefaultrole":
                            case "auth_defaultrole":
                            case "auth_default_role":
                                config.AuthDefaultRole = paramValue ?? "Viewer";
                                break;
                            case "authenableguestrole":
                            case "auth_enableguestrole":
                            case "auth_enable_guest_role":
                                config.AuthEnableGuestRole = paramValue?.ToLower() == "true" || paramValue == "1";
                                break;
                            case "authguestpermissions":
                            case "auth_guestpermissions":
                            case "auth_guest_permissions":
                                config.AuthGuestPermissions = paramValue ?? "plc:read";
                                break;
                            case "authrequireuserapproval":
                            case "auth_requireuserapproval":
                            case "auth_require_user_approval":
                                config.AuthRequireUserApproval = paramValue?.ToLower() == "true" || paramValue == "1";
                                break;
                            case "authnotifyadminonnewuser":
                            case "auth_notifyadminonnewuser":
                            case "auth_notify_admin_on_new_user":
                                config.AuthNotifyAdminOnNewUser = paramValue?.ToLower() == "true" || paramValue == "1";
                                break;
                            case "authoperatorextrapermissions":
                            case "auth_operatorextrapermissions":
                            case "auth_operator_extra_permissions":
                                config.AuthOperatorExtraPermissions = paramValue ?? "";
                                break;
                            case "authmaintenanceextrapermissions":
                            case "auth_maintenanceextrapermissions":
                            case "auth_maintenance_extra_permissions":
                                config.AuthMaintenanceExtraPermissions = paramValue ?? "";
                                break;
                            case "authrestrictedpermissions":
                            case "auth_restrictedpermissions":
                            case "auth_restricted_permissions":
                                config.AuthRestrictedPermissions = paramValue ?? "backup:restore,security:update";
                                break;
                            case "authenablerolehierarchy":
                            case "auth_enablerolehierarchy":
                            case "auth_enable_role_hierarchy":
                                config.AuthEnableRoleHierarchy = paramValue?.ToLower() == "true" || paramValue == "1";
                                break;

                            // ═══════════════════════════════════════════════════════════════
                            // 🖥️ KIOSK MODE - Herramientas del Sistema (IPCs industriales)
                            // ═══════════════════════════════════════════════════════════════
                            case "kioskmodeenabled":
                            case "kiosk_mode_enabled":
                                config.KioskModeEnabled = paramValue?.ToLower() == "true" || paramValue == "1";
                                break;
                            case "installationid":
                            case "installation_id":
                                config.InstallationId = paramValue ?? "AQF-DEFAULT-001";
                                break;
                            case "allowedsystemtoolsroles":
                            case "allowed_system_tools_roles":
                                config.AllowedSystemToolsRoles = paramValue ?? "SuperAdmin,Administrator,Maintenance";
                                break;
                            case "windowslogoutenabled":
                            case "windows_logout_enabled":
                                config.WindowsLogoutEnabled = paramValue?.ToLower() == "true" || paramValue == "1";
                                break;
                            case "apprestartenabled":
                            case "app_restart_enabled":
                                config.AppRestartEnabled = paramValue?.ToLower() == "true" || paramValue == "1";
                                break;
                            case "networkdiagnosticenabled":
                            case "network_diagnostic_enabled":
                                config.NetworkDiagnosticEnabled = paramValue?.ToLower() == "true" || paramValue == "1";
                                break;
                            case "gatewayip":
                            case "gateway_ip":
                                config.GatewayIP = paramValue ?? "192.168.1.1";
                                break;
                            case "kioskbrowserpath":
                            case "kiosk_browser_path":
                                config.KioskBrowserPath = paramValue ?? "";
                                break;
                            case "kioskbrowserargs":
                            case "kiosk_browser_args":
                                config.KioskBrowserArgs = paramValue ?? "--kiosk http://localhost:3001";
                                break;

                            case "usbtoggleenabled":
                            case "usb_toggle_enabled":
                                config.UsbToggleEnabled = paramValue?.ToLower() == "true" || paramValue == "1";
                                break;

                            // ═══════════════════════════════════════════════════════════════
                            // 🖥️ TEAMVIEWER - Soporte Remoto
                            // ═══════════════════════════════════════════════════════════════
                            case "teamviewerenabled":
                            case "teamviewer_enabled":
                                config.TeamViewerEnabled = paramValue?.ToLower() == "true" || paramValue == "1";
                                break;
                            case "teamviewerpath":
                            case "teamviewer_path":
                                config.TeamViewerPath = paramValue ?? "";
                                break;

                            // ═══════════════════════════════════════════════════════════════
                            // 🔌 CUSTOM TOOLS - Software Adicional Configurable
                            // ═══════════════════════════════════════════════════════════════
                            // --- HERRAMIENTA 1 ---
                            case "customtool1enabled":
                            case "custom_tool_1_enabled":
                                config.CustomTool1Enabled = paramValue?.ToLower() == "true" || paramValue == "1";
                                break;
                            case "customtool1name":
                            case "custom_tool_1_name":
                                config.CustomTool1Name = paramValue ?? "";
                                break;
                            case "customtool1path":
                            case "custom_tool_1_path":
                                config.CustomTool1Path = paramValue ?? "";
                                break;
                            case "customtool1args":
                            case "custom_tool_1_args":
                                config.CustomTool1Args = paramValue ?? "";
                                break;
                            case "customtool1icon":
                            case "custom_tool_1_icon":
                                config.CustomTool1Icon = paramValue ?? "🔧";
                                break;

                            // --- HERRAMIENTA 2 ---
                            case "customtool2enabled":
                            case "custom_tool_2_enabled":
                                config.CustomTool2Enabled = paramValue?.ToLower() == "true" || paramValue == "1";
                                break;
                            case "customtool2name":
                            case "custom_tool_2_name":
                                config.CustomTool2Name = paramValue ?? "";
                                break;
                            case "customtool2path":
                            case "custom_tool_2_path":
                                config.CustomTool2Path = paramValue ?? "";
                                break;
                            case "customtool2args":
                            case "custom_tool_2_args":
                                config.CustomTool2Args = paramValue ?? "";
                                break;
                            case "customtool2icon":
                            case "custom_tool_2_icon":
                                config.CustomTool2Icon = paramValue ?? "⚙️";
                                break;

                            // --- HERRAMIENTA 3 ---
                            case "customtool3enabled":
                            case "custom_tool_3_enabled":
                                config.CustomTool3Enabled = paramValue?.ToLower() == "true" || paramValue == "1";
                                break;
                            case "customtool3name":
                            case "custom_tool_3_name":
                                config.CustomTool3Name = paramValue ?? "";
                                break;
                            case "customtool3path":
                            case "custom_tool_3_path":
                                config.CustomTool3Path = paramValue ?? "";
                                break;
                            case "customtool3args":
                            case "custom_tool_3_args":
                                config.CustomTool3Args = paramValue ?? "";
                                break;
                            case "customtool3icon":
                            case "custom_tool_3_icon":
                                config.CustomTool3Icon = paramValue ?? "🔌";
                                break;

                            // ═══════════════════════════════════════════════════════════════
                            // 📞 SOPORTE AQUAFRISCH - "Llamar a Aquafrisch"
                            // ═══════════════════════════════════════════════════════════════
                            case "supportunlockenabled":
                            case "support_unlock_enabled":
                                config.SupportUnlockEnabled = paramValue?.ToLower() == "true" || paramValue == "1";
                                break;
                            case "supportphonenumber":
                            case "support_phone_number":
                                config.SupportPhoneNumber = paramValue ?? SystemConfiguration.DefaultSupportPhoneNumber;
                                break;
                            case "supportemail":
                            case "support_email":
                                config.SupportEmail = paramValue ?? SystemConfiguration.DefaultSupportEmail;
                                break;
                            case "supportunlockdurationminutes":
                            case "support_unlock_duration_minutes":
                                if (int.TryParse(paramValue, out int unlockMin))
                                    config.SupportUnlockDurationMinutes = Math.Max(5, Math.Min(unlockMin, 120)); // 5-120 min
                                break;
                            case "supportendyear":
                            case "support_end_year":
                                if (int.TryParse(paramValue, out int supportYear))
                                    config.SupportEndYear = Math.Max(2025, Math.Min(supportYear, 2100)); // 2025-2100
                                break;
                            
                            // NOTA: SupportChallengeSecret NO se lee de Excel
                            // Está hardcodeado en SupportController.cs (igual que RecoveryCodeService)

                            // ═════════════════════════════════════════════════════════════
                            // 📋 NXLOG JSONL EXPORT - TISSEO SOC PIVOT
                            // ═════════════════════════════════════════════════════════════
                            case "nxlogenabled":
                            case "nxlog_enabled":
                            case "enable_nxlog":
                            case "enablxlog":
                                config.NxLogEnabled = paramValue?.ToLower() == "true" || paramValue == "1";
                                break;
                            case "nxlogretentiondays":
                            case "nxlog_retentiondays":
                            case "nxlog_retention_days":
                                if (int.TryParse(paramValue, out int nxlogRetDays))
                                    config.NxLogRetentionDays = Math.Max(7, nxlogRetDays); // Mínimo 7 días
                                break;
                            case "nxlogsourcename":
                            case "nxlog_sourcename":
                            case "nxlog_source_name":
                            case "nxlog_source":
                                if (!string.IsNullOrWhiteSpace(paramValue))
                                    config.NxLogSourceName = paramValue.Trim().Trim('"');
                                break;

                            // ═══════════════════════════════════════════════════════════════
                            // 🚿 WASH RECIPE - Tipos de Lavado
                            // ═══════════════════════════════════════════════════════════════
                            case "washrecipeenabled":
                            case "wash_recipe_enabled":
                                // Aceptar: true/false, 1/0, on/off, si/no
                                var washValue = paramValue?.ToLower()?.Trim() ?? "";
                                config.WashRecipeEnabled = washValue == "true" || washValue == "1" || washValue == "on" || washValue == "si" || washValue == "yes";
                                _logger.LogDebug("🚿 WashRecipeEnabled raw value: '{RawValue}' -> {Parsed}", paramValue, config.WashRecipeEnabled);
                                break;
                            case "washrecipeautoloadvar":
                            case "wash_recipe_autoload_var":
                            case "washrecipeenabled_varautoload":
                                config.WashRecipeAutoLoadVar = paramValue ?? "";
                                break;
                            case "washrecipeautoloadvar2":
                            case "wash_recipe_autoload_var_2":
                            case "washrecipeenabled_varautoload_2":
                                config.WashRecipeAutoLoadVar2 = paramValue ?? "";
                                break;

                            // ═══════════════════════════════════════════════════════════════
                            // 🚆 TRAIN RECIPE - Tipos de Tren
                            // ═══════════════════════════════════════════════════════════════
                            case "trainrecipeenabled":
                            case "train_recipe_enabled":
                                // Aceptar: true/false, 1/0, on/off, si/no
                                var trainValue = paramValue?.ToLower()?.Trim() ?? "";
                                config.TrainRecipeEnabled = trainValue == "true" || trainValue == "1" || trainValue == "on" || trainValue == "si" || trainValue == "yes";
                                _logger.LogDebug("🚆 TrainRecipeEnabled raw value: '{RawValue}' -> {Parsed}", paramValue, config.TrainRecipeEnabled);
                                break;
                            case "trainrecipeautoloadvar":
                            case "train_recipe_autoload_var":
                            case "trainrecipeenabled_varautoload":
                                config.TrainRecipeAutoLoadVar = paramValue ?? "";
                                break;
                            case "trainrecipeautoloadvar2":
                            case "train_recipe_autoload_var_2":
                            case "trainrecipeenabled_varautoload_2":
                                config.TrainRecipeAutoLoadVar2 = paramValue ?? "";
                                break;

                            // ═══════════════════════════════════════════════════════════════
                            // ⚡ SEMIAUTOMATIC MODE - Modo Semiautomático
                            // ═══════════════════════════════════════════════════════════════
                            case "semiautomaticenabled":
                            case "semiautomatic_enabled":
                                var semiValue = paramValue?.ToLower()?.Trim() ?? "";
                                config.SemiautomaticEnabled = semiValue == "true" || semiValue == "1" || semiValue == "on" || semiValue == "si" || semiValue == "yes";
                                _logger.LogDebug("⚡ SemiautomaticEnabled raw value: '{RawValue}' -> {Parsed}", paramValue, config.SemiautomaticEnabled);
                                break;

                            // ═══════════════════════════════════════════════════════════════
                            // ⚡ FAST CONFIGURATION - Configuración Rápida
                            // ═══════════════════════════════════════════════════════════════
                            case "fastconfigurationenabled":
                            case "fastconfiguration_enabled":
                            case "fast_configuration_enabled":
                                var fastConfigValue = paramValue?.ToLower()?.Trim() ?? "";
                                config.FastConfigurationEnabled = fastConfigValue == "true" || fastConfigValue == "1" || fastConfigValue == "on" || fastConfigValue == "si" || fastConfigValue == "yes";
                                _logger.LogDebug("⚡ FastConfigurationEnabled raw value: '{RawValue}' -> {Parsed}", paramValue, config.FastConfigurationEnabled);
                                break;

                            // ═══════════════════════════════════════════════════════════════
                            // 🥽 WEB XR - Modo inmersivo VR (Meta Quest)
                            // ═══════════════════════════════════════════════════════════════
                            case "webxrenabled":
                            case "webxr_enabled":
                            case "web_xr_enabled":
                                var webXrValue = paramValue?.ToLower()?.Trim() ?? "";
                                config.WebXREnabled = webXrValue == "true" || webXrValue == "1" || webXrValue == "on" || webXrValue == "si" || webXrValue == "yes";
                                _logger.LogDebug("🥽 WebXREnabled raw value: '{RawValue}' -> {Parsed}", paramValue, config.WebXREnabled);
                                break;

                            // ═══════════════════════════════════════════════════════════════
                            // 🌐 ETHERCAT TOPOLOGY - Diagnóstico de Red Industrial
                            // ═══════════════════════════════════════════════════════════════
                            case "enableethercattopology":
                            case "enable_ethercat_topology":
                            case "ethercattopologyenabled":
                            case "ethercat_topology_enabled":
                                var ecatValue = paramValue?.ToLower()?.Trim() ?? "";
                                config.EnableEtherCATTopology = ecatValue == "true" || ecatValue == "1" || ecatValue == "on" || ecatValue == "si" || ecatValue == "yes";
                                _logger.LogDebug("🌐 EnableEtherCATTopology raw value: '{RawValue}' -> {Parsed}", paramValue, config.EnableEtherCATTopology);
                                break;
                            
                            case "ethercatmasternetid":
                            case "ethercat_master_netid":
                            case "ethercat_master_net_id":
                            case "ecatmasternetid":
                                config.EtherCATMasterNetId = paramValue?.Trim() ?? "";
                                _logger.LogDebug("🌐 EtherCATMasterNetId raw value: '{RawValue}'", paramValue);
                                break;
                            
                            case "ethernetidtwincat":
                            case "ethernet_id_twincat":
                            case "ethernettwincat":
                            case "twincat_ip":
                            case "twincatip":
                            case "ads_ip":
                            case "adsip":
                                config.EtherNETIdTwincat = paramValue?.Trim() ?? "";
                                _logger.LogDebug("🌐 EtherNETIdTwincat raw value: '{RawValue}'", paramValue);
                                break;
                            
                            case "esifilespath":
                            case "esi_files_path":
                            case "ethercatesipath":
                            case "ethercat_esi_path":
                                config.ESIFilesPath = paramValue?.Trim() ?? "";
                                _logger.LogDebug("🌐 ESIFilesPath raw value: '{RawValue}'", paramValue);
                                break;
                            
                            case "useethercatesifiles":
                            case "use_ethercat_esi_files":
                            case "useethercat_esifiles":
                            case "use_esi_files":
                                var esiValue = paramValue?.ToLower()?.Trim() ?? "";
                                config.UseEtherCATESIFiles = esiValue == "true" || esiValue == "1" || esiValue == "on" || esiValue == "si" || esiValue == "yes";
                                _logger.LogDebug("🌐 UseEtherCATESIFiles raw value: '{RawValue}' -> {Parsed}", paramValue, config.UseEtherCATESIFiles);
                                break;
                            
                            case "ethercatdiagfbinstance":
                            case "ethercat_diag_fb_instance":
                            case "ethercat_fb_instance":
                            case "ethercatfbinstance":
                            case "fbethercatdiag":
                            case "fb_ethercat_diag":
                            case "diag_fb_instance":
                                config.EtherCATDiagFbInstance = paramValue?.Trim() ?? "MAIN.fbEtherCATDiag";
                                _logger.LogDebug("🌐 EtherCATDiagFbInstance raw value: '{RawValue}'", paramValue);
                                break;
                            
                            case "ethercattopologyreadintervalms":
                            case "ethercat_topology_read_interval_ms":
                            case "ecattopologyinterval":
                            case "ethercat_read_interval":
                                if (int.TryParse(paramValue?.Trim(), out int ecatInterval))
                                    config.EtherCATTopologyReadIntervalMs = Math.Max(500, ecatInterval); // Mínimo 500ms
                                _logger.LogDebug("🌐 EtherCATTopologyReadIntervalMs raw value: '{RawValue}' -> {Parsed}", paramValue, config.EtherCATTopologyReadIntervalMs);
                                break;

                            // ═══════════════════════════════════════════════════════════════
                            // 📷 3D SCENE / CAMERA - Configuración de escena 3D
                            // ═══════════════════════════════════════════════════════════════
                            case "camerazoomfactor":
                            case "camera_zoom_factor":
                            case "camera_zoomfactor":
                                if (double.TryParse(paramValue?.Trim()?.Replace(",", "."), 
                                    System.Globalization.NumberStyles.Float, 
                                    System.Globalization.CultureInfo.InvariantCulture, 
                                    out double zoomFactor))
                                {
                                    config.CameraZoomFactor = zoomFactor;
                                }
                                _logger.LogDebug("📷 CameraZoomFactor raw value: '{RawValue}' -> {Parsed}", paramValue, config.CameraZoomFactor);
                                break;

                            // ═══════════════════════════════════════════════════════════════
                            // 🚂 RIDE CAMERA - Cámara montada en modelo móvil (tren)
                            // ═══════════════════════════════════════════════════════════════
                            case "rideablemodelids":
                            case "rideable_model_ids":
                            case "ride_model_ids":
                            case "rideablemodelid":
                                config.RideableModelIds = paramValue?.Trim() ?? "";
                                _logger.LogDebug("🚂 RideableModelIds: '{Value}'", config.RideableModelIds);
                                break;

                            case "ridecamerafrontoffsets":
                            case "ridecamera_front_offsets":
                            case "ride_camera_front_offsets":
                            case "ridecamerafrontoffset":
                                config.RideCameraFrontOffsets = paramValue?.Trim() ?? "";
                                _logger.LogDebug("🚂 RideCameraFrontOffsets: '{Value}'", config.RideCameraFrontOffsets);
                                break;

                            case "ridecamerarearoffsets":
                            case "ridecamera_rear_offsets":
                            case "ride_camera_rear_offsets":
                            case "ridecamerarearoffset":
                                config.RideCameraRearOffsets = paramValue?.Trim() ?? "";
                                _logger.LogDebug("🚂 RideCameraRearOffsets: '{Value}'", config.RideCameraRearOffsets);
                                break;

                            case "ridecameratrainpositionvar":
                            case "ridecamera_train_position_var":
                            case "ride_train_position_var":
                            case "ridetrainpositionvar":
                                config.RideCameraTrainPositionVar = paramValue?.Trim() ?? "";
                                _logger.LogDebug("🚂 RideCameraTrainPositionVar: '{Value}'", config.RideCameraTrainPositionVar);
                                break;

                            case "ridecameramovementaxes":
                            case "ridecameramovementaxis":
                            case "ridecamera_movement_axes":
                            case "ride_camera_movement_axes":
                            case "ridetrainmovementaxis":
                                config.RideCameraMovementAxes = paramValue?.Trim()?.ToUpperInvariant() ?? "";
                                _logger.LogDebug("🚂 RideCameraMovementAxes: '{Value}'", config.RideCameraMovementAxes);
                                break;

                            // ═══════════════════════════════════════════════════════════════
                            // 🌐 INTERNATIONALIZATION (i18n) - Sistema de traducciones
                            // ═══════════════════════════════════════════════════════════════
                            case "defaultlanguage":
                            case "default_language":
                            case "idioma":
                            case "language":
                                config.DefaultLanguage = paramValue?.Trim()?.ToUpperInvariant() ?? "SPA";
                                _logger.LogDebug("🌐 DefaultLanguage raw value: '{RawValue}' -> {Parsed}", paramValue, config.DefaultLanguage);
                                break;

                            case "exposelabelids":
                            case "expose_label_ids":
                            case "debug_labels":
                            case "show_label_ids":
                                var exposeLabelValue = paramValue?.Trim()?.ToLowerInvariant() ?? "false";
                                config.ExposeLabelIds = exposeLabelValue == "true" || exposeLabelValue == "1" || exposeLabelValue == "on" || exposeLabelValue == "si" || exposeLabelValue == "yes";
                                _logger.LogDebug("🌐 ExposeLabelIds raw value: '{RawValue}' -> {Parsed}", paramValue, config.ExposeLabelIds);
                                break;

                            // ═══════════════════════════════════════════════════════════════
                            // 📦 PRODUCT INFO - EU CRA SBOM Compliance
                            // ═══════════════════════════════════════════════════════════════
                            case "productname":
                            case "product_name":
                            case "nombreproducto":
                            case "nombre_producto":
                                if (!string.IsNullOrWhiteSpace(paramValue))
                                    config.ProductName = paramValue.Trim();
                                break;

                            case "productversion":
                            case "product_version":
                            case "versionproducto":
                            case "version_producto":
                                if (!string.IsNullOrWhiteSpace(paramValue))
                                    config.ProductVersion = paramValue.Trim();
                                break;

                            case "productmanufacturer":
                            case "product_manufacturer":
                            case "fabricante":
                            case "manufacturer":
                                if (!string.IsNullOrWhiteSpace(paramValue))
                                    config.ProductManufacturer = paramValue.Trim();
                                break;

                            case "productdescription":
                            case "product_description":
                            case "descripcionproducto":
                            case "descripcion_producto":
                                if (!string.IsNullOrWhiteSpace(paramValue))
                                    config.ProductDescription = paramValue.Trim();
                                break;

                            case "productsupporturl":
                            case "product_support_url":
                            case "urlsoporte":
                            case "url_soporte":
                            case "supporturl":
                                if (!string.IsNullOrWhiteSpace(paramValue))
                                    config.ProductSupportUrl = paramValue.Trim();
                                break;
                            // NOTA: Para email de seguridad usa 'SupportEmail' (ya existente)

                            // ═══════════════════════════════════════════════════════════════
                            // 🌐 OPC/UA SERVER - Industrial Communication Protocol
                            // ═══════════════════════════════════════════════════════════════
                            case "opcuaenabled":
                            case "opcua_enabled":
                                var opcuaValue = paramValue?.ToLower()?.Trim() ?? "";
                                config.OpcUaEnabled = opcuaValue == "true" || opcuaValue == "1" || opcuaValue == "on" || opcuaValue == "si" || opcuaValue == "yes";
                                break;
                            // ═══════════════════════════════════════════════════════════════
                            // 📡 MODBUS TCP - Industrial Communication Protocol (additive)
                            // ═══════════════════════════════════════════════════════════════
                            case "modbusenabled":
                            case "modbus_enabled":
                                var modbusValue = paramValue?.ToLower()?.Trim() ?? "";
                                config.ModbusEnabled = modbusValue == "true" || modbusValue == "1" || modbusValue == "on" || modbusValue == "si" || modbusValue == "yes";
                                break;
                            // ═══════════════════════════════════════════════════════════════
                            // 🔑 MICROSOFT ENTRA ID (SSO) — gated, patrón OPC-UA/Modbus (RhB)
                            //    ZERO REGRESSION: clave ausente/vacía/false ⇒ deshabilitado.
                            // ═══════════════════════════════════════════════════════════════
                            case "entraidenabled":
                            case "entraid_enabled":
                            case "entra_id_enabled":
                                var entraValue = paramValue?.ToLower()?.Trim() ?? "";
                                config.EntraIdEnabled = entraValue == "true" || entraValue == "1" || entraValue == "on" || entraValue == "si" || entraValue == "yes";
                                break;
                            case "entraidtenantid":
                            case "entraid_tenantid":
                            case "entraid_tenant_id":
                                config.EntraIdTenantId = paramValue?.Trim() ?? "";
                                break;
                            case "entraidclientid":
                            case "entraid_clientid":
                            case "entraid_client_id":
                                config.EntraIdClientId = paramValue?.Trim() ?? "";
                                break;
                            case "entraidauthority":
                            case "entraid_authority":
                                config.EntraIdAuthority = paramValue?.Trim() ?? "";
                                break;
                            case "entraidredirecturis":
                            case "entraid_redirecturis":
                            case "entraid_redirect_uris":
                                config.EntraIdRedirectUris = paramValue?.Trim() ?? "";
                                break;
                            case "entraidrolesource":
                            case "entraid_rolesource":
                            case "entraid_role_source":
                                var roleSource = paramValue?.Trim()?.ToLowerInvariant() ?? "";
                                if (roleSource == "roles" || roleSource == "groups")
                                    config.EntraIdRoleSource = roleSource;
                                break;
                            case "entraidrolemapadministrator":
                            case "entraid_rolemap_administrator":
                            case "entraid_rolemap_admin":
                                config.EntraIdRoleMapAdministrator = paramValue?.Trim() ?? "";
                                break;
                            case "entraidrolemapmaintenance":
                            case "entraid_rolemap_maintenance":
                                config.EntraIdRoleMapMaintenance = paramValue?.Trim() ?? "";
                                break;
                            case "entraidrolemapoperator":
                            case "entraid_rolemap_operator":
                                config.EntraIdRoleMapOperator = paramValue?.Trim() ?? "";
                                break;
                            case "entraidrolemapviewer":
                            case "entraid_rolemap_viewer":
                                config.EntraIdRoleMapViewer = paramValue?.Trim() ?? "";
                                break;
                            case "entraidrolemapauditor":
                            case "entraid_rolemap_auditor":
                                config.EntraIdRoleMapAuditor = paramValue?.Trim() ?? "";
                                break;
                            case "opcuaport":
                            case "opcua_port":
                                if (int.TryParse(paramValue, out int opcPort) && opcPort > 0 && opcPort <= 65535)
                                    config.OpcUaPort = opcPort;
                                break;
                            case "opcuaserveruri":
                            case "opcua_server_uri":
                            case "opcua_serveruri":
                                if (!string.IsNullOrWhiteSpace(paramValue))
                                    config.OpcUaServerUri = paramValue.Trim();
                                break;
                            case "opcuaservername":
                            case "opcua_server_name":
                            case "opcua_servername":
                                if (!string.IsNullOrWhiteSpace(paramValue))
                                    config.OpcUaServerName = paramValue.Trim();
                                break;
                            case "opcuacertificatemode":
                            case "opcua_certificate_mode":
                            case "opcua_certmode":
                                if (!string.IsNullOrWhiteSpace(paramValue))
                                    config.OpcUaCertificateMode = paramValue.Trim().ToLowerInvariant();
                                break;
                            case "opcuasecuritypolicy":
                            case "opcua_security_policy":
                            case "opcua_securitypolicy":
                                if (!string.IsNullOrWhiteSpace(paramValue))
                                    config.OpcUaSecurityPolicy = paramValue.Trim();
                                break;
                            case "opcuasecuritymode":
                            case "opcua_security_mode":
                            case "opcua_securitymode":
                                if (!string.IsNullOrWhiteSpace(paramValue))
                                    config.OpcUaSecurityMode = paramValue.Trim();
                                break;
                            case "opcuacertificatepath":
                            case "opcua_certificate_path":
                            case "opcua_certpath":
                                if (!string.IsNullOrWhiteSpace(paramValue))
                                    config.OpcUaCertificatePath = paramValue.Trim();
                                break;
                            case "opcuaprivatekeypath":
                            case "opcua_privatekey_path":
                            case "opcua_keypath":
                                if (!string.IsNullOrWhiteSpace(paramValue))
                                    config.OpcUaPrivateKeyPath = paramValue.Trim();
                                break;
                            case "opcuatrustedcertsfolder":
                            case "opcua_trusted_certs_folder":
                            case "opcua_trustedcerts":
                                if (!string.IsNullOrWhiteSpace(paramValue))
                                    config.OpcUaTrustedCertsFolder = paramValue.Trim();
                                break;
                            case "opcuarejectedcertsfolder":
                            case "opcua_rejected_certs_folder":
                            case "opcua_rejectedcerts":
                                if (!string.IsNullOrWhiteSpace(paramValue))
                                    config.OpcUaRejectedCertsFolder = paramValue.Trim();
                                break;
                            case "opcuacrlcheckenabled":
                            case "opcua_crl_check_enabled":
                            case "opcua_crlcheck":
                            case "opcua_crlcheckenabled":
                                config.OpcUaCrlCheckEnabled = paramValue?.ToLower() == "true" || paramValue == "1";
                                break;
                            case "opcuacrlurl":
                            case "opcua_crl_url":
                            case "opcua_crlurl":
                                if (!string.IsNullOrWhiteSpace(paramValue))
                                    config.OpcUaCrlUrl = paramValue.Trim();
                                break;
                            case "opcuacrlcheckinterval":
                            case "opcua_crl_checkinterval":
                            case "opcua_crl_check_interval":
                                if (int.TryParse(paramValue, out int crlInterval) && crlInterval > 0)
                                    config.OpcUaCrlCheckInterval = crlInterval;
                                break;
                            case "opcuacacertpath":
                            case "opcua_ca_certpath":
                            case "opcua_ca_cert_path":
                                if (!string.IsNullOrWhiteSpace(paramValue))
                                    config.OpcUaCaCertPath = paramValue.Trim();
                                break;
                            case "opcuaallowanonymous":
                            case "opcua_allowanonymous":
                            case "opcua_allow_anonymous":
                                config.OpcUaAllowAnonymous = paramValue?.ToLower() == "true" || paramValue == "1";
                                break;
                            case "opcuausername":
                            case "opcua_username":
                            case "opcua_user":
                                if (!string.IsNullOrWhiteSpace(paramValue))
                                    config.OpcUaUserName = paramValue.Trim();
                                break;
                            case "opcuauserpassword":
                            case "opcua_userpassword":
                            case "opcua_password":
                                if (!string.IsNullOrWhiteSpace(paramValue))
                                    config.OpcUaUserPassword = paramValue.Trim();
                                break;
                            // ===== SFTP Certificate Exchange (Phase 2) =====
                            case "opcuasftpenabled":
                            case "opcua_sftp_enabled":
                                var sftpVal = paramValue?.Trim().ToLower();
                                if (sftpVal == "true" || sftpVal == "1")
                                    config.OpcUaSftpEnabled = true;
                                else if (sftpVal == "false" || sftpVal == "0" || string.IsNullOrEmpty(sftpVal))
                                    config.OpcUaSftpEnabled = false;
                                else
                                {
                                    config.OpcUaSftpEnabled = false;
                                    _logger.LogWarning("⚠️ OpcUa_Sftp_Enabled has invalid value '{Value}' — expected true/false. Treating as false.", paramValue);
                                }
                                break;
                            case "opcuasftphost":
                            case "opcua_sftp_host":
                                if (!string.IsNullOrWhiteSpace(paramValue))
                                    config.OpcUaSftpHost = paramValue.Trim();
                                break;
                            case "opcuasftpport":
                            case "opcua_sftp_port":
                                if (int.TryParse(paramValue, out int sftpPort) && sftpPort > 0 && sftpPort <= 65535)
                                    config.OpcUaSftpPort = sftpPort;
                                break;
                            case "opcuasftpuser":
                            case "opcua_sftp_user":
                                if (!string.IsNullOrWhiteSpace(paramValue))
                                    config.OpcUaSftpUser = paramValue.Trim();
                                break;
                            case "opcuasftpkeypath":
                            case "opcua_sftp_keypath":
                            case "opcua_sftp_key_path":
                                if (!string.IsNullOrWhiteSpace(paramValue))
                                    config.OpcUaSftpKeyPath = paramValue.Trim();
                                break;
                            case "opcuasftpremotepath":
                            case "opcua_sftp_remotepath":
                            case "opcua_sftp_remote_path":
                                if (!string.IsNullOrWhiteSpace(paramValue))
                                    config.OpcUaSftpRemotePath = paramValue.Trim();
                                break;
                            case "opcuasftpsyncinterval":
                            case "opcua_sftp_syncinterval":
                            case "opcua_sftp_sync_interval":
                                if (int.TryParse(paramValue, out int sftpSync) && sftpSync > 0)
                                    config.OpcUaSftpSyncInterval = sftpSync;
                                break;

                            // ═══════════════════════════════════════════════════════════════
                            // � EU CRA v1.4 - OPC/UA DoS/Flooding Protection
                            // ═══════════════════════════════════════════════════════════════
                            case "opcuamaxsessioncount":
                            case "opcua_max_session_count":
                            case "opcua_maxsessions":
                                if (int.TryParse(paramValue, out int maxSes) && maxSes > 0 && maxSes <= 10000)
                                    config.OpcUaMaxSessionCount = maxSes;
                                break;
                            case "opcuamaxsubscriptioncount":
                            case "opcua_max_subscription_count":
                            case "opcua_maxsubscriptions":
                                if (int.TryParse(paramValue, out int maxSub) && maxSub > 0 && maxSub <= 100000)
                                    config.OpcUaMaxSubscriptionCount = maxSub;
                                break;
                            case "opcuaminsessiontimeoutms":
                            case "opcua_min_session_timeout_ms":
                            case "opcua_minsessiontimeout":
                                if (int.TryParse(paramValue, out int minSesT) && minSesT >= 1000)
                                    config.OpcUaMinSessionTimeoutMs = minSesT;
                                break;
                            case "opcuamaxsessiontimeoutms":
                            case "opcua_max_session_timeout_ms":
                            case "opcua_maxsessiontimeout":
                                if (int.TryParse(paramValue, out int maxSesT) && maxSesT >= 10000)
                                    config.OpcUaMaxSessionTimeoutMs = maxSesT;
                                break;
                            case "opcuaminpublishingintervalms":
                            case "opcua_min_publishing_interval_ms":
                            case "opcua_minpublishinginterval":
                                if (int.TryParse(paramValue, out int minPub) && minPub >= 10)
                                    config.OpcUaMinPublishingIntervalMs = minPub;
                                break;
                            case "opcuamaxpublishingintervalms":
                            case "opcua_max_publishing_interval_ms":
                            case "opcua_maxpublishinginterval":
                                if (int.TryParse(paramValue, out int maxPub) && maxPub >= 1000)
                                    config.OpcUaMaxPublishingIntervalMs = maxPub;
                                break;

                            // ─── EU CRA v1.4 Paso B: OPC/UA Audit Hooks ───
                            case "opcuaauditsessions":
                            case "opcua_audit_sessions":
                                config.OpcUaAuditSessions = paramValue?.ToLower() == "true" || paramValue == "1";
                                break;
                            case "opcuaquotapollintervalseconds":
                            case "opcua_quota_poll_interval_seconds":
                            case "opcua_quotapollinterval":
                                if (int.TryParse(paramValue, out int quotaPoll) && quotaPoll >= 5 && quotaPoll <= 3600)
                                    config.OpcUaQuotaPollIntervalSeconds = quotaPoll;
                                break;

                            // ═══════════════════════════════════════════════════════════════
                            // �💾 BACKUP SYSTEM
                            // ═══════════════════════════════════════════════════════════════
                            case "backupenabled":
                            case "backup_enabled":
                                config.BackupEnabled = paramValue?.ToLower() == "true" || paramValue == "1";
                                break;
                            case "backupintervalhours":
                            case "backup_intervalhours":
                            case "backup_interval_hours":
                                if (int.TryParse(paramValue, out int bkpInterval))
                                    config.BackupIntervalHours = Math.Max(0, bkpInterval);
                                break;
                            case "backupretentiondays":
                            case "backup_retentiondays":
                            case "backup_retention_days":
                                if (int.TryParse(paramValue, out int bkpRetDays))
                                    config.BackupRetentionDays = Math.Max(0, bkpRetDays);
                                break;
                            case "backupsignenabled":
                            case "backup_signenabled":
                            case "backup_sign_enabled":
                                config.BackupSignEnabled = paramValue?.ToLower() == "true" || paramValue == "1";
                                break;
                            case "backupremoteenabled":
                            case "backup_remoteenabled":
                            case "backup_remote_enabled":
                                config.BackupRemoteEnabled = paramValue?.ToLower() == "true" || paramValue == "1";
                                break;
                            case "backupremoteurl":
                            case "backup_remoteurl":
                            case "backup_remote_url":
                                config.BackupRemoteUrl = paramValue ?? "";
                                break;
                            case "backupremoteapikey":
                            case "backup_remoteapikey":
                            case "backup_remote_apikey":
                                config.BackupRemoteApiKey = paramValue ?? "";
                                break;
                            case "backupbeforerestore":
                            case "backup_beforerestore":
                            case "backup_before_restore":
                                config.BackupBeforeRestore = paramValue?.ToLower() == "true" || paramValue == "1";
                                break;
                            case "backupmaxbackups":
                            case "backup_maxbackups":
                            case "backup_max_backups":
                                if (int.TryParse(paramValue, out int bkpMax))
                                    config.BackupMaxBackups = Math.Max(0, bkpMax);
                                break;

                            // ═══════════════════════════════════════════════════════════════
                            // 🌡️ TME TEMPERATURE SENSORS - Papouch TME (HTTP)
                            // ═══════════════════════════════════════════════════════════════
                            case "enabletme1":
                            case "enable_tme1":
                            case "enable_tme_1":
                                var tme1Value = paramValue?.ToLower()?.Trim() ?? "";
                                config.EnableTME1 = tme1Value == "true" || tme1Value == "1" || tme1Value == "on" || tme1Value == "yes";
                                break;
                            case "uri_tme1":
                            case "uritme1":
                                if (!string.IsNullOrWhiteSpace(paramValue))
                                    config.UriTME1 = paramValue.Trim();
                                break;
                            case "ads_tme1":
                            case "adstme1":
                                if (!string.IsNullOrWhiteSpace(paramValue))
                                    config.AdsTME1 = paramValue.Trim();
                                break;
                            case "ads_status_tme1":
                            case "adsstatustme1":
                            case "ads_statustme1":
                                if (!string.IsNullOrWhiteSpace(paramValue))
                                    config.AdsStatusTME1 = paramValue.Trim();
                                break;
                            case "enabletme2":
                            case "enable_tme2":
                            case "enable_tme_2":
                                var tme2Value = paramValue?.ToLower()?.Trim() ?? "";
                                config.EnableTME2 = tme2Value == "true" || tme2Value == "1" || tme2Value == "on" || tme2Value == "yes";
                                break;
                            case "uri_tme2":
                            case "uritme2":
                                if (!string.IsNullOrWhiteSpace(paramValue))
                                    config.UriTME2 = paramValue.Trim();
                                break;
                            case "ads_tme2":
                            case "adstme2":
                                if (!string.IsNullOrWhiteSpace(paramValue))
                                    config.AdsTME2 = paramValue.Trim();
                                break;
                            case "ads_status_tme2":
                            case "adsstatustme2":
                            case "ads_statustme2":
                                if (!string.IsNullOrWhiteSpace(paramValue))
                                    config.AdsStatusTME2 = paramValue.Trim();
                                break;

                            // ═══ SMM (Statistics & Maintenance Module) — DEC-019/024/026 ═══
                            case "systemdeliverydate":
                            case "system_delivery_date":
                                if (!string.IsNullOrWhiteSpace(paramValue))
                                {
                                    // Probar parseo en formatos comunes (ISO, DD/MM/YYYY, DD-MM-YYYY).
                                    var formats = new[] {
                                        "yyyy-MM-dd", "yyyy/MM/dd",
                                        "dd/MM/yyyy", "dd-MM-yyyy",
                                        "MM/dd/yyyy", "yyyy-MM-ddTHH:mm:ss"
                                    };
                                    if (System.DateTime.TryParseExact(paramValue.Trim(), formats,
                                            System.Globalization.CultureInfo.InvariantCulture,
                                            System.Globalization.DateTimeStyles.None, out var sdd)
                                        || System.DateTime.TryParse(paramValue.Trim(), out sdd))
                                    {
                                        config.SystemDeliveryDate = sdd;
                                    }
                                    else
                                    {
                                        _logger.LogWarning("⚠️ SMM: SystemDeliveryDate inválida '{Val}' (formatos esperados: YYYY-MM-DD o DD/MM/YYYY). Se ignora.", paramValue);
                                    }
                                }
                                break;

                            case "continuousreadtime":
                            case "continuous_read_time":
                                // Regla R16 (DEC-026): valida formato HH:mm 00-23 horas, 00-59 minutos.
                                // Se aceptan también HH:mm:ss (Excel suele guardar el campo como hora
                                // con segundos, ej. "23:59:00"). Si llegan segundos, se descartan y se
                                // normaliza a HH:mm para mantener consistencia interna.
                                // Vacío/ausente = mantener default "23:59".
                                if (!string.IsNullOrWhiteSpace(paramValue))
                                {
                                    var trimmed = paramValue.Trim();
                                    var r16 = new System.Text.RegularExpressions.Regex(@"^([01]\d|2[0-3]):[0-5]\d(:[0-5]\d)?$");
                                    if (r16.IsMatch(trimmed))
                                    {
                                        // Normalizar a HH:mm (quitar segundos si vienen)
                                        config.ContinuousReadTime = trimmed.Length > 5 ? trimmed.Substring(0, 5) : trimmed;
                                    }
                                    else
                                    {
                                        _logger.LogWarning("⚠️ SMM R16: ContinuousReadTime '{Val}' formato inválido (esperado HH:mm o HH:mm:ss, 00:00-23:59). Usando default '23:59'.", trimmed);
                                    }
                                }
                                break;

                            default:
                                _logger.LogDebug("⚠️ Parámetro desconocido en System Config: {Param}", paramName);
                                break;
                        }

                        row++;
                    }

                    _logger.LogInformation("✅ Configuración del sistema cargada desde Excel:");
                    _logger.LogInformation("  - PlcPolling: {Enabled} ({Interval}ms)", config.EnablePlcPolling, config.PlcPollingInterval);
                    _logger.LogInformation("  - SignalR: {Enabled}", config.EnableSignalR);
                    _logger.LogInformation("  - Simulated PLC: {Enabled}", config.UseSimulatedPlc);
                    _logger.LogInformation("  - Database: {Enabled}", config.EnableDatabase);
                    _logger.LogInformation("  - 🔐 EnvironmentMode: {Mode}", config.EnvironmentMode);
                    _logger.LogInformation("  - 💻 IpcInfo: {Enabled} (Quick: {Quick}s, Full: {Full}m)", 
                        config.IpcInfoEnabled, config.IpcInfoQuickPollSeconds, config.IpcInfoFullPollMinutes);
                    _logger.LogInformation("  - 🚿 WashRecipe: {Enabled} (AutoLoad: {Var1}, AutoLoad2: {Var2})", 
                        config.WashRecipeEnabled, 
                        string.IsNullOrEmpty(config.WashRecipeAutoLoadVar) ? "N/A" : config.WashRecipeAutoLoadVar,
                        string.IsNullOrEmpty(config.WashRecipeAutoLoadVar2) ? "N/A" : config.WashRecipeAutoLoadVar2);
                    _logger.LogInformation("  - 🚆 TrainRecipe: {Enabled} (AutoLoad: {Var1}, AutoLoad2: {Var2})", 
                        config.TrainRecipeEnabled, 
                        string.IsNullOrEmpty(config.TrainRecipeAutoLoadVar) ? "N/A" : config.TrainRecipeAutoLoadVar,
                        string.IsNullOrEmpty(config.TrainRecipeAutoLoadVar2) ? "N/A" : config.TrainRecipeAutoLoadVar2);
                    _logger.LogInformation("  - ⚡ Semiautomatic: {Enabled}", config.SemiautomaticEnabled);
                    _logger.LogInformation("  - ⚡ FastConfiguration: {Enabled}", config.FastConfigurationEnabled);
                    _logger.LogInformation("  - � NxLog JSONL Export: {Enabled} (Retention: {Days} days, Source: {Source})", 
                        config.NxLogEnabled, config.NxLogRetentionDays, config.NxLogSourceName);
                    _logger.LogInformation("  - �📷 CameraZoomFactor: {Factor}", config.CameraZoomFactor);
                    _logger.LogInformation("  - 🌐 i18n: DefaultLanguage={Lang}, ExposeLabelIds={Expose}", 
                        config.DefaultLanguage, config.ExposeLabelIds);
                    _logger.LogInformation("  - 📦 Product: {Name} v{Version} by {Manufacturer}", 
                        config.ProductName, 
                        string.IsNullOrEmpty(config.ProductVersion) ? "(auto)" : config.ProductVersion,
                        config.ProductManufacturer);
                    _logger.LogInformation("  - 🌐 OPC/UA Server: {Enabled} (Port: {Port}, Security: {Policy}/{Mode})", 
                        config.OpcUaEnabled, config.OpcUaPort, config.OpcUaSecurityPolicy, config.OpcUaSecurityMode);
                    _logger.LogInformation("  - 🌡️ TME1: {Enabled} (URI: {URI}, ADS: {ADS})", 
                        config.EnableTME1, 
                        string.IsNullOrEmpty(config.UriTME1) ? "N/A" : config.UriTME1,
                        string.IsNullOrEmpty(config.AdsTME1) ? "N/A" : config.AdsTME1);
                    _logger.LogInformation("  - 🌡️ TME2: {Enabled} (URI: {URI}, ADS: {ADS})", 
                        config.EnableTME2, 
                        string.IsNullOrEmpty(config.UriTME2) ? "N/A" : config.UriTME2,
                        string.IsNullOrEmpty(config.AdsTME2) ? "N/A" : config.AdsTME2);

                    stopwatch.Stop();
                    _metricsService.RecordExcelLoadTime(stopwatch.Elapsed.TotalMilliseconds);
                    _logger.LogDebug("⏱️ System configuration loaded in {Time}ms", stopwatch.Elapsed.TotalMilliseconds);
                    
                    // 📋 EU CRA - Detectar cambios de valores sensibles vs snapshot anterior y emitir audit log.
                    // Solo se ejecuta cuando realmente se ha leído desde disco (no en cache hit).
                    SystemConfiguration? previousSnapshot;
                    lock (_cacheLock)
                    {
                        _lastKnownSystemConfig.TryGetValue(cacheKey, out previousSnapshot);
                        _lastKnownSystemConfig[cacheKey] = config;
                    }
                    if (previousSnapshot != null)
                    {
                        // Fire-and-forget: no bloqueamos la respuesta por el audit.
                        _ = LogSystemConfigDiffAsync(previousSnapshot, config, fullPath);
                    }

                    // ✅ GUARDAR EN CACHÉ POR ARCHIVO
                    lock (_cacheLock)
                    {
                        _systemConfigCache[cacheKey] = (config, DateTime.Now);
                    }
                    _logger.LogDebug("💾 Configuración guardada en caché para {Path} (válida por {Minutes} minutos)", 
                        Path.GetFileName(fullPath), _cacheExpiration.TotalMinutes);
                    
                    return config;
                }
            }
            catch (Exception ex)
            {
                stopwatch.Stop();
                _logger.LogError(ex, "Error loading system configuration from Excel: {Message}", ex.Message);
                
                var errorConfig = new SystemConfiguration();
                
                // ✅ CACHEAR CONFIG POR DEFECTO TAMBIÉN EN ERROR
                lock (_cacheLock)
                {
                    _systemConfigCache[cacheKey] = (errorConfig, DateTime.Now);
                }
                
                return errorConfig;
            }
        }

        // Métodos helper para parsing
        private bool ParseBool(string value, bool defaultValue)
        {
            if (string.IsNullOrWhiteSpace(value)) return defaultValue;
            
            value = value.ToLowerInvariant();
            if (value == "true" || value == "1" || value == "yes" || value == "si" || value == "sí" || value == "enabled")
                return true;
            if (value == "false" || value == "0" || value == "no" || value == "disabled")
                return false;
            
            return defaultValue;
        }

        private int ParseInt(string value, int defaultValue)
        {
            if (string.IsNullOrWhiteSpace(value)) return defaultValue;
            return int.TryParse(value, out int result) ? result : defaultValue;
        }
        
        /// <summary>
        /// Carga modelos 3D con children desde Excel (hoja "3D_Models")
        /// </summary>
        public async Task<List<Model3DConfig>> Load3DModelsAsync(string filePath)
        {
            try
            {
                var fullPath = Path.IsPathFullyQualified(filePath) ? filePath : Path.Combine(_configFolder, filePath);
                
                if (!File.Exists(fullPath))
                {
                    _logger.LogWarning("Excel file not found: {Path}", fullPath);
                    return new List<Model3DConfig>();
                }
                
                _logger.LogInformation("📂 Loading 3D models from Excel: {Path}", fullPath);
                
                // 🔄 Usar método con reintentos para manejar bloqueos temporales de Excel
                using (var stream = OpenExcelFileWithRetry(fullPath))
                {
                    _logger.LogInformation("📂 Excel stream opened: {Type}, Length={Length}, CanRead={CanRead}", 
                        stream.GetType().Name, stream.Length, stream.CanRead);
                    using (var package = new XLWorkbook(stream))
                    {
                        var sheetNames = package.Worksheets.Select(ws => ws.Name).ToList();
                        _logger.LogInformation("📂 Excel sheets found: [{Sheets}]", string.Join(", ", sheetNames));
                        var models = await LoadModels3DFromSheetAsync(package);
                        _logger.LogInformation("✅ Loaded {Count} 3D models (with {ChildCount} total children)", 
                            models.Count, models.Sum(m => m.Children.Count));
                        return models;
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error loading 3D models from Excel");
                return new List<Model3DConfig>();
            }
        }

        #region Alarm System Loading
        
        /// <summary>
        /// Carga la configuración de alarmas desde la hoja "Alarms" del Excel.
        /// Estructura esperada (ISO 639-2 de 3 letras):
        /// - Columna A: Index (1-based, corresponde al array PLC)
        /// - Columna B: Alarm_SPA (texto español para Alarm[Index])
        /// - Columna C: Notification_SPA (texto español para Notification[Index])
        /// - Columna D: Info_SPA (texto español para Info[Index])
        /// - Columna E: Alarm_ENG (texto inglés para Alarm[Index])
        /// - Columna F: Notification_ENG (texto inglés para Notification[Index])
        /// - Columna G: Info_ENG (texto inglés para Info[Index])
        /// - Columnas H-M: Más idiomas (ITA, FRA, RUS, etc.) si existen
        /// Variables PLC generadas: MAIN.fbMachine.st_alarmPc.{Type}[Index]
        /// </summary>
        public async Task<AlarmConfiguration> LoadAlarmsAsync(string filePath)
        {
            var fullPath = Path.IsPathFullyQualified(filePath) ? filePath : Path.Combine(_configFolder, filePath);
            var config = new AlarmConfiguration
            {
                SourceFile = fullPath,
                LoadedAt = DateTime.Now
            };
            
            try
            {
                if (!File.Exists(fullPath))
                {
                    _logger.LogWarning("🔔 Excel file not found: {Path}. Returning empty alarm configuration.", fullPath);
                    return config;
                }
                
                // 🔄 Usar método con reintentos para manejar bloqueos temporales de Excel
                using var stream = OpenExcelFileWithRetry(fullPath);
                using var package = new XLWorkbook(stream);
                
                // 📋 Listar todas las hojas disponibles para debugging
                var availableSheets = package.Worksheets.Select(ws => ws.Name).ToList();
                _logger.LogInformation("🔔 Hojas disponibles en Excel: [{Sheets}]", string.Join(", ", availableSheets));
                
                // Buscar hoja "Alarms" (varios nombres posibles)
                var sheet = FindWorksheet(package, "Alarms")
                         ?? FindWorksheet(package, "ALARMS")
                         ?? FindWorksheet(package, "Alarmas")
                         ?? FindWorksheet(package, "2) Alarms");
                
                if (sheet == null)
                {
                    _logger.LogWarning("🔔 No se encontró hoja 'Alarms' en Excel {Path}. Hojas disponibles: [{Sheets}]", fullPath, string.Join(", ", availableSheets));
                    return config;
                }
                
                _logger.LogInformation("🔔 Cargando alarmas desde hoja: '{SheetName}'", sheet.Name);
                
                // Detectar idiomas disponibles desde encabezados (fila 1)
                var columnMapping = DetectAlarmColumnMapping(sheet);
                config.AvailableLanguages = columnMapping.Keys.ToList();
                _logger.LogInformation("🔔 Idiomas detectados: {Languages}", string.Join(", ", config.AvailableLanguages));
                
                // Leer definiciones de alarmas (fila 2 en adelante)
                int row = 2;
                int emptyRows = 0;
                const int maxEmptyRows = 50; // Permitir hasta 50 filas vacías consecutivas
                const int maxRow = 500; // Límite de seguridad
                
                _logger.LogInformation("🔔 Iniciando lectura de alarmas desde fila 2...");
                
                while (row <= maxRow && emptyRows < maxEmptyRows)
                {
                    var indexCell = sheet.Cell($"A{row}").GetString().Trim();
                    
                    // Debug: mostrar las primeras 5 filas
                    if (row <= 6)
                    {
                        _logger.LogInformation("🔔 Fila {Row}: A='{IndexCell}', B='{ColB}', C='{ColC}', D='{ColD}'", 
                            row, indexCell, 
                            sheet.Cell($"B{row}").GetString().Trim(),
                            sheet.Cell($"C{row}").GetString().Trim(),
                            sheet.Cell($"D{row}").GetString().Trim());
                    }
                    
                    if (string.IsNullOrWhiteSpace(indexCell))
                    {
                        emptyRows++;
                        row++;
                        continue;
                    }
                    
                    emptyRows = 0; // Reset contador de filas vacías
                    
                    if (!int.TryParse(indexCell, out int index))
                    {
                        _logger.LogWarning("🔔 Fila {Row}: índice inválido '{Index}', saltando", row, indexCell);
                        row++;
                        continue;
                    }
                    
                    // Leer textos de Alarm para cada idioma
                    var alarmTexts = ReadAlarmTextsForType(sheet, row, "Alarm", columnMapping);
                    if (alarmTexts.Any(t => !string.IsNullOrWhiteSpace(t.Value)))
                    {
                        config.Alarms.Add(new AlarmDefinition
                        {
                            Index = index,
                            Type = AlarmType.Alarm,
                            PlcVariable = $"MAIN.fbMachine.st_alarmPc[{index}].Alarm",
                            Texts = alarmTexts
                        });
                    }
                    
                    // Leer textos de Notification para cada idioma
                    var notificationTexts = ReadAlarmTextsForType(sheet, row, "Notification", columnMapping);
                    if (notificationTexts.Any(t => !string.IsNullOrWhiteSpace(t.Value)))
                    {
                        config.Notifications.Add(new AlarmDefinition
                        {
                            Index = index,
                            Type = AlarmType.Notification,
                            PlcVariable = $"MAIN.fbMachine.st_alarmPc[{index}].Notification",
                            Texts = notificationTexts
                        });
                    }
                    
                    // Leer textos de Info para cada idioma
                    var infoTexts = ReadAlarmTextsForType(sheet, row, "Info", columnMapping);
                    if (infoTexts.Any(t => !string.IsNullOrWhiteSpace(t.Value)))
                    {
                        config.Infos.Add(new AlarmDefinition
                        {
                            Index = index,
                            Type = AlarmType.Info,
                            PlcVariable = $"MAIN.fbMachine.st_alarmPc[{index}].Info",
                            Texts = infoTexts
                        });
                    }
                    
                    row++;
                }
                
                _logger.LogInformation("🔔 Alarmas cargadas: {Alarms} Alarm, {Notifications} Notification, {Infos} Info (Total: {Total})",
                    config.Alarms.Count, config.Notifications.Count, config.Infos.Count, config.TotalCount);
                
                return config;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "🔔 Error loading alarms from Excel: {Path}", fullPath);
                return config;
            }
        }
        
        /// <summary>
        /// Detecta el mapeo de columnas por idioma desde los encabezados (ISO 639-2: SPA, ENG, ITA, FRA, etc.)
        /// Estructura: Alarm_SPA, Notification_SPA, Info_SPA, Alarm_ENG, Notification_ENG, Info_ENG, ...
        /// </summary>
        private Dictionary<string, AlarmColumnSet> DetectAlarmColumnMapping(IXLWorksheet sheet)
        {
            var mapping = new Dictionary<string, AlarmColumnSet>();
            
            // Escanear encabezados desde columna B hasta que estén vacíos
            int col = 2; // B = 2
            const int maxCol = 50; // Límite de seguridad
            
            while (col <= maxCol)
            {
                var header = sheet.Cell(1, col).GetString().Trim();
                
                if (string.IsNullOrWhiteSpace(header))
                {
                    col++;
                    continue;
                }
                
                // Quitar paréntesis si existen: (Alarm_SPA) → Alarm_SPA
                header = header.TrimStart('(').TrimEnd(')');
                
                // Parsear encabezado (formato: Type_LANG, ej: Alarm_SPA, Notification_ENG).
                // Se admite tanto separador '_' como espacio (ej: "Alarm DEU"), de modo que
                // cualquier idioma nuevo (DEU, POR, …) se detecta igual que los existentes.
                var parts = header.Split(new[] { '_', ' ' }, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length >= 2)
                {
                    var alarmType = parts[0]; // Alarm, Notification, Info
                    var langCode = parts[^1].ToUpperInvariant(); // SPA, ENG, ITA, etc.
                    
                    // Crear entrada para el idioma si no existe
                    if (!mapping.ContainsKey(langCode))
                    {
                        mapping[langCode] = new AlarmColumnSet { Language = langCode };
                    }
                    
                    // Asignar columna según tipo
                    switch (alarmType.ToLower())
                    {
                        case "alarm":
                            mapping[langCode].AlarmColumn = col;
                            break;
                        case "notification":
                            mapping[langCode].NotificationColumn = col;
                            break;
                        case "info":
                            mapping[langCode].InfoColumn = col;
                            break;
                    }
                }
                
                col++;
            }
            
            // Si no se detectaron idiomas, usar valores por defecto (B, C, D = SPA; E, F, G = ENG)
            if (mapping.Count == 0)
            {
                _logger.LogWarning("🔔 No se detectaron encabezados de idioma, usando valores por defecto");
                mapping["SPA"] = new AlarmColumnSet { Language = "SPA", AlarmColumn = 2, NotificationColumn = 3, InfoColumn = 4 };
                mapping["ENG"] = new AlarmColumnSet { Language = "ENG", AlarmColumn = 5, NotificationColumn = 6, InfoColumn = 7 };
            }
            
            // Log de mapeo detectado
            foreach (var kvp in mapping)
            {
                _logger.LogDebug("🔔 Idioma {Lang}: Alarm=Col{A}, Notification=Col{N}, Info=Col{I}",
                    kvp.Key, kvp.Value.AlarmColumn, kvp.Value.NotificationColumn, kvp.Value.InfoColumn);
            }
            
            return mapping;
        }
        
        /// <summary>
        /// Estructura para almacenar columnas por idioma
        /// </summary>
        private class AlarmColumnSet
        {
            public string Language { get; set; } = string.Empty;
            public int AlarmColumn { get; set; }
            public int NotificationColumn { get; set; }
            public int InfoColumn { get; set; }
        }
        
        /// <summary>
        /// Lee los textos multilenguaje de un tipo de alarma específico
        /// </summary>
        private Dictionary<string, string> ReadAlarmTextsForType(
            IXLWorksheet sheet, 
            int row, 
            string alarmType, 
            Dictionary<string, AlarmColumnSet> columnMapping)
        {
            var texts = new Dictionary<string, string>();
            
            foreach (var kvp in columnMapping)
            {
                var langCode = kvp.Key;
                var columns = kvp.Value;
                
                int col = alarmType.ToLower() switch
                {
                    "alarm" => columns.AlarmColumn,
                    "notification" => columns.NotificationColumn,
                    "info" => columns.InfoColumn,
                    _ => 0
                };
                
                if (col > 0)
                {
                    var text = sheet.Cell(row, col).GetString()?.Trim();
                    if (!string.IsNullOrWhiteSpace(text))
                    {
                        texts[langCode] = text;
                    }
                }
            }
            
            // Fallback: si falta un idioma principal, copiar del otro
            if (!texts.ContainsKey("ENG") && texts.ContainsKey("SPA"))
            {
                texts["ENG"] = texts["SPA"];
            }
            if (!texts.ContainsKey("SPA") && texts.ContainsKey("ENG"))
            {
                texts["SPA"] = texts["ENG"];
            }
            
            return texts;
        }
        
        #endregion
        
        #region Settings Page (Machine Configuration Parameters)
        
        /// <summary>
        /// Carga la configuración de parámetros de máquina desde la hoja "setting page" del Excel.
        /// Lee parámetros Bool (B, C, D), Int (F, G, H) y LongReal (J, K, L) a partir de la fila 2.
        /// </summary>
        /// <param name="filePath">Ruta al archivo Excel</param>
        /// <returns>Configuración de settings con los tres tipos de parámetros</returns>
        public async Task<SettingsPageConfiguration> LoadSettingsPageAsync(string filePath)
        {
            var config = new SettingsPageConfiguration();
            
            try
            {
                var fullPath = Path.IsPathFullyQualified(filePath) ? filePath : Path.Combine(_configFolder, filePath);
                
                if (!File.Exists(fullPath))
                {
                    _logger.LogWarning("⚙️ Excel file not found for settings page: {Path}", fullPath);
                    return config;
                }
                
                _logger.LogInformation("⚙️ Loading machine settings from Excel: {Path}", fullPath);
                
                // 🔄 Usar método con reintentos para manejar bloqueos temporales de Excel
                using (var stream = OpenExcelFileWithRetry(fullPath))
                using (var package = new XLWorkbook(stream))
                {
                    // Buscar hoja "setting page" (case-insensitive)
                    var sheet = package.Worksheets
                        .FirstOrDefault(ws => ws.Name.Equals("setting page", StringComparison.OrdinalIgnoreCase));
                    
                    if (sheet == null)
                    {
                        _logger.LogWarning("⚙️ Sheet 'setting page' not found in Excel file");
                        return config;
                    }
                    
                    // === Leer títulos de secciones desde las celdas A2, E2, L2 ===
                    var boolTitle = sheet.Cell("A2").GetString()?.Trim();
                    if (!string.IsNullOrEmpty(boolTitle))
                    {
                        config.BoolSectionTitle = boolTitle;
                        _logger.LogDebug("⚙️ Bool section title from A2: {Title}", boolTitle);
                    }
                    
                    var intTitle = sheet.Cell("E2").GetString()?.Trim();
                    if (!string.IsNullOrEmpty(intTitle))
                    {
                        config.IntSectionTitle = intTitle;
                        _logger.LogDebug("⚙️ Int section title from E2: {Title}", intTitle);
                    }
                    
                    var longRealTitle = sheet.Cell("L2").GetString()?.Trim();
                    if (!string.IsNullOrEmpty(longRealTitle))
                    {
                        config.LongRealSectionTitle = longRealTitle;
                        _logger.LogDebug("⚙️ LongReal section title from L2: {Title}", longRealTitle);
                    }
                    
                    var longReal2Title = sheet.Cell("T2").GetString()?.Trim();
                    if (!string.IsNullOrEmpty(longReal2Title))
                    {
                        config.LongReal2SectionTitle = longReal2Title;
                        _logger.LogDebug("⚙️ LongReal2 section title from T2: {Title}", longReal2Title);
                    }
                    
                    // Leer datos desde la fila 2 (títulos y datos en la misma fila)
                    int row = 2;
                    int maxEmptyRows = 5; // Permitir hasta 5 filas vacías consecutivas
                    int consecutiveEmpty = 0;
                    
                    while (consecutiveEmpty < maxEmptyRows)
                    {
                        bool hasData = false;
                        
                        // === BOOL: Columnas B (Nombre), C (Imagen), D (Variable PLC) ===
                        var boolName = sheet.Cell($"B{row}").GetString()?.Trim();
                        var boolImage = sheet.Cell($"C{row}").GetString()?.Trim();
                        var boolPlcVar = sheet.Cell($"D{row}").GetString()?.Trim();
                        
                        if (!string.IsNullOrEmpty(boolName) && !string.IsNullOrEmpty(boolPlcVar))
                        {
                            config.BoolSettings.Add(new ExcelBoolSetting
                            {
                                Name = boolName,
                                ImagePath = string.IsNullOrEmpty(boolImage) ? null : boolImage,
                                PlcVariable = boolPlcVar,
                                RowIndex = row - 1 // 0-based index
                            });
                            hasData = true;
                            _logger.LogDebug("⚙️ Bool setting [{Row}]: {Name} -> {PlcVar}", row, boolName, boolPlcVar);
                        }
                        
                        // === INT: Columnas F (Nombre), G (Imagen), H (Variable PLC), I (Min), J (Max), K (Unidad) ===
                        var intName = sheet.Cell($"F{row}").GetString()?.Trim();
                        var intImage = sheet.Cell($"G{row}").GetString()?.Trim();
                        var intPlcVar = sheet.Cell($"H{row}").GetString()?.Trim();
                        
                        if (!string.IsNullOrEmpty(intName) && !string.IsNullOrEmpty(intPlcVar))
                        {
                            var intSetting = new ExcelIntSetting
                            {
                                Name = intName,
                                ImagePath = string.IsNullOrEmpty(intImage) ? null : intImage,
                                PlcVariable = intPlcVar,
                                RowIndex = row - 1
                            };
                            
                            // Leer Min (columna I)
                            var minVal = sheet.Cell($"I{row}").GetString()?.Trim();
                            if (int.TryParse(minVal, out var minInt))
                                intSetting.MinValue = minInt;
                            
                            // Leer Max (columna J)
                            var maxVal = sheet.Cell($"J{row}").GetString()?.Trim();
                            if (int.TryParse(maxVal, out var maxInt))
                                intSetting.MaxValue = maxInt;
                            
                            // Leer Unidad (columna K)
                            var unit = sheet.Cell($"K{row}").GetString()?.Trim();
                            if (!string.IsNullOrEmpty(unit))
                                intSetting.Unit = unit;
                            
                            config.IntSettings.Add(intSetting);
                            hasData = true;
                            _logger.LogDebug("⚙️ Int setting [{Row}]: {Name} -> {PlcVar} (Min:{Min}, Max:{Max}, Unit:{Unit})", 
                                row, intName, intPlcVar, intSetting.MinValue, intSetting.MaxValue, intSetting.Unit);
                        }
                        
                        // === LONGREAL: Columnas M (Nombre), N (Imagen), O (Variable PLC), P (Min), Q (Max), R (Decimales), S (Unidad) ===
                        var lrealName = sheet.Cell($"M{row}").GetString()?.Trim();
                        var lrealImage = sheet.Cell($"N{row}").GetString()?.Trim();
                        var lrealPlcVar = sheet.Cell($"O{row}").GetString()?.Trim();
                        
                        if (!string.IsNullOrEmpty(lrealName) && !string.IsNullOrEmpty(lrealPlcVar))
                        {
                            var lrealSetting = new ExcelLongRealSetting
                            {
                                Name = lrealName,
                                ImagePath = string.IsNullOrEmpty(lrealImage) ? null : lrealImage,
                                PlcVariable = lrealPlcVar,
                                RowIndex = row - 1
                            };
                            
                            // Leer min/max/decimals/unit desde columnas P, Q, R, S
                            var lrealMin = sheet.Cell($"P{row}").GetString()?.Trim();
                            var lrealMax = sheet.Cell($"Q{row}").GetString()?.Trim();
                            var lrealUnit = sheet.Cell($"S{row}").GetString()?.Trim();
                            
                            if (double.TryParse(lrealMin, System.Globalization.NumberStyles.Any, 
                                System.Globalization.CultureInfo.InvariantCulture, out var minDbl))
                                lrealSetting.MinValue = minDbl;
                            if (double.TryParse(lrealMax, System.Globalization.NumberStyles.Any, 
                                System.Globalization.CultureInfo.InvariantCulture, out var maxDbl))
                                lrealSetting.MaxValue = maxDbl;
                            lrealSetting.DecimalPlaces = GetDecimalPlaces(sheet.Cell($"R{row}"));
                            lrealSetting.Unit = string.IsNullOrEmpty(lrealUnit) ? null : lrealUnit;
                            
                            config.LongRealSettings.Add(lrealSetting);
                            hasData = true;
                            _logger.LogDebug("⚙️ LongReal setting [{Row}]: {Name} -> {PlcVar} (Min:{Min}, Max:{Max}, Dec:{Decimals}, Unit:{Unit})", 
                                row, lrealName, lrealPlcVar, lrealSetting.MinValue, lrealSetting.MaxValue, lrealSetting.DecimalPlaces, lrealSetting.Unit);
                        }
                        
                        // === LONGREAL2: Columnas U (Nombre), V (Imagen), W (Variable PLC), X (Min), Y (Max), Z (Decimales), AA (Unidad) ===
                        var lreal2Name = sheet.Cell($"U{row}").GetString()?.Trim();
                        var lreal2Image = sheet.Cell($"V{row}").GetString()?.Trim();
                        var lreal2PlcVar = sheet.Cell($"W{row}").GetString()?.Trim();
                        
                        if (!string.IsNullOrEmpty(lreal2Name) && !string.IsNullOrEmpty(lreal2PlcVar))
                        {
                            var lreal2Setting = new ExcelLongRealSetting
                            {
                                Name = lreal2Name,
                                ImagePath = string.IsNullOrEmpty(lreal2Image) ? null : lreal2Image,
                                PlcVariable = lreal2PlcVar,
                                RowIndex = row - 1
                            };
                            
                            // Leer min/max/decimals/unit desde columnas X, Y, Z, AA
                            var lreal2Min = sheet.Cell($"X{row}").GetString()?.Trim();
                            var lreal2Max = sheet.Cell($"Y{row}").GetString()?.Trim();
                            var lreal2Unit = sheet.Cell($"AA{row}").GetString()?.Trim();
                            
                            if (double.TryParse(lreal2Min, System.Globalization.NumberStyles.Any, 
                                System.Globalization.CultureInfo.InvariantCulture, out var min2Dbl))
                                lreal2Setting.MinValue = min2Dbl;
                            if (double.TryParse(lreal2Max, System.Globalization.NumberStyles.Any, 
                                System.Globalization.CultureInfo.InvariantCulture, out var max2Dbl))
                                lreal2Setting.MaxValue = max2Dbl;
                            lreal2Setting.DecimalPlaces = GetDecimalPlaces(sheet.Cell($"Z{row}"));
                            lreal2Setting.Unit = string.IsNullOrEmpty(lreal2Unit) ? null : lreal2Unit;
                            
                            config.LongReal2Settings.Add(lreal2Setting);
                            hasData = true;
                            _logger.LogDebug("⚙️ LongReal2 setting [{Row}]: {Name} -> {PlcVar} (Min:{Min}, Max:{Max}, Dec:{Decimals}, Unit:{Unit})", 
                                row, lreal2Name, lreal2PlcVar, lreal2Setting.MinValue, lreal2Setting.MaxValue, lreal2Setting.DecimalPlaces, lreal2Setting.Unit);
                        }
                        
                        // Controlar filas vacías consecutivas
                        if (hasData)
                        {
                            consecutiveEmpty = 0;
                        }
                        else
                        {
                            consecutiveEmpty++;
                        }
                        
                        row++;
                    }
                }
                
                _logger.LogInformation("⚙️ Settings page loaded: {BoolCount} bool, {IntCount} int, {LRealCount} longreal, {LReal2Count} longreal2 parameters",
                    config.BoolSettings.Count, config.IntSettings.Count, config.LongRealSettings.Count, config.LongReal2Settings.Count);
            }
            catch (FormatException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "⚙️ Error loading settings page from Excel: {Path}", filePath);
            }
            
            return await Task.FromResult(config);
        }
        
        #endregion
        
        /// <summary>
        /// Invalida el caché de configuración del sistema para forzar una recarga desde Excel.
        /// Si se proporciona filePath, solo invalida el cache de ese archivo.
        /// Si no se proporciona, invalida todo el cache.
        /// </summary>
        public void InvalidateCache(string? filePath = null)
        {
            lock (_cacheLock)
            {
                if (string.IsNullOrEmpty(filePath))
                {
                    // Invalidar todo el cache
                    _systemConfigCache.Clear();
                    _stateColorsCache.Clear();
                    _variableViewsCache.Clear();
                    _elementsInfoSettingCache.Clear();
                    _manualPageCache.Clear();
                    _logger.LogInformation("🔄 Todo el caché invalidado - se recargará en la próxima petición");
                }
                else
                {
                    // Invalidar solo el archivo específico
                    var fullPath = Path.IsPathFullyQualified(filePath) ? filePath : Path.Combine(_configFolder, filePath);
                    var cacheKey = fullPath.ToLowerInvariant();
                    
                    _systemConfigCache.Remove(cacheKey);
                    _stateColorsCache.Remove(cacheKey);
                    _variableViewsCache.Remove(cacheKey);
                    _elementsInfoSettingCache.Remove(cacheKey);
                    _manualPageCache.Remove(cacheKey);
                    _logger.LogInformation("🔄 Caché invalidado para {Path} - se recargará en la próxima petición", Path.GetFileName(fullPath));
                }
            }
        }
        
        #region Wash Recipe Configuration
        
        /// <summary>
        /// Carga la configuración del editor de recetas de lavado desde la hoja "WashRecipe" del Excel.
        /// Estructura de columnas por fila (cada fila = una estación):
        /// - A2: Descripción nombre lavado (solo fila 2, título general)
        /// - A3: Variable PLC para nombre de receta (WSTRING)
        /// - B: Nombre de la estación
        /// - C: Imagen de la estación
        /// - D,E / F,G / ... / V,W: 10 pares de Variable PLC BOOL + Descripción
        /// - X,Y,Z,AA,AB / AC,AD,AE,AF,AG / ...: 10 grupos de Variable INT + Desc + Min + Max + Unidad
        /// </summary>
        public async Task<WashRecipeEditorConfiguration> LoadWashRecipeConfigAsync(string filePath)
        {
            var config = new WashRecipeEditorConfiguration();
            
            try
            {
                var fullPath = Path.IsPathFullyQualified(filePath) ? filePath : Path.Combine(_configFolder, filePath);
                
                if (!File.Exists(fullPath))
                {
                    _logger.LogWarning("🚿 Excel file not found for wash recipe: {Path}", fullPath);
                    return config;
                }
                
                _logger.LogInformation("🚿 Loading wash recipe configuration from Excel: {Path}", fullPath);
                
                await Task.Run(() =>
                {
                    // 🔄 Usar método con reintentos para manejar bloqueos temporales de Excel
                    using var stream = OpenExcelFileWithRetry(fullPath);
                    using var package = new XLWorkbook(stream);
                    
                    // Buscar hoja "WashRecipe" (case-insensitive)
                    var sheet = package.Worksheets
                        .FirstOrDefault(ws => ws.Name.Equals("WashRecipe", StringComparison.OrdinalIgnoreCase));
                    
                    if (sheet == null)
                    {
                        _logger.LogWarning("🚿 Sheet 'WashRecipe' not found in Excel file");
                        return;
                    }
                    
                    // Leer descripción del nombre de lavado desde A2
                    var recipeDesc = sheet.Cell("A2").GetString()?.Trim();
                    if (!string.IsNullOrEmpty(recipeDesc))
                    {
                        config.RecipeNameDescription = recipeDesc;
                        _logger.LogDebug("🚿 Recipe name description from A2: {Desc}", recipeDesc);
                    }
                    
                    // Leer variable PLC del nombre de receta desde A3
                    var recipeNamePlcVar = sheet.Cell("A3").GetString()?.Trim();
                    if (!string.IsNullOrEmpty(recipeNamePlcVar))
                    {
                        config.RecipeNamePlcVariable = recipeNamePlcVar;
                        _logger.LogDebug("🚿 Recipe name PLC variable from A3: {Var}", recipeNamePlcVar);
                    }
                    
                    // Leer variable PLC de la línea/número de receta desde A4
                    var recipeLinePlcVar = sheet.Cell("A4").GetString()?.Trim();
                    if (!string.IsNullOrEmpty(recipeLinePlcVar))
                    {
                        config.RecipeLineNumberPlcVariable = recipeLinePlcVar;
                        _logger.LogDebug("🚿 Recipe line number PLC variable from A4: {Var}", recipeLinePlcVar);
                    }
                    
                    // Leer configuración de escritura alternativa desde A13 (ON/OFF)
                    var alternateWriteEnabled = sheet.Cell("A13").GetString()?.Trim()?.ToUpperInvariant();
                    if (alternateWriteEnabled == "ON")
                    {
                        config.AlternateWriteEnabled = true;
                        _logger.LogDebug("🚿 Alternate write enabled from A13: ON");
                        
                        // Leer prefijo PLC alternativo desde A14
                        var alternatePlcPrefix = sheet.Cell("A14").GetString()?.Trim();
                        if (!string.IsNullOrEmpty(alternatePlcPrefix))
                        {
                            config.AlternateWritePlcPrefix = alternatePlcPrefix;
                            _logger.LogDebug("🚿 Alternate PLC prefix from A14: {Prefix}", alternatePlcPrefix);
                        }
                    }
                    
                    // Definir columnas para parámetros BOOL (10 pares: Variable, Descripción)
                    // D-E, F-G, H-I, J-K, L-M, N-O, P-Q, R-S, T-U, V-W
                    var boolColumns = new (string VarCol, string DescCol)[]
                    {
                        ("D", "E"), ("F", "G"), ("H", "I"), ("J", "K"), ("L", "M"),
                        ("N", "O"), ("P", "Q"), ("R", "S"), ("T", "U"), ("V", "W")
                    };
                    
                    // Definir columnas para parámetros INT (10 grupos de 5: Variable, Descripción, Min, Max, Unidad)
                    // INT 1: X, Y, Z, AA, AB
                    // INT 2: AC, AD, AE, AF, AG
                    // INT 3: AH, AI, AJ, AK, AL
                    // INT 4: AM, AN, AO, AP, AQ
                    // INT 5: AR, AS, AT, AU, AV
                    // INT 6: AW, AX, AY, AZ, BA
                    // INT 7: BB, BC, BD, BE, BF
                    // INT 8: BG, BH, BI, BJ, BK
                    // INT 9: BL, BM, BN, BO, BP
                    // INT 10: BQ, BR, BS, BT, BU
                    var intColumns = new (string VarCol, string DescCol, string MinCol, string MaxCol, string UnitCol)[]
                    {
                        ("X", "Y", "Z", "AA", "AB"),
                        ("AC", "AD", "AE", "AF", "AG"),
                        ("AH", "AI", "AJ", "AK", "AL"),
                        ("AM", "AN", "AO", "AP", "AQ"),
                        ("AR", "AS", "AT", "AU", "AV"),
                        ("AW", "AX", "AY", "AZ", "BA"),
                        ("BB", "BC", "BD", "BE", "BF"),
                        ("BG", "BH", "BI", "BJ", "BK"),
                        ("BL", "BM", "BN", "BO", "BP"),
                        ("BQ", "BR", "BS", "BT", "BU")
                    };
                    
                    // Leer estaciones desde fila 2 en adelante
                    int row = 2;
                    int maxEmptyRows = 5;
                    int consecutiveEmpty = 0;
                    int stationIndex = 0;
                    
                    while (consecutiveEmpty < maxEmptyRows && stationIndex < 50) // Máximo 50 estaciones
                    {
                        var stationName = sheet.Cell($"B{row}").GetString()?.Trim();
                        var stationImage = sheet.Cell($"C{row}").GetString()?.Trim();
                        
                        // Verificar si hay algo en esta fila (nombre o al menos una variable)
                        bool hasData = !string.IsNullOrEmpty(stationName);
                        
                        // También verificar si hay variables configuradas aunque no haya nombre
                        if (!hasData)
                        {
                            foreach (var (varCol, _) in boolColumns)
                            {
                                if (!string.IsNullOrEmpty(sheet.Cell($"{varCol}{row}").GetString()?.Trim()))
                                {
                                    hasData = true;
                                    break;
                                }
                            }
                        }
                        
                        if (!hasData)
                        {
                            foreach (var (varCol, _, _, _, _) in intColumns)
                            {
                                if (!string.IsNullOrEmpty(sheet.Cell($"{varCol}{row}").GetString()?.Trim()))
                                {
                                    hasData = true;
                                    break;
                                }
                            }
                        }
                        
                        if (hasData)
                        {
                            consecutiveEmpty = 0;
                            
                            var station = new WashRecipeStation
                            {
                                Index = stationIndex,
                                ExcelRow = row,
                                Name = stationName ?? $"Estación {stationIndex + 1}",
                                ImagePath = string.IsNullOrEmpty(stationImage) ? null : stationImage
                            };
                            
                            // Leer parámetros BOOL
                            for (int i = 0; i < boolColumns.Length; i++)
                            {
                                var (varCol, descCol) = boolColumns[i];
                                var plcVar = sheet.Cell($"{varCol}{row}").GetString()?.Trim();
                                var desc = sheet.Cell($"{descCol}{row}").GetString()?.Trim();
                                
                                station.BoolParameters.Add(new WashRecipeBoolParam
                                {
                                    Index = i,
                                    PlcVariable = plcVar ?? string.Empty,
                                    Description = desc ?? $"Bool {i + 1}",
                                    Value = false // Valor inicial, se leerá del PLC
                                });
                            }
                            
                            // Leer parámetros INT (ahora con 5 columnas: Var, Desc, Min, Max, Unit)
                            for (int i = 0; i < intColumns.Length; i++)
                            {
                                var (varCol, descCol, minCol, maxCol, unitCol) = intColumns[i];
                                var plcVar = sheet.Cell($"{varCol}{row}").GetString()?.Trim();
                                var desc = sheet.Cell($"{descCol}{row}").GetString()?.Trim();
                                var minText = sheet.Cell($"{minCol}{row}").GetString()?.Trim();
                                var maxText = sheet.Cell($"{maxCol}{row}").GetString()?.Trim();
                                var unit = sheet.Cell($"{unitCol}{row}").GetString()?.Trim();
                                
                                var intParam = new WashRecipeIntParam
                                {
                                    Index = i,
                                    PlcVariable = plcVar ?? string.Empty,
                                    Description = desc ?? $"Int {i + 1}",
                                    Value = 0, // Valor inicial, se leerá del PLC
                                    Unit = string.IsNullOrEmpty(unit) ? null : unit
                                };
                                
                                // Parsear Min
                                if (int.TryParse(minText, out var minVal))
                                    intParam.MinValue = minVal;
                                
                                // Parsear Max
                                if (int.TryParse(maxText, out var maxVal))
                                    intParam.MaxValue = maxVal;
                                
                                station.IntParameters.Add(intParam);
                            }
                            
                            config.Stations.Add(station);
                            _logger.LogDebug("🚿 Station [{Index}] '{Name}': {BoolCount} bool params, {IntCount} int params",
                                stationIndex, station.Name, 
                                station.BoolParameters.Count(p => p.IsConfigured),
                                station.IntParameters.Count(p => p.IsConfigured));
                            
                            stationIndex++;
                        }
                        else
                        {
                            consecutiveEmpty++;
                        }
                        
                        row++;
                    }
                    
                    config.LoadedAt = DateTime.Now;
                    _logger.LogInformation("🚿 Loaded {Count} wash recipe stations from Excel", config.Stations.Count);
                });
                
                return config;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "🚿 Error loading wash recipe configuration from {FilePath}", filePath);
                return config;
            }
        }
        
        /// <summary>
        /// Cargar configuración de TrainRecipe desde Excel
        /// 
        /// Estructura de la hoja "TrainRecipe":
        /// - A2: Título/descripción del nombre del tren
        /// - A3: Variable PLC para nombre del tipo de tren
        /// - A4: Número de línea
        /// - B2-E2: Parámetros booleanos (nombre en fila 2, variable PLC en fila 3)
        /// - F2-M2: Parámetros decimales (nombre en fila 2, variable PLC en fila 3, min/max/unidad en filas 4-6)
        /// </summary>
        public async Task<TrainRecipeConfiguration> LoadTrainRecipeConfigAsync(string filePath)
        {
            var config = new TrainRecipeConfiguration();
            
            try
            {
                var fullPath = Path.IsPathFullyQualified(filePath) ? filePath : Path.Combine(_configFolder, filePath);
                
                if (!File.Exists(fullPath))
                {
                    _logger.LogWarning("🚆 Excel file not found for train recipe: {Path}", fullPath);
                    return config;
                }
                
                _logger.LogInformation("🚆 Loading train recipe configuration from Excel: {Path}", fullPath);
                
                await Task.Run(() =>
                {
                    // 🔄 Usar método con reintentos para manejar bloqueos temporales de Excel
                    using var stream = OpenExcelFileWithRetry(fullPath);
                    using var package = new XLWorkbook(stream);
                    
                    // Buscar hoja "TrainRecipe" (case-insensitive)
                    var sheet = package.Worksheets
                        .FirstOrDefault(ws => ws.Name.Equals("TrainRecipe", StringComparison.OrdinalIgnoreCase));
                    
                    if (sheet == null)
                    {
                        _logger.LogWarning("🚆 Sheet 'TrainRecipe' not found in Excel file");
                        return;
                    }
                    
                    // Leer descripción/título del nombre del tren desde A2
                    var titleLabel = sheet.Cell("A2").GetString()?.Trim();
                    if (!string.IsNullOrEmpty(titleLabel))
                    {
                        config.TitleLabel = titleLabel;
                        _logger.LogDebug("🚆 Train title label from A2: {Label}", titleLabel);
                    }
                    
                    // ============================================
                    // Leer nombres de secciones desde B2, F2, N2
                    // ============================================
                    var sectionBoolName = sheet.Cell("B2").GetString()?.Trim();
                    if (!string.IsNullOrEmpty(sectionBoolName))
                    {
                        config.SectionBoolName = sectionBoolName;
                        _logger.LogDebug("🚆 Section BOOL name from B2: {Name}", sectionBoolName);
                    }
                    
                    // Imagen de sección BOOL desde D2
                    var sectionBoolImage = sheet.Cell("D2").GetString()?.Trim();
                    if (!string.IsNullOrEmpty(sectionBoolImage))
                    {
                        config.SectionBoolImage = sectionBoolImage;
                        _logger.LogDebug("🚆 Section BOOL image from D2: {Image}", sectionBoolImage);
                    }
                    
                    var sectionDecimalName = sheet.Cell("F2").GetString()?.Trim();
                    if (!string.IsNullOrEmpty(sectionDecimalName))
                    {
                        config.SectionDecimalName = sectionDecimalName;
                        _logger.LogDebug("🚆 Section DECIMAL name from F2: {Name}", sectionDecimalName);
                    }
                    
                    // Imagen de sección DECIMAL desde H2
                    var sectionDecimalImage = sheet.Cell("H2").GetString()?.Trim();
                    if (!string.IsNullOrEmpty(sectionDecimalImage))
                    {
                        config.SectionDecimalImage = sectionDecimalImage;
                        _logger.LogDebug("🚆 Section DECIMAL image from H2: {Image}", sectionDecimalImage);
                    }
                    
                    var sectionGantryName = sheet.Cell("N2").GetString()?.Trim();
                    if (!string.IsNullOrEmpty(sectionGantryName))
                    {
                        config.SectionGantryName = sectionGantryName;
                        _logger.LogDebug("🚆 Section GANTRY name from N2: {Name}", sectionGantryName);
                    }
                    
                    // Leer variable PLC para el número de tablas activas del Gantry desde W2
                    // Valor 1 = 4 tablas (TAB1_*), Valor 2 = 8 tablas (TAB1_* + TAB2_*)
                    var gantryTableCountPlcVar = sheet.Cell("W2").GetString()?.Trim();
                    if (!string.IsNullOrEmpty(gantryTableCountPlcVar))
                    {
                        config.GantryTableCountPlcVariable = gantryTableCountPlcVar;
                        _logger.LogDebug("🚆 Gantry table count PLC variable from W2: {Var}", gantryTableCountPlcVar);
                    }
                    
                    // ============================================
                    // Leer plantillas de variables PLC para tablas de interpolación del Gantry (fila 2)
                    // Cada tabla tiene 4 columnas: Position_X, Position_Y, Speed_Y, FunctionType
                    // Las variables deben tener {index} como placeholder para el índice del array st_Points
                    // Ejemplo: "MAIN.fbMachine.st_TrainRecipe[1].st_Points[{index}].Position_X"
                    // ============================================
                    // TAB1_FW_UP:   AC=Position_X, AD=Position_Y, AE=Speed_Y, AF=FunctionType
                    // TAB1_FW_DOWN: AG=Position_X, AH=Position_Y, AI=Speed_Y, AJ=FunctionType
                    // TAB1_BW_UP:   AK=Position_X, AL=Position_Y, AM=Speed_Y, AN=FunctionType
                    // TAB1_BW_DOWN: AO=Position_X, AP=Position_Y, AQ=Speed_Y, AR=FunctionType
                    // TAB2_FW_UP:   AS=Position_X, AT=Position_Y, AU=Speed_Y, AV=FunctionType
                    // TAB2_FW_DOWN: AW=Position_X, AX=Position_Y, AY=Speed_Y, AZ=FunctionType
                    // TAB2_BW_UP:   BA=Position_X, BB=Position_Y, BC=Speed_Y, BD=FunctionType
                    // TAB2_BW_DOWN: BE=Position_X, BF=Position_Y, BG=Speed_Y, BH=FunctionType
                    // ============================================
                    
                    // Definición de tablas con columnas para variables de interpolación, número de líneas, min_height y max_height
                    // Columnas BI-BP: LineCount, BQ-BX: MinHeight, BY-CF: MaxHeight
                    var tableDefinitions = new[]
                    {
                        //  TableId         PosX   PosY   SpeedY FuncType LineCount MinHeight MaxHeight
                        ("TAB1_FW_UP",   "AC", "AD", "AE", "AF", "BI", "BQ", "BY"),
                        ("TAB1_FW_DOWN", "AG", "AH", "AI", "AJ", "BJ", "BR", "BZ"),
                        ("TAB1_BW_UP",   "AK", "AL", "AM", "AN", "BK", "BS", "CA"),
                        ("TAB1_BW_DOWN", "AO", "AP", "AQ", "AR", "BL", "BT", "CB"),
                        ("TAB2_FW_UP",   "AS", "AT", "AU", "AV", "BM", "BU", "CC"),
                        ("TAB2_FW_DOWN", "AW", "AX", "AY", "AZ", "BN", "BV", "CD"),
                        ("TAB2_BW_UP",   "BA", "BB", "BC", "BD", "BO", "BW", "CE"),
                        ("TAB2_BW_DOWN", "BE", "BF", "BG", "BH", "BP", "BX", "CF"),
                    };
                    
                    for (int i = 0; i < tableDefinitions.Length; i++)
                    {
                        var (tableId, colPosX, colPosY, colSpeedY, colFuncType, colLineCount, colMinHeight, colMaxHeight) = tableDefinitions[i];
                        
                        var posXTemplate = sheet.Cell($"{colPosX}2").GetString()?.Trim();
                        var posYTemplate = sheet.Cell($"{colPosY}2").GetString()?.Trim();
                        var speedYTemplate = sheet.Cell($"{colSpeedY}2").GetString()?.Trim();
                        var funcTypeTemplate = sheet.Cell($"{colFuncType}2").GetString()?.Trim();
                        var lineCountPlcVar = sheet.Cell($"{colLineCount}2").GetString()?.Trim();
                        var minHeightPlcVar = sheet.Cell($"{colMinHeight}2").GetString()?.Trim();
                        var maxHeightPlcVar = sheet.Cell($"{colMaxHeight}2").GetString()?.Trim();
                        
                        var table = new GantryInterpolationTable
                        {
                            TableId = tableId,
                            TableIndex = i,
                            PositionXPlcTemplate = posXTemplate ?? string.Empty,
                            PositionYPlcTemplate = posYTemplate ?? string.Empty,
                            SpeedYPlcTemplate = speedYTemplate ?? string.Empty,
                            FunctionTypePlcTemplate = funcTypeTemplate ?? string.Empty,
                            LineCountPlcVariable = lineCountPlcVar ?? string.Empty,
                            MinHeightPlcVariable = minHeightPlcVar ?? string.Empty,
                            MaxHeightPlcVariable = maxHeightPlcVar ?? string.Empty,
                        };
                        
                        config.GantryInterpolationTables.Add(table);
                        
                        if (table.IsConfigured)
                        {
                            _logger.LogDebug("🚆 Interpolation table {TableId}: PosX={PosX}, PosY={PosY}, Speed={Speed}, Func={Func}, LineCount={LineCount}, MinH={MinH}, MaxH={MaxH}",
                                tableId, posXTemplate, posYTemplate, speedYTemplate, funcTypeTemplate, lineCountPlcVar, minHeightPlcVar, maxHeightPlcVar);
                        }
                    }
                    
                    _logger.LogDebug("🚆 Loaded {Count} Gantry interpolation tables ({Configured} configured)",
                        config.GantryInterpolationTables.Count, 
                        config.GantryInterpolationTables.Count(t => t.IsConfigured));
                    
                    // Leer variable PLC del nombre del tren desde A3
                    var trainNamePlcVar = sheet.Cell("A3").GetString()?.Trim();
                    if (!string.IsNullOrEmpty(trainNamePlcVar))
                    {
                        config.TrainNamePlcVariable = trainNamePlcVar;
                        _logger.LogDebug("🚆 Train name PLC variable from A3: {Var}", trainNamePlcVar);
                    }
                    
                    // Leer variable PLC de la línea/número desde A4
                    var lineNumberPlcVar = sheet.Cell("A4").GetString()?.Trim();
                    if (!string.IsNullOrEmpty(lineNumberPlcVar))
                    {
                        config.LineNumberPlcVariable = lineNumberPlcVar;
                        _logger.LogDebug("🚆 Line number PLC variable from A4: {Var}", lineNumberPlcVar);
                    }
                    
                    // Leer variable PLC del trigger de escritura desde A5
                    // (Se pone en TRUE cuando escribimos al PLC, el PLC la pone en FALSE al recibir)
                    var writeTriggerPlcVar = sheet.Cell("A5").GetString()?.Trim();
                    if (!string.IsNullOrEmpty(writeTriggerPlcVar))
                    {
                        config.WriteTriggerPlcVariable = writeTriggerPlcVar;
                        _logger.LogDebug("🚆 Write trigger PLC variable from A5: {Var}", writeTriggerPlcVar);
                    }
                    
                    // ============================================
                    // ESTRUCTURA POR FILAS (cada fila = un parámetro)
                    // ============================================
                    // BOOL: C=Nombre, D=Imagen, E=Variable PLC
                    // DECIMAL: G=Nombre, H=Imagen, I=Variable PLC, J=Min, K=Max, L=Decimales, M=Unidad
                    // ============================================
                    
                    int row = 2;
                    int maxEmptyRows = 5;
                    int consecutiveEmpty = 0;
                    
                    while (consecutiveEmpty < maxEmptyRows && row < 100) // Máximo 100 filas
                    {
                        // Leer parámetro BOOL de esta fila (columnas C, D, E)
                        var boolName = sheet.Cell(row, 3).GetString()?.Trim();      // C = columna 3
                        var boolImage = sheet.Cell(row, 4).GetString()?.Trim();     // D = columna 4
                        var boolPlcVar = sheet.Cell(row, 5).GetString()?.Trim();    // E = columna 5
                        
                        // Leer parámetro DECIMAL de esta fila (columnas G, H, I, J, K, L, M)
                        var decName = sheet.Cell(row, 7).GetString()?.Trim();       // G = columna 7
                        var decImage = sheet.Cell(row, 8).GetString()?.Trim();      // H = columna 8
                        var decPlcVar = sheet.Cell(row, 9).GetString()?.Trim();     // I = columna 9
                        var decMin = sheet.Cell(row, 10).GetString()?.Trim();       // J = columna 10
                        var decMax = sheet.Cell(row, 11).GetString()?.Trim();       // K = columna 11
                        var decUnit = sheet.Cell(row, 13).GetString()?.Trim();      // M = columna 13
                        
                        bool hasData = false;
                        
                        // Agregar parámetro BOOL si tiene datos
                        if (!string.IsNullOrEmpty(boolName) || !string.IsNullOrEmpty(boolPlcVar))
                        {
                            config.BoolParameters.Add(new TrainRecipeParameter
                            {
                                Name = boolName ?? $"Bool_{row - 1}",
                                Image = boolImage,
                                PlcVariable = boolPlcVar,
                                DataType = "BOOL",
                                RowIndex = row
                            });
                            _logger.LogDebug("🚆 Bool param row {Row}: {Name} -> {Var}", row, boolName, boolPlcVar);
                            hasData = true;
                        }
                        
                        // Agregar parámetro DECIMAL si tiene datos
                        if (!string.IsNullOrEmpty(decName) || !string.IsNullOrEmpty(decPlcVar))
                        {
                            var param = new TrainRecipeParameter
                            {
                                Name = decName ?? $"Decimal_{row - 1}",
                                Image = decImage,
                                PlcVariable = decPlcVar,
                                DataType = "LREAL",
                                RowIndex = row
                            };
                            
                            // Parsear Min
                            if (!string.IsNullOrEmpty(decMin) && double.TryParse(decMin, 
                                System.Globalization.NumberStyles.Any, 
                                System.Globalization.CultureInfo.InvariantCulture, out var min))
                            {
                                param.MinValue = min;
                            }
                            
                            // Parsear Max
                            if (!string.IsNullOrEmpty(decMax) && double.TryParse(decMax, 
                                System.Globalization.NumberStyles.Any, 
                                System.Globalization.CultureInfo.InvariantCulture, out var max))
                            {
                                param.MaxValue = max;
                            }
                            
                            // Parsear Decimales (precisión)
                            param.Decimals = GetDecimalPlaces(sheet.Cell(row, 12));
                            
                            // Unidad
                            if (!string.IsNullOrEmpty(decUnit))
                            {
                                param.Unit = decUnit;
                            }
                            
                            config.DecimalParameters.Add(param);
                            _logger.LogDebug("🚆 Decimal param row {Row}: {Name} -> {Var} ({Min}-{Max} {Unit})", 
                                row, decName, decPlcVar, param.MinValue, param.MaxValue, param.Unit);
                            hasData = true;
                        }
                        
                        // ============================================
                        // Leer parámetro GANTRY CONFIG de esta fila (columnas O, P, Q, R, S, T, U, V)
                        // O=Nombre, P=Icono, Q=Variable PLC, R=Min, S=Max, T=Decimales, U=Unidad, V=Visibilidad
                        // ============================================
                        var gantryName = sheet.Cell(row, 15).GetString()?.Trim();      // O = columna 15
                        var gantryImage = sheet.Cell(row, 16).GetString()?.Trim();     // P = columna 16
                        var gantryPlcVar = sheet.Cell(row, 17).GetString()?.Trim();    // Q = columna 17
                        var gantryMin = sheet.Cell(row, 18).GetString()?.Trim();       // R = columna 18
                        var gantryMax = sheet.Cell(row, 19).GetString()?.Trim();       // S = columna 19
                        var gantryUnit = sheet.Cell(row, 21).GetString()?.Trim();      // U = columna 21
                        var gantryVisibility = sheet.Cell(row, 22).GetString()?.Trim(); // V = columna 22
                        
                        // Agregar parámetro GANTRY CONFIG si tiene nombre Y visibilidad
                        if (!string.IsNullOrEmpty(gantryName) && !string.IsNullOrEmpty(gantryVisibility))
                        {
                            var gantryParam = new GantryConfigParameter
                            {
                                Index = config.GantryConfigParameters.Count,
                                RowIndex = row,
                                Name = gantryName,
                                Image = gantryImage,
                                PlcVariable = gantryPlcVar ?? string.Empty,
                                Visibility = gantryVisibility
                            };
                            
                            // Parsear Min
                            if (!string.IsNullOrEmpty(gantryMin) && double.TryParse(gantryMin, 
                                System.Globalization.NumberStyles.Any, 
                                System.Globalization.CultureInfo.InvariantCulture, out var gMin))
                            {
                                gantryParam.MinValue = gMin;
                            }
                            
                            // Parsear Max
                            if (!string.IsNullOrEmpty(gantryMax) && double.TryParse(gantryMax, 
                                System.Globalization.NumberStyles.Any, 
                                System.Globalization.CultureInfo.InvariantCulture, out var gMax))
                            {
                                gantryParam.MaxValue = gMax;
                            }
                            
                            // Parsear Decimales
                            gantryParam.Decimals = GetDecimalPlaces(sheet.Cell(row, 20));
                            
                            // Unidad
                            if (!string.IsNullOrEmpty(gantryUnit))
                            {
                                gantryParam.Unit = gantryUnit;
                            }
                            
                            config.GantryConfigParameters.Add(gantryParam);
                            _logger.LogDebug("🚆 Gantry config param row {Row}: {Name} -> {Var} (Visibility: {Vis})", 
                                row, gantryName, gantryPlcVar, gantryVisibility);
                            hasData = true;
                        }
                        
                        if (hasData)
                        {
                            consecutiveEmpty = 0;
                        }
                        else
                        {
                            consecutiveEmpty++;
                        }
                        
                        row++;
                    }
                    
                    // PLC alternativo / receta 2 (igual que WashRecipe):
                    //   A13 = ON/OFF habilita, A14 = prefijo (sustituye "st_TrainRecipe"),
                    //   A15 = OFF excluye las tablas Gantry del PLC2 (por defecto se incluyen)
                    var alternateEnabled = sheet.Cell("A13").GetString()?.Trim()?.ToUpperInvariant();
                    var alternatePlcPrefix = sheet.Cell("A14").GetString()?.Trim();
                    var alternateGantry = sheet.Cell("A15").GetString()?.Trim()?.ToUpperInvariant();

                    config.AlternateWriteEnabled = alternateEnabled == "ON";
                    config.AlternatePlcPrefix = string.IsNullOrEmpty(alternatePlcPrefix) ? null : alternatePlcPrefix;
                    config.AlternateIncludeGantryTables = alternateGantry != "OFF";

                    if (config.AlternateWriteEnabled && string.IsNullOrEmpty(config.AlternatePlcPrefix))
                    {
                        _logger.LogWarning("🚆 TrainRecipe A13=ON pero A14 (prefijo PLC2) está vacío: la escritura al PLC2 quedará deshabilitada");
                        config.AlternateWriteEnabled = false;
                    }
                    else if (!config.AlternateWriteEnabled && !string.IsNullOrEmpty(config.AlternatePlcPrefix))
                    {
                        _logger.LogWarning("🚆 TrainRecipe A14 tiene prefijo '{Prefix}' pero A13 no es ON: PLC2 deshabilitado", config.AlternatePlcPrefix);
                    }
                    else if (config.AlternateWriteEnabled)
                    {
                        _logger.LogDebug("🚆 PLC2 habilitado: prefijo '{Prefix}', tablas Gantry {Gantry}",
                            config.AlternatePlcPrefix, config.AlternateIncludeGantryTables ? "incluidas" : "excluidas (A15=OFF)");
                    }
                    
                    _logger.LogInformation("🚆 Loaded TrainRecipe config: {BoolCount} bool params, {DecimalCount} decimal params, {GantryCount} gantry config params, {TableCount} interpolation tables ({TableConfigured} configured)", 
                        config.BoolParameters.Count, config.DecimalParameters.Count, config.GantryConfigParameters.Count, 
                        config.GantryInterpolationTables.Count, config.GantryInterpolationTables.Count(t => t.IsConfigured));
                });
                
                return config;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "🚆 Error loading train recipe configuration from {FilePath}", filePath);
                if (ex is FormatException) throw;
                return config;
            }
        }
        
        #endregion
        
        #region Manual Mode Page (Modo Manual/Mantenimiento)
        
        /// <summary>
        /// Carga la configuración del modo manual desde la hoja "Manual" del Excel.
        /// Estructura:
        ///   A2: Título de la vista
        ///   B2+: Descripción del elemento
        ///   C2+: Imagen del elemento
        ///   D2+: Variable PLC (BOOL)
        /// </summary>
        /// <param name="filePath">Ruta al archivo Excel</param>
        /// <returns>Configuración del modo manual con elementos controlables</returns>
        /// <summary>
        /// Caché de la hoja "Manual" por archivo Excel. El panel de modo manual consulta
        /// /api/manual-mode/states cada 500 ms y sin caché cada petición volvía a abrir y
        /// parsear el .xlsm completo (~1 MB). Se invalida por expiración, por InvalidateCache()
        /// o si cambia la fecha de modificación del archivo.
        /// </summary>
        private readonly Dictionary<string, (ManualPageExcelConfiguration Config, DateTime Timestamp, DateTime FileWriteTimeUtc)> _manualPageCache = new();

        public async Task<ManualPageExcelConfiguration> LoadManualPageAsync(string filePath)
        {
            var config = new ManualPageExcelConfiguration();
            
            try
            {
                var fullPath = Path.IsPathFullyQualified(filePath) ? filePath : Path.Combine(_configFolder, filePath);
                
                if (!File.Exists(fullPath))
                {
                    _logger.LogWarning("🔧 Excel file not found for manual page: {Path}", fullPath);
                    return config;
                }

                var cacheKey = fullPath.ToLowerInvariant();
                var fileWriteTimeUtc = File.GetLastWriteTimeUtc(fullPath);

                lock (_cacheLock)
                {
                    if (_manualPageCache.TryGetValue(cacheKey, out var cached)
                        && DateTime.Now - cached.Timestamp < _cacheExpiration
                        && cached.FileWriteTimeUtc == fileWriteTimeUtc)
                    {
                        _logger.LogDebug("📦 Usando hoja Manual desde CACHÉ ({Count} elementos)", cached.Config.Elements.Count);
                        return cached.Config;
                    }
                }
                
                _logger.LogInformation("🔧 Loading manual mode config from Excel: {Path}", fullPath);
                
                await Task.Run(() =>
                {
                    // 🔄 Usar método con reintentos para manejar bloqueos temporales de Excel
                    using var stream = OpenExcelFileWithRetry(fullPath);
                    using var package = new XLWorkbook(stream);
                    
                    // Buscar hoja "Manual" (case-insensitive)
                    var sheet = package.Worksheets
                        .FirstOrDefault(ws => ws.Name.Equals("Manual", StringComparison.OrdinalIgnoreCase));
                    
                    if (sheet == null)
                    {
                        _logger.LogWarning("🔧 Sheet 'Manual' not found in Excel file");
                        return;
                    }
                    
                    // === Leer título de la vista desde A2 ===
                    var viewTitle = sheet.Cell("A2").GetString()?.Trim();
                    if (!string.IsNullOrEmpty(viewTitle))
                    {
                        config.ViewTitle = viewTitle;
                        _logger.LogDebug("🔧 Manual view title from A2: {Title}", viewTitle);
                    }
                    
                    // Leer elementos desde la fila 2
                    int row = 2;
                    int maxEmptyRows = 5; // Permitir hasta 5 filas vacías consecutivas
                    int consecutiveEmpty = 0;
                    
                    while (consecutiveEmpty < maxEmptyRows)
                    {
                        // === Columnas B (Descripción), C (Imagen), D (Variable PLC) ===
                        var description = sheet.Cell($"B{row}").GetString()?.Trim();
                        var imagePath = sheet.Cell($"C{row}").GetString()?.Trim();
                        var plcVariable = sheet.Cell($"D{row}").GetString()?.Trim();
                        
                        // Solo añadir si tiene descripción Y variable PLC
                        if (!string.IsNullOrEmpty(description) && !string.IsNullOrEmpty(plcVariable))
                        {
                            config.Elements.Add(new ManualElementSetting
                            {
                                Description = description,
                                ImagePath = string.IsNullOrEmpty(imagePath) ? null : imagePath,
                                PlcVariable = plcVariable,
                                RowIndex = row
                            });
                            consecutiveEmpty = 0;
                            _logger.LogDebug("🔧 Manual element [{Row}]: {Desc} -> {PlcVar}", row, description, plcVariable);
                        }
                        else
                        {
                            consecutiveEmpty++;
                        }
                        
                        row++;
                    }
                    
                    _logger.LogInformation("🔧 Manual mode config loaded: {Title} with {Count} elements", 
                        config.ViewTitle, config.Elements.Count);
                });

                lock (_cacheLock)
                {
                    _manualPageCache[cacheKey] = (config, DateTime.Now, fileWriteTimeUtc);
                }
                
                return config;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "🔧 Error loading manual mode configuration from {FilePath}", filePath);
                return config;
            }
        }
        
        #endregion
        
        #region ⚡ FAST CONFIGURATION - Panel de Configuración Rápida
        
        /// <summary>
        /// Carga la configuración del panel de configuración rápida desde la hoja "Fast_Configuration"
        /// </summary>
        /// <param name="filePath">Ruta al archivo Excel</param>
        /// <returns>Configuración con parámetros BOOL, INT y LREAL</returns>
        public async Task<FastConfigurationPageConfiguration> LoadFastConfigurationAsync(string filePath)
        {
            var config = new FastConfigurationPageConfiguration();
            
            try
            {
                var fullPath = Path.IsPathFullyQualified(filePath) ? filePath : Path.Combine(_configFolder, filePath);
                
                if (!File.Exists(fullPath))
                {
                    _logger.LogWarning("⚡ Excel file not found for fast configuration: {Path}", fullPath);
                    return config;
                }
                
                _logger.LogInformation("⚡ Loading fast configuration from Excel: {Path}", fullPath);
                
                // 🔄 Usar método con reintentos para manejar bloqueos temporales de Excel
                using (var stream = OpenExcelFileWithRetry(fullPath))
                using (var package = new XLWorkbook(stream))
                {
                    // Buscar hoja "Fast_Configuration" (case-insensitive)
                    var sheet = package.Worksheets
                        .FirstOrDefault(ws => ws.Name.Equals("Fast_Configuration", StringComparison.OrdinalIgnoreCase));
                    
                    if (sheet == null)
                    {
                        _logger.LogWarning("⚡ Sheet 'Fast_Configuration' not found in Excel file");
                        return config;
                    }
                    
                    // === Leer títulos desde las celdas A2, B2, F2, M2 ===
                    var pageTitle = sheet.Cell("A2").GetString()?.Trim();
                    if (!string.IsNullOrEmpty(pageTitle))
                    {
                        config.PageTitle = pageTitle;
                        _logger.LogDebug("⚡ Page title from A2: {Title}", pageTitle);
                    }
                    
                    var boolTitle = sheet.Cell("B2").GetString()?.Trim();
                    if (!string.IsNullOrEmpty(boolTitle))
                    {
                        config.BoolSectionTitle = boolTitle;
                        _logger.LogDebug("⚡ Bool section title from B2: {Title}", boolTitle);
                    }
                    
                    var intTitle = sheet.Cell("F2").GetString()?.Trim();
                    if (!string.IsNullOrEmpty(intTitle))
                    {
                        config.IntSectionTitle = intTitle;
                        _logger.LogDebug("⚡ Int section title from F2: {Title}", intTitle);
                    }
                    
                    var lrealTitle = sheet.Cell("M2").GetString()?.Trim();
                    if (!string.IsNullOrEmpty(lrealTitle))
                    {
                        config.LRealSectionTitle = lrealTitle;
                        _logger.LogDebug("⚡ LReal section title from M2: {Title}", lrealTitle);
                    }
                    
                    // Leer datos desde la fila 2 (títulos y datos en la misma fila)
                    int row = 2;
                    int maxEmptyRows = 5; // Permitir hasta 5 filas vacías consecutivas
                    int consecutiveEmpty = 0;
                    
                    while (consecutiveEmpty < maxEmptyRows)
                    {
                        bool hasData = false;
                        
                        // === BOOL: Columnas C (Descripción), D (Imagen), E (Variable PLC) ===
                        var boolDesc = sheet.Cell($"C{row}").GetString()?.Trim();
                        var boolImage = sheet.Cell($"D{row}").GetString()?.Trim();
                        var boolPlcVar = sheet.Cell($"E{row}").GetString()?.Trim();
                        
                        if (!string.IsNullOrEmpty(boolDesc) && !string.IsNullOrEmpty(boolPlcVar))
                        {
                            config.BoolSettings.Add(new FastConfigBoolSetting
                            {
                                Description = boolDesc,
                                ImagePath = string.IsNullOrEmpty(boolImage) ? null : boolImage,
                                PlcVariable = boolPlcVar,
                                RowIndex = row - 1 // 0-based index
                            });
                            hasData = true;
                            _logger.LogDebug("⚡ Fast Bool setting [{Row}]: {Desc} -> {PlcVar}", row, boolDesc, boolPlcVar);
                        }
                        
                        // === INT: Columnas G (Descripción), H (Imagen), I (Variable PLC), J (Min), K (Max), L (Unidad) ===
                        var intDesc = sheet.Cell($"G{row}").GetString()?.Trim();
                        var intImage = sheet.Cell($"H{row}").GetString()?.Trim();
                        var intPlcVar = sheet.Cell($"I{row}").GetString()?.Trim();
                        
                        if (!string.IsNullOrEmpty(intDesc) && !string.IsNullOrEmpty(intPlcVar))
                        {
                            var intSetting = new FastConfigIntSetting
                            {
                                Description = intDesc,
                                ImagePath = string.IsNullOrEmpty(intImage) ? null : intImage,
                                PlcVariable = intPlcVar,
                                RowIndex = row - 1
                            };
                            
                            // Leer Min (columna J)
                            var minVal = sheet.Cell($"J{row}").GetString()?.Trim();
                            if (int.TryParse(minVal, out var minInt))
                                intSetting.MinValue = minInt;
                            
                            // Leer Max (columna K)
                            var maxVal = sheet.Cell($"K{row}").GetString()?.Trim();
                            if (int.TryParse(maxVal, out var maxInt))
                                intSetting.MaxValue = maxInt;
                            
                            // Leer Unidad (columna L)
                            var unit = sheet.Cell($"L{row}").GetString()?.Trim();
                            if (!string.IsNullOrEmpty(unit))
                                intSetting.Unit = unit;
                            
                            config.IntSettings.Add(intSetting);
                            hasData = true;
                            _logger.LogDebug("⚡ Fast Int setting [{Row}]: {Desc} -> {PlcVar} (Min:{Min}, Max:{Max}, Unit:{Unit})", 
                                row, intDesc, intPlcVar, intSetting.MinValue, intSetting.MaxValue, intSetting.Unit);
                        }
                        
                        // === LREAL: Columnas N (Descripción), O (Imagen), P (Variable PLC), Q (Min), R (Max), S (Decimales), T (Unidad) ===
                        var lrealDesc = sheet.Cell($"N{row}").GetString()?.Trim();
                        var lrealImage = sheet.Cell($"O{row}").GetString()?.Trim();
                        var lrealPlcVar = sheet.Cell($"P{row}").GetString()?.Trim();
                        
                        if (!string.IsNullOrEmpty(lrealDesc) && !string.IsNullOrEmpty(lrealPlcVar))
                        {
                            var lrealSetting = new FastConfigLRealSetting
                            {
                                Description = lrealDesc,
                                ImagePath = string.IsNullOrEmpty(lrealImage) ? null : lrealImage,
                                PlcVariable = lrealPlcVar,
                                RowIndex = row - 1
                            };
                            
                            // Leer Min (columna Q)
                            var lrealMin = sheet.Cell($"Q{row}").GetString()?.Trim();
                            if (double.TryParse(lrealMin, System.Globalization.NumberStyles.Any, 
                                System.Globalization.CultureInfo.InvariantCulture, out var minDbl))
                                lrealSetting.MinValue = minDbl;
                            
                            // Leer Max (columna R)
                            var lrealMax = sheet.Cell($"R{row}").GetString()?.Trim();
                            if (double.TryParse(lrealMax, System.Globalization.NumberStyles.Any, 
                                System.Globalization.CultureInfo.InvariantCulture, out var maxDbl))
                                lrealSetting.MaxValue = maxDbl;
                            
                            // Leer Decimales (columna S)
                            lrealSetting.DecimalPlaces = GetDecimalPlaces(sheet.Cell($"S{row}"));
                            
                            // Leer Unidad (columna T)
                            var lrealUnit = sheet.Cell($"T{row}").GetString()?.Trim();
                            lrealSetting.Unit = string.IsNullOrEmpty(lrealUnit) ? null : lrealUnit;
                            
                            config.LRealSettings.Add(lrealSetting);
                            hasData = true;
                            _logger.LogDebug("⚡ Fast LReal setting [{Row}]: {Desc} -> {PlcVar} (Min:{Min}, Max:{Max}, Dec:{Dec}, Unit:{Unit})", 
                                row, lrealDesc, lrealPlcVar, lrealSetting.MinValue, lrealSetting.MaxValue, lrealSetting.DecimalPlaces, lrealSetting.Unit);
                        }
                        
                        // Controlar filas vacías consecutivas
                        if (hasData)
                        {
                            consecutiveEmpty = 0;
                        }
                        else
                        {
                            consecutiveEmpty++;
                        }
                        
                        row++;
                    }
                }
                
                _logger.LogInformation("⚡ Fast Configuration loaded: {PageTitle} with {BoolCount} bool, {IntCount} int, {LRealCount} lreal parameters",
                    config.PageTitle, config.BoolSettings.Count, config.IntSettings.Count, config.LRealSettings.Count);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "⚡ Error loading fast configuration from Excel: {Path}", filePath);
                if (ex is FormatException) throw;
            }
            
            return await Task.FromResult(config);
        }
        
        #endregion
        
        #region PLC Info Panel Configuration

        /// <summary>
        /// Carga la configuración de la card PLC Info Panel desde la hoja "Plc_InfoPanel".
        /// Las variables PLC son WSTRING de solo lectura.
        /// 
        /// Estructura de la hoja:
        /// - A2: Título de la card (solo 1 celda)
        /// - B2: Icono del título (solo 1 celda, opcional)
        /// - C2: Contenido del botón de ayuda (solo 1 celda)
        /// - D2...Dn: Nombre/descripción de cada línea
        /// - E2...En: Icono de cada línea (opcional)
        /// - F2...Fn: Variable PLC (WSTRING, requerida)
        /// </summary>
        public async Task<PlcInfoPanelConfig> LoadPlcInfoPanelAsync(string filePath)
        {
            var config = new PlcInfoPanelConfig();
            
            try
            {
                var fullPath = Path.IsPathFullyQualified(filePath) ? filePath : Path.Combine(_configFolder, filePath);
                
                if (!File.Exists(fullPath))
                {
                    _logger.LogWarning("📟 Excel file not found for PLC Info Panel: {Path}", fullPath);
                    return config;
                }
                
                _logger.LogInformation("📟 Loading PLC Info Panel configuration from Excel: {Path}", fullPath);
                
                // 🔄 Usar método con reintentos para manejar bloqueos temporales de Excel
                using (var stream = OpenExcelFileWithRetry(fullPath))
                using (var package = new XLWorkbook(stream))
                {
                    // Buscar hoja "Plc_InfoPanel" (case-insensitive)
                    var sheet = package.Worksheets
                        .FirstOrDefault(ws => ws.Name.Equals("Plc_InfoPanel", StringComparison.OrdinalIgnoreCase));
                    
                    if (sheet == null)
                    {
                        _logger.LogInformation("📟 Sheet 'Plc_InfoPanel' not found in Excel - PLC Info Panel disabled");
                        return config;
                    }
                    
                    // === Leer configuración de la card (solo de fila 2) ===
                    var title = sheet.Cell("A2").GetString()?.Trim();
                    if (!string.IsNullOrEmpty(title))
                    {
                        config.Title = title;
                        _logger.LogDebug("📟 Card title from A2: {Title}", title);
                    }
                    
                    var titleIcon = sheet.Cell("B2").GetString()?.Trim();
                    if (!string.IsNullOrEmpty(titleIcon))
                    {
                        config.TitleIcon = titleIcon;
                        _logger.LogDebug("📟 Card icon from B2: {Icon}", titleIcon);
                    }
                    
                    var helpContent = sheet.Cell("C2").GetString()?.Trim();
                    if (!string.IsNullOrEmpty(helpContent))
                    {
                        config.HelpContent = helpContent;
                        _logger.LogDebug("📟 Help content from C2: {Length} chars", helpContent.Length);
                    }
                    
                    // === Leer líneas de datos desde fila 2 ===
                    int row = 2;
                    int maxEmptyRows = 3; // Permitir hasta 3 filas vacías consecutivas
                    int consecutiveEmpty = 0;
                    
                    _logger.LogInformation("📟 Scanning Plc_InfoPanel sheet starting from row 2...");
                    
                    while (consecutiveEmpty < maxEmptyRows)
                    {
                        // Columna F (Variable PLC) es requerida
                        var plcVariable = sheet.Cell($"F{row}").GetString()?.Trim();
                        
                        // DEBUG: Log every row we check
                        _logger.LogDebug("📟 Row {Row}: F={PlcVar}, D={LineName}", 
                            row, plcVariable ?? "(empty)", sheet.Cell($"D{row}").GetString()?.Trim() ?? "(empty)");
                        
                        if (!string.IsNullOrEmpty(plcVariable))
                        {
                            var lineName = sheet.Cell($"D{row}").GetString()?.Trim();
                            var lineIcon = sheet.Cell($"E{row}").GetString()?.Trim();
                            
                            // Solo agregar si tiene nombre y variable PLC
                            if (!string.IsNullOrEmpty(lineName))
                            {
                                var line = new PlcInfoPanelLine
                                {
                                    Name = lineName,
                                    Icon = string.IsNullOrEmpty(lineIcon) ? null : lineIcon,
                                    PlcVariable = plcVariable
                                };
                                
                                config.Lines.Add(line);
                                _logger.LogDebug("📟 Line [{Row}]: {Name} ({Icon}) -> {PlcVar}", 
                                    row, lineName, lineIcon ?? "no icon", plcVariable);
                            }
                            
                            consecutiveEmpty = 0;
                        }
                        else
                        {
                            consecutiveEmpty++;
                        }
                        
                        row++;
                    }
                    
                    // Marcar como habilitado si hay líneas configuradas
                    config.IsEnabled = config.Lines.Count > 0;
                }
                
                if (config.IsEnabled)
                {
                    _logger.LogInformation("📟 PLC Info Panel loaded: '{Title}' with {LineCount} lines. Variables: [{Variables}]",
                        config.Title, config.Lines.Count, string.Join(", ", config.AllVariables));
                }
                else
                {
                    _logger.LogInformation("📟 PLC Info Panel disabled (no lines configured)");
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "📟 Error loading PLC Info Panel configuration from Excel: {Path}", filePath);
            }
            
            return await Task.FromResult(config);
        }
        
        #endregion
        
        #region OT Components (EU CRA SBOM)
        
        /// <summary>
        /// 🏭 Carga componentes OT (Operational Technology) desde hoja Excel "OT_Components"
        /// Incluye: firewalls, switches, PLCs adicionales, HMIs, etc.
        /// EU CRA Compliance: Documenta firmware/hardware industrial
        /// 
        /// Formato esperado:
        /// | Type | Manufacturer | Model | Version | SerialNumber | IpAddress | Location | Description | SupportUrl | LastUpdate |
        /// </summary>
        public async Task<List<OtComponent>> LoadOtComponentsAsync(string filePath)
        {
            var components = new List<OtComponent>();
            
            try
            {
                using var package = new XLWorkbook(filePath);
                
                var sheet = FindWorksheet(package, "OT_Components")
                         ?? FindWorksheet(package, "OT Components")
                         ?? FindWorksheet(package, "SBOM_OT")
                         ?? FindWorksheet(package, "Hardware");
                
                if (sheet == null)
                {
                    _logger.LogDebug("🏭 Hoja 'OT_Components' no encontrada en Excel - no se cargan componentes OT manuales");
                    return components;
                }
                
                _logger.LogInformation("🏭 Loading OT Components from sheet: {SheetName}", sheet.Name);
                
                // Empezar desde fila 2 (fila 1 = headers)
                int row = 2;
                int consecutiveEmpty = 0;
                
                while (consecutiveEmpty < 5) // Stop after 5 empty rows
                {
                    var type = sheet.Cell(row, 1).GetString()?.Trim();
                    var manufacturer = sheet.Cell(row, 2).GetString()?.Trim();
                    var model = sheet.Cell(row, 3).GetString()?.Trim();
                    
                    if (!string.IsNullOrEmpty(type) && !string.IsNullOrEmpty(manufacturer) && !string.IsNullOrEmpty(model))
                    {
                        var component = new OtComponent
                        {
                            Type = type.ToLower(),
                            Manufacturer = manufacturer,
                            Model = model,
                            Version = sheet.Cell(row, 4).GetString()?.Trim() ?? "Unknown",
                            SerialNumber = sheet.Cell(row, 5).GetString()?.Trim(),
                            IpAddress = sheet.Cell(row, 6).GetString()?.Trim(),
                            Location = sheet.Cell(row, 7).GetString()?.Trim(),
                            Description = sheet.Cell(row, 8).GetString()?.Trim(),
                            SupportUrl = sheet.Cell(row, 9).GetString()?.Trim()
                        };
                        
                        // Parse LastUpdate date
                        var lastUpdateText = sheet.Cell(row, 10).GetString()?.Trim();
                        if (!string.IsNullOrEmpty(lastUpdateText) && DateTime.TryParse(lastUpdateText, out var lastUpdate))
                        {
                            component.LastUpdate = lastUpdate;
                        }
                        
                        components.Add(component);
                        _logger.LogDebug("🏭 OT Component: {Type} - {Manufacturer} {Model} v{Version}", 
                            component.Type, component.Manufacturer, component.Model, component.Version);
                        
                        consecutiveEmpty = 0;
                    }
                    else
                    {
                        consecutiveEmpty++;
                    }
                    
                    row++;
                }
                
                _logger.LogInformation("🏭 Loaded {Count} OT components from Excel", components.Count);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "🏭 Error loading OT Components from Excel: {Path}", filePath);
            }
            
            return await Task.FromResult(components);
        }
        
        #endregion

        #region OPC/UA Variables & Alarms

        public async Task<List<Models.OpcUa.OpcUaVariable>> LoadOpcUaVariablesAsync(string filePath)
        {
            var fullPath = Path.IsPathFullyQualified(filePath) ? filePath : Path.Combine(_configFolder, filePath);
            
            using (var stream = OpenExcelFileWithRetry(fullPath))
            using (var package = new XLWorkbook(stream))
            {
                var variables = new List<Models.OpcUa.OpcUaVariable>();
                var sheet = FindWorksheet(package, "OPC_UA_Variables");
                
                if (sheet == null)
                {
                    _logger.LogDebug("🌐 OPC_UA_Variables sheet not found in Excel file");
                    return variables;
                }
                
                // Row 1 = header: VariableName | NodeId | DataType | AccessMode | PlcSymbolPath | Description | UpdateRateMs | Unit | ExcludeFromLog
                int row = 2;
                while (!string.IsNullOrEmpty(sheet.Cell($"A{row}").GetString()))
                {
                    var excludeRaw = sheet.Cell($"I{row}").GetString().Trim();
                    var excludeFromLog = !string.IsNullOrEmpty(excludeRaw)
                        && (excludeRaw.Equals("true", StringComparison.OrdinalIgnoreCase)
                            || excludeRaw == "1"
                            || excludeRaw.Equals("yes", StringComparison.OrdinalIgnoreCase)
                            || excludeRaw.Equals("si", StringComparison.OrdinalIgnoreCase)
                            || excludeRaw.Equals("sí", StringComparison.OrdinalIgnoreCase)
                            || excludeRaw.Equals("x", StringComparison.OrdinalIgnoreCase));

                    var variable = new Models.OpcUa.OpcUaVariable
                    {
                        VariableName = sheet.Cell($"A{row}").GetString().Trim(),
                        NodeId = sheet.Cell($"B{row}").GetString().Trim(),
                        DataType = sheet.Cell($"C{row}").GetString().Trim(),
                        AccessMode = sheet.Cell($"D{row}").GetString().Trim(),
                        PlcSymbolPath = sheet.Cell($"E{row}").GetString().Trim(),
                        Description = sheet.Cell($"F{row}").GetString().Trim(),
                        UpdateRateMs = int.TryParse(sheet.Cell($"G{row}").GetString(), out var rate) ? rate : 1000,
                        Unit = sheet.Cell($"H{row}").GetString().Trim(),
                        ExcludeFromLog = excludeFromLog
                    };
                    
                    if (!string.IsNullOrEmpty(variable.VariableName) && !string.IsNullOrEmpty(variable.NodeId))
                    {
                        variables.Add(variable);
                    }
                    row++;
                }
                
                _logger.LogInformation("🌐 Loaded {Count} OPC/UA variables from Excel", variables.Count);
                return await Task.FromResult(variables);
            }
        }

        public async Task<List<Models.OpcUa.OpcUaAlarm>> LoadOpcUaAlarmsAsync(string filePath)
        {
            var fullPath = Path.IsPathFullyQualified(filePath) ? filePath : Path.Combine(_configFolder, filePath);
            
            using (var stream = OpenExcelFileWithRetry(fullPath))
            using (var package = new XLWorkbook(stream))
            {
                var alarms = new List<Models.OpcUa.OpcUaAlarm>();
                var sheet = FindWorksheet(package, "OPC_UA_Alarms");
                
                if (sheet == null)
                {
                    _logger.LogDebug("🌐 OPC_UA_Alarms sheet not found in Excel file");
                    return alarms;
                }
                
                // Row 1 = header: AlarmName | NodeId | Severity | Index | Description
                // Parse header to detect column positions dynamically
                var headerMap = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                for (int col = 1; col <= 10; col++)
                {
                    var header = sheet.Cell(1, col).GetString().Trim();
                    if (!string.IsNullOrEmpty(header))
                        headerMap[header] = col;
                }

                int colAlarmName = headerMap.GetValueOrDefault("AlarmName", headerMap.GetValueOrDefault("AlarmIndex", 1));
                int colNodeId = headerMap.GetValueOrDefault("NodeId", 2);
                int colSeverity = headerMap.GetValueOrDefault("Severity", 3);
                int colIndex = headerMap.GetValueOrDefault("Index", 4);
                int colDescription = headerMap.GetValueOrDefault("Description", 5);

                int row = 2;
                while (!string.IsNullOrEmpty(sheet.Cell(row, 1).GetString()))
                {
                    var alarmNameRaw = sheet.Cell(row, colAlarmName).GetString().Trim();
                    
                    // Use explicit Index column if available, otherwise derive from alarm name
                    int alarmIndex;
                    if (int.TryParse(sheet.Cell(row, colIndex).GetString().Trim(), out var explicitIdx))
                    {
                        alarmIndex = explicitIdx;
                    }
                    else
                    {
                        alarmIndex = int.TryParse(alarmNameRaw, out var idx) ? idx 
                            : ExtractAlarmIndex(alarmNameRaw, row - 1);
                    }
                    
                    var severityRaw = sheet.Cell(row, colSeverity).GetString().Trim();
                    var severity = int.TryParse(severityRaw, out var sevNum) ? sevNum : 0;

                    var alarm = new Models.OpcUa.OpcUaAlarm
                    {
                        AlarmName = alarmNameRaw,
                        AlarmIndex = alarmIndex,
                        NodeId = sheet.Cell(row, colNodeId).GetString().Trim(),
                        Description = sheet.Cell(row, colDescription).GetString().Trim(),
                        Severity = severity
                    };
                    
                    if (!string.IsNullOrEmpty(alarm.NodeId))
                    {
                        alarms.Add(alarm);
                    }
                    row++;
                }
                
                _logger.LogInformation("🌐 Loaded {Count} OPC/UA alarms from Excel", alarms.Count);
                return await Task.FromResult(alarms);
            }
        }

        /// <summary>Extract alarm index from name like "TLS_M3_MAL_Alarm_042" → 42</summary>
        private static int ExtractAlarmIndex(string alarmName, int fallback)
        {
            if (string.IsNullOrEmpty(alarmName)) return fallback;
            // Try to find trailing number after last underscore
            var lastUnderscore = alarmName.LastIndexOf('_');
            if (lastUnderscore >= 0 && int.TryParse(alarmName.Substring(lastUnderscore + 1), out var idx))
                return idx;
            return fallback;
        }

        /// <summary>Parse severity: supports numeric (0,1,2) and text (High,Medium,Low,N/A)</summary>
        private static int ParseSeverity(string value)
        {
            if (int.TryParse(value, out var num))
            {
                // Map 0,1,2 system to OPC/UA 1-1000 range
                return num switch
                {
                    0 => 900,  // Critical (stops everything)
                    1 => 600,  // Warning (finish wash, no new trains)
                    2 => 300,  // Minor alarm
                    _ => Math.Clamp(num, 1, 1000)
                };
            }
            return value?.ToLowerInvariant() switch
            {
                "high" or "critical" => 900,
                "medium" or "warning" => 600,
                "low" or "minor" => 300,
                _ => 500
            };
        }

        #endregion
    }
}