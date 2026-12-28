using System.Globalization;

namespace AudioQualityChecker.CLI;

partial class Program
{
    internal sealed record ListingPreferences
    {
        public string Display { get; init; } = "adaptive";
        public string Wrap { get; init; } = "smart";
        public int DetailedLimit { get; init; } = 5;
        public int ClassicLimit { get; init; } = 25;
        public int CompactLimit { get; init; } = CompactRowLimit;

        internal bool Valid => DisplayModes.Contains(Display) && WrapModes.Contains(Wrap)
            && DetailedLimit > 0 && DetailedLimit < ClassicLimit && ClassicLimit < CompactLimit;
    }

    static readonly string[] DisplayModes = ["adaptive", "classic", "compact", "detailed"];
    static readonly string[] WrapModes = ["smart", "middle", "none"];

    internal record struct ListingRequest(string? Display, string? Wrap)
    {
        public readonly string? Validate(bool verbose, bool machine)
        {
            if (this == default) return null;
            if (machine) return "Display options apply only to text output.";
            if (verbose && Display is not (null or "detailed")) return "Use either --verbose or --display.";
            return null;
        }
    }

    internal readonly record struct ListingPlan(string Display, string Wrap, bool FlaggedOnly)
    {
        public bool Table => Display == "compact";
    }

    internal static ListingPlan ResolveListing(ListingPreferences saved, ListingRequest request, int count,
        bool redirected, bool verbose, bool explicitColumns, bool search = false)
    {
        // Existing pipes must not inherit terminal preferences or a different row limit.
        if (redirected && request == default)
            return new(verbose ? "verbose" : "compact", "legacy", !verbose && !search && count > CompactRowLimit);

        var prefs = redirected ? new ListingPreferences() : saved;
        string wrap = request.Wrap ?? prefs.Wrap;
        if (verbose) return new("verbose", wrap, false);
        string display = request.Display ?? (redirected ? "compact" : prefs.Display);
        bool flagged = !search && count > prefs.CompactLimit;
        if (display == "adaptive")
        {
            if (explicitColumns) return new("compact", wrap, flagged);
            display = count <= prefs.DetailedLimit ? "detailed"
                : count <= prefs.ClassicLimit ? "classic" : "compact";
            return new(display, wrap, flagged);
        }
        return new(display, wrap, display == "compact" && !search && count > CompactRowLimit);
    }

    static bool TryListingOption(string[] args, ref int i, ref ListingRequest request, out string? error)
    {
        error = null;
        string key = args[i].ToLowerInvariant();
        if (key is not ("--display" or "--wrap" or "--no-truncate")) return false;
        bool display = key == "--display";
        if (key != "--no-truncate" && (i + 1 >= args.Length || IsFlagToken(args[i + 1])))
        {
            error = $"Missing value for {key}.";
            return true;
        }
        string value = key == "--no-truncate" ? "none" : args[++i].ToLowerInvariant();
        var choices = display ? DisplayModes : WrapModes;
        if (!choices.Contains(value)) error = $"Use {key} with {string.Join(", ", choices)}.";
        else if ((display ? request.Display : request.Wrap) is { } previous && previous != value)
            error = $"Conflicting options for {(display ? "--display" : "--wrap")}.";
        else if (display) request.Display = value;
        else request.Wrap = value;
        return true;
    }

    static ListingPreferences EditListing(ListingPreferences draft, int action)
    {
        if (action == 29)
        {
            string? input = ReadScreenInput("Adaptive limits", "Enter three increasing file counts, e.g. 5,25,200");
            if (input == null) return draft;
            string[] values = input.Split(',', StringSplitOptions.TrimEntries);
            if (values.Length == 3
                && int.TryParse(values[0], NumberStyles.None, CultureInfo.InvariantCulture, out int first)
                && int.TryParse(values[1], NumberStyles.None, CultureInfo.InvariantCulture, out int second)
                && int.TryParse(values[2], NumberStyles.None, CultureInfo.InvariantCulture, out int third)
                && first > 0 && first < second && second < third)
                return draft with { DetailedLimit = first, ClassicLimit = second, CompactLimit = third };
            ShowText("Invalid limits", "Enter three increasing positive integers separated by commas.");
            return draft;
        }
        bool display = action == 27;
        var choices = display ? DisplayModes : WrapModes;
        int index = Choose(display ? "Result display" : "Long rows", choices,
            display ? ["Choose by result count", "Short block per file", "Table of measurements", "Full file details"]
                    : ["Wrap names and measurements", "Shorten names in the middle", "Let the terminal wrap"],
            Array.IndexOf(choices, display ? draft.Display : draft.Wrap));
        if (index < 0) return draft;
        return display ? draft with { Display = choices[index] } : draft with { Wrap = choices[index] };
    }
}
