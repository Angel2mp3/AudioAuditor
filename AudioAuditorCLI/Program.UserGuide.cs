using System.Text;
using AudioQualityChecker.Services;

namespace AudioQualityChecker.CLI;

partial class Program
{
    const string UserGuideIntro = "The same guide is available in the GUI. Interface directions and shortcuts describe the GUI; use <command> --help for CLI instructions.";

    static int RunUserGuide(string[] args)
    {
        if (args is ["--help"] or ["-h"])
        {
            Console.WriteLine("""
USAGE: audioauditor user-guide [topic-id | --list | --search <text> | --all]

  user-guide          Browse topics in a terminal; print the full guide when redirected
  user-guide <topic>  Read one topic, e.g. user-guide fake
  --list              List topic IDs, chapters and titles
  --search <text>     List matching topics, e.g. --search "bpm tempo"
  --all               Print the complete guide for reading, piping or saving
  --help, -h          Show this help

Choose one topic or option at a time. Quote search text containing spaces.
In the topic picker, type to filter titles and summaries, then press Enter to read.
Use arrow keys or Page Up/Down to scroll; Enter or Esc returns to the topic picker.
""");
            return 0;
        }

        if (args is ["--list"])
        {
            PrintGuideTopics(UserGuideCatalog.Topics);
            return 0;
        }
        if (args is ["--search", var query] && !string.IsNullOrWhiteSpace(query) && !IsFlagToken(query))
        {
            var matches = UserGuideCatalog.Search(query);
            if (matches.Count == 0) Console.WriteLine("No guide topics found.");
            else PrintGuideTopics(matches);
            return 0;
        }
        if (args is ["--all"] || args.Length == 0 && !CanUseLiveTerminal())
        {
            Console.WriteLine("AudioAuditor Guide\n\n" + UserGuideIntro);
            foreach (var topic in UserGuideCatalog.Topics)
                Console.WriteLine("\n" + GuideArticle(topic));
            return 0;
        }
        if (args is [var id] && !IsFlagToken(id))
        {
            var topic = UserGuideCatalog.Topics.FirstOrDefault(topic => topic.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
            if (topic == null) return Error($"Unknown guide topic: {id}. Use user-guide --list for topic IDs.");
            ReadGuideTopic(topic);
            return 0;
        }
        if (args.Length != 0)
            return Error("Use user-guide [topic-id | --list | --search <text> | --all]. Choose one topic or option at a time; search text must not be empty.");

        int selected = 0;
        while (true)
        {
            selected = Choose("User Guide", UserGuideCatalog.Topics.Select(topic => topic.Chapter + " / " + topic.Title).ToArray(),
                UserGuideCatalog.Topics.Select(topic => topic.Summary).ToArray(), selected);
            if (selected < 0) return 0;
            ReadGuideTopic(UserGuideCatalog.Topics[selected]);
        }
    }

    static void PrintGuideTopics(IReadOnlyList<GuideTopic> topics)
    {
        foreach (var topic in topics) Console.WriteLine($"{topic.Id}  {topic.Chapter} / {topic.Title}");
    }

    static string GuideArticle(GuideTopic topic)
    {
        var text = new StringBuilder().AppendLine(topic.Chapter + " / " + topic.Title).AppendLine().AppendLine(topic.Summary);
        foreach (var section in topic.Sections)
            text.AppendLine().AppendLine(section.Heading).AppendLine(section.Text);
        if (topic.Links.Count > 0) text.AppendLine();
        foreach (var (label, url) in topic.Links) text.AppendLine($"{label}: {url}");
        return text.ToString().TrimEnd();
    }

    static void ReadGuideTopic(GuideTopic topic)
    {
        string text = UserGuideIntro + "\n\n" + GuideArticle(topic);
        if (CanUseLiveTerminal()) ShowText("User Guide: " + topic.Title, text, wrap: true);
        else Console.WriteLine(text);
    }

    internal static string[] WrapGuideText(string text, int width)
    {
        width = Math.Max(1, width);
        var lines = new List<string>();
        foreach (string source in text.ReplaceLineEndings("\n").Split('\n'))
        {
            string remaining = source;
            while (remaining.Length > width)
            {
                int end = remaining.LastIndexOf(' ', width);
                if (end <= 0) end = width;
                // Keep surrogate pairs together when a long word needs splitting.
                if (char.IsHighSurrogate(remaining[end - 1]) && char.IsLowSurrogate(remaining[end]))
                    end = end == 1 ? 2 : end - 1;
                lines.Add(remaining[..end]);
                remaining = remaining[end..].TrimStart();
            }
            lines.Add(remaining);
        }
        return lines.ToArray();
    }
}
