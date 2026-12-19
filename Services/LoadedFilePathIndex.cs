using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using AudioQualityChecker.Models;

namespace AudioQualityChecker.Services;

internal sealed class LoadedFilePathIndex : IDisposable
{
    private readonly ObservableCollection<AudioFileInfo> _rows;
    private readonly Dictionary<string, int> _paths = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<AudioFileInfo, (string Path, int Count)> _entries = new(ReferenceEqualityComparer.Instance);

    internal LoadedFilePathIndex(ObservableCollection<AudioFileInfo> rows)
    {
        _rows = rows;
        foreach (var row in rows) Add(row);
        rows.CollectionChanged += Changed;
    }

    internal bool Contains(string path)
    {
        lock (_entries) return _paths.ContainsKey(path);
    }

    private void Add(AudioFileInfo row)
    {
        if (_entries.TryGetValue(row, out var entry)) _entries[row] = (entry.Path, entry.Count + 1);
        else
        {
            _entries.Add(row, (row.FilePath, 1));
            row.PropertyChanged += PathChanged;
        }
        _paths.TryGetValue(row.FilePath, out int count);
        _paths[row.FilePath] = count + 1;
    }

    private void Remove(AudioFileInfo row)
    {
        var entry = _entries[row];
        RemovePath(entry.Path, 1);
        if (entry.Count > 1) _entries[row] = (entry.Path, entry.Count - 1);
        else
        {
            _entries.Remove(row);
            row.PropertyChanged -= PathChanged;
        }
    }

    private void RemovePath(string path, int count)
    {
        int remaining = _paths[path] - count;
        if (remaining == 0) _paths.Remove(path);
        else _paths[path] = remaining;
    }

    private void PathChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is not (null or "" or nameof(AudioFileInfo.FilePath)) || sender is not AudioFileInfo row) return;
        lock (_entries)
        {
            if (!_entries.TryGetValue(row, out var entry)) return;
            if (StringComparer.OrdinalIgnoreCase.Equals(entry.Path, row.FilePath)) return;
            RemovePath(entry.Path, entry.Count);
            _paths.TryGetValue(row.FilePath, out int count);
            _paths[row.FilePath] = count + entry.Count;
            _entries[row] = (row.FilePath, entry.Count);
        }
    }

    private void Changed(object? sender, NotifyCollectionChangedEventArgs e)
    {
        lock (_entries)
        {
            if (e.Action == NotifyCollectionChangedAction.Move) return;
            if (e.Action == NotifyCollectionChangedAction.Reset)
            {
                Clear();
                foreach (var row in _rows) Add(row);
                return;
            }
            if (e.OldItems != null) foreach (AudioFileInfo row in e.OldItems) Remove(row);
            if (e.NewItems != null) foreach (AudioFileInfo row in e.NewItems) Add(row);
        }
    }

    private void Clear()
    {
        foreach (var row in _entries.Keys) row.PropertyChanged -= PathChanged;
        _entries.Clear(); _paths.Clear();
    }

    public void Dispose()
    {
        _rows.CollectionChanged -= Changed;
        lock (_entries) Clear();
    }
}
