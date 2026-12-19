using AudioAuditor.TrueHd.Headers;
using AudioAuditor.TrueHd.Reader;
namespace AudioAuditor.TrueHd.Parser;

public sealed record RestartHeader(int SyncWord, int OutputTiming, int MinChannel, int MaxChannel,
    int MaxMatrixChannel, int DitherShift, uint DitherSeed, int MaxShift, int MaxLsbs, int MaxBits,
    bool ErrorProtection, byte LosslessCheck, bool HiresOutputTiming, IReadOnlyList<int> ChannelAssignment, bool HeavyDrcPresent = false, int HeavyDrcGain = 0, int HeavyDrcTime = 0);
public sealed record SubstreamDirectory(bool ExtraWord, bool RestartNonexistent, bool CrcPresent,
    bool Reserved, int EndWord, int DrcGain, int DrcTime);
public sealed record SubstreamSegment(IReadOnlyList<ParsedBlock> Blocks, int ZeroSamples);
public sealed record AccessUnit(Frame Frame, int InputTiming, MajorSyncHeader Header,
    IReadOnlyList<SubstreamDirectory> Directories, IReadOnlyList<SubstreamSegment> Segments,
    ReadOnlyMemory<byte> ExtraData)
{
    public bool HasValidBranch { get; internal set; }
    public bool HasInvalidBranch { get; internal set; }
}
public sealed class ParsedBlock
{
    public RestartHeader? Restart { get; }
    public int SampleCount => Parameters.BlockSize;
    public ReadOnlyMemory<int> Residuals { get; }
    public ReadOnlyMemory<int> BypassedLsbs { get; }
    internal BlockParameters Parameters { get; }
    internal ParsedBlock(RestartHeader? restart, BlockParameters parameters, int[] residuals, int[] bypassed)
    { Restart = restart; Parameters = parameters; Residuals = residuals; BypassedLsbs = bypassed; }
}
internal sealed class BlockParameters
{
    public bool Initialized, ErrorProtection;
    public int Sync, Min, Max, MatrixMax, MaxLsbs, MaxShift, MaxBits, DitherShift;
    public uint Seed;
    public int Guards = 255, BlockSize = 8, Matrices;
    public int[] Assignment = new int[16], HuffOffset = new int[16], HuffType = new int[16], HuffLsbs = new int[16],
        Quantization = new int[16], OutputShift = new int[16], MatrixChannel = new int[16], FracBits = new int[16],
        BypassBits = new int[16], DitherScale = new int[16], CfShift = new int[16], CfMask = new int[16],
        DeltaBits = new int[16], DeltaPrecision = new int[16];
    public int[,] Coefficients = new int[16, 16], Deltas = new int[16, 16], FilterOrder = new int[2, 16], FilterQ = new int[2, 16];
    public int[,,] FilterCoefficients = new int[2, 16, 8], FilterStates = new int[2, 16, 8];
    public bool[,] NewFilterStates = new bool[2, 16];
    public BlockParameters Copy()
    {
        var copy = (BlockParameters)MemberwiseClone();
        // All arrays are fixed-size and bounded by the physical codec dimensions.
        foreach (var field in typeof(BlockParameters).GetFields())
            if (field.GetValue(this) is Array array) field.SetValue(copy, array.Clone());
        return copy;
    }
}
