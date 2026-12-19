using System.Text.Json;
using AudioQualityChecker.Models;
using AudioQualityChecker.Services;

namespace AudioQualityChecker.CLI;

partial class Program
{
    private sealed record FavoriteCommandEntry(string FilePath, int Order);

    static int RunFavorites(string[] args)
    {
        if (args.Contains("--help"))
        {
            WriteHelp("USAGE: audioauditorcli favorites [list|add|remove|up|down <file>] [--json]\nRead and update the same saved favorites as the desktop app. Audio files are unchanged.");
            return 0;
        }
        string action = args.Length == 0 || IsFlagToken(args[0]) ? "list" : args[0].ToLowerInvariant();
        if (action is not ("list" or "add" or "remove" or "up" or "down")) return Error("Unknown favorites action.");
        string? path = null; bool json = false;
        for (int i = args.Length > 0 && !IsFlagToken(args[0]) ? 1 : 0; i < args.Length; i++)
        {
            if (args[i] == "--json") json = true;
            else if (IsFlagToken(args[i]) || path != null) return Error("Unknown favorites option: " + args[i]);
            else path = Path.GetFullPath(args[i]);
        }
        if ((action == "list" && path != null) || (action != "list" && path == null)) return Error("Specify one file for add, remove, up or down.");
        // remove/up/down still accept a moved or deleted file so stale entries can be cleaned up.
        if (action == "add")
        {
            int cue = path!.LastIndexOf("#CUE", StringComparison.OrdinalIgnoreCase);
            if (!File.Exists(cue > 0 ? path[..cue] : path)) return Error("File not found: " + path);
        }
        if (File.Exists(FavoritesService.FavoritesFilePath))
            _ = JsonSerializer.Deserialize<List<FavoriteCommandEntry>>(File.ReadAllText(FavoritesService.FavoritesFilePath))
                ?? throw new InvalidDataException("The favorites file is invalid.");
        var rows = FavoritesService.GetAll().ToList();
        if (action != "list")
        {
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            var row = rows.FirstOrDefault(r => r.FilePath.Equals(path, comparison))
                ?? new AudioFileInfo { FilePath = path!, FileName = Path.GetFileName(path)! };
            switch (action)
            {
                case "add" when !row.IsFavorite: FavoritesService.Toggle(row); break;
                case "remove" when row.IsFavorite: FavoritesService.Toggle(row); break;
                case "up": FavoritesService.MoveUp(row, rows); break;
                case "down": FavoritesService.MoveDown(row, rows); break;
            }
            var expected = FavoritesService.GetAll().Select(r => new FavoriteCommandEntry(r.FilePath, r.FavoriteOrder)).ToArray();
            var saved = File.Exists(FavoritesService.FavoritesFilePath)
                ? JsonSerializer.Deserialize<List<FavoriteCommandEntry>>(File.ReadAllText(FavoritesService.FavoritesFilePath)) ?? new()
                : new List<FavoriteCommandEntry>();
            if (!expected.SequenceEqual(saved)) return Error("The favorites could not be saved.");
            rows = FavoritesService.GetAll().ToList();
        }
        using var stdout = CheckedStdout.Open();
        if (json)
            stdout.WriteLine(JsonSerializer.Serialize(rows.Select(r => new { filePath = r.FilePath, order = r.FavoriteOrder })));
        else if (rows.Count == 0)
            stdout.WriteLine("No favorites saved. Add one with: favorites add <file>");
        else
            foreach (var r in rows) stdout.WriteLine($"{r.FavoriteOrder,4}. {TerminalFrame.HumanText(r.FilePath)}");
        return 0;
    }
}
