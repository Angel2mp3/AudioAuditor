using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;

namespace AudioQualityChecker.Services;

public enum UpdateNoticeType { Regular, Features, Security }

/// <summary>Optional, plain-text highlights from a GitHub release body.</summary>
public sealed class ReleaseAnnouncement
{
    public static ReleaseAnnouncement Default { get; } = new(UpdateNoticeType.Regular, Array.Empty<string>());
    public UpdateNoticeType Type { get; }
    public IReadOnlyList<string> Highlights { get; }
    public string Title => Type switch
    {
        UpdateNoticeType.Features => "New features available",
        UpdateNoticeType.Security => "Security update available",
        _ => "Update available"
    };
    public string TypeLabel => Type switch
    {
        UpdateNoticeType.Features => "New Features",
        UpdateNoticeType.Security => "Security Update",
        _ => "Regular Update"
    };
    public string Summary => Highlights.Count > 0 ? Limit(Highlights[0], 160) : "See the full release notes for details.";
    public string Details => Highlights.Count > 0
        ? string.Join(Environment.NewLine + Environment.NewLine, Highlights.Select(h => "• " + h))
        : Summary;

    private ReleaseAnnouncement(UpdateNoticeType type, string[] highlights)
    {
        Type = type;
        Highlights = Array.AsReadOnly(highlights);
    }

    public static ReleaseAnnouncement Parse(string? body)
    {
        if (string.IsNullOrWhiteSpace(body)) return Default;
        // The full release response is separately capped by UpdateChecker.
        body = body[..Math.Min(body.Length, 32_768)].Replace("\r\n", "\n").Replace('\r', '\n');
        var type = UpdateNoticeType.Regular;
        bool markerInCode = false;
        foreach (string line in body.Split('\n'))
        {
            string trimmed = line.Trim();
            if (trimmed.StartsWith("```") || trimmed.StartsWith("~~~")) { markerInCode = !markerInCode; continue; }
            if (markerInCode) continue;
            var marker = Match(trimmed, @"(?i)^<!--\s*audioauditor-update:\s*(regular|features|security)\s*-->$");
            if (!marker.Success) continue;
            type = marker.Groups[1].Value.ToLowerInvariant() switch
            {
                "features" => UpdateNoticeType.Features,
                "security" => UpdateNoticeType.Security,
                _ => UpdateNoticeType.Regular
            };
            break;
        }
        body = Replace(body, @"(?s)<!--.*?(?:-->|$)", "");
        bool inHighlights = false, inCode = false;
        var highlights = new List<string>(5);
        foreach (string line in body.Split('\n'))
        {
            string trimmed = line.Trim();
            if (trimmed.StartsWith("```") || trimmed.StartsWith("~~~")) { inCode = !inCode; continue; }
            if (inCode) continue;
            if (Match(trimmed, @"^#{1,6}\s").Success)
            {
                if (inHighlights) break;
                inHighlights = Match(trimmed, @"(?i)^#{1,6}\s+Highlights\s*#*\s*$").Success;
                continue;
            }
            if (!inHighlights || trimmed.Length < 2 || trimmed[0] is not ('-' or '*' or '+') || !char.IsWhiteSpace(trimmed[1]))
                continue;
            string text = PlainText(trimmed[2..]);
            if (text.Length > 0) highlights.Add(Limit(text, 240));
            if (highlights.Count == 5) break;
        }
        return new ReleaseAnnouncement(type, highlights.ToArray());
    }

    private static string PlainText(string text)
    {
        text = WebUtility.HtmlDecode(text);
        text = Replace(text, @"\x1B\[[0-?]*[ -/]*[@-~]", "");
        text = Replace(text, @"<[^>]*>", "");
        text = Replace(text, @"!\[[^\]]*\]\([^)]*\)", "");
        text = Replace(text, @"\[([^\]]*)\]\([^)]*\)", "$1");
        text = text.Replace("**", "").Replace("__", "").Replace("~~", "").Replace("`", "").Replace("*", "");
        text = new string(text.Where(c => !char.IsControl(c) && CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.Format).ToArray());
        return Replace(text, @"\s+", " ").Trim();
    }

    private static string Limit(string text, int length)
    {
        if (text.Length <= length) return text;
        if (char.IsHighSurrogate(text[length - 1])) length--;
        return text[..length].TrimEnd() + "…";
    }

    private static Match Match(string text, string pattern) => Regex.Match(text, pattern,
        RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
    private static string Replace(string text, string pattern, string replacement) => Regex.Replace(text, pattern,
        replacement, RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
}
