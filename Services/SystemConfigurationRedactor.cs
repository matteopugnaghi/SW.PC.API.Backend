// ============================================================================
// SystemConfigurationRedactor.cs — Lo que la pantalla recibe de System Config
// ============================================================================
// GET /api/config/system lo llama cualquier usuario con sesión (la pantalla lo
// usa para saber qué funciones están activadas). Los parámetros que guardan un
// secreto no salen nunca del servidor.
//
// Regla: toda propiedad de texto de SystemConfiguration cuyo nombre termina en
// uno de los sufijos de SecretSuffixes se omite. Un parámetro secreto nuevo
// debe seguir esa convención de nombre.
// ============================================================================

using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using SW.PC.API.Backend.Models.Excel;

namespace SW.PC.API.Backend.Services;

public static class SystemConfigurationRedactor
{
    private static readonly string[] SecretSuffixes =
        { "Password", "Pass", "Secret", "SecretKey", "ApiKey", "Passphrase", "Token" };

    public static IReadOnlyList<PropertyInfo> SecretProperties { get; } =
        typeof(SystemConfiguration)
            .GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(p => p.PropertyType == typeof(string)
                     && SecretSuffixes.Any(s => p.Name.EndsWith(s, StringComparison.Ordinal)))
            .ToArray();

    public static JsonObject ToClientJson(SystemConfiguration config, JsonSerializerOptions options)
    {
        var json = JsonSerializer.SerializeToNode(config, options)!.AsObject();
        foreach (var property in SecretProperties)
        {
            json.Remove(options.PropertyNamingPolicy?.ConvertName(property.Name) ?? property.Name);
        }
        return json;
    }
}
