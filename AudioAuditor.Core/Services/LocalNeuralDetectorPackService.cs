using System.Buffers;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using AudioQualityChecker.Models;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace AudioQualityChecker.Services;

public sealed class AiDetectorPackManifest
{
    public int SchemaVersion { get; set; } = 2;
    public string PackVersion { get; set; } = "";
    public string Worker { get; set; } = "";
    public List<string> WorkerArguments { get; set; } = new();
    public Dictionary<string, string> Files { get; set; } = new(StringComparer.Ordinal);
}

public sealed record AiDetectorPackStatus(bool Available, string Version, string Message);

/// <summary>
/// Fail-closed host for the optional CPU-only AudioSeal/PerTh detector pack. No package manager,
/// model download, or network lookup occurs here; every file must be listed and hash-verified by
/// the installed pack manifest before its worker can run.
/// </summary>
public static class LocalNeuralDetectorPackService
{
    private const int MaxWorkerOutputChars = 4 * 1024 * 1024;

    /// <summary>
    /// Detectors this host understands. A pack may omit the optional ones, so packs built before a
    /// detector was added still validate and newer packs are not rejected by an older allow-list.
    /// </summary>
    private static readonly HashSet<string> KnownDetectorIds =
        new(StringComparer.Ordinal) { "audioseal", "perth", "wavmark" };

    private static readonly HashSet<string> RequiredDetectorIds =
        new(StringComparer.Ordinal) { "audioseal", "perth" };

    /// <summary>
    /// Manifest digests of the reviewed pack releases this build will run.
    ///
    /// A set rather than a current/legacy pair: there were already two older packs in circulation
    /// when a third was cut, and two slots cannot hold three, so the pair forced a guess about
    /// which release to orphan. Every entry is a specific reviewed artifact and is named here;
    /// remove one only when that release is known to be out of circulation.
    /// </summary>
    internal static readonly IReadOnlySet<string> TrustedManifestSha256Set =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            // audio-provenance-win-x64-2026.08.17.7 — AudioSeal + PerTh, worker.py complete-response
            // fixes (no detector can be dropped from a response).
            "DAC9592B5B019952202EC7A7E7AED6A0530F1D71F8287745BAA6855039787B83",
            "EA6A3F93A973D71E51A3B79CE6759E1D84F893FCFDEDF1139336BA050821F908",
            "C46EF6D03E872FAE9324AE7F2F4E15A1EFA01028F2EA1EE3F497BC4AD5234347"
        };

    internal const string TrustedManifestSha256 =
        "DAC9592B5B019952202EC7A7E7AED6A0530F1D71F8287745BAA6855039787B83";
    private static readonly SemaphoreSlim WorkerGate = new(1, 1);
    private static readonly object ManifestGate = new();
    private static readonly object WorkerProcessGate = new();
    private static AiDetectorPackManifest? _verifiedManifest;
    private static string? _verifiedWorkerPath;
    private static Process? _workerProcess;
    private static Task? _workerErrorDrain;

    static LocalNeuralDetectorPackService()
    {
        AppDomain.CurrentDomain.ProcessExit += (_, _) => StopWorker();
    }

    public static string PackDirectory =>
        Path.Combine(AppPaths.LocalAppDataDirectory, "detector-packs", "audio-provenance");

    public static bool IsInstalled =>
        File.Exists(Path.Combine(PackDirectory, "manifest.json"));

    public static string CacheIdentity
    {
        get
        {
            try
            {
                string path = Path.Combine(PackDirectory, "manifest.json");
                string hash = File.Exists(path) ? HashFile(path) : "";
                return IsTrustedManifestHash(hash)
                    ? hash[..16]
                    : "unavailable";
            }
            catch
            {
                return "unavailable";
            }
        }
    }

    public static AiDetectorPackStatus GetStatus()
    {
        try
        {
            if (!TryLoadVerifiedManifest(out var manifest, out _, out string error))
                return new(false, "", error);
            return new(true, manifest!.PackVersion, "The local detector pack is ready.");
        }
        catch
        {
            return new(false, "", "The local detector pack could not be verified.");
        }
    }

    public static Task<IReadOnlyList<AiEvidenceRecord>> AnalyzeAsync(
        string filePath,
        AiDetectionMode mode = AiDetectionMode.Standard,
        int memoryLimitMb = 0,
        CancellationToken cancellationToken = default)
        => AnalyzeCoreAsync(filePath, mode, memoryLimitMb, cancellationToken, null);

    public static Task<IReadOnlyList<AiEvidenceRecord>> AnalyzeQueuedAsync(string filePath,
        AiDetectionMode mode, int memoryLimitMb, CancellationToken cancellationToken)
        => AnalyzeCoreAsync(filePath, mode, memoryLimitMb, cancellationToken, TimeSpan.FromSeconds(120));

    internal static async Task<IReadOnlyList<AiEvidenceRecord>> AnalyzeCoreAsync(string filePath,
        AiDetectionMode mode, int memoryLimitMb, CancellationToken cancellationToken, TimeSpan? executionTimeout)
    {
        if (!TryLoadVerifiedManifest(out var manifest, out string? workerPath, out string error))
            return Unavailable(error);

        await WorkerGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        // The queued scan's budget starts after the resident worker becomes available.
        using var execution = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (executionTimeout.HasValue) execution.CancelAfter(executionTimeout.Value);
        var callerToken = cancellationToken;
        cancellationToken = execution.Token;
        string tempWav = Path.Combine(
            Path.GetTempPath(),
            "audioauditor-ai-" + Guid.NewGuid().ToString("N") + ".wav");
        try
        {
            if (!CreateNormalizedWav(filePath, tempWav, cancellationToken))
                return Error("Audio could not be decoded for local watermark analysis.");

            Process process = GetOrStartWorker(manifest!, workerPath!);
            string request = JsonSerializer.Serialize(new
            {
                path = tempWav,
                mode = mode == AiDetectionMode.Thorough ? "thorough" : "standard"
            });
            await process.StandardInput.WriteLineAsync(
                request.AsMemory(), cancellationToken).ConfigureAwait(false);
            await process.StandardInput.FlushAsync(cancellationToken).ConfigureAwait(false);

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromMinutes(30));
            Task<string?> outputTask = process.StandardOutput.ReadLineAsync();
            while (!outputTask.IsCompleted)
            {
                timeout.Token.ThrowIfCancellationRequested();
                if (process.HasExited)
                    throw new IOException("The local detector worker exited unexpectedly.");
                if (memoryLimitMb > 0)
                {
                    // Preserve the existing parent-process WorkingSet64 meaning and add the child
                    // rather than substituting a different API in one frontend.
                    long combined = Process.GetCurrentProcess().WorkingSet64 + process.WorkingSet64;
                    if (combined >= (long)memoryLimitMb * 1024 * 1024)
                        throw new InvalidOperationException("The detector pack reached the configured memory limit.");
                }
                await Task.Delay(250, timeout.Token).ConfigureAwait(false);
                process.Refresh();
            }

            string? output = await outputTask.ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(output))
                throw new IOException("The local detector worker returned no evidence.");
            // This bounds the parse, not the read: ReadLineAsync has already materialized the line
            // by the time we get here. Bounding the read too would need a chunked line reader, and
            // the worker is SHA-256 verified against a pinned manifest before it launches, so a
            // worker able to emit a hostile response already implies full code execution.
            if (output.Length > MaxWorkerOutputChars)
                throw new InvalidOperationException("Detector output exceeded the safety limit.");

            var evidence = JsonSerializer.Deserialize<List<AiEvidenceRecord>>(output,
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            if (!ValidateWorkerEvidence(evidence, out string evidenceError))
            {
                StopWorker();
                return Error(evidenceError);
            }

            foreach (var record in evidence!)
            {
                if (!KnownDetectorIds.Contains(record.DetectorId))
                {
                    StopWorker();
                    return Error("The local detector returned an unknown detector identifier.");
                }
                record.Kind = AiEvidenceKind.EmbeddedWatermark;
                record.Strength = AiEvidenceStrength.Authoritative;
                record.Provider = ProviderFor(record.DetectorId);
                record.IsRemote = false;
                record.DetectorVersion = record.DetectorVersion.Length > 0
                    ? record.DetectorVersion
                    : manifest!.PackVersion;
                record.CheckedAtUtc = DateTime.UtcNow;
            }
            return NormalizeWorkerEvidence(evidence!, mode, manifest!.PackVersion);
        }
        catch (OperationCanceledException) when (!callerToken.IsCancellationRequested)
        {
            StopWorker();
            return Failure(AiEvidenceOutcome.TimedOut, "The local detector timed out.");
        }
        catch (OperationCanceledException)
        {
            StopWorker();
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                                   or InvalidOperationException or JsonException)
        {
            StopWorker();
            return Error(ex.Message);
        }
        finally
        {
            try { if (File.Exists(tempWav)) File.Delete(tempWav); } catch { }
            WorkerGate.Release();
        }
    }

    internal static bool VerifyManifest(string root, AiDetectorPackManifest manifest, out string error)
    {
        error = "";
        if (manifest.SchemaVersion != 2 || string.IsNullOrWhiteSpace(manifest.PackVersion)
            || string.IsNullOrWhiteSpace(manifest.Worker)
            || manifest.WorkerArguments.Count is 0 or > 8
            || manifest.Files.Count is 0 or > 20000)
        {
            error = "The detector pack manifest is incomplete.";
            return false;
        }

        string fullRoot = Path.GetFullPath(root);
        var expectedFiles = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in manifest.Files)
        {
            string path = Path.GetFullPath(Path.Combine(root, pair.Key));
            if (!IsWithinRoot(fullRoot, path)
                || pair.Value.Length != 64
                || !pair.Value.All(Uri.IsHexDigit)
                || !expectedFiles.TryAdd(path, pair.Value))
            {
                error = "A detector pack file entry is invalid or outside the pack directory.";
                return false;
            }
        }

        var payloadFiles = new List<KeyValuePair<string, string>>(expectedFiles.Count);
        var pendingDirectories = new Stack<string>();
        pendingDirectories.Push(fullRoot);
        string manifestPath = Path.GetFullPath(Path.Combine(fullRoot, "manifest.json"));
        try
        {
            while (pendingDirectories.Count > 0)
            {
                string directory = pendingDirectories.Pop();
                if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0)
                {
                    error = "The detector pack contains a linked directory.";
                    return false;
                }

                foreach (string entry in Directory.EnumerateFileSystemEntries(directory))
                {
                    FileAttributes attributes = File.GetAttributes(entry);
                    if ((attributes & FileAttributes.ReparsePoint) != 0)
                    {
                        error = "The detector pack contains a linked file or directory.";
                        return false;
                    }
                    if ((attributes & FileAttributes.Directory) != 0)
                    {
                        pendingDirectories.Push(entry);
                        continue;
                    }

                    string fullEntry = Path.GetFullPath(entry);
                    if (fullEntry.Equals(manifestPath, StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (!expectedFiles.TryGetValue(fullEntry, out string? hash))
                    {
                        error = "The detector pack contains an unverified file.";
                        return false;
                    }
                    payloadFiles.Add(new(fullEntry, hash));
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            error = "The detector pack file tree could not be verified.";
            return false;
        }

        if (payloadFiles.Count != expectedFiles.Count)
        {
            error = "A detector pack file is missing.";
            return false;
        }

        int hashFailed = 0;
        try
        {
            Parallel.ForEach(payloadFiles, new ParallelOptions
            {
                MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount, 2, 8)
            }, pair =>
            {
                if (!HashFile(pair.Key).Equals(pair.Value, StringComparison.OrdinalIgnoreCase))
                    Interlocked.Exchange(ref hashFailed, 1);
            });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                                   or AggregateException)
        {
            hashFailed = 1;
        }
        if (hashFailed != 0)
        {
            error = "A detector pack file failed SHA-256 verification.";
            return false;
        }

        string worker = Path.GetFullPath(Path.Combine(root, manifest.Worker));
        if (!IsWithinRoot(fullRoot, worker)
            || !Path.GetExtension(worker).Equals(".exe", StringComparison.OrdinalIgnoreCase)
            || !manifest.Files.Keys.Any(k => Path.GetFullPath(Path.Combine(root, k))
                .Equals(worker, StringComparison.OrdinalIgnoreCase)))
        {
            error = "The detector worker is not a verified pack file.";
            return false;
        }
        foreach (string argument in manifest.WorkerArguments)
        {
            if (string.IsNullOrWhiteSpace(argument) || Path.IsPathRooted(argument)
                || argument.Contains("..", StringComparison.Ordinal))
            {
                error = "A detector worker argument is unsafe.";
                return false;
            }
            string argumentPath = Path.GetFullPath(Path.Combine(root, argument));
            if (!IsWithinRoot(fullRoot, argumentPath)
                || !manifest.Files.Keys.Any(k => Path.GetFullPath(Path.Combine(root, k))
                    .Equals(argumentPath, StringComparison.OrdinalIgnoreCase)))
            {
                error = "A detector worker argument is not a verified pack file.";
                return false;
            }
        }
        return true;
    }

    private static bool TryLoadVerifiedManifest(
        out AiDetectorPackManifest? manifest,
        out string? workerPath,
        out string error)
    {
        manifest = null;
        workerPath = null;
        string path = Path.Combine(PackDirectory, "manifest.json");
        if (!File.Exists(path))
        {
            error = "The optional local detector pack is not installed.";
            return false;
        }

        if (HasReparsePoint(PackDirectory, path)
            || !IsTrustedManifestHash(HashFile(path)))
        {
            error = "The detector pack manifest is not an approved release.";
            return false;
        }

        lock (ManifestGate)
        {
            if (_verifiedManifest != null && _verifiedWorkerPath != null)
            {
                manifest = _verifiedManifest;
                workerPath = _verifiedWorkerPath;
                error = "";
                return true;
            }

            manifest = JsonSerializer.Deserialize<AiDetectorPackManifest>(File.ReadAllText(path),
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            if (manifest == null)
            {
                error = "The detector pack manifest is invalid.";
                return false;
            }
            if (!VerifyManifest(PackDirectory, manifest, out error))
                return false;

            workerPath = Path.GetFullPath(Path.Combine(PackDirectory, manifest.Worker));
            _verifiedManifest = manifest;
            _verifiedWorkerPath = workerPath;
        }
        return true;
    }

    private static bool IsTrustedManifestHash(string hash) =>
        TrustedManifestSha256Set.Contains(hash);

    /// <summary>
    /// Fills in any detector the worker did not report on.
    ///
    /// A shorter response is legitimate — a pack built before WavMark existed only knows two
    /// detectors, and <see cref="ValidateWorkerEvidence"/> deliberately accepts that. But returning
    /// fewer records than there are detectors makes the missing one invisible rather than
    /// unavailable, which is the same failure the evidence report exists to prevent. Synthesizing
    /// the gap here means the host enforces the full set regardless of which pack is installed.
    /// </summary>
    internal static IReadOnlyList<AiEvidenceRecord> NormalizeWorkerEvidence(
        IReadOnlyList<AiEvidenceRecord> evidence, AiDetectionMode mode, string packVersion)
    {
        foreach (var record in evidence)
            if (record.DetectorId == "perth") DemotePerthDetection(record);

        var reported = new HashSet<string>(evidence.Select(e => e.DetectorId), StringComparer.Ordinal);
        if (reported.Count >= KnownDetectorIds.Count) return evidence;

        var complete = new List<AiEvidenceRecord>(evidence);
        foreach (string detectorId in KnownDetectorIds)
        {
            if (reported.Contains(detectorId)) continue;

            bool wavMarkOutsideThorough =
                detectorId == "wavmark" && mode != AiDetectionMode.Thorough;

            complete.Add(new AiEvidenceRecord
            {
                DetectorId = detectorId,
                DetectorVersion = packVersion,
                Kind = AiEvidenceKind.EmbeddedWatermark,
                Strength = AiEvidenceStrength.Authoritative,
                Outcome = wavMarkOutsideThorough
                    ? AiEvidenceOutcome.NotRun
                    : AiEvidenceOutcome.Unavailable,
                Signal = SignalFor(detectorId),
                Provider = ProviderFor(detectorId),
                IsRemote = false,
                CheckedAtUtc = DateTime.UtcNow,
                Details =
                {
                    wavMarkOutsideThorough
                        ? "WavMark decoding runs in Thorough mode only."
                        : "The installed detector pack did not report a result for this detector."
                }
            });
        }
        return complete;
    }

    /// <summary>
    /// PerTh was trained on speech. On 56 human-made commercial music tracks it reported a
    /// watermark in 16, scoring up to 0.99 across 11 of 12 windows, so no threshold separates real
    /// marks from noise on music. Its score stays visible as information but never counts toward
    /// an AI result. AudioSeal reported none on the same set.
    /// </summary>
    internal static void DemotePerthDetection(AiEvidenceRecord record)
    {
        if (record.Outcome != AiEvidenceOutcome.Detected) return;
        record.Outcome = AiEvidenceOutcome.NotDetected;
        record.Payload = "";
        record.Regions.Clear();
        record.Details.Add($"PerTh score {record.Confidence ?? 0:P0}. PerTh is designed for speech and is unreliable on music, so this score does not count toward the AI result.");
    }

    internal static bool ValidateWorkerEvidence(
        IReadOnlyList<AiEvidenceRecord>? evidence,
        out string error)
    {
        error = "The local detector returned invalid evidence.";
        if (evidence is null
            || evidence.Count < RequiredDetectorIds.Count
            || evidence.Count > KnownDetectorIds.Count)
            return false;

        var detectorIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (AiEvidenceRecord record in evidence)
        {
            if (record is null
                || !detectorIds.Add(record.DetectorId)
                || !KnownDetectorIds.Contains(record.DetectorId)
                || record.Outcome is not (AiEvidenceOutcome.Detected
                                            or AiEvidenceOutcome.NotDetected
                                            or AiEvidenceOutcome.Unsupported
                                            or AiEvidenceOutcome.Unavailable
                                            or AiEvidenceOutcome.NotRun
                                            or AiEvidenceOutcome.Error)
                || record.IsRemote || record.IsPending
                || record.DetectorVersion.Length > 128
                || record.Provider.Length > 128
                || record.Signal.Length is 0 or > 256
                || record.Model.Length > 128
                || record.ModelVersion.Length > 128
                || record.Payload.Length > 4096
                || record.Attestation.Length > 4096
                || record.Confidence is double confidence
                   && (!double.IsFinite(confidence) || confidence is < 0 or > 1)
                || record.Details is null || record.Details.Count > 16
                || record.Details.Any(detail => detail is null || detail.Length > 1024)
                || !RegionsValid(record.Regions)
                || !RegionsValid(record.ScannedRegions))
                return false;
        }

        error = "";
        return detectorIds.IsSubsetOf(KnownDetectorIds)
               && detectorIds.IsSupersetOf(RequiredDetectorIds);
    }

    private static bool RegionsValid(List<AiEvidenceRegion>? regions)
    {
        if (regions is null || regions.Count > 64) return false;
        foreach (AiEvidenceRegion region in regions)
        {
            if (region is null
                || !double.IsFinite(region.StartSeconds)
                || !double.IsFinite(region.EndSeconds)
                || region.StartSeconds < 0
                || region.EndSeconds < region.StartSeconds
                || region.Confidence is double confidence
                   && (!double.IsFinite(confidence) || confidence is < 0 or > 1))
                return false;
        }
        return true;
    }

    private static string HashFile(string path)
    {
        const int bufferSize = 64 * 1024;
        // A pooled read buffer avoids a large allocation for every small file in the pack.
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
            bufferSize: 1, FileOptions.SequentialScan);
        byte[] buffer = ArrayPool<byte>.Shared.Rent(bufferSize);
        try
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            int read;
            while ((read = stream.Read(buffer, 0, bufferSize)) != 0)
                hash.AppendData(buffer, 0, read);
            return Convert.ToHexString(hash.GetHashAndReset());
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    private static bool IsWithinRoot(string root, string path)
    {
        string normalizedRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        string normalizedPath = Path.GetFullPath(path);
        return normalizedPath.Equals(normalizedRoot, StringComparison.OrdinalIgnoreCase)
               || normalizedPath.StartsWith(normalizedRoot + Path.DirectorySeparatorChar,
                   StringComparison.OrdinalIgnoreCase);
    }

    private static bool HasReparsePoint(string root, string path)
    {
        try
        {
            string fullRoot = Path.GetFullPath(root);
            string fullPath = Path.GetFullPath(path);
            if (!IsWithinRoot(fullRoot, fullPath)) return true;
            if ((File.GetAttributes(fullRoot) & FileAttributes.ReparsePoint) != 0) return true;

            string current = fullRoot;
            foreach (string part in Path.GetRelativePath(fullRoot, fullPath)
                         .Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
            {
                if (part.Length == 0 || part == ".") continue;
                current = Path.Combine(current, part);
                if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0) return true;
            }
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                                   or ArgumentException or NotSupportedException)
        {
            return true;
        }
    }

    private static Process GetOrStartWorker(
        AiDetectorPackManifest manifest, string workerPath)
    {
        lock (WorkerProcessGate)
        {
            if (_workerProcess is { HasExited: false })
                return _workerProcess;

            StopWorkerNoLock();
            if (!VerifyManifest(PackDirectory, manifest, out string error))
                throw new IOException(error);

            var psi = new ProcessStartInfo
            {
                FileName = workerPath,
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                WorkingDirectory = PackDirectory
            };
            foreach (string argument in manifest.WorkerArguments)
                psi.ArgumentList.Add(argument);
            psi.ArgumentList.Add("--serve-jsonl");
            psi.Environment["HF_HUB_OFFLINE"] = "1";
            psi.Environment["HF_HUB_DISABLE_TELEMETRY"] = "1";
            psi.Environment["TRANSFORMERS_OFFLINE"] = "1";
            psi.Environment["PYTHONNOUSERSITE"] = "1";
            psi.Environment["PYTHONDONTWRITEBYTECODE"] = "1";

            var process = new Process { StartInfo = psi };
            if (!process.Start())
            {
                process.Dispose();
                throw new IOException("The local detector worker could not start.");
            }
            _workerProcess = process;
            _workerErrorDrain = DrainWorkerErrorsAsync(process.StandardError);
            return process;
        }
    }

    private static async Task DrainWorkerErrorsAsync(StreamReader reader)
    {
        var buffer = new char[4096];
        try
        {
            while (await reader.ReadAsync(buffer).ConfigureAwait(false) > 0)
            {
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
        }
    }

    private static void StopWorker()
    {
        lock (WorkerProcessGate)
            StopWorkerNoLock();
    }

    private static void StopWorkerNoLock()
    {
        Process? process = _workerProcess;
        _workerProcess = null;
        _workerErrorDrain = null;
        TryKill(process);
        process?.Dispose();
    }

    private static void TryKill(Process? process)
    {
        if (process is null) return;
        try
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
        }
    }

    private static bool CreateNormalizedWav(string sourcePath, string targetPath, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var (reader, samples, format) = AudioAnalyzer.OpenAudioFile(sourcePath, ct: ct);
        using (reader)
        {
            ISampleProvider mono = format.Channels == 1
                ? samples
                : new AveragingMonoSampleProvider(samples);
            ISampleProvider normalized = mono.WaveFormat.SampleRate == 16000
                ? mono
                : new WdlResamplingSampleProvider(mono, 16000);
            WaveFileWriter.CreateWaveFile16(targetPath, new CancellableSamples(normalized, ct));
        }
        return File.Exists(targetPath) && new FileInfo(targetPath).Length > 44;
    }

    private sealed class CancellableSamples(ISampleProvider source, CancellationToken ct) : ISampleProvider
    {
        public WaveFormat WaveFormat => source.WaveFormat;
        public int Read(float[] buffer, int offset, int count)
        {
            ct.ThrowIfCancellationRequested();
            int read = source.Read(buffer, offset, count);
            ct.ThrowIfCancellationRequested();
            return read;
        }
    }

    private static IReadOnlyList<AiEvidenceRecord> Unavailable(string detail) =>
        RequiredDetectorIds
            .Select(id => MakeFailure(id, AiEvidenceOutcome.Unavailable, detail))
            .ToArray();

    private static IReadOnlyList<AiEvidenceRecord> Error(string detail) => new[]
    {
        MakeFailure("local-neural-pack", AiEvidenceOutcome.Error, detail)
    };

    private static IReadOnlyList<AiEvidenceRecord> Failure(
        AiEvidenceOutcome outcome, string detail) => new[]
    {
        MakeFailure("local-neural-pack", outcome, detail)
    };

    private static AiEvidenceRecord MakeFailure(string id, AiEvidenceOutcome outcome, string detail) => new()
    {
        DetectorId = id,
        Kind = AiEvidenceKind.EmbeddedWatermark,
        Strength = AiEvidenceStrength.Authoritative,
        Outcome = outcome,
        Signal = SignalFor(id),
        CheckedAtUtc = DateTime.UtcNow,
        Details = new List<string> { detail }
    };

    private static string ProviderFor(string detectorId) => detectorId switch
    {
        "audioseal" => "Meta",
        "perth" => "Resemble AI",
        "wavmark" => "WavMark",
        _ => ""
    };

    private static string SignalFor(string detectorId) => detectorId switch
    {
        "audioseal" => "AudioSeal watermark",
        "perth" => "PerTh watermark",
        "wavmark" => "WavMark watermark",
        _ => "Local watermark detector"
    };

    private sealed class AveragingMonoSampleProvider : ISampleProvider
    {
        private readonly ISampleProvider _source;
        private readonly int _channels;
        private float[] _sourceBuffer = Array.Empty<float>();

        public AveragingMonoSampleProvider(ISampleProvider source)
        {
            _source = source;
            _channels = source.WaveFormat.Channels;
            WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(source.WaveFormat.SampleRate, 1);
        }

        public WaveFormat WaveFormat { get; }

        public int Read(float[] buffer, int offset, int count)
        {
            int requested = count * _channels;
            if (_sourceBuffer.Length < requested) _sourceBuffer = new float[requested];
            int read = _source.Read(_sourceBuffer, 0, requested);
            int frames = read / _channels;
            for (int frame = 0; frame < frames; frame++)
            {
                double sum = 0;
                for (int channel = 0; channel < _channels; channel++)
                    sum += _sourceBuffer[frame * _channels + channel];
                buffer[offset + frame] = (float)(sum / _channels);
            }
            return frames;
        }
    }
}
