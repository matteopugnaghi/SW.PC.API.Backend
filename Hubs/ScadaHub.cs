using Microsoft.AspNetCore.SignalR;
using SW.PC.API.Backend.Authorization;
using SW.PC.API.Backend.Models;
using SW.PC.API.Backend.Models.TwinCAT;
using SW.PC.API.Backend.Models.Database;
using SW.PC.API.Backend.Models.Excel;
using SW.PC.API.Backend.Services;

namespace SW.PC.API.Backend.Hubs
{
    /// <summary>
    /// Hub SignalR para comunicación en tiempo real entre backend y frontend
    /// </summary>
    public class ScadaHub : Hub
    {
        private readonly ILogger<ScadaHub> _logger;
        private readonly ITwinCATService _twinCATService;
        private readonly IMetricsService _metricsService;
        private readonly PlcPollingService _plcPollingService;
        private readonly IServiceProvider _serviceProvider;
        
        public ScadaHub(
            ILogger<ScadaHub> logger, 
            ITwinCATService twinCATService,
            IMetricsService metricsService,
            PlcPollingService plcPollingService,
            IServiceProvider serviceProvider)
        {
            _logger = logger;
            _twinCATService = twinCATService;
            _metricsService = metricsService;
            _plcPollingService = plcPollingService;
            _serviceProvider = serviceProvider;
        }
        
        public override async Task OnConnectedAsync()
        {
            // 👤 Obtener información del cliente
            // JWT serializa ClaimTypes.Name como "unique_name" o la URI completa
            string username = Context.User?.Identity?.Name 
                ?? Context.User?.FindFirst(System.Security.Claims.ClaimTypes.Name)?.Value
                ?? Context.User?.FindFirst("unique_name")?.Value
                ?? Context.User?.FindFirst("http://schemas.xmlsoap.org/ws/2005/05/identity/claims/name")?.Value
                ?? Context.User?.FindFirst("sub")?.Value
                ?? "Anonymous";
            string ipAddress = Context.GetHttpContext()?.Connection?.RemoteIpAddress?.ToString() ?? "unknown";
            
            // 🖥️ Nombre de equipo del cliente (identidad VERIFICADA, nunca adivinada):
            //  - CN del certificado cliente mTLS, o nombre del dispositivo por token
            //    (?deviceKey= en la URL del hub) — ambos solo con MtlsEnabled=TRUE —, o
            //  - Environment.MachineName si la conexión es loopback (kiosco local = esta máquina).
            //  - En cualquier otro caso queda "" (HTTP :5000 o equipo sin registrar).
            string hostName = "";
            var httpCtx = Context.GetHttpContext();
            if (httpCtx != null)
            {
                var origin = OriginContext.FromHttpContext(httpCtx);
                if (!string.IsNullOrEmpty(origin.MachineName))
                    hostName = origin.MachineName;
                else if (origin.RemoteIp == "127.0.0.1")
                    hostName = Environment.MachineName;
            }
            
            // ⛔ RECHAZAR conexiones sin JWT válido (token ausente o expirado).
            // El hub NO lleva [Authorize] a propósito (para poder registrar el motivo aquí),
            // pero una conexión anónima NO debe contar como HMI activo: si lo hiciera,
            //   1) incrementaría ActiveConnections → el contador de vida del PLC
            //      (CounterCycleLive) seguiría subiendo aunque NO haya ningún usuario logueado, y
            //   2) escribiría "Anonymous" en UserLogged del PLC.
            // Abortamos ANTES de incrementar/registrar: solo cuentan clientes autenticados y
            // el usuario reportado al PLC es SIEMPRE el real. Causa típica de una conexión
            // anónima: una reconexión de SignalR con el token ya caducado.
            if (Context.User?.Identity?.IsAuthenticated != true)
            {
                _logger.LogWarning("⛔ Conexión SignalR rechazada (sin JWT válido) - ConnectionId={ConnectionId}, IP={IPAddress}", 
                    Context.ConnectionId, ipAddress);
                Context.Abort();
                return;
            }
            
            // 🔍 Debug: Ver todos los claims disponibles
            var claims = Context.User.Claims.Select(c => $"{c.Type}={c.Value}");
            _logger.LogInformation("🔍 Claims del usuario: {Claims}", string.Join(", ", claims));
            
            // 🔒 HostName Interlocking: la sesión de este cliente fue cerrada por una toma de
            // control mientras estaba desconectado (micro-corte de red) y reconecta con un JWT
            // todavía válido. Se le avisa para que vuelva al login y NO se registra como HMI
            // activo (no cuenta para el PLC ni vuelve a figurar como equipo conectado).
            var takeoverNotice = await HostInterlock.GetTakeoverNoticeAsync(_serviceProvider, httpCtx, _logger);
            if (takeoverNotice != null)
            {
                _logger.LogWarning("🔒 Conexión SignalR rechazada (sesión cerrada por interlocking) - ConnectionId={ConnectionId}, User={Username}, Host={HostName}",
                    Context.ConnectionId, username, hostName);
                await Clients.Caller.SendAsync(HostInterlock.TerminatedEvent, takeoverNotice);
                // Cierre diferido: abortar al instante podría descartar el aviso recién enviado.
                var rejectedConnection = Context;
                _ = Task.Delay(TimeSpan.FromSeconds(2)).ContinueWith(_ =>
                {
                    try { rejectedConnection.Abort(); } catch { /* conexión ya cerrada */ }
                });
                return;
            }

            // 🔒 Sesión cerrada por cualquier otro motivo (logout, cierre por el administrador,
            // inactividad): el token aún no ha caducado, pero ya no da acceso.
            var closedSessions = httpCtx?.RequestServices.GetService<ISessionRevocationChecker>();
            if (httpCtx != null && closedSessions != null && await closedSessions.IsSessionClosedAsync(httpCtx))
            {
                _logger.LogWarning("⛔ Conexión SignalR rechazada (sesión cerrada) - ConnectionId={ConnectionId}, User={Username}",
                    Context.ConnectionId, username);
                Context.Abort();
                return;
            }
            
            lock (ClientConnectionTrackerService.LockObj)
            {
                ClientConnectionTrackerService.ActiveConnections++;
                _metricsService.SetSignalRActiveConnections(ClientConnectionTrackerService.ActiveConnections);
                _metricsService.SetSignalRStatus(true, true, $"OK - {ClientConnectionTrackerService.ActiveConnections} conexiones");
                
                // 👤 Registrar cliente conectado. La pantalla se hereda de una desconexión
                // reciente del mismo usuario@IP (reconexión SignalR) para que el PLC no vea el
                // slot CurrentScreen vacío antes de que el cliente reenvíe SetActiveView;
                // si no hay herencia queda vacía hasta que invoque SetActiveView.
                var inheritedScreen = ClientConnectionTrackerService.TakeInheritedScreen(username, ipAddress);
                ClientConnectionTrackerService.ConnectedClients[Context.ConnectionId] = (username, ipAddress, inheritedScreen, hostName);
            }
            
            _logger.LogInformation("👤 Client connected: {ConnectionId} - User: {Username}, IP: {IPAddress} (Total: {Count})", 
                Context.ConnectionId, username, ipAddress, ClientConnectionTrackerService.ActiveConnections);
            
            await base.OnConnectedAsync();
            
            // Enviar estado inicial del PLC
            await Clients.Caller.SendAsync("PlcConnectionStatus", new 
            { 
                isConnected = _twinCATService.IsConnected,
                timestamp = DateTime.Now
            });
            
            // 🔔 Enviar warnings pendientes al nuevo cliente (si hay)
            var lastFilterResult = _plcPollingService.GetLastFilterResult();
            if (lastFilterResult?.HasWarnings == true)
            {
                var warning = lastFilterResult.ToSystemWarning();
                if (warning != null)
                {
                    _logger.LogInformation("🔔 Enviando SystemWarning pendiente al nuevo cliente {ConnectionId}", Context.ConnectionId);
                    await Clients.Caller.SendAsync("SystemWarning", warning);
                }
            }
            
            // 📤 Actualizar PLC con usuarios e IPs
            await ClientConnectionTrackerService.UpdatePlcClientsAsync(_serviceProvider, _twinCATService, _logger);
        }
        
        public override async Task OnDisconnectedAsync(Exception? exception)
        {
            bool wasCounted = false;
            string username = "Unknown";
            
            lock (ClientConnectionTrackerService.LockObj)
            {
                // Solo decrementamos si esta conexión llegó a contarse (estaba registrada).
                // Las conexiones anónimas rechazadas en OnConnectedAsync NO se registran ni
                // incrementan, así que NO deben decrementar aquí (evita contador negativo y
                // reescrituras innecesarias de UserLogged en el PLC).
                if (ClientConnectionTrackerService.ConnectedClients.TryGetValue(Context.ConnectionId, out var clientInfo))
                {
                    username = clientInfo.Username;
                    ClientConnectionTrackerService.ConnectedClients.Remove(Context.ConnectionId);
                    // 🕐 Conservar el slot en los arrays del PLC durante la gracia de reconexión
                    ClientConnectionTrackerService.RememberDisconnectedClient(clientInfo);
                    
                    ClientConnectionTrackerService.ActiveConnections--;
                    if (ClientConnectionTrackerService.ActiveConnections < 0) 
                        ClientConnectionTrackerService.ActiveConnections = 0;
                    
                    _metricsService.SetSignalRActiveConnections(ClientConnectionTrackerService.ActiveConnections);
                    _metricsService.SetSignalRStatus(true, ClientConnectionTrackerService.ActiveConnections > 0, 
                        ClientConnectionTrackerService.ActiveConnections > 0 
                            ? $"OK - {ClientConnectionTrackerService.ActiveConnections} conexiones" 
                            : "Esperando conexiones...");
                    
                    wasCounted = true;
                }
            }
            
            // Conexión no contada (anónima rechazada) → no hay nada que actualizar en el PLC.
            if (!wasCounted)
            {
                await base.OnDisconnectedAsync(exception);
                return;
            }
            
            _logger.LogInformation("👤 Client disconnected: {ConnectionId} - User: {Username} (Total: {Count})", 
                Context.ConnectionId, username, ClientConnectionTrackerService.ActiveConnections);
            
            // 📺 Quitar la vista de esta conexión (recalcula la unión de vistas para el polling)
            _plcPollingService.RemoveClientView(Context.ConnectionId);
            
            // 📤 Actualizar PLC con usuarios, IPs y pantallas (el slot de este cliente se conserva
            // durante la gracia de reconexión y se vacía después si no reconecta)
            await ClientConnectionTrackerService.UpdatePlcClientsAsync(_serviceProvider, _twinCATService, _logger);
            
            await base.OnDisconnectedAsync(exception);
        }
        
        /// <summary>
        /// El cliente se suscribe a una variable PLC específica
        /// </summary>
        public async Task SubscribeToVariable(string variableName)
        {
            _logger.LogInformation("📥 Client {ConnectionId} subscribed to variable {VariableName}", 
                Context.ConnectionId, variableName);
            
            await Groups.AddToGroupAsync(Context.ConnectionId, $"var_{variableName}");
            
            // 🔔 Enviar valor actual inmediatamente al cliente que se suscribe
            var currentValue = _plcPollingService.GetVariableCurrentValue(variableName);
            if (currentValue != null)
            {
                _logger.LogInformation("📤 Enviando valor actual de {VariableName} = {Value} al cliente", 
                    variableName, currentValue);
                    
                await Clients.Caller.SendAsync("PlcVariableUpdated", new 
                {
                    variableName = variableName,
                    value = currentValue,
                    timestamp = DateTime.Now,
                    isInitialValue = true
                });
            }
            else
            {
                _logger.LogWarning("⚠️ Variable {VariableName} no tiene valor actual, iniciando reintentos...", 
                    variableName);
                
                // 🔧 ROBUSTO: Múltiples reintentos con backoff exponencial + ForceRead
                var connectionId = Context.ConnectionId;
                var pollingService = _plcPollingService;
                var clients = Clients;
                var logger = _logger;
                
                _ = Task.Run(async () =>
                {
                    int[] delaysMs = { 200, 500, 1000, 2000 }; // 4 reintentos: 200ms, 500ms, 1s, 2s
                    
                    for (int attempt = 0; attempt < delaysMs.Length; attempt++)
                    {
                        try
                        {
                            await Task.Delay(delaysMs[attempt]);
                            
                            // Primero intentar obtener del cache
                            var value = pollingService.GetVariableCurrentValue(variableName);
                            
                            // Si es el último intento y aún no hay valor, forzar lectura directa
                            if (value == null && attempt == delaysMs.Length - 1)
                            {
                                logger.LogInformation("🔧 Forzando lectura directa de {VariableName} en último intento", 
                                    variableName);
                                value = await pollingService.ForceReadVariableAsync(variableName);
                            }
                            
                            if (value != null)
                            {
                                await clients.Client(connectionId).SendAsync("PlcVariableUpdated", new 
                                {
                                    variableName = variableName,
                                    value = value,
                                    timestamp = DateTime.Now,
                                    isInitialValue = true,
                                    retryAttempt = attempt + 1
                                });
                                logger.LogInformation("📤 Valor enviado en intento {Attempt}: {VariableName} = {Value}", 
                                    attempt + 1, variableName, value);
                                return; // Éxito, salir del loop
                            }
                        }
                        catch (Exception ex)
                        {
                            logger.LogWarning(ex, "Error en reintento {Attempt} para {VariableName}", 
                                attempt + 1, variableName);
                        }
                    }
                    
                    // Después de todos los reintentos (incluyendo ForceRead), enviar fallback
                    try
                    {
                        await clients.Client(connectionId).SendAsync("PlcVariableUpdated", new 
                        {
                            variableName = variableName,
                            value = 0,
                            timestamp = DateTime.Now,
                            isInitialValue = true,
                            isFallback = true
                        });
                        logger.LogWarning("⚠️ Variable {VariableName} sin valor después de {Count} reintentos + ForceRead, enviando fallback 0", 
                            variableName, delaysMs.Length);
                    }
                    catch (Exception ex)
                    {
                        logger.LogError(ex, "Error enviando fallback para {VariableName}", variableName);
                    }
                });
            }
        }
        
        /// <summary>
        /// El cliente se desuscribe de una variable PLC
        /// </summary>
        public async Task UnsubscribeFromVariable(string variableName)
        {
            _logger.LogInformation("Client {ConnectionId} unsubscribed from variable {VariableName}", 
                Context.ConnectionId, variableName);
            
            await Groups.RemoveFromGroupAsync(Context.ConnectionId, $"var_{variableName}");
        }

        /// <summary>
        /// 🩺 Heartbeat ligero solicitado periódicamente por el watchdog del cliente.
        /// No realiza ningún trabajo: su único propósito es servir de "prueba de vida" real
        /// con dos efectos:
        ///   1) El cliente puede detectar conexiones "zombi" (half-open): si esta invocación
        ///      no responde, la conexión está muerta aunque el cliente la crea viva, y fuerza
        ///      una reconexión limpia.
        ///   2) Reinicia el ClientTimeoutInterval del servidor para esta conexión, evitando que
        ///      el backend la descarte por inactividad y mantenga viva la cuenta de
        ///      ActiveConnections que alimenta el contador CounterCycleLive del PLC.
        /// Devuelve el timestamp del servidor (epoch ms).
        /// </summary>
        public Task<long> Heartbeat()
        {
            return Task.FromResult(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        }

        /// <summary>
        /// El cliente notifica que cambió de vista (página).
        /// Esto optimiza qué variables se leen del PLC y actualiza el array por usuario
        /// CurrentScreenPlcVariable[0..5] en el PLC (paralelo a UserLogged).
        /// </summary>
        /// <param name="viewName">Nombre de la vista: principal, alarmas, estadisticas, tiposTren, etc.</param>
        public async Task SetActiveView(string viewName)
        {
            _logger.LogInformation("🎯 Client {ConnectionId} cambió a vista: {View}", 
                Context.ConnectionId, viewName);
            
            // 📺 Registrar la pantalla de ESTA conexión (array por usuario en el PLC)
            ClientConnectionTrackerService.SetClientScreen(Context.ConnectionId, viewName);
            
            // Notificar al PlcPollingService (el polling usa la UNIÓN de vistas de todos los clientes)
            _plcPollingService.SetClientView(Context.ConnectionId, viewName);
            
            // 📤 Reflejar la pantalla en el PLC (CurrentScreenPlcVariable[0..5])
            await ClientConnectionTrackerService.UpdatePlcClientsAsync(_serviceProvider, _twinCATService, _logger, quiet: true);
            
            // Confirmar al cliente
            await Clients.Caller.SendAsync("ViewChanged", new 
            {
                view = viewName,
                activeVariables = _plcPollingService.ActiveVariablesCount,
                totalVariables = _plcPollingService.TotalVariablesCount,
                filteringEnabled = _plcPollingService.ViewFilteringEnabled
            });
        }

        /// <summary>
        /// 🎯 El cliente activa una vista adicional (MODEL_DETAIL, SCREEN_PANEL, etc.)
        /// Usado cuando se abre un panel que necesita variables específicas.
        /// </summary>
        /// <param name="viewName">Nombre de la vista adicional a activar</param>
        public async Task ActivateAdditionalView(string viewName)
        {
            _logger.LogInformation("🎯 Client {ConnectionId} activó vista adicional: {View}", 
                Context.ConnectionId, viewName);
            
            var wasAdded = _plcPollingService.ActivateAdditionalView(viewName);
            
            // ⚡ Obtener valores actuales de las variables de esta vista
            var currentValues = _plcPollingService.GetCurrentValuesForView(viewName);
            
            await Clients.Caller.SendAsync("AdditionalViewActivated", new 
            {
                view = viewName,
                wasAdded = wasAdded,
                activeVariables = _plcPollingService.ActiveVariablesCount,
                totalVariables = _plcPollingService.TotalVariablesCount,
                additionalViews = _plcPollingService.AdditionalViews
            });
            
            // ⚡ Enviar valores iniciales de las variables de esta vista
            if (currentValues.Count > 0)
            {
                _logger.LogInformation("⚡ Enviando {Count} valores iniciales para vista {View}", 
                    currentValues.Count, viewName);
                
                foreach (var kvp in currentValues)
                {
                    await Clients.Caller.SendAsync("PlcVariableUpdated", new 
                    {
                        name = kvp.Key,
                        value = kvp.Value,
                        timestamp = DateTime.Now
                    });
                }
            }
        }

        /// <summary>
        /// 🎯 El cliente desactiva una vista adicional (MODEL_DETAIL, SCREEN_PANEL, etc.)
        /// Usado cuando se cierra un panel.
        /// </summary>
        /// <param name="viewName">Nombre de la vista adicional a desactivar</param>
        public async Task DeactivateAdditionalView(string viewName)
        {
            _logger.LogInformation("🎯 Client {ConnectionId} desactivó vista adicional: {View}", 
                Context.ConnectionId, viewName);
            
            var wasRemoved = _plcPollingService.DeactivateAdditionalView(viewName);
            
            await Clients.Caller.SendAsync("AdditionalViewDeactivated", new 
            {
                view = viewName,
                wasRemoved = wasRemoved,
                activeVariables = _plcPollingService.ActiveVariablesCount,
                totalVariables = _plcPollingService.TotalVariablesCount,
                additionalViews = _plcPollingService.AdditionalViews
            });
        }

        /// <summary>
        /// El cliente solicita información sobre el estado actual del filtrado de vistas
        /// </summary>
        public async Task GetViewFilteringStatus()
        {
            await Clients.Caller.SendAsync("ViewFilteringStatus", new 
            {
                currentView = _plcPollingService.CurrentView,
                activeVariables = _plcPollingService.ActiveVariablesCount,
                totalVariables = _plcPollingService.TotalVariablesCount,
                filteringEnabled = _plcPollingService.ViewFilteringEnabled
            });
        }
        
        /// <summary>
        /// El cliente solicita escribir una variable PLC
        /// </summary>
        public async Task<PlcOperationResponse> WriteVariable(PlcWriteRequest request)
        {
            // 🔒 Mismo criterio que la pantalla: solo escribe al PLC quien puede usar los botones
            // de los paneles de la escena (MainView_ScreenDisplay) o del panel de detalle de un
            // elemento (MainView_DisplayModelLabel). El rol sale de la sesión.
            if (!await CanWritePlcVariablesAsync(request?.VariableName))
            {
                return new PlcOperationResponse
                {
                    Success = false,
                    Message = "No autorizado para escribir al PLC",
                    Timestamp = DateTime.Now
                };
            }

            try
            {
                _logger.LogInformation("🔘 Write request: Variable={VariableName}, Value={Value} (Type: {ValueType}), DataType={DataType}", 
                    request.VariableName, request.Value, request.Value?.GetType()?.Name ?? "null", request.DataType);
                
                var dataType = GetTypeFromString(request.DataType ?? "bool");
                _logger.LogInformation("🔘 Resolved DataType: {DataType}", dataType.Name);
                
                // Convertir el valor al tipo correcto si es necesario
                object convertedValue = request.Value;
                
                // 🔄 Si el valor viene como JsonElement (desde SignalR), extraer el valor nativo
                if (request.Value is System.Text.Json.JsonElement jsonElement)
                {
                    convertedValue = dataType switch
                    {
                        Type t when t == typeof(bool) => jsonElement.GetBoolean(),
                        Type t when t == typeof(short) => jsonElement.GetInt16(),
                        Type t when t == typeof(int) => jsonElement.GetInt32(),
                        Type t when t == typeof(sbyte) => jsonElement.GetSByte(),
                        Type t when t == typeof(float) => jsonElement.GetSingle(),
                        Type t when t == typeof(double) => jsonElement.GetDouble(),
                        Type t when t == typeof(string) => jsonElement.GetString() ?? "",
                        _ => jsonElement.ValueKind == System.Text.Json.JsonValueKind.Number 
                            ? jsonElement.GetDouble() 
                            : jsonElement.GetRawText()
                    };
                    _logger.LogInformation("🔄 Converted JsonElement to {DataType}: {ConvertedValue}", 
                        dataType.Name, convertedValue);
                }
                else if (dataType == typeof(bool) && request.Value is not bool)
                {
                    convertedValue = Convert.ToBoolean(request.Value);
                    _logger.LogInformation("🔘 Converted value from {OriginalType} to bool: {ConvertedValue}", 
                        request.Value?.GetType()?.Name, convertedValue);
                }
                else if (dataType == typeof(short) && request.Value is not short)
                {
                    convertedValue = Convert.ToInt16(request.Value);
                }
                else if (dataType == typeof(int) && request.Value is not int)
                {
                    convertedValue = Convert.ToInt32(request.Value);
                }
                else if (dataType == typeof(float) && request.Value is not float)
                {
                    convertedValue = Convert.ToSingle(request.Value);
                }
                else if (dataType == typeof(double) && request.Value is not double)
                {
                    convertedValue = Convert.ToDouble(request.Value);
                }
                
                var success = await _twinCATService.WriteVariableAsync(
                    request.VariableName, 
                    convertedValue, 
                    dataType
                );
                
                _logger.LogInformation("🔘 Write result: {Success}", success);
                
                return new PlcOperationResponse
                {
                    Success = success,
                    Message = success ? "Variable written successfully" : "Failed to write variable",
                    Timestamp = DateTime.Now
                };
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "❌ Error writing variable {VariableName}: {Message}", request.VariableName, ex.Message);
                return new PlcOperationResponse
                {
                    Success = false,
                    Message = ex.Message,
                    Timestamp = DateTime.Now
                };
            }
        }
        
        /// <summary>
        /// Permisos de módulo que dan derecho a escribir variables del PLC por el hub
        /// (los dos sitios desde los que la pantalla lo hace).
        /// </summary>
        public static readonly string[] PlcWriteModules = { "MainView_ScreenDisplay", "MainView_DisplayModelLabel" };

        private async Task<bool> CanWritePlcVariablesAsync(string? variableName)
        {
            var user = Context.User;
            var http = Context.GetHttpContext();
            if (user?.Identity?.IsAuthenticated != true || http == null)
                return false;

            var closedSessions = http.RequestServices.GetService<ISessionRevocationChecker>();
            if (closedSessions != null && await closedSessions.IsSessionClosedAsync(http))
            {
                _logger.LogWarning("⛔ Escritura al PLC rechazada: la sesión de {User} está cerrada", user.Identity?.Name);
                return false;
            }

            var origin = OriginContext.FromHttpContext(http);
            var result = await ModulePermissionEvaluator.EvaluateAsync(
                user,
                http.RequestServices.GetService<IRolePermissionsService>(),
                origin,
                "edit",
                PlcWriteModules);

            if (result == ModulePermissionResult.Granted)
                return true;

            var roles = string.Join(",", user.FindAll(System.Security.Claims.ClaimTypes.Role).Select(c => c.Value));
            _logger.LogWarning("⛔ Escritura al PLC rechazada: {User} ({Roles}) → {Variable} [{Result}]",
                user.Identity?.Name, roles, variableName, result);
            try
            {
                var audit = http.RequestServices.GetService<IAuditLogService>();
                if (audit != null)
                {
                    await audit.LogAsync(
                        AuditCategory.Security,
                        AuditAction.PermissionDenied,
                        AuditResult.Warning,
                        details: $"Escritura al PLC rechazada: variable '{variableName}'. Roles={roles}" +
                                 (result == ModulePermissionResult.DeniedByOrigin ? " (restricción de origen)" : ""),
                        userName: user.Identity?.Name ?? "unknown",
                        ipAddress: origin.RemoteIp);
                }
            }
            catch { /* la auditoría nunca debe romper la respuesta */ }

            return false;
        }

        /// <summary>
        /// El cliente solicita leer una variable PLC
        /// </summary>
        public async Task<PlcOperationResponse> ReadVariable(string variableName, string? dataType = null)
        {
            try
            {
                var type = GetTypeFromString(dataType ?? "object");
                var value = await _twinCATService.ReadVariableAsync(variableName, type);
                
                return new PlcOperationResponse
                {
                    Success = true,
                    Message = "Variable read successfully",
                    Data = value,
                    Timestamp = DateTime.Now
                };
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error reading variable {VariableName}", variableName);
                return new PlcOperationResponse
                {
                    Success = false,
                    Message = ex.Message,
                    Timestamp = DateTime.Now
                };
            }
        }
        
        #region Alarm System Methods
        
        /// <summary>
        /// Suscribirse al grupo de alarmas para recibir actualizaciones de estado
        /// </summary>
        public async Task SubscribeToAlarms()
        {
            _logger.LogInformation("🔔 Client {ConnectionId} subscribed to alarms", Context.ConnectionId);
            await Groups.AddToGroupAsync(Context.ConnectionId, "alarms");
            
            // 🔔 Enviar estados actuales de alarmas activas al cliente que se suscribe
            try
            {
                var activeAlarms = new List<object>();
                
                foreach (var state in _plcPollingService.GetAllVariableStates())
                {
                    // Solo variables de alarma que están activas (valor = true)
                    if (state.Key.Contains("st_alarmPc[") && 
                        (state.Key.EndsWith("].Alarm") || state.Key.EndsWith("].Notification") || state.Key.EndsWith("].Info")))
                    {
                        var value = state.Value;
                        if (value != null && value is bool boolValue && boolValue)
                        {
                            string alarmType = "unknown";
                            if (state.Key.EndsWith("].Alarm")) alarmType = "alarm";
                            else if (state.Key.EndsWith("].Notification")) alarmType = "notification";
                            else if (state.Key.EndsWith("].Info")) alarmType = "info";
                            
                            activeAlarms.Add(new
                            {
                                variableName = state.Key,
                                alarmType = alarmType,
                                isActive = true,
                                timestamp = DateTime.Now,
                                isInitialValue = true
                            });
                        }
                    }
                }
                
                if (activeAlarms.Count > 0)
                {
                    _logger.LogInformation("🔔 Enviando {Count} alarmas activas iniciales al cliente {ConnectionId}", 
                        activeAlarms.Count, Context.ConnectionId);
                    
                    foreach (var alarm in activeAlarms)
                    {
                        await Clients.Caller.SendAsync("AlarmStateChanged", alarm);
                    }
                }
                else
                {
                    _logger.LogInformation("🔔 No hay alarmas activas para enviar al cliente {ConnectionId}", 
                        Context.ConnectionId);
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "🔔 Error enviando estados iniciales de alarmas");
            }
        }
        
        /// <summary>
        /// Desuscribirse del grupo de alarmas
        /// </summary>
        public async Task UnsubscribeFromAlarms()
        {
            _logger.LogInformation("🔔 Client {ConnectionId} unsubscribed from alarms", Context.ConnectionId);
            await Groups.RemoveFromGroupAsync(Context.ConnectionId, "alarms");
        }
        
        /// <summary>
        /// Suscribirse a un tipo específico de alarma (Alarm, Notification, Info)
        /// </summary>
        public async Task SubscribeToAlarmType(string alarmType)
        {
            var groupName = $"alarm_{alarmType.ToLower()}";
            _logger.LogInformation("🔔 Client {ConnectionId} subscribed to {GroupName}", Context.ConnectionId, groupName);
            await Groups.AddToGroupAsync(Context.ConnectionId, groupName);
        }
        
        /// <summary>
        /// Desuscribirse de un tipo específico de alarma
        /// </summary>
        public async Task UnsubscribeFromAlarmType(string alarmType)
        {
            var groupName = $"alarm_{alarmType.ToLower()}";
            _logger.LogInformation("🔔 Client {ConnectionId} unsubscribed from {GroupName}", Context.ConnectionId, groupName);
            await Groups.RemoveFromGroupAsync(Context.ConnectionId, groupName);
        }
        
        #endregion

        #region System Logs (L3) - Real-time diagnostics

        /// <summary>
        /// Subscribe to real-time system log entries (Warning/Error/Critical).
        /// Entries are pushed via "SystemLogEntry" event while subscribed.
        /// </summary>
        public async Task SubscribeToSystemLogs()
        {
            _logger.LogInformation("📋 Client {ConnectionId} subscribed to system logs", Context.ConnectionId);
            await Groups.AddToGroupAsync(Context.ConnectionId, "system_logs");
        }

        /// <summary>
        /// Unsubscribe from system log entries.
        /// </summary>
        public async Task UnsubscribeFromSystemLogs()
        {
            _logger.LogInformation("📋 Client {ConnectionId} unsubscribed from system logs", Context.ConnectionId);
            await Groups.RemoveFromGroupAsync(Context.ConnectionId, "system_logs");
        }

        #endregion
        
        private Type GetTypeFromString(string typeName)
        {
            return typeName.ToUpper() switch
            {
                "BOOL" or "BOOLEAN" => typeof(bool),
                "SINT" or "INT8" or "SBYTE" => typeof(sbyte),
                "INT" or "INT16" or "SHORT" => typeof(short),  // TwinCAT INT = 16 bits
                "DINT" or "INT32" => typeof(int),               // TwinCAT DINT = 32 bits
                "REAL" or "FLOAT" or "SINGLE" => typeof(float),
                "LREAL" or "DOUBLE" => typeof(double),
                "STRING" => typeof(string),
                _ => typeof(object)
            };
        }
    }
    
    /// <summary>
    /// Servicio de fondo para enviar actualizaciones de PLC a los clientes conectados
    /// </summary>
    public class PlcNotificationService : BackgroundService
    {
        private readonly ILogger<PlcNotificationService> _logger;
        private readonly IHubContext<ScadaHub> _hubContext;
        private readonly ITwinCATService _twinCATService;
        
        public PlcNotificationService(
            ILogger<PlcNotificationService> logger,
            IHubContext<ScadaHub> hubContext,
            ITwinCATService twinCATService)
        {
            _logger = logger;
            _hubContext = hubContext;
            _twinCATService = twinCATService;
            
            // Suscribirse a cambios de variables PLC
            _twinCATService.OnVariableChanged += OnPlcVariableChanged;
        }
        
        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            _logger.LogInformation("PLC Notification Service started");
            
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    // Enviar estado de conexión PLC cada 5 segundos
                    await _hubContext.Clients.All.SendAsync("PlcConnectionStatus", new
                    {
                        isConnected = _twinCATService.IsConnected,
                        timestamp = DateTime.Now
                    }, stoppingToken);
                    
                    await Task.Delay(5000, stoppingToken);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Error in PLC notification service");
                }
            }
            
            _logger.LogInformation("PLC Notification Service stopped");
        }
        
        private async void OnPlcVariableChanged(object? sender, PlcNotification notification)
        {
            try
            {
                // Enviar notificación a todos los clientes suscritos a esta variable
                await _hubContext.Clients.Group($"var_{notification.VariableName}")
                    .SendAsync("VariableChanged", new
                    {
                        variableName = notification.VariableName,
                        value = notification.NewValue,
                        timestamp = notification.Timestamp
                    });
                
                // 🔔 Detectar si es una variable de alarma y notificar al grupo de alarmas
                if (IsAlarmVariable(notification.VariableName))
                {
                    await SendAlarmNotification(notification);
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error sending variable change notification for {VariableName}", 
                    notification.VariableName);
            }
        }
        
        /// <summary>
        /// Verifica si una variable es de tipo alarma
        /// </summary>
        private bool IsAlarmVariable(string variableName)
        {
            return variableName.Contains("st_alarmPc[") && 
                   (variableName.EndsWith("].Alarm") || 
                    variableName.EndsWith("].Notification") || 
                    variableName.EndsWith("].Info"));
        }
        
        /// <summary>
        /// Envía notificación de cambio de alarma a los clientes suscritos
        /// </summary>
        private async Task SendAlarmNotification(PlcNotification notification)
        {
            try
            {
                // Determinar tipo de alarma
                string alarmType = "unknown";
                if (notification.VariableName.EndsWith("].Alarm")) alarmType = "alarm";
                else if (notification.VariableName.EndsWith("].Notification")) alarmType = "notification";
                else if (notification.VariableName.EndsWith("].Info")) alarmType = "info";
                
                var alarmUpdate = new
                {
                    variableName = notification.VariableName,
                    alarmType = alarmType,
                    isActive = Convert.ToBoolean(notification.NewValue),
                    timestamp = notification.Timestamp
                };
                
                // Notificar al grupo general de alarmas
                await _hubContext.Clients.Group("alarms")
                    .SendAsync("AlarmStateChanged", alarmUpdate);
                
                // Notificar al grupo específico del tipo de alarma
                await _hubContext.Clients.Group($"alarm_{alarmType}")
                    .SendAsync("AlarmStateChanged", alarmUpdate);
                
                _logger.LogDebug("🔔 Alarm notification sent: {Variable} = {Value}", 
                    notification.VariableName, notification.NewValue);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "🔔 Error sending alarm notification for {VariableName}", 
                    notification.VariableName);
            }
        }
    }
}