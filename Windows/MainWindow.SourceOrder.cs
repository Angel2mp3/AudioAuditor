using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Windows.Data;
using AudioQualityChecker.Models;

namespace AudioQualityChecker;

public partial class MainWindow
{
    private readonly Dictionary<AudioFileInfo, long> _sourcePositions = new(ReferenceEqualityComparer.Instance);
    private long _nextSourcePosition;

    private void TrackSourceOrder(object? sender, NotifyCollectionChangedEventArgs e)
    {
        _fileCollectionRevision++;
        if (e.Action == NotifyCollectionChangedAction.Add && e.NewStartingIndex == _files.Count - e.NewItems!.Count)
        {
            foreach (AudioFileInfo row in e.NewItems)
            {
                _sourcePositions[row] = _nextSourcePosition++;
                row.PropertyChanged += WatchIssueChanges;
                if (_issueFilter != 0) _issueFilterVerdicts[row] = SearchFilter(row);
            }
        }
        else if (e.Action == NotifyCollectionChangedAction.Remove)
        {
            foreach (AudioFileInfo row in e.OldItems!)
            {
                _sourcePositions.Remove(row);
                row.PropertyChanged -= WatchIssueChanges;
                _issueFilterVerdicts.Remove(row);
            }
        }
        else
        {
            foreach (var row in _sourcePositions.Keys) row.PropertyChanged -= WatchIssueChanges;
            _sourcePositions.Clear(); _nextSourcePosition = 0;
            foreach (var row in _files)
            {
                _sourcePositions[row] = _nextSourcePosition++;
                row.PropertyChanged += WatchIssueChanges;
            }
            RecordIssueFilterVerdicts();
        }
    }

    private sealed class SourceOrderComparer(Dictionary<AudioFileInfo, long> positions) : IComparer
    {
        public int Compare(object? x, object? y)
        {
            if (ReferenceEquals(x, y)) return 0;
            long a = x is AudioFileInfo first && positions.TryGetValue(first, out var firstPosition) ? firstPosition : long.MaxValue;
            long b = y is AudioFileInfo second && positions.TryGetValue(second, out var secondPosition) ? secondPosition : long.MaxValue;
            return a.CompareTo(b);
        }
    }
}
