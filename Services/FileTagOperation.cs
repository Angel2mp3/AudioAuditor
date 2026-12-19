using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Threading;
using AudioQualityChecker.Models;

namespace AudioQualityChecker.Services;

internal sealed class FileTagOperation : IDisposable
{
    private readonly CancellationTokenSource _cancellation = new();
    internal IReadOnlyList<(AudioFileInfo Row, string Path)> Targets { get; }
    internal CancellationToken Token { get; }
    internal string? Status { get; set; }

    internal FileTagOperation(IEnumerable<AudioFileInfo> rows)
    {
        Token = _cancellation.Token;
        Targets = rows.Select(row => (row, row.FilePath)).ToArray();
        foreach (var (row, _) in Targets) row.PropertyChanged += SourceChanged;
    }

    private void SourceChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(AudioFileInfo.FilePath)) Cancel();
    }

    internal void Cancel()
    {
        try { _cancellation.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    public void Dispose()
    {
        foreach (var (row, _) in Targets) row.PropertyChanged -= SourceChanged;
        _cancellation.Dispose();
    }

    internal static (string Title, string Artist) WriteMatch(string path, AcoustIdResult match, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        string title = "", artist = "";
        MetadataWriteTransaction.Edit(path, backup: false, file =>
        {
            var tag = file.Tag;
            if (!string.IsNullOrEmpty(match.Title)) tag.Title = match.Title;
            if (!string.IsNullOrEmpty(match.Artist)) tag.Performers = new[] { match.Artist };
            if (!string.IsNullOrEmpty(match.Album)) tag.Album = match.Album;
            if (match.Year.HasValue) tag.Year = (uint)match.Year.Value;
            if (match.TrackNumber.HasValue) tag.Track = (uint)match.TrackNumber.Value;
            title = tag.Title ?? ""; artist = tag.FirstPerformer ?? "";
        }, ct);
        return (title, artist);
    }
}
