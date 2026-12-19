using System.Text.Json;

namespace AudioQualityChecker.Services;

public static partial class C2paProvenanceDetector
{
    private static readonly HashSet<string> GenerativeSourceTypes =
        new(StringComparer.OrdinalIgnoreCase)
        {
            "trainedAlgorithmicMedia",
            "compositeWithTrainedAlgorithmicMedia",
            "algorithmicallyEnhanced",
            "compositeSynthetic"
        };

    private static JsonElement ResolveActiveManifest(JsonElement root, JsonElement active)
    {
        if (active.ValueKind == JsonValueKind.Object) return active;
        string? label = active.ValueKind == JsonValueKind.String ? active.GetString() : null;
        if (!string.IsNullOrEmpty(label)
            && TryGetPropertyIgnoreCase(root, "manifests", out JsonElement manifests)
            && manifests.ValueKind == JsonValueKind.Object
            && manifests.TryGetProperty(label, out JsonElement resolved))
            return resolved;
        return root;
    }

    private static bool TryGetGenerativeSourceType(JsonElement element, out string sourceType)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (JsonProperty property in element.EnumerateObject())
            {
                if (property.Name.Equals("digitalSourceType", StringComparison.OrdinalIgnoreCase)
                    && property.Value.ValueKind == JsonValueKind.String)
                {
                    string value = property.Value.GetString() ?? "";
                    string terminal = value.TrimEnd('/').Split('/', '#').LastOrDefault() ?? value;
                    if (GenerativeSourceTypes.Contains(terminal))
                    {
                        sourceType = terminal;
                        return true;
                    }
                }
                if (TryGetGenerativeSourceType(property.Value, out sourceType)) return true;
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement item in element.EnumerateArray())
                if (TryGetGenerativeSourceType(item, out sourceType)) return true;
        }
        sourceType = "";
        return false;
    }

    private static bool IsValidationFailure(string code) =>
        code.Contains("mismatch", StringComparison.OrdinalIgnoreCase)
        || code.Contains("invalid", StringComparison.OrdinalIgnoreCase)
        || code.Contains("failure", StringComparison.OrdinalIgnoreCase)
        || code.Contains("error", StringComparison.OrdinalIgnoreCase)
        || code.Contains("revoked", StringComparison.OrdinalIgnoreCase);

    private static string MapProvider(string signer)
    {
        if (signer.Contains("Adobe", StringComparison.OrdinalIgnoreCase)) return "Adobe";
        if (signer.Contains("Stability", StringComparison.OrdinalIgnoreCase)) return "Stability AI";
        return "";
    }
}
