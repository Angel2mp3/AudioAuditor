using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace AudioQualityChecker.Services.Scrobbling
{
    /// <summary>A play that a service has not confirmed yet. <see cref="PlayedAt"/> is in Unix seconds.</summary>
    internal sealed record PendingScrobble(string Service, string Artist, string Title, string Album, double DurationSeconds, long PlayedAt)
    {
        /// <summary>How often sending failed. Plays that keep failing go behind the others.</summary>
        public int Attempts { get; init; }
        public string? Destination { get; init; }

        public ScrobbleTrack Track => new(Artist, Title, Album, DurationSeconds);
        public bool IsSame(PendingScrobble other) => this with { Attempts = 0 } == other with { Attempts = 0 };
    }

    /// <summary>Unsent plays, kept in the settings folder so they survive a lost connection or a restart. Holds no sign-in details.</summary>
    internal sealed class ScrobbleQueue(string path)
    {
        internal const int MaxPerService = 1000;
        private readonly object _gate = new();
        private List<PendingScrobble> _items = new();
        private bool _loaded;
        // Changes the file could not take yet. They are repeated on what is stored there, so a delivered
        // play or a signed-out account does not come back.
        private readonly List<Func<List<PendingScrobble>, List<PendingScrobble>>> _unsaved = new();

        public IReadOnlyList<PendingScrobble> For(string service, string? destination = null)
        {
            lock (_gate)
            {
                if (!_loaded) Change(items => items);
                return _items.Where(p => p.Service == service && p.Destination == destination)
                    .OrderBy(p => p.Attempts).ThenBy(p => p.PlayedAt).ToArray();
            }
        }

        public void Add(PendingScrobble play) => Change(items =>
        {
            items.RemoveAll(play.IsSame);
            items.Add(play);
            int excess = items.Count(p => p.Service == play.Service) - MaxPerService;
            foreach (var old in items.Where(p => p.Service == play.Service).OrderBy(p => p.PlayedAt).Take(Math.Max(0, excess)).ToArray())
                items.Remove(old);
            return items;
        });

        public void Remove(PendingScrobble play) => Change(items => { items.RemoveAll(play.IsSame); return items; });

        public void MarkFailed(PendingScrobble play) => Change(items =>
        {
            int at = items.FindIndex(play.IsSame);
            if (at >= 0) items[at] = play with { Attempts = play.Attempts + 1 };
            return items;
        });

        public void Clear(string service, string? destination = null) => Change(items =>
        {
            items.RemoveAll(p => p.Service == service && p.Destination == destination);
            return items;
        });

        // The file is read again before every change: another window of the app may have written to it.
        private void Change(Func<List<PendingScrobble>, List<PendingScrobble>> edit)
        {
            lock (_gate)
            {
                try
                {
                    if (!File.Exists(path) && _unsaved.Count == 0)
                    {
                        // Nothing stored and nothing to add: leave no files behind.
                        _items = edit(new()); _loaded = true;
                        if (_items.Count == 0) return;
                    }
                    Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
                    using var writing = SharedFileWriteLock.Acquire(path);
                    var stored = JsonStoreFile.Load(path, text => JsonSerializer.Deserialize<List<PendingScrobble>>(text) ?? new()) ?? new();
                    stored.RemoveAll(p => p is not { Service: not null, Artist: not null, Title: not null, Album: not null });
                    var original = stored.ToArray();
                    foreach (var earlier in _unsaved) stored = earlier(stored);
                    stored = edit(stored);
                    if (!original.SequenceEqual(stored)) JsonStoreFile.WriteAtomic(path, JsonSerializer.Serialize(stored));
                    _items = stored; _loaded = true;
                    _unsaved.Clear();
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Kept in memory and written with the next change.
                    _items = edit(_items); _loaded = true; _unsaved.Add(edit);
                }
            }
        }
    }
}
