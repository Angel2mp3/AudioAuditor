namespace AudioAuditor.TrueHd.AtmosMetadata;

public readonly record struct Position3(double X, double Y, double Z);
public sealed record ProgramAssignment(bool DistributeBeds, IReadOnlyList<uint> BedMasks, int BedObjects, int IsfObjects, int DynamicObjects);
public sealed record MetadataUpdate(int SampleOffset, IReadOnlyList<BlockUpdate> Blocks);
public sealed record BlockUpdate(int OffsetFactor, int RampDurationCode, int RampDuration);
public sealed record ObjectBasicInfo(int Gain = -128, double Priority = 0);
public sealed record ObjectRenderInfo(Position3 Position, bool Differential = false, bool DistanceSpecified = false,
    double? Distance = null, int ZoneConstraints = 0, bool EnableElevation = true, Position3 Size = default,
    bool UseScreenReference = false, double ScreenFactor = 0, double DepthFactor = 0.25, bool Snap = false)
{
    internal static ObjectRenderInfo Default => new(new Position3(0.5, 0.5, 0));
}
public sealed record ObjectInfo(bool Inactive, bool BedOrIsf, ObjectBasicInfo Basic, ObjectRenderInfo Render);
public sealed record ObjectElement(MetadataUpdate Update, int ReservedData, IReadOnlyList<IReadOnlyList<ObjectInfo>> Objects);
public sealed record Trim(bool Default, bool Disabled, double? Centre, double? Surround, double? Height, double? BalanceTopBottom, double? BalanceListener);
public sealed record TrimElement(int WarpMode, int Reserved, int Mode, IReadOnlyList<Trim> Trims, IReadOnlyList<bool> DisablePerObject);
public sealed record HeadphoneBlock(int RenderMode, bool DisableHeadTracking);
public sealed record HeadphoneElement(int Mode, int BlockCount, IReadOnlyList<IReadOnlyList<HeadphoneBlock>> Objects);
public sealed record ObjectDescription(int BlockCount, bool Present, int SubMode, IReadOnlyList<IReadOnlyList<int>> DialogIndications);
public sealed record ExtendedObjectElement(IReadOnlyList<IReadOnlyList<double>> Divergence,
    IReadOnlyList<IReadOnlyList<Position3>> PositionRefinements);
public sealed record DownmixRoute(int Destination, int GainCode);
public sealed record BedObjectElement(bool IsChannels, IReadOnlyList<bool> Presence, IReadOnlyList<int>? Loro,
    IReadOnlyList<int>? Ltrt, int? PreferredDownmix, int? LfeGain, bool CustomDownmix, int? WideToFront,
    int? Back4ToBack2, IReadOnlyList<DownmixRoute?> To71, IReadOnlyList<DownmixRoute?> To51, int? Top4ToTop2);
public sealed record MetadataElement(int Id, int? AlternateId, bool DiscardUnknown, ReadOnlyMemory<byte> RawData);
public sealed record OamdPayload(int Version, int ObjectCount, ProgramAssignment Program, bool AlternateData,
    ObjectElement? ObjectElement, TrimElement? Trim, HeadphoneElement? Headphones, ObjectDescription? Description,
    ExtendedObjectElement? Extended, BedObjectElement? Bed, IReadOnlyList<MetadataElement> Elements)
{
    public IReadOnlyList<IReadOnlyList<Position3>> GetPositions()
    {
        if (!DimensionsValid()) throw new ArgumentException("Metadata dimensions do not match their declared counts.");
        if (ObjectElement == null)
            return Enumerable.Range(0, ObjectCount).Select(_ => (IReadOnlyList<Position3>)Array.Empty<Position3>()).ToArray();
        return ObjectElement.Objects.Select((obj, oi) => (IReadOnlyList<Position3>)obj.Select((block, bi) =>
        {
            var coarse = block.Render.Position;
            var refinement = Extended?.PositionRefinements.Count > 0 ? Extended.PositionRefinements[oi][bi] : default;
            return new Position3((Math.Clamp(coarse.X + refinement.X, 0, 1) - 0.5) * 2,
                (0.5 - Math.Clamp(coarse.Y + refinement.Y, 0, 1)) * 2, Math.Clamp(coarse.Z + refinement.Z, -1, 1));
        }).ToArray()).ToArray();
    }
    internal bool DimensionsValid()
    {
        if (ObjectCount is < 1 or > 159) return false;
        int? blocks = ObjectElement?.Update.Blocks.Count;
        if (ObjectElement != null && (blocks is < 1 or > 8 || ObjectElement.Objects.Count != ObjectCount || ObjectElement.Objects.Any(x => x.Count != blocks)))
            return false;
        if (Extended == null) return true;
        return (Extended.Divergence.Count == 0 || Extended.Divergence.Count == ObjectCount && Extended.Divergence.All(x => x.Count == blocks)) &&
            (Extended.PositionRefinements.Count == 0 || Extended.PositionRefinements.Count == ObjectCount && Extended.PositionRefinements.All(x => x.Count == blocks));
    }

}
