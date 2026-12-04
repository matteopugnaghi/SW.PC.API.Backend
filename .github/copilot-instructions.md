# Industrial SCADA/HMI System - AI Development Guide

This is a dual-stack industrial automation system: **ASP.NET Core backend + React/Babylon.js frontend** for 3D SCADA visualization with TwinCAT PLC integration.

## 🏭 Architecture Overview

**Multi-Project Architecture** - One shared codebase supports multiple industrial installations. Each project has its own configuration, 3D models, and database.

```
PC Industrial → Backend (HTTP: 5000 / HTTPS: 5001) → TwinCAT PLC (ADS)
                   ↓
              React Frontend (Port 3001) ← SignalR Real-time
                   ↓
              Projects/{projectId}/ ← Config, Models, Data per project
```

**Security**: Self-contained deployment with HTTPS support (self-signed certificate, recommended for production).

## 📂 Multi-Project System

### Project Selection (`active-project.json`)
```json
{
  "activeProject": "default"     // Legacy mode: uses ExcelConfigs/, wwwroot/models/, Data/
}
// OR
{
  "activeProject": "cliente-abc" // Multi-project: uses Projects/cliente-abc/
}
```

### Project Folder Structure
```
Projects/
├── cliente-abc/
│   ├── config/
│   │   └── ProjectConfig.xlsm    ← Excel configuration
│   ├── models/
│   │   └── *.glb                 ← 3D models
│   ├── data/
│   │   └── project.db            ← SQLite database
│   ├── backups/                  ← Automatic backups
│   └── README.md
└── _template/                    ← Template for new projects
```

### Project Management APIs
| Endpoint | Method | Description |
|----------|--------|-------------|
| `/api/projects` | GET | List all available projects |
| `/api/projects/active` | GET | Get active project info and paths |
| `/api/projects/{id}/create` | POST | Create new project structure |
| `/api/projects/backup` | POST | Create backup of active project |
| `/api/projects/backups` | GET | List available backups |
| `/api/projects/backup/{id}/download` | GET | Download backup ZIP |

### Key Services
- **ProjectContextService** (`Services/ProjectContextService.cs`) - Manages global project context (Singleton)
- **RequestProjectContextService** (`Services/RequestProjectContextService.cs`) - Per-request project context (Scoped)
- **ProjectDbContextFactory** (`Data/ProjectDbContextFactory.cs`) - Creates DbContext with project-specific database path
- **ProjectContextMiddleware** (`Middleware/ProjectContextMiddleware.cs`) - Reads X-Project-Id header in Development mode
- **ProjectsController** (`Controllers/ProjectsController.cs`) - REST API for project management

### Multi-Tenant Development Mode
In Development mode, the frontend can switch between projects by sending the `X-Project-Id` header:
- Frontend stores selected project in `localStorage` and `api._selectedProjectId`
- All API calls include `X-Project-Id` header via `api.getProjectHeaders()`
- Backend middleware reads header and sets `IRequestProjectContext` for that request
- Each project has its own database (users, sessions, audit logs are independent)

**Important**: In Production, the `X-Project-Id` header is ignored for security - project is always read from `active-project.json`.

## 🔧 Technology Stack

### Backend (SW.PC.API.Backend_/)
- **ASP.NET Core 8.0** with JWT authentication
- **SignalR Hub** (`/hubs/scada`) for real-time PLC data
- **TwinCAT.Ads** integration (simulated for development)
- **Excel configuration** via EPPlus (per-project `ProjectConfig.xlsm`)
- **SQLite** database (per-project `project.db`)

### Frontend (my-3d-app/)
- **React 19.2** with Babylon.js 8.33 for 3D rendering
- **SignalR client** for real-time updates
- **i18next** for internationalization (ES/EN)
- **Multi-view system**: Main, Alarms, Statistics, Recipes

## 🚀 Essential Development Workflows

### Backend Development
```powershell
# Build and run (use VS Code tasks)
dotnet build      # or Ctrl+Shift+P → "Tasks: Run Task" → "build"
dotnet run        # Backend runs on http://localhost:5000
dotnet watch run  # Auto-reload during development
```

### Frontend Development
```powershell
cd my-3d-app
npm start              # Standard mode (port 3000)
npm run start:dev      # Development mode (port 3001)
npm run start:backend  # Backend integration mode
```

### Integration Testing
1. Start backend: `dotnet run` (port 5000 HTTP, 5001 HTTPS)
2. Start frontend: `npm run start:dev` (port 3001)
3. Check console logs for SignalR connection status
4. Swagger UI: `http://localhost:5000`
5. **Production**: Use HTTPS (port 5001) for secure communication

## 📋 Configuration System

### Excel-Based Project Configuration
- **ProjectConfig.xlsm** defines the entire system configuration
- **Location**: `Projects/{projectId}/config/` (multi-project) or `ExcelConfigs/` (legacy)
- **Sheets**: `General`, `PLC_Variables`, `HMI_Screens`, `3D_Models`, `System Config`
- **Service**: `ExcelConfigService.cs` loads configurations based on active project

### Configuration Modes
| Mode | `activeProject` | Config Path | Models Path | Database |
|------|-----------------|-------------|-------------|----------|
| Legacy | `"default"` | `ExcelConfigs/` | `wwwroot/models/` | `Data/Aquafrisch.db` |
| Multi-Project | `"proyecto-x"` | `Projects/proyecto-x/config/` | `Projects/proyecto-x/models/` | `Projects/proyecto-x/data/project.db` |

### Key Models (`Models/`)
- `ProjectConfiguration` - Main project structure from Excel
- `PlcVariable` - TwinCAT variable definitions with binding metadata
- `Model3DConfig` - 3D model configuration with PLC variable bindings
- `HMIScreen` - Screen definitions with component layout

## 🔄 Real-time Communication Patterns

### SignalR Hub (`Hubs/ScadaHub.cs`)
```csharp
// Client subscription pattern
await Clients.Caller.SendAsync("PlcDataUpdate", data);
await Groups.AddToGroupAsync(Context.ConnectionId, $"var_{variableName}");
```

### Frontend SignalR Service (`services/signalr.js`)
```javascript
// Auto-connection with reconnection logic
connection.start().then(() => {
    console.log('✅ SignalR conectado exitosamente');
});
```

## 🎮 3D Scene Architecture (`BabylonScene.js`)

### Key Components
- **Multi-camera system**: Free, orbital, top-down views
- **Dynamic model loading** from backend API
- **Real-time animations** driven by PLC variable changes
- **Interactive GUI** with view switcher and controls

### 3D Model Integration Pattern
1. Models stored in `wwwroot/models/` (GLB/GLTF format)
2. API serves model metadata via `/api/models`
3. Frontend loads via Babylon.js loaders
4. Real-time updates via SignalR variable subscriptions

## 🔧 Service Layer Patterns

### TwinCAT Integration (`Services/TwinCATService.cs`)
- **Mock implementation** for development (simulated variables)
- **ADS Configuration** via appsettings.json
- **Event-driven** variable change notifications
- **Background service** (`PlcNotificationService`) for continuous monitoring

### Model Service Pattern (`Services/ModelService.cs`)
```csharp
// Standard service interface pattern
Task<IEnumerable<Model3D>> GetAllModelsAsync();
Task<Model3D?> GetModelByIdAsync(string id);
```

### Protocol drivers convention
Each industrial protocol has its **own** interface (no shared base): `ITwinCATService` (ADS, source of truth for the PLC), `IOpcUaServerService` (gated by Excel `System Config → OpcUaEnabled`, disabled = `DisabledOpcUaServerService` stub). New protocols follow the same gated + stub pattern.
- **Modbus TCP** (planned, not yet implemented): server + client driver gated by `System Config → ModbusEnabled`, sheets `Modbus_Variables`/`Modbus_Alarms`. See the `modbus-protocol` skill in [.github/skills/modbus-protocol/SKILL.md](.github/skills/modbus-protocol/SKILL.md) before implementing.

## 🌐 CORS & API Configuration

### Multi-port CORS Setup (`Program.cs`)
```csharp
policy.WithOrigins("http://localhost:3001", "http://localhost:3000", "http://localhost:5173")
      .AllowCredentials();  // Required for SignalR
```

### JWT Authentication with SignalR
- Token passed via query string for WebSocket connections
- Path-based routing: `/hubs/*` uses access_token parameter

## 🔒 Autorización de la API

- La API está cerrada por defecto: un endpoint sin atributo exige sesión (`Authorization/ApiAuthorization.cs`).
- Un endpoint público se marca con `[AllowAnonymous]` y se añade, con su motivo, a `PublicActions` en `Tests/Authorization/ApiAuthorizationTests.cs`; si no, la prueba falla.
- Quién llama y con qué rol se toma siempre de la sesión, nunca del cuerpo ni de la dirección de la petición.
- Lo que la pantalla condiciona a un permiso de módulo lleva `[RequireModulePermission]` con ese mismo permiso. Quien puede ver una vista puede usar lo que hay en ella, así que se usa `"view"`.
- Una acción que cambia algo lleva un rol o un permiso de módulo. Si solo debe exigir sesión, se declara con su motivo en `SessionOnlyChanges` (`Tests/Authorization/ApiAuthorizationTests.cs`); si no, la prueba falla.
- Lo desactivado en `System Config` lo rechaza el servidor, no solo la pantalla.
- Un endpoint de depuración va entre `#if DEBUG` y `#endif`: no existe en lo que se publica.
- Un parámetro de `System Config` que guarda un secreto termina en `Password`, `Pass`, `Secret`, `SecretKey`, `ApiKey`, `Passphrase` o `Token`; así no sale por `GET /api/config/system`.
- Frontend: el token se añade a las llamadas a `/api/` en un único punto (`src/services/authFetch.js`).

## 📁 Critical File Locations

### Backend Multi-Project Files
- **Backend entry**: `Program.cs` (DI container, CORS, SignalR setup)
- **Global project context**: `Services/ProjectContextService.cs` (Singleton, reads active-project.json)
- **Request project context**: `Services/RequestProjectContextService.cs` (Scoped, per-request)
- **Project middleware**: `Middleware/ProjectContextMiddleware.cs` (reads X-Project-Id header)
- **Database factory**: `Data/ProjectDbContextFactory.cs` (creates DbContext per project)
- **Active project selector**: `active-project.json` (determines which project is active in production)
- **PLC simulation**: `Services/TwinCATService.cs` (replace with real ADS for production)
- **Excel parsing**: `Services/ExcelConfigService.cs` (project configuration loader, cache per file path)
- **Deploy script**: `Deploy-Manual-Remote.ps1` (automated production deployment)

### Frontend Multi-Project Files
- **API service**: `my-3d-app/src/services/api.js` (includes `getProjectHeaders()` for X-Project-Id)
- **Project selector**: `my-3d-app/src/components/ProjectSelector.js` (UI for selecting project)
- **Login page**: `my-3d-app/src/components/Login.js` (includes ProjectSelector, sends auth headers)
- **3D scene**: `my-3d-app/src/BabylonScene.js` (Babylon.js integration)

## 🏷️ Git Conventions (Backend AND Frontend)

**Commits**: prefix `[Autor: Matteo] ` + descriptive message in Spanish (problem, cause, fix). Commits and tags are SSH-signed (`commit.gpgsign=true`, `tag.gpgsign=true` in both repos).

**Tags (releases) — CalVer `YYYY.MM.increment`, digits only**:
- Format is **exactly three segments**: `2026.10.21`. The third segment is a **monthly incremental counter**, NOT the day. It is zero-padded to 2 digits (`.01`, `.02` …) as implemented in `GitOperationsService.GetNextCalVerTagAsync`.
- Next tag = highest third segment among tags of the current `YYYY.MM` **+ 1**; if the month has no tags, start at `.01`. Example: frontend had `2026.10.07`, `2026.10.08`, `2026.10.21` → next is `2026.10.22`.
- **Never** a `v` prefix (`v2026.10.21` ❌). **Never** a 4th segment (`2026.10.21.1` ❌). Both repos follow the same rule.
- Tags are **annotated** (`git tag -a`) with a Spanish message; when backend and frontend must be deployed together, state the required counterpart tag in the message.
- Legacy tags with `v` prefix or 4 segments exist in history (frontend, May–Sep 2026): leave them as they are, do not rename.
- Backend (`master`) and frontend (`main`) are separate repos with independent counters; always commit, tag and push both when a change spans both.

## 🚀 Production Deployment

### Deploy Command
```powershell
.\Deploy-Manual-Remote.ps1  # Deploys to 192.168.2.161
```

### File Mapping: Development → Production

| Source (Development) | Destination (Production) | Notes |
|---------------------|--------------------------|-------|
| `publish\*` | `Backend\*.exe,dll` | Self-contained (includes .NET) |
| `Projects\{id}\*` | `Backend\Projects\{id}\` | **Project-specific files** |
| `active-project.json` | `Backend\active-project.json` | **Project selector** |
| `my-3d-app\build\*` | `Backend\wwwroot\` | React frontend (html, js, css) |
| *(generated)* | `Backend\deploy-version.json` | **Deploy metadata (IsSigned, version, date)** |

> **Important**: In multi-project mode, 3D models/config/data come from `Projects/{id}/`.
> Legacy mode (`default`) uses `wwwroot/models/`, `ExcelConfigs/`, `Data/`.

### Residual Folders Cleaned by Deploy Script
The script removes these legacy folders from production:
- `Backend\publish\`, `Backend\backups\`, `Backend\ExcelConfigs\`
- `Backend\Projects\_template\`, `Backend\wwwroot\audit\`, `Backend\wwwroot\sbom\`

### Production URLs
- HTTP: `http://192.168.2.161:5000`
- HTTPS: `https://192.168.2.161:5001` (recommended)

## 📚 Documentation Structure (`docs/`)

All technical documentation is organized in the `docs/` folder:

| Folder | Content |
|--------|---------|
| `docs/architecture/` | System architecture, **SOFTWARE_INTEGRITY**, DATA_MANAGEMENT, logs, 3D models |
| `docs/compliance/` | EU CRA compliance, security, terceros |
| `docs/development/` | API examples, integration guides, troubleshooting |
| `docs/configuration/` | Excel mapping, SystemConfig |
| `docs/deployment/` | Deploy manuals, Kiosk setup |
| `docs/user-guides/` | End-user manuals (EU CRA Anexo II) |
| `docs/internal/` | ⚠️ Internal only - credentials, processes |
| `docs/changelog/` | Integration status, work logs |

### Key Documentation Files
- **SOFTWARE_INTEGRITY.md** - Panel indicators (lights), badges (SIGNED/DEPLOYED), system status
- **DATA_MANAGEMENT.md** - Backup system, restore, export/import
- **INSTALACION_PRODUCCION.md** - Complete deploy guide with file mapping

**Key docs**: `docs/README.md` (index), `docs/compliance/ROADMAP_CUMPLIMIENTO_CRA.md`

## ⚠️ Development Notes

- **SQLite database**: `Data/Aquafrisch.db` (users, sessions, audit logs)
- **TwinCAT simulation** active (real PLC integration available)
- **Excel configuration** system fully operational
- **Multi-language support** implemented (ES/EN via i18next)
- **Self-contained deployment**: Includes .NET 8.0 runtime, no installation needed on production PC