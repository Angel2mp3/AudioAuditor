using System.Collections;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq.Expressions;
using System.Reflection;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using AudioQualityChecker.Models;

namespace AudioQualityChecker;

public partial class MainWindow
{
    // Header clicks sort through one typed comparer instead of SortDescriptions. WPF's
    // SortDescription path reads every key by reflection, and its unstable sort reshuffled
    // equal rows (most of a Yes/No column) on every click. Ties here keep the files' load order.
    private void FileGrid_Sorting(object? sender, DataGridSortingEventArgs e)
    {
        if (_filteredView is not ListCollectionView view || ColumnSortComparer.KeyFor(e.Column.SortMemberPath) is not { } key)
            return; // DataGrid's own sort handles anything this comparer cannot read
        e.Handled = true;
        var direction = e.Column.SortDirection == ListSortDirection.Ascending ? ListSortDirection.Descending : ListSortDirection.Ascending;
        var keys = (Keyboard.Modifiers & ModifierKeys.Shift) != 0 && view.CustomSort is ColumnSortComparer current
            ? current.Keys.ToList() : new List<ColumnSortKey>();
        int existing = keys.FindIndex(k => ReferenceEquals(k.Column, e.Column));
        var next = new ColumnSortKey(e.Column, key, direction);
        if (existing >= 0) keys[existing] = next; else keys.Add(next);
        view.CustomSort = new ColumnSortComparer(keys, _sourcePositions);
        foreach (var column in FileGrid.Columns)
            column.SortDirection = keys.FirstOrDefault(k => ReferenceEquals(k.Column, column))?.Direction;
    }

    internal sealed record ColumnSortKey(DataGridColumn Column, Func<AudioFileInfo, object?> Read, ListSortDirection Direction);

    internal sealed class ColumnSortComparer(IReadOnlyList<ColumnSortKey> keys, Dictionary<AudioFileInfo, long> positions) : IComparer
    {
        private static readonly Dictionary<string, Func<AudioFileInfo, object?>?> Readers = new(StringComparer.Ordinal);
        internal IReadOnlyList<ColumnSortKey> Keys => keys;

        internal static Func<AudioFileInfo, object?>? KeyFor(string? path)
        {
            if (string.IsNullOrEmpty(path)) return null;
            if (Readers.TryGetValue(path, out var cached)) return cached;
            var property = typeof(AudioFileInfo).GetProperty(path, BindingFlags.Public | BindingFlags.Instance);
            Func<AudioFileInfo, object?>? reader = null;
            if (property?.GetMethod != null && property.GetIndexParameters().Length == 0)
            {
                var row = Expression.Parameter(typeof(AudioFileInfo));
                reader = Expression.Lambda<Func<AudioFileInfo, object?>>(
                    Expression.Convert(Expression.Property(row, property), typeof(object)), row).Compile();
            }
            return Readers[path] = reader;
        }

        public int Compare(object? x, object? y)
        {
            if (ReferenceEquals(x, y)) return 0;
            if (x is not AudioFileInfo a || y is not AudioFileInfo b) return x is null ? -1 : y is null ? 1 : 0;
            foreach (var key in keys)
            {
                int result = Comparer.Default.Compare(key.Read(a), key.Read(b));
                if (result != 0) return key.Direction == ListSortDirection.Descending ? -result : result;
            }
            long first = positions.TryGetValue(a, out var p) ? p : long.MaxValue;
            long second = positions.TryGetValue(b, out var q) ? q : long.MaxValue;
            return first.CompareTo(second);
        }
    }
}
