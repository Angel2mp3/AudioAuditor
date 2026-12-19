using AudioAuditor.TrueHd.Bitstream;
using AudioAuditor.TrueHd.Diagnostics;
namespace AudioAuditor.TrueHd.AtmosMetadata;

/// <summary>Bounded OAMD version-zero parsing, independent of PCM reconstruction.</summary>
public static class OamdParser
{
    // ETSI TS 103 420 V1.2.1, table 16.
    private static readonly double[] DepthFactors = [.25, .5, 1, 2];
    private static readonly double[] Distance = [1.1, 1.3, 1.6, 2, 2.5, 3.2, 4, 5, 6.3, 7.9, 10, 12.6, 15.8, 20, 25.1, 50.1];
    private static readonly double[] TrimGains = [6, 3, 1.5, .75, -.75, -1.5, -3, -4.5, -6, -7.5, -9, -10.5, -12, -13.5, -15, -36];
    private static readonly int[] Ramps = [32, 64, 128, 256, 320, 480, 1000, 1001, 1024, 1600, 1601, 1602, 1920, 2000, 2002, 2048];
    private static readonly int[][] StandardBeds = [[0, 1], [2], [3], [4, 5], [6, 7], [8, 9], [10, 11], [12, 13], [14, 15], [16]];
    private static readonly int[] IsfCounts = [4, 8, 10, 14, 15, 30, 0, 0];
    public static OamdPayload Read(ReadOnlyMemory<byte> bytes, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var r = new BitReader(bytes);
        int version = N(r, 2); if (version == 3) version += N(r, 3);
        if (version != 0) throw Invalid("oamd.unsupported_version", "Unsupported OAMD version.");
        int count = N(r, 5); if (count == 31) count += N(r, 7); count++;
        if (count > 159) throw Invalid("oamd.object_dimensions", "Too many metadata objects.");
        var program = ReadProgram(r, count);
        bool alternate = r.ReadBit();
        int elementCount = N(r, 4); if (elementCount == 15) elementCount += N(r, 5);
        ObjectElement? objects = null; TrimElement? trim = null; HeadphoneElement? headphones = null;
        ObjectDescription? description = null; ExtendedObjectElement? extended = null; BedObjectElement? bed = null;
        List<MetadataElement> elements = [];
        for (int i = 0; i < elementCount; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int id = N(r, 4);
            uint encodedSize = r.ReadVariable(4, 4);
            if (encodedSize >= r.Remaining / 8) throw Invalid("oamd.element_bounds", "Object metadata element exceeds its enclosing payload.");
            byte[] raw = r.ReadBytes((int)encodedSize + 1);
            var er = new BitReader(raw);
            int? alternateId = alternate ? N(er, 4) : null;
            bool discard = er.ReadBit();
            switch (id)
            {
                case 1: objects = ReadObjects(er, count, program, cancellationToken); break;
                case 2: trim = ReadTrim(er, count); break;
                case 3: headphones = ReadHeadphones(er, count, program); break;
                case 4: description = ReadDescription(er, count); break;
                case 5: extended = ReadExtended(er, objects, cancellationToken); break;
                case 6: bed ??= ReadBed(er, program); break;
            }
            elements.Add(new(id, alternateId, discard, raw));
        }
        var payload = new OamdPayload(version, count, program, alternate, objects, trim, headphones, description, extended, bed, elements.AsReadOnly());
        if (!payload.DimensionsValid()) throw Invalid("oamd.object_dimensions", "Metadata dimensions do not match the declared counts.");
        return payload;
    }
    private static ProgramAssignment ReadProgram(BitReader r, int count)
    {
        List<uint> beds = []; int isf = 0, dynamic = 0; bool distribute = false;
        if (r.ReadBit())
        {
            dynamic = count;
            if (r.ReadBit()) { beds.Add(1u << 3); dynamic--; }
        }
        else
        {
            int content = N(r, 4);
            if ((content & 1) != 0)
            {
                distribute = r.ReadBit(); int instances = r.ReadBit() ? N(r, 3) + 2 : 1;
                for (int i = 0; i < instances; i++)
                {
                    uint mask;
                    if (r.ReadBit()) mask = 1u << 3;
                    else if (r.ReadBit())
                    {
                        int std = N(r, 10); mask = 0;
                        for (int bit = 0; bit < 10; bit++) if (((std >> bit) & 1) != 0)
                            foreach (int speaker in StandardBeds[bit]) mask |= 1u << speaker;
                    }
                    else mask = r.ReadUnsigned(17);
                    beds.Add(mask);
                }
            }
            if ((content & 2) != 0) isf = IsfCounts[N(r, 3)];
            if ((content & 4) != 0) { dynamic = N(r, 5); if (dynamic == 31) dynamic += N(r, 7); dynamic++; }
            if ((content & 8) != 0) r.Skip((N(r, 4) + 1) * 8);
        }
        int bedCount = beds.Sum(x => System.Numerics.BitOperations.PopCount(x));
        if (bedCount + isf + dynamic > count) throw Invalid("oamd.object_dimensions", "Program object counts exceed the payload count.");
        return new(distribute, beds.AsReadOnly(), bedCount, isf, dynamic);
    }
    private static ObjectElement ReadObjects(BitReader r, int count, ProgramAssignment program, CancellationToken ct)
    {
        int offset = N(r, 2) switch { 0 => 0, 1 => new[] { 8, 16, 18, 24 }[N(r, 2)], 2 => N(r, 5), _ => throw Invalid("oamd.sample_offset", "Reserved metadata sample-offset code.") };
        int blocks = N(r, 3) + 1;
        List<BlockUpdate> updates = [];
        for (int i = 0; i < blocks; i++)
        {
            int factor = N(r, 6), code = N(r, 2);
            int ramp = code switch { 0 => 0, 1 => 512, 2 => 1536, _ => r.ReadBit() ? Ramps[N(r, 4)] : N(r, 11) };
            updates.Add(new(factor, code, ramp));
        }
        int reserved = r.ReadBit() ? 32 : N(r, 5);
        int[] previousGain = new int[8];
        List<IReadOnlyList<ObjectInfo>> objects = [];
        for (int obj = 0; obj < count; obj++)
        {
            ct.ThrowIfCancellationRequested();
            List<ObjectInfo> data = [];
            var basic = new ObjectBasicInfo(); var render = ObjectRenderInfo.Default;
            for (int block = 0; block < blocks; block++)
            {
                bool inactive = r.ReadBit();
                int status = inactive ? 0 : block == 0 ? 1 : N(r, 2);
                if (status == 0) basic = new();
                else if (status is 1 or 3)
                {
                    int bits = status == 1 ? 3 : N(r, 2);
                    if ((bits & 2) != 0)
                    {
                        int gainCode = N(r, 2);
                        int index = gainCode == 2 ? N(r, 6) : 0;
                        int gain = gainCode switch { 0 => 0, 1 => -128, 2 => index <= 14 ? 15 - index : 14 - index, _ => obj == 0 ? 0 : previousGain[block] };
                        basic = basic with { Gain = gain };
                    }
                    if ((bits & 1) != 0) basic = basic with { Priority = r.ReadBit() ? 1 : N(r, 5) / 32.0 };
                }
                previousGain[block] = basic.Gain;
                bool bed = obj < program.BedObjects + program.IsfObjects;
                int renderStatus = inactive || bed ? 0 : block == 0 ? 1 : N(r, 2);
                if (renderStatus == 0) render = ObjectRenderInfo.Default;
                else if (renderStatus is 1 or 3) render = ReadRender(r, render, renderStatus, block);
                if (r.ReadBit()) r.Skip((N(r, 4) + 1) * 8);
                data.Add(new(inactive, bed, basic, render));
            }
            objects.Add(data.AsReadOnly());
        }
        return new(new(offset, updates.AsReadOnly()), reserved, objects.AsReadOnly());
    }
    private static ObjectRenderInfo ReadRender(BitReader r, ObjectRenderInfo previous, int status, int block)
    {
        var value = previous;
        int bits = status == 1 ? 15 : N(r, 4);
        if ((bits & 1) != 0)
        {
            bool differential = block != 0 && r.ReadBit();
            double x, y, z;
            if (differential) { x = previous.Position.X + r.ReadSigned(3) / 62.0; y = previous.Position.Y + r.ReadSigned(3) / 62.0; z = previous.Position.Z + r.ReadSigned(3) / 15.0; }
            else { x = N(r, 6) / 62.0; y = N(r, 6) / 62.0; int sign = r.ReadBit() ? 1 : -1; z = N(r, 4) / 15.0 * sign; }
            bool distance = r.ReadBit();
            double? factor = distance ? r.ReadBit() ? double.PositiveInfinity : Distance[N(r, 4)] : null;
            value = value with { Differential = differential, Position = new(Math.Clamp(x, 0, 1), Math.Clamp(y, 0, 1), Math.Clamp(z, -1, 1)), DistanceSpecified = distance, Distance = factor };
        }
        if ((bits & 2) != 0) { int zone = N(r, 3); value = value with { ZoneConstraints = zone == 7 ? 0 : zone, EnableElevation = r.ReadBit() }; }
        if ((bits & 4) != 0)
        {
            int mode = N(r, 2); Position3 size = default;
            if (mode == 1) { double sizeValue = N(r, 5) / 31.0; size = new(sizeValue, sizeValue, sizeValue); }
            if (mode == 2) size = new(N(r, 5) / 31.0, N(r, 5) / 31.0, N(r, 5) / 31.0);
            value = value with { Size = size };
        }
        if ((bits & 8) != 0)
        {
            bool screen = r.ReadBit();
            value = screen ? value with { UseScreenReference = true, ScreenFactor = (N(r, 3) + 1) / 8.0, DepthFactor = DepthFactors[N(r, 2)] } :
                value with { UseScreenReference = false, ScreenFactor = 0 };
        }
        return value with { Snap = r.ReadBit() };
    }
    private static TrimElement ReadTrim(BitReader r, int count)
    {
        int warp = N(r, 2), reserved = N(r, 2), mode = N(r, 2); List<Trim> trims = [];
        if (mode == 2) for (int i = 0; i < 9; i++)
        {
            bool def = r.ReadBit(), disabled = !def && r.ReadBit();
            double? centre = null, surround = null, height = null, tb = null, lis = null;
            if (!def && !disabled)
            {
                int presence = N(r, 5);
                if ((presence & 1) != 0) centre = TrimGains[N(r, 4)];
                if ((presence & 2) != 0) surround = TrimGains[N(r, 4)];
                if ((presence & 4) != 0) height = TrimGains[N(r, 4)];
                if ((presence & 8) != 0) { int sign = r.ReadBit() ? 1 : -1; tb = (N(r, 4) + 1) / 16.0 * sign; }
                if ((presence & 16) != 0) { int sign = r.ReadBit() ? 1 : -1; lis = (N(r, 4) + 1) / 16.0 * sign; }
            }
            trims.Add(new(def, disabled, centre, surround, height, tb, lis));
        }
        List<bool> perObject = []; if (r.ReadBit()) for (int obj = 0; obj < count; obj++) perObject.Add(r.ReadBit());
        return new(warp, reserved, mode, trims.AsReadOnly(), perObject.AsReadOnly());
    }
    private static HeadphoneElement ReadHeadphones(BitReader r, int count, ProgramAssignment program)
    {
        int mode = N(r, 3), blocks = N(r, 3) + 1; List<IReadOnlyList<HeadphoneBlock>> objects = [];
        if (mode > 3) return new(mode, blocks, objects.AsReadOnly());
        bool disabled = mode == 0 || mode != 3 && r.ReadBit();
        for (int obj = 0; obj < count; obj++)
        {
            if (mode == 3 && obj > program.BedObjects && obj < program.BedObjects + program.IsfObjects) { objects.Add(objects[program.BedObjects]); continue; }
            List<HeadphoneBlock> data = [];
            for (int block = 0; block < blocks; block++) data.Add(mode == 3 ? new(Math.Min(N(r, 2), 2), r.ReadBit()) : new(mode, disabled));
            objects.Add(data.AsReadOnly());
        }
        return new(mode, blocks, objects.AsReadOnly());
    }
    private static ObjectDescription ReadDescription(BitReader r, int count)
    {
        int blocks = N(r, 3) + 1; bool present = r.ReadBit();
        if (!present) return new(blocks, false, 0, []);
        int mode = N(r, 2); bool extra = mode == 1 && r.ReadBit(); List<IReadOnlyList<int>> objects = [];
        if (mode >= 2)
        {
            int size = N(r, 5) + 1; if (r.ReadBit()) size += checked((int)r.ReadVariable(2, 3)); r.Skip(size * 8);
            return new(blocks, true, mode, Enumerable.Range(0, count).Select(_ => (IReadOnlyList<int>)new int[blocks]).ToArray());
        }
        for (int obj = 0; obj < count; obj++)
        {
            List<int> data = [];
            for (int block = 0; block < blocks; block++)
            {
                if (mode == 0) data.Add(r.ReadBit() ? 1 : 2);
                else { int code = N(r, 2); if (code == 2 && extra) r.Skip(5); data.Add(new[] { 2, 1, 3, 0 }[code]); }
            }
            objects.Add(data.AsReadOnly());
        }
        return new(blocks, true, mode, objects.AsReadOnly());
    }
    private static ExtendedObjectElement ReadExtended(BitReader r, ObjectElement? objects, CancellationToken ct)
    {
        bool divergence = r.ReadBit(); List<IReadOnlyList<double>> divs = []; List<IReadOnlyList<Position3>> refinements = [];
        if (objects == null) return new(divs.AsReadOnly(), refinements.AsReadOnly());
        if (divergence) foreach (var obj in objects.Objects)
        {
            ct.ThrowIfCancellationRequested(); List<double> data = [];
            foreach (var info in obj)
            {
                double value = 0;
                if (!info.Inactive && !info.BedOrIsf && r.ReadBit())
                {
                    int mode = N(r, 2);
                    value = mode switch { 0 => new[] { .500755, .608529, .704833, 1 }[N(r, 2)], 1 => data.LastOrDefault(), _ => OamdTables.Divergence[N(r, 6)] };
                }
                data.Add(value);
            }
            divs.Add(data.AsReadOnly());
        }
        if (r.ReadBit()) foreach (var obj in objects.Objects)
        {
            ct.ThrowIfCancellationRequested(); List<Position3> data = [];
            foreach (var info in obj)
            {
                double x = 0, y = 0, z = 0;
                if (!info.Inactive && !info.BedOrIsf && r.ReadBit())
                {
                    int presence = N(r, 3);
                    double One(double scale) => new[] { 1.0, 2, -1, -2 }[N(r, 2)] / scale;
                    if ((presence & 1) != 0) x = One(310); if ((presence & 2) != 0) y = One(310); if ((presence & 4) != 0) z = One(75);
                }
                data.Add(new(x, y, z));
            }
            refinements.Add(data.AsReadOnly());
        }
        return new(divs.AsReadOnly(), refinements.AsReadOnly());
    }
    private static BedObjectElement ReadBed(BitReader r, ProgramAssignment program)
    {
        uint mask = program.BedMasks.Aggregate(0u, (x, y) => x | y);
        bool[] presence = new uint[] { 0x300, 0x3000, 0xc00, 0xc0, 0xc000, 0x10008 }.Select(x => (mask & x) != 0).ToArray();
        bool channels = r.ReadBit(); int[]? loro = null, ltrt = null;
        int? preferred = null, lfe = null, wide = null, back = null, top = null;
        DownmixRoute?[] to71 = new DownmixRoute?[3], to51 = new DownmixRoute?[3]; bool custom = false;
        if (channels)
        {
            if (r.ReadBit()) loro = [N(r, 3), N(r, 3)];
            if (r.ReadBit()) ltrt = [N(r, 3), N(r, 3)];
            if (loro != null || ltrt != null) preferred = N(r, 2);
            if (presence[5] && r.ReadBit()) lfe = N(r, 5);
            custom = r.ReadBit();
            if (custom)
            {
                if (presence[4] && r.ReadBit()) wide = N(r, 3);
                if (presence[3] && r.ReadBit()) back = N(r, 3);
                for (int i = 0; i < 3; i++) if (presence[2 - i])
                {
                    if (r.ReadBit()) { int destination = r.ReadBit() ? 0 : r.ReadBit() ? 1 : 2; to71[i] = new(destination, N(r, 3)); }
                    if (r.ReadBit()) { int destination = r.ReadBit() ? 0 : 1; to51[i] = new(destination, N(r, 3)); }
                }
                if ((presence[0] || presence[1]) && r.ReadBit()) top = N(r, 3);
            }
        }
        return new(channels, presence, loro, ltrt, preferred, lfe, custom, wide, back, to71, to51, top);
    }
    private static int N(BitReader r, int bits) => (int)r.ReadUnsigned(bits);
    private static TrueHdException Invalid(string rule, string message) => new(new(rule, Severity.Fatal, message, 0));
}
