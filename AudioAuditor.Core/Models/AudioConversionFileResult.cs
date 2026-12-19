namespace AudioQualityChecker.Models;

public sealed record AudioConversionFileResult(string SourcePath, string? OutputPath, string Outcome, string? Error);
