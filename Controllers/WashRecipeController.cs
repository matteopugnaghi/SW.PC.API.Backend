// ============================================================================
// WashRecipeController.cs - API para Editor de Recetas de Lavado
// ============================================================================
// Endpoints para configuración, lectura y escritura de parámetros de lavado
// Trabaja con Excel (configuración) y PLC (valores en tiempo real)
// ============================================================================

using SW.PC.API.Backend.Authorization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using System.Security.Claims;
using SW.PC.API.Backend.Models;
using SW.PC.API.Backend.Services;

namespace SW.PC.API.Backend.Controllers
{
    [ApiController]
    [Route("api/wash-recipe")]
    [Authorize]
    public class WashRecipeController : ControllerBase
    {
        private readonly ILogger<WashRecipeController> _logger;
        private readonly IExcelConfigService _excelService;
        private readonly ITwinCATService _twinCatService;
        private readonly IRequestProjectContext _projectContext;
        private readonly IOperationLogService _operationLog;
        private readonly IPlcWriteVerificationService _verifier;
        
        // Cache de config mínima (variable de nombre + alternate) por fichero Excel:
        // evita parsear el .xlsm en cada poll de 3s de la vista (endpoint active-name)
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (DateTime Ts, string? NameVar, bool AltEnabled, string? AltPrefix)> _activeNameVarCache = new();
        private static readonly TimeSpan _activeNameCacheTtl = TimeSpan.FromMinutes(5);
        
        public WashRecipeController(
            ILogger<WashRecipeController> logger,
            IExcelConfigService excelService,
            ITwinCATService twinCatService,
            IRequestProjectContext projectContext,
            IOperationLogService operationLog,
            IPlcWriteVerificationService verifier)
        {
            _verifier = verifier;
            _logger = logger;
            _excelService = excelService;
            _twinCatService = twinCatService;
            _projectContext = projectContext;
            _operationLog = operationLog;
        }
        
        /// <summary>
        /// Obtiene la configuración del editor de recetas desde Excel (hoja WashRecipe)
        /// No incluye valores del PLC, solo la estructura de parámetros
        /// GET /api/wash-recipe/config
        /// </summary>
        [HttpGet("config")]
        [RequireModulePermission("WashTypesView", "view")]
        public async Task<ActionResult<WashRecipeConfigResponse>> GetConfiguration()
        {
            try
            {
                _logger.LogInformation("🚿 Loading wash recipe configuration from Excel");
                
                var excelPath = _excelService.GetExcelConfigPath();
                var config = await _excelService.LoadWashRecipeConfigAsync(excelPath);
                
                // Construir URL base para imágenes (endpoint de este mismo controlador)
                // El ImagePath del Excel puede incluir "Images/" o ser solo el nombre del archivo
                var imageBaseUrl = "/api/wash-recipe/image/";
                
                var response = new WashRecipeConfigResponse
                {
                    RecipeNameDescription = config.RecipeNameDescription,
                    RecipeNamePlcVariable = config.RecipeNamePlcVariable,
                    RecipeNameValue = config.RecipeNameValue,
                    AlternateWriteEnabled = config.AlternateWriteEnabled,
                    AlternateWritePlcPrefix = config.AlternateWritePlcPrefix,
                    LoadedAt = config.LoadedAt,
                    Stations = config.Stations.Select(s => new WashRecipeStationDto
                    {
                        Index = s.Index,
                        Name = s.Name,
                        ImageUrl = !string.IsNullOrEmpty(s.ImagePath) 
                            ? $"{imageBaseUrl}{Path.GetFileName(s.ImagePath)}" 
                            : null,
                        BoolParameters = s.BoolParameters.Select(p => new WashRecipeBoolParamDto
                        {
                            Index = p.Index,
                            PlcVariable = p.PlcVariable,
                            Description = p.Description,
                            Value = p.Value,
                            IsConfigured = p.IsConfigured
                        }).ToList(),
                        IntParameters = s.IntParameters.Select(p => new WashRecipeIntParamDto
                        {
                            Index = p.Index,
                            PlcVariable = p.PlcVariable,
                            Description = p.Description,
                            Value = p.Value,
                            MinValue = p.MinValue,
                            MaxValue = p.MaxValue,
                            Unit = p.Unit,
                            IsConfigured = p.IsConfigured
                        }).ToList()
                    }).ToList()
                };
                
                _logger.LogInformation("🚿 Wash recipe config loaded: {StationCount} stations", response.Stations.Count);
                return Ok(response);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "🚿 Error loading wash recipe configuration");
                return StatusCode(500, new { error = "Error loading wash recipe configuration", details = ex.Message });
            }
        }
        
        /// <summary>
        /// Lee SOLO el nombre de receta activa del PLC (1-2 lecturas ADS).
        /// Pensado para el polling de la vista: el read-from-plc completo lee TODOS
        /// los parámetros de todas las estaciones y parsea el Excel en cada llamada.
        /// GET /api/wash-recipe/active-name
        /// </summary>
        [HttpGet("active-name")]
        [RequireModulePermission("WashTypesView", "view")]
        public async Task<ActionResult<WashRecipePlcOperationResult>> ReadActiveName()
        {
            try
            {
                var excelPath = _excelService.GetExcelConfigPath();
                var cacheKey = excelPath.ToLowerInvariant();
                
                if (!_activeNameVarCache.TryGetValue(cacheKey, out var cached) ||
                    (DateTime.Now - cached.Ts) > _activeNameCacheTtl)
                {
                    var config = await _excelService.LoadWashRecipeConfigAsync(excelPath);
                    cached = (DateTime.Now, config.RecipeNamePlcVariable, config.AlternateWriteEnabled, config.AlternateWritePlcPrefix);
                    _activeNameVarCache[cacheKey] = cached;
                }
                
                var recipeNameValue = string.Empty;
                if (!string.IsNullOrEmpty(cached.NameVar))
                {
                    var result = await _twinCatService.ReadVariableAsync(cached.NameVar, typeof(string));
                    recipeNameValue = result?.ToString() ?? string.Empty;
                }
                
                var alternateRecipeNameValue = string.Empty;
                if (cached.AltEnabled && !string.IsNullOrEmpty(cached.AltPrefix) && !string.IsNullOrEmpty(cached.NameVar))
                {
                    try
                    {
                        var alternateVariable = cached.NameVar.Replace("st_WashRecipe", cached.AltPrefix);
                        var result = await _twinCatService.ReadVariableAsync(alternateVariable, typeof(string));
                        alternateRecipeNameValue = result?.ToString() ?? string.Empty;
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning("🚿 Could not read alternate recipe name: {Error}", ex.Message);
                    }
                }
                
                return Ok(new WashRecipePlcOperationResult
                {
                    Success = true,
                    Message = "OK",
                    ParametersProcessed = 1,
                    Data = new WashRecipeConfigResponse
                    {
                        RecipeNamePlcVariable = cached.NameVar,
                        RecipeNameValue = recipeNameValue,
                        AlternateWriteEnabled = cached.AltEnabled,
                        AlternateWritePlcPrefix = cached.AltPrefix,
                        AlternateRecipeNameValue = alternateRecipeNameValue,
                        LoadedAt = DateTime.Now
                    }
                });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "🚿 Error reading active recipe name from PLC");
                return StatusCode(500, new WashRecipePlcOperationResult
                {
                    Success = false,
                    Message = $"Error reading active recipe name: {ex.Message}"
                });
            }
        }
        
        /// <summary>
        /// Lee todos los valores actuales del PLC para la configuración de recetas
        /// GET /api/wash-recipe/read-from-plc
        /// OPTIMIZADO: Lecturas en paralelo para máxima velocidad
        /// </summary>
        [HttpGet("read-from-plc")]
        [RequireModulePermission("WashTypesView", "view")]
        public async Task<ActionResult<WashRecipePlcOperationResult>> ReadFromPlc()
        {
            try
            {
                _logger.LogInformation("🚿 Reading wash recipe values from PLC (parallel mode)");
                var stopwatch = System.Diagnostics.Stopwatch.StartNew();
                
                // Primero obtener la configuración del Excel
                var excelPath = _excelService.GetExcelConfigPath();
                var config = await _excelService.LoadWashRecipeConfigAsync(excelPath);
                
                var errors = new System.Collections.Concurrent.ConcurrentBag<string>();
                int processed = 0;
                int failed = 0;
                
                // Leer nombre de la receta desde PLC (si hay variable configurada)
                string recipeNameValue = string.Empty;
                string alternateRecipeNameValue = string.Empty;
                
                if (!string.IsNullOrEmpty(config.RecipeNamePlcVariable))
                {
                    try
                    {
                        var result = await _twinCatService.ReadVariableAsync(config.RecipeNamePlcVariable, typeof(string));
                        if (result != null)
                        {
                            recipeNameValue = result.ToString() ?? string.Empty;
                            config.RecipeNameValue = recipeNameValue;
                            Interlocked.Increment(ref processed);
                        }
                        else
                        {
                            Interlocked.Increment(ref failed);
                            errors.Add($"RecipeName ({config.RecipeNamePlcVariable}): Null value");
                        }
                    }
                    catch (Exception ex)
                    {
                        Interlocked.Increment(ref failed);
                        errors.Add($"RecipeName: {ex.Message}");
                    }
                }
                
                // Leer nombre de receta alternativa (si A13=ON y hay prefijo A14)
                if (config.AlternateWriteEnabled && !string.IsNullOrEmpty(config.AlternateWritePlcPrefix) && !string.IsNullOrEmpty(config.RecipeNamePlcVariable))
                {
                    try
                    {
                        // Reemplazar st_WashRecipe con el prefijo alternativo
                        var alternateVariable = config.RecipeNamePlcVariable.Replace("st_WashRecipe", config.AlternateWritePlcPrefix);
                        var result = await _twinCatService.ReadVariableAsync(alternateVariable, typeof(string));
                        if (result != null)
                        {
                            alternateRecipeNameValue = result.ToString() ?? string.Empty;
                            Interlocked.Increment(ref processed);
                            _logger.LogDebug("🚿 Alternate recipe name read from {Variable}: {Value}", alternateVariable, alternateRecipeNameValue);
                        }
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning("🚿 Could not read alternate recipe name: {Error}", ex.Message);
                    }
                }
                
                // Preparar todas las tareas de lectura en paralelo
                var readTasks = new List<Task>();
                
                foreach (var station in config.Stations)
                {
                    // Tareas para parámetros BOOL
                    foreach (var param in station.BoolParameters.Where(p => p.IsConfigured))
                    {
                        var localParam = param; // Captura local para closure
                        var localStation = station;
                        readTasks.Add(Task.Run(async () =>
                        {
                            try
                            {
                                var result = await _twinCatService.ReadVariableAsync(localParam.PlcVariable, typeof(bool));
                                if (result != null)
                                {
                                    localParam.Value = Convert.ToBoolean(result);
                                    Interlocked.Increment(ref processed);
                                }
                                else
                                {
                                    Interlocked.Increment(ref failed);
                                    errors.Add($"S{localStation.Index}/B{localParam.Index}: Null");
                                }
                            }
                            catch (Exception ex)
                            {
                                Interlocked.Increment(ref failed);
                                errors.Add($"S{localStation.Index}/B{localParam.Index}: {ex.Message}");
                            }
                        }));
                    }
                    
                    // Tareas para parámetros INT
                    foreach (var param in station.IntParameters.Where(p => p.IsConfigured))
                    {
                        var localParam = param;
                        var localStation = station;
                        readTasks.Add(Task.Run(async () =>
                        {
                            try
                            {
                                var result = await _twinCatService.ReadVariableAsync(localParam.PlcVariable, typeof(int));
                                if (result != null)
                                {
                                    localParam.Value = Convert.ToInt32(result);
                                    Interlocked.Increment(ref processed);
                                }
                                else
                                {
                                    Interlocked.Increment(ref failed);
                                    errors.Add($"S{localStation.Index}/I{localParam.Index}: Null");
                                }
                            }
                            catch (Exception ex)
                            {
                                Interlocked.Increment(ref failed);
                                errors.Add($"S{localStation.Index}/I{localParam.Index}: {ex.Message}");
                            }
                        }));
                    }
                }
                
                // Ejecutar todas las lecturas en paralelo
                if (readTasks.Count > 0)
                {
                    await Task.WhenAll(readTasks);
                }
                
                stopwatch.Stop();
                _logger.LogInformation("🚿 Read from PLC completed in {Ms}ms: {Processed} OK, {Failed} failed", 
                    stopwatch.ElapsedMilliseconds, processed, failed);
                
                // Construir respuesta con valores leídos
                var imageBaseUrl = "/api/wash-recipe/image/";
                var responseData = new WashRecipeConfigResponse
                {
                    RecipeNameDescription = config.RecipeNameDescription,
                    RecipeNamePlcVariable = config.RecipeNamePlcVariable,
                    RecipeNameValue = config.RecipeNameValue,
                    AlternateWriteEnabled = config.AlternateWriteEnabled,
                    AlternateWritePlcPrefix = config.AlternateWritePlcPrefix,
                    AlternateRecipeNameValue = alternateRecipeNameValue,
                    LoadedAt = DateTime.Now,
                    Stations = config.Stations.Select(s => new WashRecipeStationDto
                    {
                        Index = s.Index,
                        Name = s.Name,
                        ImageUrl = !string.IsNullOrEmpty(s.ImagePath) ? $"{imageBaseUrl}{Path.GetFileName(s.ImagePath)}" : null,
                        BoolParameters = s.BoolParameters.Select(p => new WashRecipeBoolParamDto
                        {
                            Index = p.Index,
                            PlcVariable = p.PlcVariable,
                            Description = p.Description,
                            Value = p.Value,
                            IsConfigured = p.IsConfigured
                        }).ToList(),
                        IntParameters = s.IntParameters.Select(p => new WashRecipeIntParamDto
                        {
                            Index = p.Index,
                            PlcVariable = p.PlcVariable,
                            Description = p.Description,
                            Value = p.Value,
                            MinValue = p.MinValue,
                            MaxValue = p.MaxValue,
                            Unit = p.Unit,
                            IsConfigured = p.IsConfigured
                        }).ToList()
                    }).ToList()
                };
                
                var errorsList = errors.ToList();
                return Ok(new WashRecipePlcOperationResult
                {
                    Success = failed == 0,
                    Message = failed == 0 
                        ? $"Leídos {processed} parámetros del PLC en {stopwatch.ElapsedMilliseconds}ms" 
                        : $"Leídos {processed} parámetros, {failed} fallidos ({stopwatch.ElapsedMilliseconds}ms)",
                    ParametersProcessed = processed,
                    ParametersFailed = failed,
                    Errors = errorsList.Count > 0 ? errorsList : null,
                    Data = responseData
                });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "🚿 Error reading wash recipe from PLC");
                return StatusCode(500, new WashRecipePlcOperationResult
                {
                    Success = false,
                    Message = $"Error reading from PLC: {ex.Message}"
                });
            }
        }
        
        /// <summary>
        /// Escribe todos los valores al PLC
        /// POST /api/wash-recipe/write-to-plc
        /// Body: { stations: [{ stationIndex, boolValues: [...], intValues: [...] }] }
        /// </summary>
        [HttpPost("write-to-plc")]
        [RequireModulePermission("WashTypes_Editor", "view")]
        public async Task<ActionResult<WashRecipePlcOperationResult>> WriteToPlc([FromBody] WriteWashRecipeToPlcRequest request)
        {
            try
            {
                _logger.LogInformation("🚿 Writing wash recipe values to PLC");
                
                var errors = new List<string>();
                var writtenParams = new List<Dictionary<string, object>>(); // Para tracking de cambios
                int processed = 0;
                int failed = 0;
                var username = User.FindFirst(ClaimTypes.Name)?.Value ?? "System";
                var batch = _verifier.CreateBatch($"Editor receta de lavado '{request.RecipeNameValue ?? "?"}' → PLC");
                
                // Escribir nombre de la receta al PLC (si hay variable configurada)
                if (!string.IsNullOrEmpty(request.RecipeNamePlcVariable) && request.RecipeNameValue != null)
                {
                    try
                    {
                        // Leer valor actual del PLC para comparar
                        var currentValueObj = await _twinCatService.ReadVariableAsync(request.RecipeNamePlcVariable, typeof(string));
                        var currentName = currentValueObj?.ToString() ?? "";
                        
                        var success = await WriteAndRecordAsync(batch,
                            request.RecipeNamePlcVariable,
                            request.RecipeNameValue,
                            typeof(string));
                        
                        if (success)
                        {
                            processed++;
                            // Solo registrar si el valor cambió
                            if (currentName != request.RecipeNameValue)
                            {
                                writtenParams.Add(new Dictionary<string, object> { 
                                    {"name", request.RecipeName ?? "RecipeName"}, {"old", currentName}, {"new", request.RecipeNameValue}, {"type", "string"} 
                                });
                            }
                            _logger.LogDebug("🚿 Recipe name written to PLC: {Name}", request.RecipeNameValue);
                        }
                        else
                        {
                            failed++;
                            errors.Add($"RecipeName ({request.RecipeNamePlcVariable}): Write failed");
                        }
                    }
                    catch (Exception ex)
                    {
                        failed++;
                        errors.Add($"RecipeName ({request.RecipeNamePlcVariable}): {ex.Message}");
                    }
                }
                
                foreach (var station in request.Stations)
                {
                    // Escribir parámetros BOOL
                    foreach (var param in station.BoolValues)
                    {
                        if (string.IsNullOrEmpty(param.PlcVariable)) continue;
                        
                        try
                        {
                            // Leer valor actual del PLC para comparar
                            var currentValueObj = await _twinCatService.ReadVariableAsync(param.PlcVariable, typeof(bool));
                            var currentBool = currentValueObj != null && Convert.ToBoolean(currentValueObj);
                            
                            var success = await WriteAndRecordAsync(batch,
                                param.PlcVariable, 
                                param.Value, 
                                typeof(bool));
                            
                            if (success)
                            {
                                processed++;
                                // Solo registrar si el valor cambió
                                if (currentBool != param.Value)
                                {
                                    writtenParams.Add(new Dictionary<string, object> { 
                                        {"name", param.Name ?? param.PlcVariable}, {"old", currentBool}, {"new", param.Value}, {"type", "bool"} 
                                    });
                                }
                            }
                            else
                            {
                                failed++;
                                errors.Add($"Station {station.StationIndex}, {param.PlcVariable}: Write failed");
                            }
                        }
                        catch (Exception ex)
                        {
                            failed++;
                            errors.Add($"Station {station.StationIndex}, {param.PlcVariable}: {ex.Message}");
                        }
                    }
                    
                    // Escribir parámetros INT
                    foreach (var param in station.IntValues)
                    {
                        if (string.IsNullOrEmpty(param.PlcVariable)) continue;
                        
                        try
                        {
                            // Leer valor actual del PLC para comparar
                            var currentValueObj = await _twinCatService.ReadVariableAsync(param.PlcVariable, typeof(int));
                            var currentInt = currentValueObj != null ? Convert.ToInt32(currentValueObj) : 0;
                            
                            var success = await WriteAndRecordAsync(batch,
                                param.PlcVariable, 
                                param.Value, 
                                typeof(int));
                            
                            if (success)
                            {
                                processed++;
                                // Solo registrar si el valor cambió
                                if (currentInt != param.Value)
                                {
                                    writtenParams.Add(new Dictionary<string, object> { 
                                        {"name", param.Name ?? param.PlcVariable}, {"old", currentInt}, {"new", param.Value}, {"type", "int"} 
                                    });
                                }
                            }
                            else
                            {
                                failed++;
                                errors.Add($"Station {station.StationIndex}, {param.PlcVariable}: Write failed");
                            }
                        }
                        catch (Exception ex)
                        {
                            failed++;
                            errors.Add($"Station {station.StationIndex}, {param.PlcVariable}: {ex.Message}");
                        }
                    }
                }
                
                // Verificación por relectura (L3 + L2 retentivo si hay discrepancias)
                var verification = await _verifier.VerifyAsync(batch, OperationCategory.Recipe, username);
                if (!verification.Success)
                {
                    var verifyErrors = verification.ToErrorStrings();
                    errors.AddRange(verifyErrors);
                    failed += verifyErrors.Count;
                }

                _logger.Log(failed == 0 ? LogLevel.Information : LogLevel.Error,
                    "🚿 Write to PLC completed: {Processed} OK, {Failed} failed. {Verification}", processed, failed, verification.Summary);
                
                // 📋 Operation Log (L2) - Registrar escritura al PLC con detalles (cambios o errores)
                if (writtenParams.Count > 0 || failed > 0)
                {
                    var details = new Dictionary<string, object>
                    {
                        { "RecipeName", request.RecipeNameValue ?? "?" },
                        { "Changes", writtenParams }
                    };
                    if (errors.Count > 0) details["Errors"] = errors.Take(50).ToList();
                    await _operationLog.LogAsync(
                        OperationCategory.Recipe,
                        OperationAction.WashTypeWritePlcFromEditor,
                        failed == 0
                            ? $"{writtenParams.Count} parámetros escritos al PLC"
                            : $"{writtenParams.Count} parámetros escritos al PLC, {failed} ERRORES",
                        username,
                        details);
                }
                
                return Ok(new WashRecipePlcOperationResult
                {
                    Success = failed == 0,
                    Message = failed == 0 
                        ? $"Escritos y verificados {processed} parámetros en el PLC" 
                        : $"Escritos {processed} parámetros, {failed} fallidos",
                    ParametersProcessed = processed,
                    ParametersFailed = failed,
                    Errors = errors.Count > 0 ? errors : null
                });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "🚿 Error writing wash recipe to PLC");
                return StatusCode(500, new WashRecipePlcOperationResult
                {
                    Success = false,
                    Message = $"Error writing to PLC: {ex.Message}"
                });
            }
        }
        
        /// <summary>
        /// Escribe al PLC comprobando el resultado del driver y registrando la escritura en el lote
        /// para su verificación posterior por relectura. Devuelve false si el driver rechazó la escritura.
        /// </summary>
        private async Task<bool> WriteAndRecordAsync(PlcWriteBatch batch, string variable, object value, Type dataType)
        {
            try
            {
                await batch.WriteAsync(variable, value, dataType);
                return true;
            }
            catch (PlcWriteException)
            {
                return false;
            }
        }

        /// <summary>
        /// Recarga la configuración del Excel (invalida caché)
        /// POST /api/wash-recipe/reload-config
        /// </summary>
        [HttpPost("reload-config")]
        [Authorize(Roles = "Administrator,SuperAdmin")]
        public ActionResult ReloadConfiguration()
        {
            try
            {
                _excelService.InvalidateCache();
                _activeNameVarCache.Clear();
                _logger.LogInformation("🚿 Wash recipe configuration cache invalidated");
                return Ok(new { success = true, message = "Configuration cache cleared" });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "🚿 Error reloading configuration");
                return StatusCode(500, new { error = ex.Message });
            }
        }
        
        /// <summary>
        /// Obtiene una imagen de estación desde la carpeta config/Images del proyecto
        /// GET /api/wash-recipe/image/{imageName}
        /// </summary>
        [HttpGet("image/{imageName}")]
        [AllowAnonymous]
        public IActionResult GetStationImage(string imageName)
        {
            try
            {
                _logger.LogInformation("🖼️ Image request received: '{ImageName}'", imageName);
                
                if (string.IsNullOrEmpty(imageName))
                {
                    return BadRequest("Image name is required");
                }
                
                // Sanitizar el nombre de la imagen
                imageName = Path.GetFileName(imageName);
                
                // Obtener la ruta de imágenes del proyecto activo
                var configPath = _projectContext.ConfigPath;
                var imagesPath = Path.Combine(configPath, "Images", imageName);
                
                _logger.LogInformation("🖼️ Looking for image at: {ImagePath}", imagesPath);
                
                if (!System.IO.File.Exists(imagesPath))
                {
                    _logger.LogWarning("🖼️ Station image not found: {ImagePath}", imagesPath);
                    return NotFound($"Image not found: {imageName}");
                }
                
                // Determinar el content type según la extensión
                var extension = Path.GetExtension(imageName).ToLowerInvariant();
                var contentType = extension switch
                {
                    ".png" => "image/png",
                    ".jpg" or ".jpeg" => "image/jpeg",
                    ".gif" => "image/gif",
                    ".webp" => "image/webp",
                    ".svg" => "image/svg+xml",
                    ".bmp" => "image/bmp",
                    _ => "application/octet-stream"
                };
                
                var fileBytes = System.IO.File.ReadAllBytes(imagesPath);
                return File(fileBytes, contentType);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "🖼️ Error loading station image: {ImageName}", imageName);
                return StatusCode(500, new { error = ex.Message });
            }
        }
    }
}
