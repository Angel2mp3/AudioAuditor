using System.Threading;
using System.Threading.Tasks;

namespace AudioQualityChecker;

internal sealed class ScanPublicationBudget
{
    private readonly SemaphoreSlim _slots;
    public int Capacity { get; }
    public int InUse => Capacity - _slots.CurrentCount;
    public ScanPublicationBudget(int capacity) { Capacity = capacity; _slots = new SemaphoreSlim(capacity, capacity); }
    public Task WaitAsync(CancellationToken token) => _slots.WaitAsync(token);
    public void Release() => _slots.Release();
}
