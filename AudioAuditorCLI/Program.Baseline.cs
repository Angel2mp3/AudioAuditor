using System.Text.Json;
using AudioQualityChecker.Services;

namespace AudioQualityChecker.CLI;

partial class Program
{
    static void PrintBaselineHelp() => Console.WriteLine(@"
USAGE: audioauditorcli baseline <save|check|accept|forget> <path>... [options]

Remembers a fingerprint of the audio stored in each file, so you can tell later whether
the sound itself has changed. Editing tags or artwork never counts as a change.

COMMANDS:
  save      Record files that are not in the baseline yet
  check     Compare files with the baseline and list what changed or is missing
  accept    Record the current audio of files that changed on purpose
  forget    Remove files or folders from the baseline (the files are not touched)

OPTIONS:
  --no-recursive   Do not include subfolders
  --json           Print the result as JSON

Save never replaces a recorded file that now differs. It is reported instead; use accept
once you know the change is right.

EXIT CODES: 0 nothing wrong, 1 usage error, 2 some files could not be checked,
            3 audio changed, possibly corrupt or missing, 130 cancelled");

    static int RunBaseline(string[] args)
    {
        if (args.Length == 0 || args.Any(arg => arg is "--help" or "-h")) { PrintBaselineHelp(); return args.Length == 0 ? 1 : 0; }
        string action = args[0].ToLowerInvariant();
        if (action is not ("save" or "check" or "accept" or "forget")) return Error($"Unknown baseline command: {args[0]}. Use save, check, accept or forget.");
        bool recursive = true, json = false;
        var paths = new List<string>();
        foreach (string arg in args.Skip(1))
        {
            if (arg.Equals("--no-recursive", StringComparison.OrdinalIgnoreCase)) recursive = false;
            else if (arg.Equals("--recursive", StringComparison.OrdinalIgnoreCase) || arg.Equals("-r", StringComparison.OrdinalIgnoreCase)) recursive = true;
            else if (arg.Equals("--json", StringComparison.OrdinalIgnoreCase)) json = true;
            else if (IsFlagToken(arg)) return Error($"Unknown option: {arg}");
            else paths.Add(arg);
        }
        if (paths.Count == 0) return Error("No input path specified.");

        using var cancellation = new CommandCancellation();
        try
        {
            bool incomplete = false;
            List<AudioBaselineResult> results;
            if (action == "forget") results = AudioBaselineService.Forget(paths, recursive, cancellation.Token);
            else
            {
                // A path that has gone is what a check is for, as long as the baseline knows it.
                var gone = paths.Where(path => !File.Exists(path) && !Directory.Exists(path) && AudioBaselineService.Contains(path)).ToList();
                var present = paths.Except(gone).ToList();
                var files = present.Count == 0 ? [] : CollectFiles(present, recursive, out incomplete, out _, allowArchives: false, writing: false);
                files.AddRange(gone);
                var folders = gone.Concat(paths.Where(Directory.Exists)).ToList();
                if (files.Count == 0 && !(action == "check" && folders.Any(AudioBaselineService.Contains))) return Error("No supported audio files found.");

                int shown = 0;
                var progress = json ? null : new SynchronousProgress<(int Done, int Total)>(p =>
                {
                    int step = p.Total < 20 ? 0 : p.Done * 10 / p.Total;
                    if (step <= shown) return;
                    shown = step;
                    Console.WriteLine($"  {p.Done:N0} / {p.Total:N0}...");
                });
                results = action switch
                {
                    "save" => AudioBaselineService.Save(files, progress, cancellation.Token),
                    "accept" => AudioBaselineService.Accept(files, progress, cancellation.Token),
                    _ => AudioBaselineService.Check(files, folders, recursive, progress, cancellation.Token)
                };
                // A folder that has gone stands for its files, which the check lists one by one.
                results.RemoveAll(row => row.Status == AudioBaselineStatus.Unreadable && row.Saved == null && gone.Any(path => Path.GetFullPath(path) == row.Path));
            }
            // Being told that nothing changed is worthless when nothing could be compared.
            bool nothingCompared = action == "check" && results.All(row => row.Status is AudioBaselineStatus.NotRecorded or AudioBaselineStatus.NotSupported);
            int exitCode = results.Any(row => row.IsProblem) ? 3
                : incomplete || nothingCompared || results.Any(row => row.Status == AudioBaselineStatus.Unreadable)
                    || action == "accept" && results.All(row => row.Status == AudioBaselineStatus.NotRecorded) ? 2 : 0;
            if (json)
                Console.WriteLine(JsonSerializer.Serialize(new
                {
                    results = results.Select(row => new { path = row.Path, status = row.Status.ToString(), detail = row.Detail, saved = row.Saved }),
                    summary = results.GroupBy(row => row.Status).ToDictionary(group => group.Key.ToString(), group => group.Count()),
                    exitCode
                }, new JsonSerializerOptions { WriteIndented = true }));
            else PrintBaseline(results, action);
            return exitCode;
        }
        catch (OperationCanceledException) when (cancellation.Token.IsCancellationRequested)
        {
            Console.Error.WriteLine("Cancelled. Files that were already finished are kept.");
            return 130;
        }
        catch (AudioBaselineException ex) { Error(ex.Message); return 2; }
        finally { CleanupTempDirs(); }
    }

    /// <summary>True for a path that exists, or that the baseline still remembers.</summary>
    static bool IsBaselinePath(string path)
    {
        try { return File.Exists(path) || Directory.Exists(path) || AudioBaselineService.Contains(path); }
        catch (Exception ex) when (ex is IOException or ArgumentException or NotSupportedException) { return false; }
    }

    static void PrintBaseline(List<AudioBaselineResult> results, string action)
    {
        foreach (var row in AudioBaselineService.InOrder(results.Where(row => row.Detail.Length > 0)))
        {
            SetColor(row.IsProblem ? ConsoleColor.Red : row.Status == AudioBaselineStatus.Unreadable ? ConsoleColor.Yellow : ConsoleColor.Gray);
            Console.WriteLine($"  {row.StatusText}: {TerminalFrame.HumanText(row.Path)}");
            ResetColor();
            Console.WriteLine($"      {TerminalFrame.HumanText(row.Detail)}");
        }
        Console.WriteLine(results.Count == 0 ? "  Nothing in the baseline matches." : "  " + AudioBaselineService.Summarize(results));
        if (action == "check" && results.Any(row => row.Status == AudioBaselineStatus.NotRecorded))
            Console.WriteLine("  Add new files with: baseline save <path>");
        if (action != "forget" && results.Any(row => row.IsProblem))
            Console.WriteLine("  If a change is right, record it with: baseline accept <path>. Remove missing files with: baseline forget <path>.");
    }
}
