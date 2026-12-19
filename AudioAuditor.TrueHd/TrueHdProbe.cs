using AudioAuditor.TrueHd.Diagnostics;
using AudioAuditor.TrueHd.Headers;
using AudioAuditor.TrueHd.Reader;
namespace AudioAuditor.TrueHd;

public enum IdentificationStatus { Identified, NotRecognized, LimitReached, Truncated }
public sealed record ProbeResult(IdentificationStatus Status, MajorSyncHeader? Header, int BytesRead,
    IReadOnlyList<Diagnostic> Diagnostics);
public static class TrueHdProbe
{
    /// <summary>Reads at most maxBytes and leaves the caller-owned stream open at its consumed position.</summary>
    public static async Task<ProbeResult> IdentifyAsync(Stream stream, int maxBytes = 65536,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(stream);
        if (maxBytes < 8) throw new ArgumentOutOfRangeException(nameof(maxBytes));
        var extractor = new FrameExtractor();
        var diagnostics = new DiagnosticCollection(32);
        byte[] chunk = new byte[Math.Min(65536, maxBytes)];
        int total = 0;
        while (total < maxBytes)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int read = await stream.ReadAsync(chunk.AsMemory(0, Math.Min(chunk.Length, maxBytes - total)), cancellationToken).ConfigureAwait(false);
            if (read == 0) return new(extractor.HasPendingFrame ? IdentificationStatus.Truncated : IdentificationStatus.NotRecognized,
                null, total, diagnostics.Details);
            total += read;
            extractor.Push(chunk.AsSpan(0, read));
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    if (!extractor.TryRead(out var frame)) break;
                    if (frame!.IsMajorSync)
                        return new(IdentificationStatus.Identified, MajorSyncHeader.Read(frame, diagnostics), total, diagnostics.Details);
                }
                catch (TrueHdException error) { diagnostics.Add(error.Diagnostic); }
            }
        }
        return new(IdentificationStatus.LimitReached, null, total, diagnostics.Details);
    }
}
