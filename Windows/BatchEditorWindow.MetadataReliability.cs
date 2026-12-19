using System.Windows;
using System.Windows.Threading;

namespace AudioQualityChecker;

public partial class BatchEditorWindow
{
    private bool _batchToolBusy, _batchCloseRequested;
    private CancellationTokenSource? _batchWriteCts;

    private void InitializeBatchMetadataReliability()
    {
        Closing += (_, e) =>
        {
            if (!_batchToolBusy) return;
            _batchCloseRequested = true;
            _batchWriteCts?.Cancel();
            _searchCts?.Cancel();
            _convertCts?.Cancel();
            e.Cancel = true;
            StatusText.Text = "Stopping the operation. Completed changes will be kept.";
        };
    }

    private void SetBatchMetadataBusy(bool busy)
    {
        _batchToolBusy = busy;
        Tabs.IsEnabled = !busy;
        MePasteMetadata.IsEnabled = !busy;
        if (busy) _batchWriteCts ??= new CancellationTokenSource();
        else
        {
            _batchWriteCts?.Dispose();
            _batchWriteCts = null;
            // Some callers update their result flag just after SetBusy(false).
            if (_batchCloseRequested) Dispatcher.BeginInvoke(new Action(Close), DispatcherPriority.Background);
        }
    }
}
