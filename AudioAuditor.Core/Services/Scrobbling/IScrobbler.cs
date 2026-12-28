using System;
using System.Threading;
using System.Threading.Tasks;

namespace AudioQualityChecker.Services.Scrobbling
{
    public enum ScrobbleOutcome
    {
        Sent,
        /// <summary>The service refused this play for good, for example because it ignores the artist.</summary>
        Rejected,
        /// <summary>Not delivered for now; the same play can be sent again later.</summary>
        Retry,
        /// <summary>The sign-in is no longer accepted. The play can be sent after signing in again.</summary>
        SignIn,
        /// <summary>Nothing was sent, because the service is off, offline mode is on or the track has no name.</summary>
        Skipped
    }

    public readonly record struct ScrobbleResult(ScrobbleOutcome Outcome, string? Message = null)
    {
        internal static readonly ScrobbleResult Sent = new(ScrobbleOutcome.Sent), Skipped = new(ScrobbleOutcome.Skipped);

        /// <summary>Only a plain "bad request" speaks about the play itself. Anything else may be a proxy, an outage or a limit.</summary>
        internal static ScrobbleResult FromStatus(System.Net.HttpStatusCode status, string message) => new((int)status switch
        {
            401 or 403 => ScrobbleOutcome.SignIn,
            400 or 413 or 422 => ScrobbleOutcome.Rejected,
            _ => ScrobbleOutcome.Retry
        }, message);

        /// <summary>A sign-in page of a hotel or train network answers every request with success.</summary>
        internal static bool IsWebPage(string body)
        {
            var text = body.AsSpan().TrimStart();
            return text.StartsWith("<!doctype", StringComparison.OrdinalIgnoreCase) || text.StartsWith("<html", StringComparison.OrdinalIgnoreCase);
        }
    }

    public interface IScrobbler : IDisposable
    {
        string ServiceName { get; }
        bool IsEnabled { get; }
        bool IsAuthenticated { get; }
        string ProfileUrl { get; }
        string Username { get; }

        /// <summary>What the service knows the account by. Kept in memory only, to notice another account.</summary>
        internal string AccountSecret => "";

        // Services with configurable servers must bind a retry to its original destination.
        internal string? QueueDestination => null;
        internal Task<ScrobbleResult> SendQueuedAsync(PendingScrobble play, CancellationToken ct)
            => ScrobbleAsync(play.Track, DateTimeOffset.FromUnixTimeSeconds(play.PlayedAt), ct);

        /// <summary>
        /// Human-readable reason the most recent submission failed, or null if the last
        /// operation succeeded. Lets the host surface scrobble failures instead of dropping
        /// them silently.
        /// </summary>
        string? LastError { get; }

        Task<ScrobbleResult> TrackStartedAsync(ScrobbleTrack track, CancellationToken ct);
        Task TrackStoppedAsync(CancellationToken ct);
        Task<ScrobbleResult> ScrobbleAsync(ScrobbleTrack track, DateTimeOffset playedAt, CancellationToken ct);
    }
}
