namespace AudioAuditor.TrueHd.Diagnostics;

public enum Severity { Debug, Warning, Error, Fatal }
public enum CheckStatus { NotPerformed, Absent, Passed, Failed, Unsupported }
public sealed record Diagnostic(string Rule, Severity Severity, string Message,
    long ByteOffset, int BitOffset = 0, long? AccessUnit = null, int? Substream = null);
public sealed class TrueHdException(Diagnostic diagnostic, bool reported = false) : IOException(diagnostic.Message)
{
    public Diagnostic Diagnostic { get; } = diagnostic;
    internal bool Reported { get; } = reported;
}

/// <summary>Bounded details and complete rule counts.</summary>
public sealed class DiagnosticCollection
{
    private readonly List<Diagnostic> details = [];
    private readonly Dictionary<string, long> counts = new(StringComparer.Ordinal);
    private readonly int limit;
    public DiagnosticCollection(int limit = 1024)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(limit);
        this.limit = limit;
    }
    public IReadOnlyList<Diagnostic> Details => details.AsReadOnly();
    public IReadOnlyDictionary<string, long> Counts => new System.Collections.ObjectModel.ReadOnlyDictionary<string, long>(counts);
    public long Total { get; private set; }
    public long Suppressed => Total - details.Count;
    public bool HasErrors { get; private set; }
    public Severity MaximumSeverity { get; private set; }
    public void Add(Diagnostic diagnostic)
    {
        // Rule identities are implementation constants, never untrusted payload strings.
        if (!counts.ContainsKey(diagnostic.Rule) && counts.Count >= 1024)
            throw new InvalidOperationException("Diagnostic rule limit exceeded.");
        counts[diagnostic.Rule] = checked(counts.GetValueOrDefault(diagnostic.Rule) + 1);
        Total = checked(Total + 1);
        HasErrors |= diagnostic.Severity >= Severity.Error;
        MaximumSeverity = (Severity)Math.Max((int)MaximumSeverity, (int)diagnostic.Severity);
        if (details.Count < limit) details.Add(diagnostic);
    }
}
