using System.Collections.Specialized;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Threading;
using AudioQualityChecker.Models;

namespace AudioQualityChecker.Services;

public static class FolderResultHeader
{
    private static readonly ConditionalWeakTable<CollectionViewGroup, FolderResultSummary> Summaries = new();
    public static readonly DependencyProperty GroupProperty = DependencyProperty.RegisterAttached(
        "Group", typeof(CollectionViewGroup), typeof(FolderResultHeader), new PropertyMetadata(null, GroupChanged));
    public static void SetGroup(DependencyObject target, CollectionViewGroup value) => target.SetValue(GroupProperty, value);
    public static CollectionViewGroup? GetGroup(DependencyObject target) => target.GetValue(GroupProperty) as CollectionViewGroup;
    internal static FolderResultSummary SummaryFor(CollectionViewGroup group) => Summaries.GetValue(group, g => new(g));

    private static void GroupChanged(DependencyObject target, DependencyPropertyChangedEventArgs args)
    {
        if (target is not TextBlock text) return;
        if (args.NewValue is not CollectionViewGroup group)
        {
            BindingOperations.ClearBinding(text, TextBlock.TextProperty);
            BindingOperations.ClearBinding(text, FrameworkElement.ToolTipProperty);
            return;
        }
        var summary = SummaryFor(group);
        text.SetBinding(TextBlock.TextProperty, new Binding(nameof(FolderResultSummary.Text)) { Source = summary });
        text.SetBinding(FrameworkElement.ToolTipProperty, new Binding(nameof(FolderResultSummary.FullText)) { Source = summary });
    }
}

internal sealed class FolderResultSummary : INotifyPropertyChanged
{
    private readonly CollectionViewGroup _group;
    private readonly Dictionary<AudioFileInfo, (Verdict Value, int Copies)> _members = new(ReferenceEqualityComparer.Instance);
    private readonly int[] _statuses = new int[6];
    private readonly DispatcherTimer _timer;
    private int _total, _mqa, _trueHd, _atmos, _dtsX;
    private readonly record struct Verdict(AudioStatus Status, bool Mqa, bool TrueHd, bool Atmos, bool DtsX)
    {
        internal static Verdict Read(AudioFileInfo file)
        {
            bool immersive = file.DolbyAudio is { DetectorRevision: DolbyAudioAnalysis.CurrentRevision, Selected.AtmosStatus: AtmosDetectionStatus.Present };
            bool dts = file.DolbyAudio?.Selected?.IsDts == true;
            return new(file.Status, file.IsMqa,
                file.TrueHd?.Codec == "TrueHD" || file.DolbyAudio?.Selected?.Codec == "TrueHD",
                immersive && !dts, immersive && dts);
        }
    }

    internal FolderResultSummary(CollectionViewGroup group)
    {
        _group = group;
        _timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(100) };
        _timer.Tick += (_, _) => { _timer.Stop(); Publish(); };
        foreach (var row in group.Items.OfType<AudioFileInfo>()) Add(row);
        CollectionChangedEventManager.AddHandler((INotifyCollectionChanged)group.Items, CollectionChanged);
        Publish();
    }

    public string Text { get; private set; } = "";
    private IReadOnlyList<string> _albumIssues = Array.Empty<string>();
    public string FullText => _albumIssues.Count == 0 ? $"{_group.Name} {Text}"
        : $"{_group.Name} {Text}\n\nAlbum checks:\n• " + string.Join("\n• ", _albumIssues);
    public event PropertyChangedEventHandler? PropertyChanged;

    private void Count(Verdict value, int delta)
    {
        _total += delta;
        if ((uint)value.Status < _statuses.Length) _statuses[(int)value.Status] += delta;
        if (value.Mqa) _mqa += delta;
        if (value.TrueHd) _trueHd += delta;
        if (value.Atmos) _atmos += delta;
        if (value.DtsX) _dtsX += delta;
    }

    private void Add(AudioFileInfo row)
    {
        if (_members.TryGetValue(row, out var previous))
        {
            _members[row] = (previous.Value, previous.Copies + 1);
            Count(previous.Value, 1);
            return;
        }
        var value = Verdict.Read(row);
        _members[row] = (value, 1);
        Count(value, 1);
        PropertyChangedEventManager.AddHandler(row, RowChanged, string.Empty);
    }

    private void Remove(AudioFileInfo row)
    {
        if (!_members.TryGetValue(row, out var previous)) return;
        Count(previous.Value, -1);
        if (previous.Copies > 1) _members[row] = (previous.Value, previous.Copies - 1);
        else
        {
            _members.Remove(row);
            PropertyChangedEventManager.RemoveHandler(row, RowChanged, string.Empty);
        }
    }

    private void CollectionChanged(object? sender, NotifyCollectionChangedEventArgs args)
    {
        if (args.Action == NotifyCollectionChangedAction.Reset)
        {
            foreach (var row in _members.Keys) PropertyChangedEventManager.RemoveHandler(row, RowChanged, string.Empty);
            _members.Clear(); Array.Clear(_statuses); _total = _mqa = _trueHd = _atmos = _dtsX = 0;
            foreach (var row in _group.Items.OfType<AudioFileInfo>()) Add(row);
        }
        else
        {
            if (args.OldItems != null) foreach (AudioFileInfo row in args.OldItems) Remove(row);
            if (args.NewItems != null) foreach (AudioFileInfo row in args.NewItems) Add(row);
        }
        Schedule();
    }

    private void RowChanged(object? sender, PropertyChangedEventArgs args)
    {
        // Fields the album checks read but the verdict counts do not.
        bool albumField = args.PropertyName is null or "" or nameof(AudioFileInfo.Album) or nameof(AudioFileInfo.TrackNumber)
            or nameof(AudioFileInfo.DiscNumber) or nameof(AudioFileInfo.SampleRate) or nameof(AudioFileInfo.BitsPerSample);
        if (!albumField && args.PropertyName is not (nameof(AudioFileInfo.Status) or nameof(AudioFileInfo.IsMqa)
            or nameof(AudioFileInfo.TrueHd) or nameof(AudioFileInfo.DolbyAudio))) return;
        if (!_timer.Dispatcher.CheckAccess())
        {
            _timer.Dispatcher.BeginInvoke(() => RowChanged(sender, args));
            return;
        }
        if (sender is not AudioFileInfo row || !_members.TryGetValue(row, out var previous)) return;
        var next = Verdict.Read(row);
        if (next == previous.Value)
        {
            if (albumField) Schedule();
            return;
        }
        Count(previous.Value, -previous.Copies); Count(next, previous.Copies);
        _members[row] = (next, previous.Copies);
        Schedule();
    }

    private void Schedule() { if (!_timer.IsEnabled) _timer.Start(); }
    internal void Publish()
    {
        Text = $"— {DisplayText.Count(_total, "file")} · {_statuses[(int)AudioStatus.Valid]:N0} real · {_statuses[(int)AudioStatus.Fake]:N0} fake"
            + $" · {_statuses[(int)AudioStatus.Unknown]:N0} unknown · {_statuses[(int)AudioStatus.Corrupt]:N0} corrupted";
        if (_statuses[(int)AudioStatus.Optimized] > 0) Text += $" · {_statuses[(int)AudioStatus.Optimized]:N0} optimized";
        if (_statuses[(int)AudioStatus.Analyzing] > 0) Text += $" · {_statuses[(int)AudioStatus.Analyzing]:N0} analyzing";
        if (_mqa > 0) Text += $" · {_mqa:N0} MQA";
        if (_trueHd > 0) Text += $" · {_trueHd:N0} TrueHD";
        if (_atmos > 0) Text += $" · {_atmos:N0} Atmos";
        if (_dtsX > 0) Text += $" · {_dtsX:N0} DTS:X";
        // Judged once the folder has finished analyzing, so a half-scanned album is not reported
        // as missing the tracks still in the queue.
        _albumIssues = _statuses[(int)AudioStatus.Analyzing] > 0 ? Array.Empty<string>() : AlbumConsistency.Check(_members.Keys);
        if (_albumIssues.Count > 0) Text += $" · ⚠ {DisplayText.Count(_albumIssues.Count, "album issue")}";
        PropertyChanged?.Invoke(this, new(nameof(Text)));
        PropertyChanged?.Invoke(this, new(nameof(FullText)));
    }
}
