using System.Collections;
using System.Diagnostics;
using System.IO.Compression;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using AudioQualityChecker;
using AudioQualityChecker.Models;
using AudioQualityChecker.Services;

namespace AudioAuditor.Core.Tests;

[Collection("CLI process state")]
public sealed class CliExperienceTests : IDisposable
{
    const BindingFlags Any = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
    static readonly Assembly CliAssembly = Assembly.Load("AudioAuditorCLI");
    static readonly Type Cli = CliAssembly.GetType("AudioQualityChecker.CLI.Program")!;
    readonly string _root = Path.Combine(Path.GetTempPath(), "aa-cli-experience-" + Guid.NewGuid().ToString("N"));
    string Settings => Path.Combine(_root, "settings");
    string Config => Path.Combine(Settings, "cli-config.txt");
    string Cache => Path.Combine(Settings, "scan_cache.db");
    static object? Call(string name, params object?[] args) => Cli.GetMethod(name, Any)!.Invoke(null, args);
    static T Property<T>(object value, string name) => (T)value.GetType().GetProperty(name)!.GetValue(value)!;

    public CliExperienceTests() => Directory.CreateDirectory(Settings);
    public void Dispose() => Directory.Delete(_root, true);

    async Task<(int Code, string Output, string Error)> Run(string[] args, string? input = null)
    {
        var start = new ProcessStartInfo("dotnet")
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true,
            RedirectStandardOutput = true, RedirectStandardError = true
        };
        start.ArgumentList.Add("exec");
        start.ArgumentList.Add("--runtimeconfig");
        start.ArgumentList.Add(Path.ChangeExtension(typeof(CliExperienceTests).Assembly.Location, ".runtimeconfig.json"));
        start.ArgumentList.Add("--depsfile");
        start.ArgumentList.Add(Path.ChangeExtension(typeof(CliExperienceTests).Assembly.Location, ".deps.json"));
        start.ArgumentList.Add(CliAssembly.Location);
        foreach (string arg in new[] { "--offline", "--no-update-check", "--no-color", "--no-banner", "--no-fun" }.Concat(args)) start.ArgumentList.Add(arg);
        start.Environment["AUDIOAUDITOR_SETTINGS_DIR"] = Settings;
        start.Environment["PATH"] = Settings + Path.PathSeparator + start.Environment["PATH"];
        using var process = Process.Start(start)!;
        try
        {
            var output = process.StandardOutput.ReadToEndAsync();
            var error = process.StandardError.ReadToEndAsync();
            if (input != null) await process.StandardInput.WriteAsync(input);
            process.StandardInput.Close();
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(45));
            return (process.ExitCode, await output, await error);
        }
        finally { if (!process.HasExited) { process.Kill(true); await process.WaitForExitAsync(); } }
    }

    [Theory]
    [InlineData(0, "detailed", false)]
    [InlineData(1, "detailed", false)]
    [InlineData(5, "detailed", false)]
    [InlineData(6, "classic", false)]
    [InlineData(25, "classic", false)]
    [InlineData(26, "compact", false)]
    [InlineData(200, "compact", false)]
    [InlineData(201, "compact", true)]
    public void AdaptiveListingUsesMatchingRows(int count, string expected, bool issuesOnly)
    {
        var preferences = Activator.CreateInstance(Cli.GetNestedType("ListingPreferences", BindingFlags.NonPublic)!)!;
        var plan = Call("ResolveListing", preferences, null, count, false, false, false, false)!;
        Assert.Equal(expected, Property<string>(plan, "Display"));
        Assert.Equal(issuesOnly, Property<bool>(plan, "FlaggedOnly"));
        Assert.Equal("smart", Property<string>(plan, "Wrap"));
    }

    [Fact]
    public void CustomLimitsDoNotChangePipesOrExplicitColumns()
    {
        string path = Path.Combine(Settings, "cli-ui.json");
        File.WriteAllText(path, """{"Listing":{"DetailedLimit":1,"ClassicLimit":2,"CompactLimit":3,"Wrap":"middle"}}""");
        var saved = Property<object>(Call("ReadUiPreferences", path)!, "Listing");
        object Plan(int count, bool redirected = false, bool columns = false) =>
            Call("ResolveListing", saved, null, count, redirected, false, columns, false)!;
        Assert.Equal("classic", Property<string>(Plan(2), "Display"));
        Assert.Equal("compact", Property<string>(Plan(1, columns: true), "Display"));
        Assert.False(Property<bool>(Plan(3), "FlaggedOnly"));
        Assert.True(Property<bool>(Plan(4), "FlaggedOnly"));
        Assert.False(Property<bool>(Plan(4, redirected: true), "FlaggedOnly"));
        Assert.Equal("legacy", Property<string>(Plan(1, redirected: true), "Wrap"));
        File.WriteAllText(path, """{"Listing":{"DetailedLimit":25,"ClassicLimit":25}}""");
        Assert.IsType<InvalidDataException>(Assert.Throws<TargetInvocationException>(() => Call("ReadUiPreferences", path)).InnerException);
    }

    [Theory]
    [InlineData(40)]
    [InlineData(80)]
    [InlineData(120)]
    public void SmartRowsRetainLongNamesAndMeasurements(int width)
    {
        string name = string.Concat(Enumerable.Repeat("Fjörður界e\u0301", 18)) + "-02.flac";
        var row = new AudioFileInfo { FileName = name, FilePath = Path.Combine(_root, name), ActualBitrate = 921, EffectiveFrequency = 20100 };
        var rows = new List<AudioFileInfo> { row };
        var layout = Call("LayoutRows", rows, width, 1, "smart")!;
        var lines = ((IEnumerable<string>)Call("TableLines", row, layout, width, "smart")!).ToArray();
        var frame = CliAssembly.GetType("AudioQualityChecker.CLI.TerminalFrame")!;
        int Cells(string s) => (int)frame.GetMethod("VisibleLength", Any)!.Invoke(null, [s])!;
        int indent = 3 + Property<int>(layout, "Number") + Property<int>(layout, "Tag");
        Assert.All(lines, line => Assert.True(Cells(line) + indent <= width));
        Assert.Contains("921k", string.Concat(lines));
        Assert.Contains("-02.flac", string.Concat(lines));
        Assert.DoesNotContain("…", string.Concat(lines));
        string shorter = (string)Call("MiddleName", name, 18)!;
        Assert.EndsWith("-02.flac", shorter);
        Assert.True(Cells(shorter) <= 18);
    }

    [Fact]
    public void HighlightedSearchResultFitsOnOneLine()
    {
        var file = new AudioFileInfo { FileName = new string('a', 100) + ".wav", FilePath = Path.Combine(_root, "Sample.wav") };
        var (lines, selected) = ((List<string>, int))Call("BuildResultLines", new List<AudioFileInfo> { file }, 40, 0)!;
        var frame = CliAssembly.GetType("AudioQualityChecker.CLI.TerminalFrame")!;
        var length = (int)frame.GetMethod("VisibleLength", Any)!.Invoke(null, [lines[selected]])!;
        Assert.InRange(length, 1, 40);
    }

    [Fact]
    public void SelectionPreviewUsesOnlyTheHighlightedRowAndClearsOnFolders()
    {
        var file = new AudioFileInfo { FileName = "Example Band - Sample Song (Studio Edition).flac", ActualBitrate = 921 };
        List<string> Preview(AudioFileInfo? selected) =>
            (List<string>)Call("SelectionPreview", selected, 40, 18, new[] { "bitrate" })!;
        var preview = Preview(file);
        Assert.Contains("Edition).flac", preview[1]);
        Assert.Contains("921k", preview.Last());
        Assert.Empty(Preview(null));
        file.FileName = "Other Sample.flac";
        Assert.Equal("Other Sample.flac", Preview(file)[0]);
    }

    [Fact]
    public async Task DisplayOverridesAreLocalToPrintedResults()
    {
        string wave = Wave();
        var original = await Run(["scan", wave, "--fast", "--no-cache"]);
        Assert.Equal(0, original.Code);
        await File.WriteAllTextAsync(Path.Combine(Settings, "cli-ui.json"), """{"Listing":{"Display":"detailed","Wrap":"middle"}}""");
        var redirected = await Run(["scan", wave, "--fast", "--no-cache"]);
        Assert.Equal(original.Output, redirected.Output);
        var classic = await Run(["scan", wave, "--fast", "--display", "classic", "--no-truncate"]);
        Assert.Equal(0, classic.Code);
        Assert.Contains("Format:", classic.Output);
        var detailed = await Run(["analyze", wave, "--fast", "--display", "adaptive"]);
        Assert.Equal(0, detailed.Code);
        Assert.Contains("Quality:", detailed.Output);
        var table = await Run(["scan", wave, "--display", "adaptive", "--columns", "bitrate,cutoff,lufs,dr"]);
        Assert.Equal(0, table.Code);
        Assert.Contains("Bitrate", table.Output);
        Assert.Contains("LUFS", table.Output);
        Assert.DoesNotContain("Quality:", table.Output);
        Assert.NotEqual(0, (await Run(["scan", wave, "--wrap", "invalid"])).Code);
        Assert.NotEqual(0, (await Run(["scan", wave, "--display", "classic", "--json"])).Code);
    }

    string Wave()
    {
        string path = Path.Combine(_root, "test tone.wav");
        using var stream = File.Create(path);
        using var w = new BinaryWriter(stream);
        int samples = 22050;
        w.Write("RIFF"u8); w.Write(36 + samples * 2); w.Write("WAVEfmt "u8); w.Write(16);
        w.Write((short)1); w.Write((short)1); w.Write(44100); w.Write(88200); w.Write((short)2); w.Write((short)16);
        w.Write("data"u8); w.Write(samples * 2);
        for (int i = 0; i < samples; i++) w.Write((short)(5000 * Math.Sin(2 * Math.PI * 440 * i / 44100)));
        return path;
    }

    [Theory]
    [InlineData("{")]
    [InlineData("null")]
    [InlineData("{\"Sort\":\"unsupported\"}")]
    [InlineData("{\"Columns\":[\"unsupported\"]}")]
    [InlineData("{\"Accent\":\"unsupported\"}")]
    [InlineData("{\"ScanProfile\":\"bad/profile\"}")]
    public async Task InvalidUiPreferencesAllowStartupAndScan(string contents)
    {
        string preferences = Path.Combine(Settings, "cli-ui.json");
        await File.WriteAllTextAsync(preferences, contents);
        string history = Path.Combine(Settings, "cli-work.json");
        await File.WriteAllTextAsync(history, "null");
        var help = await Run(["--help"]);
        Assert.Equal(0, help.Code);
        Assert.Contains("Repair cli-ui.json", help.Error);
        var scan = await Run(["scan", Wave(), "--fast", "--no-ai"]);
        Assert.True(scan.Code == 0, scan.Error);
        Assert.Contains("Repair cli-ui.json", scan.Error);
        Assert.Equal(contents, await File.ReadAllTextAsync(preferences));
        Assert.Equal("null", await File.ReadAllTextAsync(history));
    }

    [Fact]
    public async Task MissingDefaultScanProfileFallsBackButExplicitSelectionStillFails()
    {
        string preferences = Path.Combine(Settings, "cli-ui.json");
        const string contents = "{\"ScanProfile\":\"missing-profile\"}";
        await File.WriteAllTextAsync(preferences, contents);
        string audio = Wave();
        var scan = await Run(["scan", audio, "--fast", "--no-ai"]);
        Assert.True(scan.Code == 0, scan.Error);
        Assert.Contains("Repair cli-ui.json", scan.Error);
        Assert.Equal(contents, await File.ReadAllTextAsync(preferences));
        var explicitProfile = await Run(["scan", audio, "--profile", "missing-profile"]);
        Assert.NotEqual(0, explicitProfile.Code);
        Assert.Contains("Unknown scan profile", explicitProfile.Error);
    }

    [Fact]
    public async Task ProviderEvidenceSurvivesReloadAndRetriesOnlyFailures()
    {
        string audio = Wave();
        string cacheFile = Path.Combine(Settings, "providers.json.gz");
        var source = AudioFileStamp.Capture(audio)!.Value;
        var contextType = Cli.GetNestedType("ScanProviderContext", BindingFlags.NonPublic)!;
        int successfulCalls = 0, failedCalls = 0;
        bool offline = AudioAuditorSettings.OfflineMode;
        AudioAuditorSettings.OfflineMode = false;
        try
        {
            async Task<AudioFileInfo> RunFakeChecks(ScanProviderEvidenceCache? cache, AudioFileStamp stamp,
                bool fail, bool changeDuringCheck = false)
            {
                var row = new AudioFileInfo { FilePath = audio };
                object context = Activator.CreateInstance(contextType, stamp, "fixture", cache)!;
                Task Invoke(string detector, Func<CancellationToken, Task<AiEvidenceRecord>> check) =>
                    (Task)Call("CheckScanProviderAsync", row, context, detector, check, CancellationToken.None)!;

                await Invoke("cosmic", _ =>
                {
                    successfulCalls++;
                    if (changeDuringCheck) File.AppendAllText(audio, "changed during check");
                    return Task.FromResult(new AiEvidenceRecord {
                        DetectorId = "cosmic", IsRemote = true, Outcome = AiEvidenceOutcome.NotDetected });
                });
                await Invoke("openai-provenance-api", _ =>
                {
                    failedCalls++;
                    return Task.FromResult(new AiEvidenceRecord {
                        DetectorId = "openai-provenance-api", IsRemote = true,
                        Outcome = fail ? AiEvidenceOutcome.Error : AiEvidenceOutcome.Detected });
                });
                return row;
            }

            using (var cache = new ScanProviderEvidenceCache(cacheFile))
                await RunFakeChecks(cache, source, fail: true);
            using (var cache = new ScanProviderEvidenceCache(cacheFile))
            {
                var second = await RunFakeChecks(cache, source, fail: false);
                Assert.Equal(2, second.AiEvidenceReport.Evidence.Count);
                Assert.Equal((1, 2), (successfulCalls, failedCalls));
            }
            using (var cache = new ScanProviderEvidenceCache(cacheFile))
                await RunFakeChecks(cache, source, fail: false);
            Assert.Equal((1, 2), (successfulCalls, failedCalls));
            await RunFakeChecks(null, source, fail: false);
            Assert.Equal((2, 3), (successfulCalls, failedCalls));

            File.AppendAllText(audio, "new source");
            using (var cache = new ScanProviderEvidenceCache(cacheFile))
            {
                var skipped = await RunFakeChecks(cache, source, fail: false);
                Assert.NotEmpty(skipped.ErrorMessage);
                Assert.Empty(skipped.AiEvidenceReport.Evidence);
                Assert.Equal((2, 3), (successfulCalls, failedCalls));
                var changed = await RunFakeChecks(cache, AudioFileStamp.Capture(audio)!.Value, fail: false, changeDuringCheck: true);
                Assert.Empty(changed.AiEvidenceReport.Evidence);
                Assert.Equal((3, 3), (successfulCalls, failedCalls));
            }
            var current = AudioFileStamp.Capture(audio)!.Value;
            using (var cache = new ScanProviderEvidenceCache(cacheFile))
            using (var cancellation = new CancellationTokenSource())
            {
                object context = Activator.CreateInstance(contextType, current, "fixture", cache)!;
                var row = new AudioFileInfo { FilePath = audio };
                Task<AiEvidenceRecord> CancelAfterCheck(CancellationToken token)
                {
                    cancellation.Cancel();
                    return Task.FromResult(new AiEvidenceRecord {
                        DetectorId = "cosmic", IsRemote = true, Outcome = AiEvidenceOutcome.Detected });
                }
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => (Task)Call("CheckScanProviderAsync",
                    row, context, "cosmic", (Func<CancellationToken, Task<AiEvidenceRecord>>)CancelAfterCheck, cancellation.Token)!);
                Assert.Empty(row.AiEvidenceReport.Evidence);
            }
            using (var cache = new ScanProviderEvidenceCache(cacheFile))
                await RunFakeChecks(cache, current, fail: false);
            Assert.Equal((4, 4), (successfulCalls, failedCalls));
            Assert.True(ScanProviderEvidenceCache.TryClear(cacheFile));
            using (var cache = new ScanProviderEvidenceCache(cacheFile))
                await RunFakeChecks(cache, current, fail: false);
            Assert.Equal((5, 5), (successfulCalls, failedCalls));
        }
        finally { AudioAuditorSettings.OfflineMode = offline; }
    }

    [Fact]
    public async Task WatchQueueCoalescesActiveChangesAndOverflow()
    {
        var type = Cli.GetNestedType("WatchQueue", BindingFlags.NonPublic)!;
        object queue = Activator.CreateInstance(type, 2)!;
        object? Invoke(string name, params object?[] args) =>
            type.GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(queue, args);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await using var reader = ((IAsyncEnumerable<string>)Invoke("ReadAllAsync", timeout.Token)!).GetAsyncEnumerator(timeout.Token);
        Invoke("Enqueue", "active.wav");
        Assert.True(await reader.MoveNextAsync());
        Assert.Equal("active.wav", reader.Current);
        Invoke("BeginAudio", "active.wav");
        for (int i = 0; i < 10_000; i++) Invoke("Enqueue", "active.wav");
        Invoke("Enqueue", "one.wav");
        Invoke("Enqueue", "two.wav");
        for (int i = 0; i < 1_000; i++) Invoke("Enqueue", $"overflow-{i}.wav");
        Assert.True((bool)Invoke("FinishAudio", "active.wav", true)!);

        foreach (string expected in new[] { "one.wav", "two.wav", "" })
        {
            Assert.True(await reader.MoveNextAsync());
            Assert.Equal(expected, reader.Current);
        }
        Invoke("Complete");
        Assert.False(await reader.MoveNextAsync());
    }

    [Fact]
    public void WatchRetryPrunesOnlyCompletedTasks()
    {
        var pending = new TaskCompletionSource();
        var retries = new List<Task> { Task.CompletedTask, pending.Task, Task.FromException(new IOException()) };
        Call("PruneCompletedRetries", retries);
        Assert.Single(retries);
        Assert.Same(pending.Task, retries[0]);
    }

    [Fact]
    public async Task UnixCliMetadataWorkflowsDistinguishCase()
    {
        if (!OperatingSystem.IsLinux()) return;
        string fixture = Wave();
        string destination = Path.Combine(_root, "destination");
        string sources = Path.Combine(_root, "sources");
        Directory.CreateDirectory(destination);
        Directory.CreateDirectory(sources);
        string Create(string folder, string name, string title, string album)
        {
            string path = Path.Combine(folder, name);
            File.Copy(fixture, path);
            MetadataEditService.Write(path, new EditableTags { Title = title, Album = album });
            return path;
        }
        string upper = Create(destination, "Track.wav", "Saffron Tides", "Initial");
        string lower = Create(destination, "track.wav", "Winter Pines", "Initial");
        string input = Path.Combine(_root, "import.csv");
        await File.WriteAllTextAsync(input, "filename,album\nTrack.wav,Imported upper\ntrack.wav,Imported lower");
        var imported = await Run(["metadata", "import", destination, "--input", input, "--fields", "Album", "--yes"]);
        Assert.True(imported.Code == 0, imported.Error);
        Assert.Equal("Imported upper", MetadataEditService.Read(upper).Album);
        Assert.Equal("Imported lower", MetadataEditService.Read(lower).Album);

        var copied = await Run(["metadata", "copy", lower, "--source", upper, "--fields", "Album", "--yes"]);
        Assert.True(copied.Code == 0, copied.Error);
        Assert.Equal("Imported upper", MetadataEditService.Read(lower).Album);

        Create(sources, "Source.wav", "Saffron Tides", "Transferred upper");
        Create(sources, "source.wav", "Winter Pines", "Transferred lower");
        var transferred = await Run(["metadata", "transfer", destination, "--source", sources, "--fields", "Album", "--yes"]);
        Assert.True(transferred.Code == 0, transferred.Error);
        Assert.Equal("Transferred upper", MetadataEditService.Read(upper).Album);
        Assert.Equal("Transferred lower", MetadataEditService.Read(lower).Album);
    }

    async Task<string> SeedCache()
    {
        string audio = Wave();
        var result = await Run(["scan", audio, "--json", "--fast", "--no-ai"]);
        Assert.True(result.Code == 0, result.Error);
        Assert.True(File.Exists(Cache));
        // Each row is the entry's JSON, Brotli-compressed behind a 4-byte little-endian length.
        using (var db = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={Cache};Pooling=False"))
        {
            db.Open();
            using var read = db.CreateCommand();
            read.CommandText = "SELECT key, data FROM entries";
            var rows = new List<(string Key, byte[] Data)>();
            using (var reader = read.ExecuteReader())
                while (reader.Read()) rows.Add((reader.GetString(0), (byte[])reader[1]));
            var (key, data) = Assert.Single(rows);
            byte[] json = new byte[System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(data)];
            Assert.True(BrotliDecoder.TryDecompress(data.AsSpan(4), json, out _));
            var entry = JsonNode.Parse(json)!;
            entry["Title"] = "cached-title-sentinel";
            byte[] edited = JsonSerializer.SerializeToUtf8Bytes(entry);
            byte[] blob = new byte[4 + BrotliEncoder.GetMaxCompressedLength(edited.Length)];
            System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(blob, edited.Length);
            Assert.True(BrotliEncoder.TryCompress(edited, blob.AsSpan(4), out int written));
            using var write = db.CreateCommand();
            write.CommandText = "UPDATE entries SET data = $data WHERE key = $key";
            write.Parameters.AddWithValue("$data", blob.AsSpan(0, 4 + written).ToArray());
            write.Parameters.AddWithValue("$key", key);
            Assert.Equal(1, write.ExecuteNonQuery());
        }
        return audio;
    }

    [Fact]
    public async Task OfflineIdentifyAndInvalidThemesFailBeforeDispatch()
    {
        var identify = await Run(["identify", Wave()]);
        Assert.Equal(1, identify.Code);
        Assert.Contains("disabled in Offline Mode", identify.Error);
        Assert.DoesNotContain("Fingerprinting", identify.Output);

        foreach (string[] args in new[] { new[] { "--theme", "--version" }, new[] { "--theme", "invalid", "--version" } })
        {
            var invalid = await Run(args);
            Assert.Equal(1, invalid.Code);
            Assert.Empty(invalid.Output);
            Assert.Contains("theme", invalid.Error);
        }
        await File.WriteAllTextAsync(Config, "--theme invalid");
        var saved = await Run(["scan", Path.Combine(_root, "missing.wav"), "--json"]);
        Assert.Equal(1, saved.Code);
        Assert.Empty(saved.Output);
        Assert.Contains("Unknown theme", saved.Error);
    }

    [Fact]
    public async Task WritableCommandsSkipArchivesAndReportPartialBatches()
    {
        string audio = Wave(), archive = Path.Combine(_root, "album.zip");
        using (var zip = ZipFile.Open(archive, ZipArchiveMode.Create))
            zip.CreateEntryFromFile(audio, "archived.wav");
        var original = await File.ReadAllBytesAsync(archive);
        foreach (string[] args in new[]
        {
            new[] { "rename", archive, "--yes" },
            new[] { "metadata", "set", archive, "--title", "New title" },
            new[] { "metadata", "enrich", archive, "--yes" },
        })
        {
            var rejected = await Run(args);
            Assert.Equal(1, rejected.Code);
            Assert.DoesNotContain("Extracted", rejected.Error);
            Assert.DoesNotContain("successfully", rejected.Output);
        }

        var partial = await Run(["metadata", "set", _root, "--title", "New title"]);
        Assert.Equal(2, partial.Code);
        Assert.Contains("archives are not writable targets", partial.Error);
        using (var tags = TagLib.File.Create(audio)) Assert.Equal("New title", tags.Tag.Title);
        Assert.Equal(original, await File.ReadAllBytesAsync(archive));

        var invalid = await Run(["metadata", "set", _root, "--year", "invalid"]);
        Assert.Equal(1, invalid.Code);
        Assert.DoesNotContain(" updated.", invalid.Output);
    }

    [Fact]
    public async Task CueFailOnMatchesBeforeFilteringInScanExportAndStreaming()
    {
        var wave = Wave();
        var cue = Path.ChangeExtension(wave, ".cue");
        await File.WriteAllTextAsync(cue, $"FILE \"{Path.GetFileName(wave)}\" WAVE\n  TRACK 01 AUDIO\n    INDEX 01 00:00:00");
        string[] flags = [cue, "--fail-on", "cue", "--filter", "name:unmatched", "--fast", "--no-ai"];
        foreach (string mode in new[] { "--json", "--jsonl" })
        {
            var result = await Run(["scan", .. flags, mode]);
            Assert.True(result.Code == 3, result.Error + result.Output);
        }
        var exported = await Run(["export", .. flags, "-o", Path.Combine(Settings, "report.csv")]);
        Assert.True(exported.Code == 3, exported.Error + exported.Output);
    }

    [Fact]
    public async Task CheckLogJsonContainsOneArrayIncludingInputErrors()
    {
        string tool = Path.Combine(Settings, OperatingSystem.IsWindows() ? "cambia.exe" : "cambia");
        if (OperatingSystem.IsWindows())
            File.Copy(Path.Combine(Environment.SystemDirectory, "where.exe"), tool);
        else
        {
            await File.WriteAllTextAsync(tool, "#!/bin/sh\nexit 0\n");
            File.SetUnixFileMode(tool, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        }
        string log = Path.Combine(_root, "unsupported.log");
        string emptyFolder = Directory.CreateDirectory(Path.Combine(_root, "no-logs")).FullName;
        await File.WriteAllTextAsync(log, "Unsupported rip log fixture");

        var result = await Run(["checklog", log, emptyFolder, "--json"]);
        Assert.True(result.Code == 0, result.Error);
        using var json = JsonDocument.Parse(result.Output);
        Assert.Equal(2, json.RootElement.GetArrayLength());
        Assert.Equal(log, json.RootElement[0].GetProperty("SourceFile").GetString());
        Assert.Equal(emptyFolder, json.RootElement[1].GetProperty("SourceFile").GetString());
        Assert.Contains("No rip log found", json.RootElement[1].GetProperty("Error").GetString());
    }

    [Fact]
    public async Task HumanOutputSanitizesTagsAndJsonRetainsThem()
    {
        string wave = Wave();
        const string title = "title\u001b[31m\u009b2J\nnext";
        using (var tags = TagLib.File.Create(wave))
        {
            tags.Tag.Title = title;
            tags.Save();
        }
        foreach (string[] args in new[] { new[] { "info", wave, "--fast", "--no-ai" }, new[] { "scan", wave, "--verbose", "--fast", "--no-ai" } })
        {
            var human = await Run(args);
            Assert.Equal(0, human.Code);
            Assert.DoesNotContain('\u001b', human.Output);
            Assert.DoesNotContain('\u009b', human.Output);
            Assert.Contains("title [31m 2J next", human.Output);
        }
        var machine = await Run(["scan", wave, "--json", "--fast", "--no-ai"]);
        using var json = JsonDocument.Parse(machine.Output);
        Assert.Equal(title, json.RootElement[0].GetProperty("title").GetString());
    }

    [Fact]
    public void TerminalCellsAndFailedStagedCopyPreserveBoundaries()
    {
        var frame = CliAssembly.GetType("AudioQualityChecker.CLI.TerminalFrame")!;
        object? RunFrame(string name, params object[] args) => frame.GetMethod(name, Any)!.Invoke(null, args);
        Assert.Equal(7, RunFrame("VisibleLength", "字e\u0301👩‍🎤🇧🇷"));
        Assert.Equal("字e\u0301…", RunFrame("Clip", "字e\u0301👩‍🎤", 4));
        Assert.Equal(3, RunFrame("RowsOccupied", new[] { "ab字字" }, 3));
        Assert.Equal("x y z", RunFrame("HumanText", "x\r\ny\u009dz"));

        string target = Path.Combine(_root, "portable-cli");
        File.WriteAllText(target, "working executable");
        Action<string> failCopy = temporary =>
        {
            File.WriteAllText(temporary, "incomplete");
            throw new IOException("copy failed");
        };
        Assert.IsType<IOException>(Assert.Throws<TargetInvocationException>(() =>
            Call("WriteCliArtifact", target, Array.Empty<string>(), failCopy, CancellationToken.None, true)).InnerException);
        Assert.Equal("working executable", File.ReadAllText(target));
        Assert.Empty(Directory.EnumerateFiles(_root, "*.aa-tmp-*"));
    }

    [Fact]
    public async Task FilesMoveMigratesOnlyCompletedFavorites()
    {
        string wave = Wave(), other = Path.Combine(_root, "conflict.wav");
        File.Copy(wave, other);
        string destination = Directory.CreateDirectory(Path.Combine(Settings, "moved")).FullName;
        File.Copy(other, Path.Combine(destination, Path.GetFileName(other)));
        string favorites = Path.Combine(Settings, "favorites.json");
        await File.WriteAllTextAsync(favorites, JsonSerializer.Serialize(new[]
        {
            new { FilePath = wave, Order = 1 }, new { FilePath = other, Order = 2 },
        }));
        var result = await Run(["files", "move", wave, other, "-o", destination, "--yes", "--json"]);
        Assert.Equal(2, result.Code);
        string moved = Path.Combine(destination, Path.GetFileName(wave));
        Assert.True(File.Exists(moved));
        Assert.True(File.Exists(other));
        using var json = JsonDocument.Parse(await File.ReadAllTextAsync(favorites));
        Assert.Equal(new[] { moved, other }, json.RootElement.EnumerateArray().Select(entry => entry.GetProperty("FilePath").GetString()));
    }

    [Fact]
    public async Task ReportExportCannotOverwriteTheOriginalCueSheet()
    {
        string audio = Wave();
        string cue = Path.Combine(_root, "album.cue");
        string report = Path.Combine(_root, "saved.json");
        await File.WriteAllTextAsync(cue, $"FILE \"{Path.GetFileName(audio)}\" WAVE\n  TRACK 01 AUDIO\n    INDEX 01 00:00:00\n");
        var scan = await Run(["scan", cue, "--fast", "--no-ai", "--json"]);
        Assert.True(scan.Code == 0, scan.Error + scan.Output);
        await File.WriteAllTextAsync(report, scan.Output);
        byte[] original = await File.ReadAllBytesAsync(cue);

        var export = await Run(["report", report, "-o", cue, "--format", "csv"]);

        Assert.Equal(original, await File.ReadAllBytesAsync(cue));
        Assert.NotEqual(0, export.Code);
    }

    [Fact]
    public async Task PartialMultiFileCueMoveIsRejectedWithoutChangingFiles()
    {
        string first = Wave(), second = Path.Combine(_root, "second.wav");
        File.Copy(first, second);
        string cue = Path.Combine(_root, "multi.cue");
        await File.WriteAllTextAsync(cue, $"FILE \"{Path.GetFileName(first)}\" WAVE\n  TRACK 01 AUDIO\n    INDEX 01 00:00:00\n"
            + $"FILE \"{Path.GetFileName(second)}\" WAVE\n  TRACK 02 AUDIO\n    INDEX 01 00:00:00\n");
        byte[] original = await File.ReadAllBytesAsync(cue);
        string destination = Path.Combine(_root, "partial-destination");

        var result = await Run(["files", "move", first, "-o", destination, "--yes"]);

        Assert.Equal(2, result.Code);
        Assert.True(File.Exists(first));
        Assert.True(File.Exists(second));
        Assert.False(File.Exists(Path.Combine(destination, Path.GetFileName(first))));
        Assert.Equal(original, await File.ReadAllBytesAsync(cue));
    }

    [Fact]
    public async Task MoveChecksEveryCueSheetThatReferencesAnAudioFile()
    {
        string first = Wave(), second = Path.Combine(_root, "second.wav");
        File.Copy(first, second);
        string single = Path.Combine(_root, "a-single.cue"), multi = Path.Combine(_root, "z-multi.cue");
        await File.WriteAllTextAsync(single, $"FILE \"{Path.GetFileName(first)}\" WAVE\n  TRACK 01 AUDIO\n    INDEX 01 00:00:00\n");
        await File.WriteAllTextAsync(multi, $"FILE \"{Path.GetFileName(first)}\" WAVE\n  TRACK 01 AUDIO\n    INDEX 01 00:00:00\n"
            + $"FILE \"{Path.GetFileName(second)}\" WAVE\n  TRACK 02 AUDIO\n    INDEX 01 00:00:00\n");
        string destination = Path.Combine(_root, "multi-sheet-destination");

        var result = await Run(["files", "move", first, "-o", destination, "--yes"]);

        Assert.Equal(2, result.Code);
        Assert.True(File.Exists(first));
        Assert.True(File.Exists(second));
        Assert.True(File.Exists(single) || File.Exists(Path.Combine(destination, Path.GetFileName(single))));
        Assert.True(File.Exists(multi));
        Assert.False(File.Exists(Path.Combine(destination, Path.GetFileName(first))));
    }

    [Fact]
    public async Task CompleteMultiFileCueMoveKeepsTheSheetWithItsAudio()
    {
        string first = Wave(), second = Path.Combine(_root, "second.wav");
        File.Copy(first, second);
        string cue = Path.Combine(_root, "multi.cue");
        await File.WriteAllTextAsync(cue, $"FILE \"{Path.GetFileName(first)}\" WAVE\n  TRACK 01 AUDIO\n    INDEX 01 00:00:00\n"
            + $"FILE \"{Path.GetFileName(second)}\" WAVE\n  TRACK 02 AUDIO\n    INDEX 01 00:00:00\n");
        string destination = Path.Combine(_root, "complete-destination");

        var result = await Run(["files", "move", first, second, "-o", destination, "--yes"]);

        Assert.True(result.Code == 0, result.Error + result.Output);
        Assert.True(File.Exists(Path.Combine(destination, Path.GetFileName(first))));
        Assert.True(File.Exists(Path.Combine(destination, Path.GetFileName(second))));
        Assert.True(File.Exists(Path.Combine(destination, Path.GetFileName(cue))));
        Assert.False(File.Exists(first));
        Assert.False(File.Exists(second));
        Assert.False(File.Exists(cue));
    }

    [Fact]
    public async Task RenameReportsAConflictWithoutDiscardingSuccessfulWork()
    {
        string first = Wave(), second = Path.Combine(_root, "02_source.wav");
        File.Copy(first, second);
        foreach (var (file, title) in new[] { (first, "First"), (second, "Second") })
        {
            using var tags = TagLib.File.Create(file);
            tags.Tag.Title = title;
            tags.Tag.Performers = ["Artist"];
            tags.Save();
        }
        string occupied = Path.Combine(_root, "Artist - Second.wav");
        File.Copy(second, occupied);
        var result = await Run(["rename", first, second, "--style", "ArtistTitle", "--rename-clean", "--include-review", "--yes"]);
        Assert.True(result.Code == 2, result.Error + result.Output);
        Assert.Contains("target exists", result.Error);
        Assert.True(File.Exists(Path.Combine(_root, "Artist - First.wav")));
        Assert.True(File.Exists(second));
        Assert.True(File.Exists(occupied));
    }

    [Fact]
    public async Task AlreadyCleanRenameIsASuccessfulNoOp()
    {
        string audio = Path.Combine(_root, "Artist - Clean.wav");
        File.Copy(Wave(), audio);
        using (var tags = TagLib.File.Create(audio))
        {
            tags.Tag.Title = "Clean";
            tags.Tag.Performers = ["Artist"];
            tags.Save();
        }

        var result = await Run(["rename", audio, "--style", "ArtistTitle", "--rename-clean", "--yes"]);

        Assert.True(result.Code == 0, result.Error + result.Output);
        Assert.True(File.Exists(audio));
    }

    [Fact]
    public async Task RenameReportsSourceDeletedAfterConfirmation()
    {
        string audio = Wave();
        using (var tags = TagLib.File.Create(audio))
        {
            tags.Tag.Title = "Deleted";
            tags.Tag.Performers = ["Artist"];
            tags.Save();
        }
        var start = new ProcessStartInfo("dotnet")
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true,
            RedirectStandardOutput = true, RedirectStandardError = true
        };
        start.ArgumentList.Add("exec");
        start.ArgumentList.Add("--runtimeconfig");
        start.ArgumentList.Add(Path.ChangeExtension(typeof(CliExperienceTests).Assembly.Location, ".runtimeconfig.json"));
        start.ArgumentList.Add("--depsfile");
        start.ArgumentList.Add(Path.ChangeExtension(typeof(CliExperienceTests).Assembly.Location, ".deps.json"));
        start.ArgumentList.Add(CliAssembly.Location);
        foreach (string arg in new[] { "--offline", "--no-update-check", "--no-color", "--no-banner", "--no-fun",
            "rename", audio, "--style", "ArtistTitle", "--rename-clean", "--include-review" }) start.ArgumentList.Add(arg);
        start.Environment["AUDIOAUDITOR_SETTINGS_DIR"] = Settings;
        start.Environment["PATH"] = Settings + Path.PathSeparator + start.Environment["PATH"];
        using var process = Process.Start(start)!;
        try
        {
            var errors = process.StandardError.ReadToEndAsync();
            var output = new System.Text.StringBuilder();
            var buffer = new char[256];
            bool deleted = false;
            while (!deleted)
            {
                int count = await process.StandardOutput.ReadAsync(buffer, 0, buffer.Length).WaitAsync(TimeSpan.FromSeconds(45));
                if (count == 0) throw new IOException("Rename ended before its confirmation prompt.");
                output.Append(buffer, 0, count);
                if (!output.ToString().Contains("Apply ", StringComparison.Ordinal)) continue;
                File.Delete(audio);
                deleted = true;
                await process.StandardInput.WriteLineAsync("y");
                process.StandardInput.Close();
            }
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(45));
            output.Append(await process.StandardOutput.ReadToEndAsync());
            string error = await errors;

            Assert.Equal(2, process.ExitCode);
            Assert.Contains("Failed", error);
            Assert.False(File.Exists(Path.Combine(_root, "Artist - Deleted.wav")));
        }
        finally { if (!process.HasExited) { process.Kill(true); await process.WaitForExitAsync(); } }
    }

    [Fact]
    public void HomeIsShortAndSearchStillFindsEveryToolAndAlias()
    {
        var home = ((IEnumerable)Call("MenuChoices", "", false)!).Cast<object>().ToArray();
        Assert.Equal(new[] { "Scan files or folders", "Open report", "Browse results", "Recent work", "Settings", "Help", "More tools", "Command prompt", "Exit" },
            home.Select(e => Property<string>(e, "Label")));
        Assert.True(((Array)Call("MenuChoices", "", true)!).Length > home.Length);
        foreach (string query in new[] { "analyze", "metadata", "convert", "cache", "whats-new" })
            Assert.NotEmpty(((Array)Call("MenuChoices", query, false)!).Cast<object>());
        Assert.True((bool)Call("SubmitMenuCommand", "exit ")!);
        Assert.True((bool)Call("SubmitMenuCommand", "report \"album.csv\"")!);
        Assert.False((bool)Call("SubmitMenuCommand", "report ")!);
        Assert.False((bool)Call("SubmitMenuCommand", "scan \"Music\"")!);
    }

    [Fact]
    public async Task SpectrogramFailsWhenEveryReportSourceIsUnavailable()
    {
        string audio = Wave();
        var scan = await Run(["scan", audio, "--fast", "--no-ai", "--json", "--no-cache"]);
        Assert.True(scan.Code == 0, scan.Error + scan.Output);
        string report = Path.Combine(_root, "missing.json");
        await File.WriteAllTextAsync(report, scan.Output.Replace(Path.GetFileName(audio), "missing.wav"));
        string output = Path.Combine(_root, "images");

        var ordinary = await Run(["spectrogram", "--from-report", report, "-o", output]);
        var strict = await Run(["spectrogram", "--from-report", report, "-o", output, "--strict"]);

        Assert.Equal(1, ordinary.Code);
        Assert.Equal(2, strict.Code);
    }

    [Theory]
    [InlineData("--cpu", "low")]
    [InlineData("--memory", "1024")]
    public async Task ResourceOptionsWorkBeforeAndAfterTheCommand(string option, string value)
    {
        string audio = Wave();
        var leading = await Run([option, value, "scan", audio, "--fast", "--no-ai", "--json", "--no-cache"]);
        Assert.True(leading.Code == 0, leading.Error + leading.Output);
        using (var document = JsonDocument.Parse(leading.Output)) Assert.Equal(1, document.RootElement.GetArrayLength());

        var trailing = await Run(["scan", audio, "--fast", "--no-ai", "--json", "--no-cache", option, value]);
        Assert.True(trailing.Code == 0, trailing.Error + trailing.Output);
        using (var document = JsonDocument.Parse(trailing.Output)) Assert.Equal(1, document.RootElement.GetArrayLength());
    }

    [Fact]
    public void CacheResolutionHonorsCommandSessionLaunchAndSavedPrecedence()
    {
        bool Resolve(string[] args, string[] saved, bool? session = null, bool? launch = null) =>
            (bool)Call("ResolveCachePolicy", args, saved, session, launch)!;
        Assert.True(Resolve([], []));
        Assert.False(Resolve([], ["--no-cache"]));
        Assert.True(Resolve(["--no-config"], ["--no-cache"]));
        Assert.False(Resolve(["--no-config"], ["--cache"], false));
        Assert.True(Resolve([], ["--no-cache"], null, true));
        Assert.False(Resolve([], ["--cache"], false, true));
        Assert.True(Resolve(["--cache", "scan", "music"], ["--no-cache"], false));
        Assert.True(Resolve(["scan", "music", "--cache"], ["--no-cache"], false));
        Assert.False(Resolve(["scan", "music", "--cache", "--no-cache"], ["--cache"]));
        Assert.True(Resolve(["--filter", "--no-cache"], []));
        Assert.True(Resolve([], ["# --no-cache", "--filter \"--no-cache\""]));
    }

    [Fact]
    public void CacheConfigMergePreservesUnrelatedFlagsCommentsAndQuotedValues()
    {
        string[] existing = ["# Keep this", "", "--cpu low --no-cache --filter \"folder:My Music\"", "--future value", "--cache"];
        var merged = (string[])Call("MergeCacheLines", existing, false)!;
        Assert.Equal(new[] { "# Keep this", "", "--cpu low --filter \"folder:My Music\"", "--future value", "--no-cache" }, merged);
        var everyday = (string[])Call("MergeEverydayLines", new[] { "--no-cache --no-ai" }, new[] { "--cache" })!;
        Assert.Equal(new[] { "--no-ai", "--cache" }, everyday);
    }

    [Theory]
    [InlineData(0, false, true)]
    [InlineData(0, true, true)]
    [InlineData(1, true, false)]
    [InlineData(9, true, false)]
    public void StartupNoticesDependOnGuidanceRatherThanApplicationVersion(int seen, bool established, bool expected)
    {
        string? notice = (string?)Call("CliStartupNotice", seen, established);
        Assert.Equal(expected, notice != null);
        if (expected) Assert.Contains(established ? "whats-new" : "Welcome", notice!);
    }

    [Fact]
    public void GuidancePersistsIndependentlyAndNeverDowngradesFutureRevisions()
    {
        string path = Path.Combine(Settings, "cli-guidance.json"), options = Path.Combine(Settings, "options.txt");
        File.WriteAllText(options, "WhatsNewRevisionSeen=2\nScanCacheEnabled=False\n");
        string before = File.ReadAllText(options);
        Assert.Equal(0, Call("ReadCliGuidanceRevision", path));
        File.WriteAllText(path, "{broken");
        Assert.Equal(0, Call("ReadCliGuidanceRevision", path));
        Call("MarkCliGuidanceSeen", path);
        Assert.Equal(1, Call("ReadCliGuidanceRevision", path));
        File.WriteAllText(path, "{\"RevisionSeen\":9}");
        Call("MarkCliGuidanceSeen", path);
        Assert.Equal(9, Call("ReadCliGuidanceRevision", path));
        Assert.Equal(before, File.ReadAllText(options));
        Assert.Throws<TargetInvocationException>(() => Call("MarkCliGuidanceSeen", Settings));
    }

    [Fact]
    public async Task DefaultsAreOnAndSavedChoicesNeverChangeGuiPreferences()
    {
        string options = Path.Combine(Settings, "options.txt");
        const string original = "ScanCacheEnabled=False\nScanCacheDefaultOnMigrated=True\n";
        File.WriteAllText(options, original);
        Assert.Contains("CLI scan cache: on", (await Run(["cache", "status"])).Output);
        Assert.Equal(0, (await Run(["cache", "off"])).Code);
        Assert.Contains("CLI scan cache: off", (await Run(["cache", "status"])).Output);
        Assert.Contains("CLI scan cache: on", (await Run(["cache", "status", "--no-config"])).Output);
        Assert.Equal(0, (await Run(["cache", "on"])).Code);
        Assert.Contains("CLI scan cache: on", (await Run(["cache", "status"])).Output);
        Assert.Equal(original, File.ReadAllText(options));
    }

    [Fact]
    public async Task DisabledCacheDoesNotReadOrOverwriteEntriesAndOverridesWorkInEitherPosition()
    {
        string audio = await SeedCache();
        byte[] before = File.ReadAllBytes(Cache);
        File.WriteAllText(Config, "--no-cache\n");
        foreach (string[] args in new[] {
            new[] { "--cache", "scan", audio, "--json", "--fast", "--no-ai" },
            new[] { "scan", audio, "--json", "--fast", "--no-ai", "--cache" } })
        {
            var enabled = await Run(args);
            Assert.True(enabled.Code == 0, enabled.Error);
            Assert.Contains("cached-title-sentinel", enabled.Output);
        }
        var disabled = await Run(["scan", audio, "--json", "--fast", "--no-ai"]);
        Assert.True(disabled.Code == 0, disabled.Error);
        Assert.DoesNotContain("cached-title-sentinel", disabled.Output);
        Assert.Equal(before, File.ReadAllBytes(Cache));
        Assert.False(File.Exists(Path.Combine(Settings, "cli-guidance.json")));
    }

    [Fact]
    public async Task OneCommandOverrideDoesNotLeakAtThePlainInteractivePrompt()
    {
        File.WriteAllText(Config, "--no-cache\n");
        var result = await Run([], "cache status --cache\ncache status\ncache on\ncache status --no-cache\ncache status\nexit\n");
        Assert.True(result.Code == 0, result.Error);
        var values = System.Text.RegularExpressions.Regex.Matches(result.Output, "CLI scan cache: (on|off)")
            .Select(m => m.Groups[1].Value);
        Assert.Equal(new[] { "on", "off", "off", "on" }, values);
        Assert.DoesNotContain("Welcome!", result.Output);
        Assert.False(File.Exists(Path.Combine(Settings, "cli-guidance.json")));
    }

    [Fact]
    public async Task CacheDisabledStreamingAndSpectrogramAnalysisLeaveNoCache()
    {
        string audio = Wave();
        var streamed = await Run(["scan", audio, "--jsonl", "--fast", "--no-ai", "--no-cache"]);
        Assert.True(streamed.Code == 0, streamed.Error);
        Assert.All(streamed.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries), line => Assert.NotNull(JsonNode.Parse(line)));
        Assert.False(File.Exists(Cache));
        var spectrogram = await Run(["spectrogram", audio, "--cutoff", "--dry-run", "--no-cache"]);
        Assert.True(spectrogram.Code == 0, spectrogram.Error);
        Assert.False(File.Exists(Cache));
    }

    [Fact]
    public async Task CacheDependentFiltersFailClearlyAndResumeStillUsesExplicitJournals()
    {
        string audio = Wave(), journal = Path.Combine(_root, "scan.jsonl");
        foreach (string[] args in new[] {
            new[] { "scan", audio, "--changed", "--no-cache" },
            new[] { "spectrogram", audio, "--scanned", "--dry-run", "--no-cache" },
            new[] { "spectrogram", audio, "--unscanned", "--dry-run", "--no-cache" } })
        {
            var invalid = await Run(args);
            Assert.NotEqual(0, invalid.Code); Assert.Contains("--cache", invalid.Error);
        }
        var initial = await Run(["scan", audio, "--checkpoint", journal, "--jsonl", "--fast", "--no-ai", "--no-cache"]);
        Assert.True(initial.Code == 0, initial.Error);
        Assert.True(File.Exists(journal)); Assert.False(File.Exists(Cache));
        var resumed = await Run(["scan", "--resume", journal, "--jsonl", "--no-cache"]);
        Assert.True(resumed.Code == 0, resumed.Error);
        Assert.Contains("\"reused\":1", resumed.Output.Replace(" ", ""));
        Assert.False(File.Exists(Cache));
    }

    [Fact]
    public async Task ZeroMatchScanReplacesThePreviousInteractiveSession()
    {
        string first = Path.Combine(_root, "first-session.wav"), second = Path.Combine(_root, "second-session.wav");
        File.Copy(Wave(), first); File.Copy(Wave(), second);
        string input = $"scan \"{first}\" --fast --no-ai --no-cache\n"
            + $"scan \"{second}\" --filter no-such-match --fast --no-ai --no-cache\nresults\nexit\n";
        var result = await Run([], input);
        Assert.True(result.Code == 0, result.Error);
        int occurrences = result.Output.Split("first-session.wav", StringSplitOptions.None).Length - 1;
        Assert.Equal(1, occurrences);
        Assert.Contains("No files matched --status or --filter", result.Output);
    }

    [Fact]
    public async Task OfflineStrictCosmicScanReturnsUnavailableEvidenceAndFailure()
    {
        var scan = await Run(["scan", Wave(), "--cosmic", "--strict", "--json", "--fast", "--no-ai", "--no-cache"]);
        Assert.Equal(2, scan.Code);
        Assert.Contains("disabled in Offline Mode", scan.Error);
        using var document = JsonDocument.Parse(scan.Output);
        var evidence = document.RootElement[0].GetProperty("aiEvidenceReport").GetProperty("evidence")
            .EnumerateArray().Single(item => item.GetProperty("detectorId").GetString() == "cosmic");
        Assert.Equal((int)AiEvidenceOutcome.Unavailable, evidence.GetProperty("outcome").GetInt32());
    }

    [Fact]
    public async Task ClearingRequiresConfirmationAndKeepsReportsCheckpointsAndPreferences()
    {
        await SeedCache();
        string report = Path.Combine(Settings, "report.csv"), checkpoint = Path.Combine(Settings, "scan.jsonl");
        File.WriteAllText(report, "report"); File.WriteAllText(checkpoint, "checkpoint");
        File.WriteAllText(Config, "--no-cache\n");
        var refused = await Run(["cache", "clear"]);
        Assert.NotEqual(0, refused.Code); Assert.Contains("shared with the GUI", refused.Error); Assert.True(File.Exists(Cache));
        var cleared = await Run(["cache", "clear", "--yes"]);
        Assert.True(cleared.Code == 0, cleared.Error);
        using (var db = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={Cache};Pooling=False"))
        {
            db.Open();
            using var count = db.CreateCommand();
            count.CommandText = "SELECT COUNT(*) FROM entries";
            Assert.Equal(0L, (long)count.ExecuteScalar()!);
        }
        Assert.True(File.Exists(report)); Assert.True(File.Exists(checkpoint)); Assert.Equal("--no-cache\n", File.ReadAllText(Config));
    }

    [Fact]
    public async Task OfflineGuideHelpAndCompletionExposeTheNewControls()
    {
        var guide = await Run(["whats-new"]);
        Assert.Equal(0, guide.Code); Assert.Empty(guide.Error);
        Assert.Contains("Your commands still work", guide.Output); Assert.Contains("cache on / cache off", guide.Output);
        Assert.DoesNotContain('\x1b', guide.Output);
        Assert.False(File.Exists(Path.Combine(Settings, "cli-guidance.json")));
        Assert.NotEqual(0, (await Run(["whats-new", "unexpected"])).Code);
        foreach (string shell in new[] { "powershell", "bash", "zsh" })
        {
            var result = await Run(["completion", shell]);
            Assert.Equal(0, result.Code); Assert.Contains("whats-new", result.Output); Assert.Contains("--no-cache", result.Output);
        }
        foreach (string command in new[] { "cache", "whats-new" })
            Assert.Equal(0, (await Run([command, "--help"])).Code);
    }
}
