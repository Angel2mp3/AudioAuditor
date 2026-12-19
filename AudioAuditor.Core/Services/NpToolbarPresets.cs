using System;
using System.Collections.Generic;
using System.Linq;

namespace AudioQualityChecker.Services;

/// <summary>Toolbar visibility shared by desktop clients.</summary>
public static class NpToolbarPresets
{
    public static string Resolve(string? preset, string? order, string? hidden, string? transport)
    {
        if (preset is "Compact" or "Balanced" or "Classic" or "Custom") return preset;
        return string.IsNullOrWhiteSpace(order) && string.IsNullOrWhiteSpace(hidden)
            && string.IsNullOrWhiteSpace(transport) ? "Balanced" : "Custom";
    }

    public static HashSet<string> Hidden(string preset, IEnumerable<string> optionalIds, string? savedHidden)
    {
        if (preset == "Custom")
            return new((savedHidden ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries), StringComparer.OrdinalIgnoreCase);
        if (preset == "Classic") return new(StringComparer.OrdinalIgnoreCase);
        var pins = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "queue", "t_shuffle", "t_loop", "lyricsoff" };
        if (preset == "Balanced") pins.UnionWith(new[] { "eq", "visualizer", "focusedlyrics" });
        return new(optionalIds.Where(id => !pins.Contains(id)), StringComparer.OrdinalIgnoreCase);
    }
}
