using AudioAuditor.TrueHd.AtmosMetadata;
using AudioAuditor.TrueHd.Decoder;
using AudioAuditor.TrueHd.Headers;
using AudioAuditor.TrueHd.Parser;
using AudioAuditor.TrueHd.Presentations;

namespace AudioAuditor.TrueHd.Verifier;

public sealed record PresentationLayout(int Presentation, int Channels, IReadOnlyList<ChannelLabel> Labels);
public sealed record StreamFacts(bool ObjectPresentationSignaled, long OamdPayloads, int MaximumObjects,
    IReadOnlyList<PresentationLayout> ChannelPresentations, bool LayoutVaries);

internal sealed class StreamFactsCollector
{
    private bool objectPresentation, varies;
    private long payloads;
    private int maximumObjects;
    private readonly List<PresentationLayout> layouts = [];
    private (FormatInfo Info, ushort Flags, byte Substreams, byte Extended, int A, int B, int C)? previousLayout;

    internal void Observe(AccessUnit unit, ExtraDataResult extra)
    {
        objectPresentation |= unit.Header.Format == StreamFormat.Fba && (unit.Header.SubstreamInfo & 0x80) != 0;
        if (extra.Evolution != null)
            foreach (var payload in extra.Evolution.Payloads)
                if (payload.ObjectMetadata is { } metadata)
                {
                    payloads++;
                    maximumObjects = Math.Max(maximumObjects, metadata.ObjectCount);
                }
        int Channels(int index) => index < unit.Segments.Count && unit.Segments[index].Blocks.Count > 0
            ? unit.Segments[index].Blocks[^1].Parameters.MatrixMax + 1 : 0;
        var signature = (unit.Header.FormatInfo, unit.Header.Flags, unit.Header.SubstreamInfo,
            unit.Header.ExtendedSubstreamInfo, Channels(0), Channels(1), Channels(2));
        if (previousLayout == signature) return;
        previousLayout = signature;
        foreach (var presentation in unit.Header.Presentations.All.Take(3))
        {
            if (presentation.Kind == PresentationKind.Invalid) continue;
            int index = unit.Header.Presentations.Select(presentation.Index).Effective.Single();
            if (index >= unit.Segments.Count || unit.Segments[index].Blocks.Count == 0) continue;
            int channels = unit.Segments[index].Blocks[^1].Parameters.MatrixMax + 1;
            var labels = ChannelLabels.Get(unit.Header, index, channels);
            var previous = layouts.Where(l => l.Presentation == index).ToArray();
            if (previous.Any(l => l.Channels == channels && l.Labels.SequenceEqual(labels))) continue;
            varies |= previous.Length != 0;
            // A changing source must not grow the completion message without a bound.
            if (layouts.Count < 12) layouts.Add(new(index, channels, labels.ToArray()));
        }
    }

    internal StreamFacts Snapshot() => new(objectPresentation, payloads, maximumObjects, layouts.ToArray(), varies);
}
