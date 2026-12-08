using System.Text.Json;
using Microsoft.Extensions.Configuration.Memory;

namespace Spacebar.Server;

internal static class UpstreamConfiguration
{
    // A TS config file is opt-in. Never scan the existing installations or import their .env.
    internal static void AddFile(ConfigurationManager configuration, string root)
    {
        var path = configuration["Spacebar:ConfigFile"] ?? configuration["CONFIG_PATH"];
        if (string.IsNullOrWhiteSpace(path)) return;
        using var file = File.OpenRead(Path.GetFullPath(path, root));
        using var parsed = JsonDocument.Parse(file);
        if (parsed.RootElement.ValueKind != JsonValueKind.Object) throw new InvalidDataException("Spacebar config must be a JSON object.");
        var values = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        Flatten(values, "Spacebar", parsed.RootElement);
        // Native settings, environment variables and command-line arguments retain precedence.
        configuration.Sources.Insert(0, new MemoryConfigurationSource { InitialData = values });
    }

    internal static void Flatten(Dictionary<string, string?> values, string key, JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (var child in element.EnumerateObject()) Flatten(values, key + ":" + child.Name, child.Value);
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            int index = 0;
            foreach (var item in element.EnumerateArray()) Flatten(values, $"{key}:{index++}", item);
        }
        else values[key] = element.ValueKind == JsonValueKind.Null ? null : element.ToString();
    }
}
