using System.Runtime.InteropServices;

namespace AudioQualityChecker.Services;

public sealed class AudioDecodeLimitException(string message) : IOException(message);

internal sealed class CompatibilityDecodeBudget(long totalBytes = 256L * 1024 * 1024,
    int pcmBytes = 64 * 1024 * 1024, int encodedBytes = 64 * 1024 * 1024)
{
    internal static readonly CompatibilityDecodeBudget Shared = new();
    private readonly object _gate = new();
    private long _used;
    internal int MaxPcmBytes => pcmBytes;
    internal int MaxEncodedBytes => encodedBytes;
    internal long Used { get { lock (_gate) return _used; } }

    internal Lease Reserve(long bytes)
    {
        lock (_gate)
        {
            if (bytes < 0 || bytes > totalBytes - _used)
                throw new AudioDecodeLimitException("The compatibility decoder memory budget is full. Try fewer concurrent files.");
            _used += bytes;
        }
        return new Lease(this, bytes);
    }

    internal sealed class Lease(CompatibilityDecodeBudget owner, long bytes) : IDisposable
    {
        private CompatibilityDecodeBudget? _owner = owner;
        public void Dispose()
        {
            var current = Interlocked.Exchange(ref _owner, null);
            if (current != null) lock (current._gate) current._used -= bytes;
        }
    }
}

internal sealed class BufferedPcm(CompatibilityDecodeBudget budget) : IDisposable
{
    private List<float> _samples = [];
    private CompatibilityDecodeBudget.Lease? _capacity;
    internal int Count => _samples.Count;

    internal void EnsureAdditional(int count)
    {
        if (count < 0 || count > budget.MaxPcmBytes / sizeof(float) - _samples.Count)
            throw new AudioDecodeLimitException("This file exceeds the compatibility decoder's decoded audio safety limit.");
        int required = _samples.Count + count;
        if (required <= _samples.Capacity) return;
        int capacity = (int)Math.Min(budget.MaxPcmBytes / sizeof(float), Math.Max((long)required, Math.Max(4096L, _samples.Capacity * 2L)));
        var replacement = budget.Reserve(capacity * (long)sizeof(float));
        try { _samples.Capacity = capacity; }
        catch { replacement.Dispose(); throw; }
        // Reserve the replacement before releasing the old array: resizing overlaps both.
        _capacity?.Dispose();
        _capacity = replacement;
    }

    internal void Add(float sample) => _samples.Add(sample);

    internal void Trim(int skip, int count)
    {
        if (skip < 0 || count < 0 || skip > _samples.Count - count) throw new ArgumentOutOfRangeException(nameof(skip));
        for (int i = 0; i < count; i++) _samples[i] = _samples[skip + i];
        _samples.RemoveRange(count, _samples.Count - count);
    }

    internal byte[] Finish(out CompatibilityDecodeBudget.Lease retained, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        var copy = budget.Reserve(_samples.Count * (long)sizeof(float));
        try
        {
            byte[] bytes = MemoryMarshal.AsBytes(CollectionsMarshal.AsSpan(_samples)).ToArray();
            retained = copy;
            return bytes;
        }
        catch { copy.Dispose(); throw; }
    }

    public void Dispose()
    {
        _samples = [];
        _capacity?.Dispose();
        _capacity = null;
    }
}
