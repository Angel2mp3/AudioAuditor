using System.Runtime.CompilerServices;
using AudioAuditor.TrueHd.Diagnostics;
namespace AudioAuditor.TrueHd.Reader;

public static class StreamReader
{
    /// <summary>Extracts frames without closing the caller's stream.</summary>
    public static async IAsyncEnumerable<Frame> ReadFramesAsync(Stream stream, DiagnosticCollection diagnostics,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(diagnostics);
        var extractor = new FrameExtractor();
        byte[] chunk = new byte[65536];
        long supplied = 0, extractedEnd = 0;
        bool gapReported = false;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int read = await stream.ReadAsync(chunk, cancellationToken).ConfigureAwait(false);
            if (read == 0) break;
            supplied = checked(supplied + read);
            extractor.Push(chunk.AsSpan(0, read));
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                Frame? frame;
                try { if (!extractor.TryRead(out frame)) break; }
                catch (TrueHdException error) { diagnostics.Add(error.Diagnostic); gapReported = true; continue; }
                long expected = frame!.Index == 0 && frame.Timestamp != null ? 16 : extractedEnd;
                if (frame.Offset > expected && !gapReported)
                    diagnostics.Add(new("extract.skipped_bytes", Severity.Error, "Bytes were skipped while finding an access unit.", expected, AccessUnit: frame.Index));
                extractedEnd = checked(frame.Offset + frame.Data.Length);
                gapReported = false;
                yield return frame;
            }
        }
        if (supplied > extractedEnd)
            diagnostics.Add(new("extract.trailing_bytes", Severity.Error, "Input ended with bytes outside a complete access unit.", extractedEnd));
        if (extractor.FrameCount == 0)
            diagnostics.Add(new("access_unit.missing_initial_sync", Severity.Fatal, "No complete TrueHD or MLP access unit was found.", 0));
    }
}
