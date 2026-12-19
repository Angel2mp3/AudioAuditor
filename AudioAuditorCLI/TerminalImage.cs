using System.Text;
using SkiaSharp;

namespace AudioQualityChecker.CLI;

/// <summary>
/// Shows an image inside the terminal. Picks the best protocol the terminal speaks: Kitty
/// graphics, iTerm2 inline images, Sixel (Windows Terminal 1.22+, foot, mlterm, xterm -ti 340…),
/// and otherwise half-block characters in truecolor or the 256-colour palette, which any colour
/// terminal can draw. <c>AUDIOAUDITOR_TERMINAL_IMAGES</c> = kitty, iterm, sixel, blocks or none
/// overrides the detection.
/// </summary>
internal static class TerminalImage
{
    internal enum Protocol { None, Kitty, ITerm, Sixel, TrueColorBlocks, Blocks256 }

    /// <summary>The protocol to use, and the pixel width of one cell when the terminal reported it (0 if unknown).</summary>
    internal readonly record struct Mode(Protocol Protocol, int CellWidth = 0)
    {
        internal bool IsBlocks => Protocol is Protocol.TrueColorBlocks or Protocol.Blocks256;
    }

    /// <summary>What the terminal answered: Sixel support (DA1 attribute 4) and its cell size in pixels.</summary>
    internal readonly record struct Reply(bool Sixel, int CellWidth, int CellHeight);

    /// <summary>Picks a protocol. Only queries the terminal when the environment does not decide.</summary>
    internal static Mode Detect(Func<string, string?> env, bool trueColor, Func<Reply>? query = null)
    {
        var blocks = new Mode(trueColor ? Protocol.TrueColorBlocks : Protocol.Blocks256);
        switch (env("AUDIOAUDITOR_TERMINAL_IMAGES")?.Trim().ToLowerInvariant())
        {
            case "none": return new Mode(Protocol.None);
            case "kitty": return new Mode(Protocol.Kitty);
            case "iterm": return new Mode(Protocol.ITerm);
            case "sixel": return new Mode(Protocol.Sixel, (query ?? QueryTerminal)().CellWidth);
            case "blocks": return blocks;
        }
        // tmux and screen drop image sequences unless specially configured, and they pass on
        // the outer terminal's variables, so KITTY_WINDOW_ID there says nothing about tmux.
        if (env("TMUX") != null || env("STY") != null) return blocks;
        string term = env("TERM") ?? "", program = env("TERM_PROGRAM") ?? "";
        if (env("KITTY_WINDOW_ID") != null || term == "xterm-kitty"
            || program.Equals("WezTerm", StringComparison.OrdinalIgnoreCase) || program.Equals("ghostty", StringComparison.OrdinalIgnoreCase))
            return new Mode(Protocol.Kitty);
        if (program.Equals("iTerm.app", StringComparison.OrdinalIgnoreCase)) return new Mode(Protocol.ITerm);
        if (term == "dumb") return blocks;
        var reply = (query ?? QueryTerminal)();
        return reply.Sixel ? new Mode(Protocol.Sixel, reply.CellWidth) : blocks;
    }

    /// <summary>
    /// Asks for the cell size (CSI 16 t) and the primary device attributes (DA1) in one go. Every
    /// terminal answers DA1, so its reply marks the end; one that stays silent within the timeout
    /// counts as having neither.
    /// </summary>
    static Reply QueryTerminal()
    {
        if (Console.IsInputRedirected || Console.IsOutputRedirected) return default;
        try
        {
            while (Console.KeyAvailable) Console.ReadKey(intercept: true);
            Console.Out.Write("\x1b[16t\x1b[c");
            Console.Out.Flush();
            var reply = new StringBuilder();
            long deadline = Environment.TickCount64 + 400;
            while (Environment.TickCount64 < deadline)
            {
                if (!Console.KeyAvailable) { Thread.Sleep(5); continue; }
                char c = Console.ReadKey(intercept: true).KeyChar;
                reply.Append(c);
                if (c == 'c' && reply.ToString().Contains("[?", StringComparison.Ordinal)) break;
            }
            return ParseReply(reply.ToString());
        }
        catch (Exception e) when (e is InvalidOperationException or IOException) { return default; }
    }

    /// <summary>Reads <c>ESC[6;height;widtht</c> and a DA1 reply such as <c>ESC[?61;4;6;22c</c>.</summary>
    internal static Reply ParseReply(string reply)
    {
        bool sixel = false;
        int da1 = reply.IndexOf("[?", StringComparison.Ordinal);
        if (da1 >= 0 && reply.IndexOf('c', da1) is var end and > 0)
            sixel = reply[(da1 + 2)..end].Split(';').Contains("4");
        int cellWidth = 0, cellHeight = 0;
        int size = reply.IndexOf("[6;", StringComparison.Ordinal);
        if (size >= 0 && reply.IndexOf('t', size) is var stop and > 0
            && reply[(size + 3)..stop].Split(';') is [var h, var w]
            && int.TryParse(h, out int height) && int.TryParse(w, out int width) && width is > 0 and < 200 && height is > 0 and < 400)
            (cellWidth, cellHeight) = (width, height);
        return new Reply(sixel, cellWidth, cellHeight);
    }

    /// <summary>Writes <paramref name="bitmap"/> to fit <paramref name="columns"/> terminal columns, never enlarging it.</summary>
    internal static void Write(TextWriter output, SKBitmap bitmap, Mode mode, int columns)
    {
        columns = Math.Max(10, columns);
        // Without a reported cell size, 8 px per cell is a safe floor for common font sizes, so
        // the image never runs off the right edge.
        int cell = mode.CellWidth > 0 ? mode.CellWidth : 8;
        int fitColumns = Math.Min(columns - 1, (int)Math.Ceiling(bitmap.Width / (double)cell));
        switch (mode.Protocol)
        {
            case Protocol.Kitty:
                output.Write(Kitty(EncodePng(bitmap), fitColumns));
                break;
            case Protocol.ITerm:
                output.Write(ITerm(EncodePng(bitmap), fitColumns));
                break;
            case Protocol.Sixel:
                using (var scaled = Scale(bitmap, Math.Min(bitmap.Width, (columns - 1) * cell)))
                    output.Write(Sixel(scaled));
                break;
            case Protocol.TrueColorBlocks or Protocol.Blocks256:
                using (var scaled = Scale(bitmap, Math.Min(bitmap.Width, Math.Min(columns - 1, 200)), halfBlocks: true))
                    output.Write(HalfBlocks(scaled, mode.Protocol == Protocol.TrueColorBlocks));
                break;
        }
        output.Flush();
    }

    static byte[] EncodePng(SKBitmap bitmap)
    {
        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    /// <summary>Resizes to <paramref name="width"/>, keeping the aspect ratio. Half blocks draw two pixels per cell, so the height is kept even.</summary>
    internal static SKBitmap Scale(SKBitmap source, int width, bool halfBlocks = false) =>
        Resize(source, width, Math.Max(halfBlocks ? 2 : 1, (int)Math.Round((double)source.Height * Math.Max(1, width) / source.Width)), halfBlocks);

    internal static SKBitmap Resize(SKBitmap source, int width, int height, bool halfBlocks = false)
    {
        width = Math.Max(1, width);
        if (halfBlocks && height % 2 == 1) height++;
        if (width == source.Width && height == source.Height) return source.Copy();
        return source.Resize(new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Opaque), SKFilterQuality.High) ?? source.Copy();
    }

    internal static string Kitty(byte[] png, int columns)
    {
        string payload = Convert.ToBase64String(png);
        var sb = new StringBuilder(payload.Length + 256);
        for (int offset = 0; offset < payload.Length; offset += 4096)
        {
            bool last = offset + 4096 >= payload.Length;
            sb.Append("\x1b_G");
            if (offset == 0) sb.Append("a=T,f=100,c=").Append(columns).Append(',');
            sb.Append("m=").Append(last ? '0' : '1').Append(';')
              .Append(payload, offset, Math.Min(4096, payload.Length - offset)).Append("\x1b\\");
        }
        return sb.Append('\n').ToString();
    }

    internal static string ITerm(byte[] png, int columns) =>
        $"\x1b]1337;File=inline=1;size={png.Length};width={columns};preserveAspectRatio=1:{Convert.ToBase64String(png)}\a\n";

    /// <summary>
    /// Sixel with at most 256 colours. Images that already use 256 colours or fewer keep them
    /// exactly; others get a palette chosen from the image itself (median cut), so a resized
    /// spectrogram keeps its smooth gradient instead of banding.
    /// </summary>
    internal static string Sixel(SKBitmap bitmap)
    {
        int width = bitmap.Width, height = bitmap.Height;
        var pixels = bitmap.Pixels;
        var (palette, indices) = Quantize(pixels);

        var sb = new StringBuilder(width * height / 2);
        sb.Append("\x1bP0;1;0q\"1;1;").Append(width).Append(';').Append(height);
        for (int i = 0; i < palette.Count; i++)
            sb.Append('#').Append(i).Append(";2;").Append(Percent(palette[i].Red)).Append(';')
              .Append(Percent(palette[i].Green)).Append(';').Append(Percent(palette[i].Blue));

        // One six-pixel-high band at a time: a bit mask per column for every colour the band uses.
        var masks = new byte[palette.Count][];
        var used = new List<int>();
        var inUse = new bool[palette.Count];
        for (int band = 0; band < height; band += 6)
        {
            used.Clear();
            int rows = Math.Min(6, height - band);
            for (int r = 0; r < rows; r++)
            {
                int rowStart = (band + r) * width;
                for (int x = 0; x < width; x++)
                {
                    int colour = indices[rowStart + x];
                    var mask = masks[colour] ??= new byte[width];
                    if (!inUse[colour]) { inUse[colour] = true; used.Add(colour); }
                    mask[x] |= (byte)(1 << r);
                }
            }
            used.Sort();
            for (int u = 0; u < used.Count; u++)
            {
                var mask = masks[used[u]];
                if (u > 0) sb.Append('$');
                sb.Append('#').Append(used[u]);
                for (int x = 0; x < width;)
                {
                    int run = 1;
                    while (x + run < width && mask[x + run] == mask[x]) run++;
                    char ch = (char)(63 + mask[x]);
                    if (run > 3) sb.Append('!').Append(run).Append(ch);
                    else sb.Append(ch, run);
                    x += run;
                }
                Array.Clear(mask);
                inUse[used[u]] = false;
            }
            sb.Append('-');
        }
        return sb.Append("\x1b\\\n").ToString();
    }

    static int Percent(byte channel) => (channel * 100 + 127) / 255;

    /// <summary>Exact colours when there are 256 or fewer, otherwise a median-cut palette over a 15-bit histogram.</summary>
    internal static (List<SKColor> Palette, int[] Indices) Quantize(SKColor[] pixels)
    {
        var indices = new int[pixels.Length];
        var exact = new Dictionary<uint, int>();
        var palette = new List<SKColor>();
        for (int i = 0; i < pixels.Length; i++)
        {
            uint key = (uint)pixels[i] | 0xFF000000;
            if (!exact.TryGetValue(key, out int index))
            {
                if (palette.Count == 256) { palette.Clear(); break; }
                exact[key] = index = palette.Count;
                palette.Add(new SKColor(key));
            }
            indices[i] = index;
        }
        if (palette.Count > 0) return (palette, indices);

        var counts = new int[32768];
        var sums = new long[32768 * 3];
        foreach (var p in pixels)
        {
            int bin = Bin(p);
            counts[bin]++;
            sums[bin * 3] += p.Red; sums[bin * 3 + 1] += p.Green; sums[bin * 3 + 2] += p.Blue;
        }
        var boxes = new List<List<int>> { Enumerable.Range(0, 32768).Where(b => counts[b] > 0).ToList() };
        while (boxes.Count < 256)
        {
            // Split the box spanning the widest channel range, at the pixel-count median.
            int best = -1, bestRange = 0, bestChannel = 0;
            for (int b = 0; b < boxes.Count; b++)
            {
                if (boxes[b].Count < 2) continue;
                for (int channel = 0; channel < 3; channel++)
                {
                    int min = 31, max = 0;
                    foreach (int bin in boxes[b]) { int v = Channel(bin, channel); min = Math.Min(min, v); max = Math.Max(max, v); }
                    if (max - min > bestRange) (best, bestRange, bestChannel) = (b, max - min, channel);
                }
            }
            if (best < 0) break;
            var box = boxes[best];
            box.Sort((a, c) => Channel(a, bestChannel).CompareTo(Channel(c, bestChannel)));
            long total = box.Sum(b => (long)counts[b]), seen = 0;
            int split = 1;
            for (; split < box.Count - 1; split++) { seen += counts[box[split - 1]]; if (seen * 2 >= total) break; }
            boxes[best] = box.GetRange(0, split);
            boxes.Add(box.GetRange(split, box.Count - split));
        }
        var lookup = new int[32768];
        foreach (var box in boxes)
        {
            long n = 0, r = 0, g = 0, b = 0;
            foreach (int bin in box) { n += counts[bin]; r += sums[bin * 3]; g += sums[bin * 3 + 1]; b += sums[bin * 3 + 2]; }
            foreach (int bin in box) lookup[bin] = palette.Count;
            palette.Add(new SKColor((byte)(r / n), (byte)(g / n), (byte)(b / n)));
        }
        for (int i = 0; i < pixels.Length; i++) indices[i] = lookup[Bin(pixels[i])];
        return (palette, indices);

        static int Bin(SKColor c) => (c.Red >> 3) << 10 | (c.Green >> 3) << 5 | c.Blue >> 3;
        static int Channel(int bin, int channel) => (bin >> (10 - channel * 5)) & 31;
    }

    /// <summary>One cell per two pixels: ▀ with the top pixel as foreground and the bottom one as background.</summary>
    internal static string HalfBlocks(SKBitmap bitmap, bool trueColor)
    {
        var sb = new StringBuilder();
        for (int y = 0; y + 1 < bitmap.Height; y += 2)
        {
            string? lastFg = null, lastBg = null;
            for (int x = 0; x < bitmap.Width; x++)
            {
                string fg = Colour(bitmap.GetPixel(x, y), trueColor, foreground: true);
                string bg = Colour(bitmap.GetPixel(x, y + 1), trueColor, foreground: false);
                if (fg != lastFg) { sb.Append(fg); lastFg = fg; }
                if (bg != lastBg) { sb.Append(bg); lastBg = bg; }
                sb.Append('▀');
            }
            sb.Append("\x1b[0m\n");
        }
        return sb.ToString();
    }

    internal static string Colour(SKColor c, bool trueColor, bool foreground)
    {
        string layer = foreground ? "38" : "48";
        if (trueColor) return $"\x1b[{layer};2;{c.Red};{c.Green};{c.Blue}m";
        int cube = 16 + 36 * ((c.Red * 5 + 127) / 255) + 6 * ((c.Green * 5 + 127) / 255) + (c.Blue * 5 + 127) / 255;
        return $"\x1b[{layer};5;{cube}m";
    }
}
