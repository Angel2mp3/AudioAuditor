namespace AudioAuditor.TrueHd.Presentations;

public enum PresentationKind { Invalid, Independent, CopyOf, DownmixOf }
public sealed record Presentation(int Index, byte SubstreamMask, PresentationKind Kind, int? RelatedIndex);
public sealed record PresentationSelection(IReadOnlyList<int> Requested, IReadOnlyList<int> Effective, byte SubstreamMask);

public sealed class PresentationMap
{
    private readonly byte[] masks;
    public bool Fbb { get; }
    public byte SubstreamInfo { get; }
    public byte ExtendedSubstreamInfo { get; }
    public PresentationMap(bool fbb, byte substreamInfo, byte extendedSubstreamInfo)
    {
        Fbb = fbb; SubstreamInfo = substreamInfo; ExtendedSubstreamInfo = extendedSubstreamInfo;
        masks = fbb ? [1, (byte)((substreamInfo & 8) != 0 ? 3 : 0), 0, 0] :
            [1, (byte)((substreamInfo >> 2) & 3), (byte)((substreamInfo >> 4) & 7),
                (byte)(((substreamInfo >> 4) & 8) | (7 ^ (7 >> (extendedSubstreamInfo & 3))))];
    }
    public Presentation Get(int index)
    {
        if (index is < 0 or >= 4) return new(index, 0, PresentationKind.Invalid, null);
        byte mask = masks[index];
        if ((mask >> index) != 0)
        {
            for (int higher = index + 1; higher < 4; higher++)
                if ((masks[higher] >> higher) != 0 && ((masks[higher] >> index) & 1) != 0)
                    return new(index, mask, PresentationKind.DownmixOf, higher);
            return new(index, mask, PresentationKind.Independent, null);
        }
        for (int lower = index - 1; lower >= 0; lower--)
            if ((mask >> lower) != 0) return new(index, mask, PresentationKind.CopyOf, lower);
        return new(index, mask, PresentationKind.Invalid, null);
    }
    public IReadOnlyList<Presentation> All => Array.AsReadOnly(Enumerable.Range(0, 4).Select(Get).ToArray());
    public PresentationSelection Select(params int[] requested)
    {
        if (requested.Length == 0) throw new ArgumentException("Select at least one presentation.", nameof(requested));
        byte mask = 0;
        var effective = new SortedSet<int>();
        int highest = Enumerable.Range(0, 4).Last(i => (masks[i] >> i) != 0);
        foreach (int index in requested)
        {
            if (index is < 0 or >= 4) throw new ArgumentOutOfRangeException(nameof(requested));
            var presentation = Get(index);
            int resolved = presentation.Kind switch
            {
                PresentationKind.Invalid => highest,
                PresentationKind.CopyOf => presentation.RelatedIndex!.Value,
                _ => index
            };
            effective.Add(resolved);
            mask |= masks[presentation.Kind == PresentationKind.Invalid ? highest : index];
        }
        return new(Array.AsReadOnly(requested.Distinct().Order().ToArray()), Array.AsReadOnly(effective.ToArray()), mask);
    }
}
