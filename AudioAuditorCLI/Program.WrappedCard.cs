using System.Globalization;
using AudioQualityChecker.Services;
using SkiaSharp;

namespace AudioQualityChecker.CLI;

partial class Program
{
    // ═══════════════════════════════════════════
    //  stats --png: the Wrapped summary as a shareable image
    // ═══════════════════════════════════════════

    const int WrappedCardWidth = 1080, WrappedCardHeight = 1350;

    /// <summary>Draws the same totals and top lists as the text summary onto a portrait card.</summary>
    internal static void SaveWrappedCard(StatsData s, string range, string outputPath)
    {
        using var surface = SKSurface.Create(new SKImageInfo(WrappedCardWidth, WrappedCardHeight, SKColorType.Rgba8888, SKAlphaType.Opaque));
        var canvas = surface.Canvas;
        using (var background = new SKPaint
        {
            Shader = SKShader.CreateLinearGradient(new SKPoint(0, 0), new SKPoint(WrappedCardWidth, WrappedCardHeight),
                new[] { new SKColor(0x14, 0x10, 0x2A), new SKColor(0x0B, 0x2A, 0x3C) }, SKShaderTileMode.Clamp)
        })
            canvas.DrawRect(0, 0, WrappedCardWidth, WrappedCardHeight, background);

        using var typeface = SpectrogramTypeface();
        using var bold = SKTypeface.FromFamilyName(typeface.FamilyName, SKFontStyle.Bold) ?? typeface;
        var accent = new SKColor(0x7C, 0xC4, 0xFF);
        var muted = new SKColor(0xA8, 0xB3, 0xC7);
        const float left = 80, right = WrappedCardWidth - 80;

        void Text(string text, float x, float y, float size, SKColor color, bool heavy = false, float maxWidth = right - left)
        {
            using var paint = new SKPaint { Typeface = heavy ? bold : typeface, TextSize = size, Color = color, IsAntialias = true };
            canvas.DrawText(Fit(text, paint, maxWidth), x, y, paint);
        }

        float y = 150;
        Text("AudioAuditor Wrapped", left, y, 64, SKColors.White, heavy: true);
        Text(range, left, y += 60, 34, muted);

        int plays = s.TrackPlayCounts.Values.Sum(t => t.PlayCount);
        var listened = TimeSpan.FromSeconds(Math.Max(0, s.TotalListeningSeconds));
        var tiles = new[]
        {
            ($"{(int)listened.TotalHours}h {listened.Minutes:D2}m", "listening"),
            (plays.ToString("N0", CultureInfo.CurrentCulture), plays == 1 ? "play" : "plays"),
            (s.TotalFilesScanned.ToString("N0", CultureInfo.CurrentCulture), s.TotalFilesScanned == 1 ? "file scanned" : "files scanned"),
        };
        y += 140;
        float tileWidth = (right - left) / tiles.Length;
        for (int i = 0; i < tiles.Length; i++)
        {
            float x = left + i * tileWidth;
            Text(tiles[i].Item1, x, y, 62, accent, heavy: true, maxWidth: tileWidth - 20);
            Text(tiles[i].Item2, x, y + 46, 30, muted, maxWidth: tileWidth - 20);
        }

        y += 150;
        var tracks = s.TrackPlayCounts.Values.Where(t => t.PlayCount > 0)
            .OrderByDescending(t => t.PlayCount).ThenByDescending(t => t.SecondsListened).Take(5)
            .Select(t => (Name: string.IsNullOrWhiteSpace(t.Title) ? "Untitled track" : string.IsNullOrWhiteSpace(t.Artist) ? t.Title : $"{t.Artist} – {t.Title}", Plays: t.PlayCount))
            .ToList();
        var artists = s.ArtistPlayCounts.Where(p => p.Value > 0 && !string.IsNullOrWhiteSpace(p.Key))
            .OrderByDescending(p => p.Value).Take(5).Select(p => (Name: p.Key, Plays: p.Value)).ToList();
        foreach (var (title, rows) in new[] { ("Top tracks", tracks), ("Top artists", artists) })
        {
            if (rows.Count == 0) continue;
            Text(title, left, y += 30, 38, SKColors.White, heavy: true);
            y += 20;
            for (int i = 0; i < rows.Count; i++)
            {
                y += 52;
                string count = rows[i].Plays.ToString("N0", CultureInfo.CurrentCulture);
                Text($"{i + 1}", left, y, 34, accent, heavy: true);
                Text(rows[i].Name, left + 56, y, 34, SKColors.White, maxWidth: right - left - 56 - 140);
                using var countPaint = new SKPaint { Typeface = typeface, TextSize = 30, Color = muted, IsAntialias = true };
                canvas.DrawText(count, right - countPaint.MeasureText(count), y, countPaint);
            }
            y += 50;
        }

        if (tracks.Count == 0 && artists.Count == 0)
        {
            Text("No plays recorded yet.", left, y += 30, 38, SKColors.White, heavy: true);
            Text("Play music in AudioAuditor and your top tracks and artists appear here.", left, y + 50, 28, muted);
        }

        var footer = new List<string>();
        if (s.BitrateCount > 0) footer.Add($"Avg bitrate {s.BitrateSum / s.BitrateCount:N0} kbps");
        if (s.LufsCount > 0) footer.Add($"Avg loudness {s.LufsSum / s.LufsCount:F1} LUFS");
        if (s.TotalLibraryBytes > 0) footer.Add($"Library {s.TotalLibraryBytes / (1024.0 * 1024 * 1024):N1} GB");
        if (footer.Count > 0) Text(string.Join("  ·  ", footer), left, WrappedCardHeight - 80, 28, muted);

        using var image = surface.Snapshot();
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        using var output = new FileStream(outputPath, FileMode.CreateNew, FileAccess.Write);
        data.SaveTo(output);
    }

    /// <summary>Shortens <paramref name="text"/> with an ellipsis until it fits <paramref name="maxWidth"/>.</summary>
    static string Fit(string text, SKPaint paint, float maxWidth)
    {
        if (paint.MeasureText(text) <= maxWidth) return text;
        var elements = StringInfo.GetTextElementEnumerator(text);
        var parts = new List<string>();
        while (elements.MoveNext()) parts.Add(elements.GetTextElement());
        for (int keep = parts.Count - 1; keep > 0; keep--)
        {
            string candidate = string.Concat(parts.Take(keep)).TrimEnd() + "…";
            if (paint.MeasureText(candidate) <= maxWidth) return candidate;
        }
        return "…";
    }
}
