using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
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

    /// <summary>
    /// Measures and writes the gain of every target in turn. With <paramref name="albums"/> all tracks are
    /// measured first, because an album's gain needs every one of them.
    /// </summary>
    internal async Task<(int Written, int Failed, IReadOnlyList<string> Notes)> WriteReplayGainAsync(bool albums, Func<AudioFileInfo, string, double, Task> written)
    {
        int done = 0, failed = 0;
        var notes = new List<string>();
        async Task Write(AudioFileInfo row, string path, TrackReplayGainMeasurement measured, AlbumReplayGainMeasurement? album)
        {
            try { TrackReplayGainService.Write(path, measured, createBackup: false, Token, album); }
            catch (OperationCanceledException) when (Token.IsCancellationRequested) { throw; }
            catch { failed++; return; }
            await written(row, path, measured.Gain).ConfigureAwait(false);
            done++;
        }
        var tracks = new Dictionary<string, (TrackReplayGainMeasurement? Measurement, Exception? Error)>(StringComparer.Ordinal);
        foreach (var (row, path) in Targets)
        {
            Token.ThrowIfCancellationRequested();
            try { tracks[path] = (AudioAnalyzer.MeasureTrackReplayGain(path, Token), null); }
            catch (OperationCanceledException) when (Token.IsCancellationRequested) { throw; }
            catch (Exception ex) { tracks[path] = (null, ex); failed++; continue; }
            if (!albums) await Write(row, path, tracks[path].Measurement!, null).ConfigureAwait(false);
        }
        if (albums)
        {
            var gains = TrackReplayGainService.MeasureAlbums(tracks);
            foreach (var (row, path) in Targets)
            {
                Token.ThrowIfCancellationRequested();
                if (tracks[path].Measurement is not { } measured) continue;
                if (gains[path].Reason is { } reason) notes.Add($"{System.IO.Path.GetFileName(path)}: {reason}");
                await Write(row, path, measured, gains[path].Album).ConfigureAwait(false);
            }
        }
        return (done, failed, notes);
    }

    /// <summary>What the operation did, for the status line and the closing message.</summary>
    internal static string ReplayGainSummary(int written, int failed, IReadOnlyList<string> notes) =>
        $"Replay Gain written to {written} file{(written == 1 ? "" : "s")}" + (failed > 0 ? $" ({failed} failed)" : "")
        + (notes.Count == 0 ? "" : $". {(notes.Count == 1 ? "1 file has" : $"{notes.Count} files have")} no album gain ({notes[0]})");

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
            var tag = TagFields.Of(file);
            if (!string.IsNullOrEmpty(match.Title)) tag.Title = match.Title;
            if (!string.IsNullOrEmpty(match.Artist)) tag.Performers = new[] { match.Artist };
            if (!string.IsNullOrEmpty(match.Album)) tag.Album = match.Album;
            if (match.Year.HasValue) tag.Year = (uint)match.Year.Value;
            if (match.TrackNumber.HasValue) tag.Track = (uint)match.TrackNumber.Value;
            title = tag.Title ?? ""; artist = TagFields.Artist(tag);
        }, ct);
        return (title, artist);
    }
}
