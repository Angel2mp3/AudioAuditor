using System.IO;
using AudioQualityChecker.Services;

namespace AudioQualityChecker.CLI;

partial class Program
{
    private static void WriteUpdateAnnouncement(TextWriter output, string latestVersion,
        string currentVersion, ReleaseAnnouncement announcement)
    {
        output.WriteLine($"  [{announcement.TypeLabel}] AudioAuditor v{latestVersion} available (current: v{currentVersion})");
        if (announcement.Highlights.Count == 0) output.WriteLine("  " + announcement.Summary);
        else foreach (string highlight in announcement.Highlights.Take(3)) output.WriteLine("  - " + highlight);
        output.WriteLine("  Full release notes: https://github.com/Angel2mp3/AudioAuditor/releases/latest");
    }
}
