using AudioQualityChecker.Services;

namespace AudioQualityChecker.CLI;

partial class Program
{
    static bool _cliCacheEnabled = true;
    static bool? _cliSessionCache;
    static bool? _cliLaunchCache;

    internal static bool? CacheSwitch(IEnumerable<string> arguments)
    {
        var args = arguments.ToArray();
        bool? value = null;
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i].Equals("--cache", StringComparison.OrdinalIgnoreCase)) value = true;
            else if (args[i].Equals("--no-cache", StringComparison.OrdinalIgnoreCase)) value = false;
            else if (OptionTakesValue(args[i])) i++;
        }
        return value;
    }

    internal static bool ResolveCachePolicy(string[] args, IEnumerable<string> savedLines, bool? session, bool? launch) =>
        CacheSwitch(args) ?? session ?? launch
            ?? (HasGlobalSwitch(args, "--no-config") ? null : CacheSwitch(savedLines
                .Where(line => !line.TrimStart().StartsWith('#')).SelectMany(SplitInteractiveInput))) ?? true;

    sealed class CliCacheScope : IDisposable
    {
        readonly bool _previous = _cliCacheEnabled;
        public CliCacheScope(string[] args, bool useConfig = true, bool inheritCurrent = false)
        {
            if (inheritCurrent) { _cliCacheEnabled = CacheSwitch(args) ?? _previous; return; }
            string[] saved = [];
            if (useConfig && !HasGlobalSwitch(args, "--no-config"))
            {
                try { if (File.Exists(_configPath)) saved = File.ReadAllLines(_configPath); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                { Console.Error.WriteLine("Could not read CLI cache preferences: " + error.Message); }
            }
            _cliCacheEnabled = ResolveCachePolicy(args, saved, _cliSessionCache, _cliLaunchCache);
        }
        public void Dispose() => _cliCacheEnabled = _previous;
    }

    static void LoadCliCache() { if (_cliCacheEnabled) ScanCacheService.EnsureLoaded(); }
    static void SaveCliCache()
    {
        if (!_cliCacheEnabled) return;
        var error = ScanCacheService.SaveToDisk();
        if (error != null) Console.Error.WriteLine("Scan cache could not be saved: " + error.Message);
    }

    internal static string[] MergeCacheLines(IEnumerable<string> source, bool enabled)
    {
        var lines = new List<string>();
        foreach (string line in source)
        {
            if (line.TrimStart().StartsWith('#')) { lines.Add(line); continue; }
            var tokens = SplitInteractiveInput(line);
            var kept = new List<string>();
            bool changed = false;
            for (int i = 0; i < tokens.Length; i++)
            {
                if (tokens[i].Equals("--cache", StringComparison.OrdinalIgnoreCase)
                    || tokens[i].Equals("--no-cache", StringComparison.OrdinalIgnoreCase)) changed = true;
                else kept.Add(tokens[i]);
                if (OptionTakesValue(tokens[i]) && i + 1 < tokens.Length) kept.Add(tokens[++i]);
            }
            if (!changed) lines.Add(line);
            else if (kept.Count > 0) lines.Add(FormatInteractiveCommand(kept));
        }
        lines.Add(enabled ? "--cache" : "--no-cache");
        return lines.ToArray();
    }

    static int RunCache(string[] args)
    {
        if (args is ["--help"] or ["-h"])
        {
            Console.WriteLine("""
USAGE: audioauditor cache [status | on | off | clear [--yes]]

  status       Show the effective CLI cache setting and shared cache location
  on / off     Save the CLI default without changing the GUI preference
  clear        Clear shared scan results and CLI provider evidence; confirmation required
  --yes        Confirm clearing the shared cache in an unattended command

Caching defaults to on. --cache and --no-cache override it for one command.
Turning caching off skips scan-cache reads and writes; it keeps existing entries.
Reports, explicit checkpoints and scan recovery are saved separately.
""");
            return 0;
        }
        if (args.Length == 0 || args is ["status"])
        {
            Console.WriteLine("CLI scan cache: " + OnOff(_cliCacheEnabled));
            Console.WriteLine("Shared cache: " + AppPaths.AppDataPath("scan_cache.db"));
            Console.WriteLine("CLI provider evidence: " + ScanProviderEvidenceCache.FilePath);
            Console.WriteLine("The GUI has its own on/off preference. Clearing this cache affects both interfaces.");
            return 0;
        }
        if (args is ["on"] or ["off"])
        {
            bool enabled = args[0] == "on";
            var lines = File.Exists(_configPath) ? File.ReadAllLines(_configPath) : [];
            if (lines.Any(line => !line.TrimStart().StartsWith('#') && line.Count(c => c == '"') % 2 != 0))
                return Error("Unclosed quote in CLI configuration. Repair it in config advanced first.");
            AtomicWriteText(_configPath, string.Join(Environment.NewLine, MergeCacheLines(lines, enabled)) + Environment.NewLine);
            _cliSessionCache = enabled;
            Console.WriteLine("CLI scan caching is " + OnOff(enabled) + ". The GUI preference is unchanged.");
            return 0;
        }
        if (args is ["clear"] or ["clear", "--yes"])
        {
            if (args.Length == 1)
            {
                if (Console.IsInputRedirected) return Error("Clearing affects scan results shared with the GUI and CLI provider evidence. Use cache clear --yes to confirm.");
                Console.Write("Clear shared scan results and CLI provider evidence? Reports and checkpoints are kept. [y/N] ");
                if (!string.Equals(Console.ReadLine()?.Trim(), "y", StringComparison.OrdinalIgnoreCase)) return 0;
            }
            if (!ScanCacheService.TryClear() || !ScanProviderEvidenceCache.TryClear())
                return Error("The scan caches could not be cleared. Close other AudioAuditor windows and try again.");
            Console.WriteLine("Shared scan results and CLI provider evidence cleared. An open GUI may still hold results in memory.");
            return 0;
        }
        return Error("Use cache status, cache on, cache off, or cache clear [--yes].");
    }
}
