using System.Buffers.Binary;
using AudioQualityChecker.Models;
using AudioQualityChecker.Services;
using AudioQualityChecker.Services.Analysis;
using NAudio.Wave;

namespace AudioAuditor.RegressionTests;

public sealed class AudioDefectTests
{
    private static float[] Tone(int rate = 48000, int seconds = 1) => Enumerable.Range(0, rate * seconds)
        .Select(i => (float)(.3 * Math.Sin(i * 2 * Math.PI * 440 / rate) * Math.Min(1, Math.Min(i, rate * seconds - 1 - i) / (rate * .02)))).ToArray();

    private static AudioDefectResult Detect(float[] pcm, int rate = 48000, int channels = 1, int block = 4096,
        AudioDefectSensitivity sensitivity = AudioDefectSensitivity.Conservative)
    {
        var detector = new AudioDefectContributor(rate, channels, sensitivity);
        for (int pos = 0; pos < pcm.Length; pos += block * channels)
        {
            var input = pcm.Skip(pos).Take(block * channels).ToArray();
            detector.ProcessBlock(input, [], input.Length / channels, channels);
        }
        return detector.Finish();
    }

    [Theory]
    [InlineData(44100)][InlineData(48000)][InlineData(96000)]
    public void CleanToneSilenceAndFadesHaveNoFindings(int rate)
    {
        Assert.Equal(AudioDefectStatus.NoSuspectedDefects, Detect(Tone(rate), rate).Status);
        Assert.Empty(Detect(new float[rate], rate).Findings);
    }

    [Fact]
    public void IsolatedImpulseIsLocatedAcrossBlockBoundaries()
    {
        var pcm = Tone(); pcm[24575] = .95f;
        var a = Detect(pcm); var b = Detect(pcm, block: 17);
        Assert.Contains(a.Findings, f => f.Kind == AudioDefectKind.ClickPop && Math.Abs(f.StartSeconds - 24575 / 48000.0) < .001);
        Assert.Equal(a.Findings.Select(f => (f.Kind, f.StartSeconds, f.EndSeconds)), b.Findings.Select(f => (f.Kind, f.StartSeconds, f.EndSeconds)));
    }

    [Fact]
    public void DropoutNeedsActiveContextOnBothSides()
    {
        var pcm = Tone(); Array.Clear(pcm, 24575, 240);
        Assert.Contains(Detect(pcm).Findings, f => f.Kind == AudioDefectKind.Dropout);
        Array.Clear(pcm, 24575, pcm.Length - 24575);
        Assert.DoesNotContain(Detect(pcm).Findings, f => f.Kind == AudioDefectKind.Dropout);
    }

    [Fact]
    public void StuckSamplesAreSeparateFromClipping()
    {
        var pcm = Tone(); Array.Fill(pcm, .65f, 24575, 240);
        Assert.Contains(Detect(pcm).Findings, f => f.Kind == AudioDefectKind.StuckSamples);
        Array.Fill(pcm, 1f, 24575, 240);
        Assert.DoesNotContain(Detect(pcm).Findings, f => f.Kind == AudioDefectKind.StuckSamples);
    }

    [Fact]
    public void ExactBrokenBufferRepeatIsFound()
    {
        var pcm = Tone();
        var block = Enumerable.Range(0, 256).Select(i => (float)(-.3 + .6 * i / 255)).ToArray();
        for (int repeat = 0; repeat < 8; repeat++) Array.Copy(block, 0, pcm, 24000 + repeat * block.Length, block.Length);
        Assert.Contains(Detect(pcm).Findings, f => f.Kind == AudioDefectKind.RepeatedAudio);
    }

    [Fact]
    public void ChannelSpecificImpulseDoesNotCancelInOppositePolarityStereo()
    {
        var tone = Tone(); var pcm = new float[tone.Length * 2];
        for (int i = 0; i < tone.Length; i++) { pcm[i * 2] = tone[i]; pcm[i * 2 + 1] = -tone[i]; }
        pcm[24000 * 2 + 1] = .95f;
        Assert.Contains(Detect(pcm, channels: 2).Findings, f => f.Kind == AudioDefectKind.ClickPop && f.Channels.SequenceEqual(new[] { 2 }));
    }

    [Fact]
    public void AbruptFileEdgesAreMarkedAndCueBoundariesAreNot()
    {
        var pcm = Tone(); pcm[0] = pcm[^1] = .5f;
        var result = Detect(pcm);
        Assert.Equal(2, result.Findings.Count(f => f.AtFileBoundary));
        Assert.DoesNotContain(AudioDefectScanner.ForCue(result, .1, .9).Findings, f => f.AtFileBoundary);
        Assert.Equal(2, AudioDefectScanner.ForCue(result, 0, 1).Findings.Count(f => f.AtFileBoundary));
    }

    [Fact]
    public void EventLimitDoesNotStopCoverageOrCounts()
    {
        var pcm = new float[48000 * 24];
        int expected = 0;
        for (int i = 480; i < pcm.Length - 480; i += 961) { pcm[i] = .6f + (i % 7) * .03f; expected++; }
        var result = Detect(pcm);
        Assert.Equal(24, result.CoverageSeconds);
        Assert.Equal(1000, result.Findings.Length);
        Assert.True(result.OmittedEvents > 0);
        Assert.True(result.Counts.Values.Sum() > 1000);
        Assert.Equal(expected, result.Counts.Values.Sum());
        Assert.Equal(expected - result.Findings.Length, result.OmittedEvents);
    }

    [Fact]
    public void NonFiniteAndEmptyAudioCannotPass()
    {
        var pcm = Tone(); pcm[100] = float.NaN;
        Assert.Equal(AudioDefectStatus.Incomplete, Detect(pcm).Status);
        Assert.Equal(AudioDefectStatus.Incomplete, Detect([]).Status);
    }

    [Fact]
    public void CueProjectionKeepsOverlappingDefectsAndNeverPassesUncoveredTracks()
    {
        var result = new AudioDefectResult { Status = AudioDefectStatus.SuspectedDefects, CoverageSeconds = 2,
            Findings = [new() { Kind = AudioDefectKind.Dropout, StartSeconds = .15, EndSeconds = .25, Channels = [1] }],
            Counts = new() { [AudioDefectKind.Dropout] = 1 } };
        var track = AudioDefectScanner.ForCue(result, .2, .4);
        Assert.Single(track.Findings); Assert.Equal(0, track.Findings[0].StartSeconds);
        Assert.InRange(track.Findings[0].EndSeconds, .04999, .05001);
        Assert.Equal(AudioDefectStatus.Incomplete, AudioDefectScanner.ForCue(result, 3, 4).Status);
        var partial = AudioDefectScanner.ForCue(result, 1, 3);
        Assert.Equal(AudioDefectStatus.Incomplete, partial.Status);
        Assert.Equal(1, partial.CoverageSeconds);
        Assert.Contains("exceeds the decoded coverage", partial.Details);
    }

    [Theory]
    [InlineData(".wav")]
    [InlineData(".wave")]
    [InlineData(".bwf")]
    [InlineData(".rf64")]
    public void TruncatedWaveAliasesNeverPassOrInventFileEdges(string extension)
    {
        const int rate = 48000;
        string path = Path.Combine(Path.GetTempPath(), "aa-defects-truncated-" + Guid.NewGuid() + extension);
        try
        {
            var pcm = Tone(rate, 3); pcm[rate - 1] = .9f;
            using (var writer = new WaveFileWriter(path, new WaveFormat(rate, 16, 1))) writer.WriteSamples(pcm, 0, pcm.Length);
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.Read)) stream.SetLength(44 + rate * 2);
            var settings = new AnalysisSettingsSnapshot { EnableAudioDefects = true };
            var integrated = AudioAnalyzer.AnalyzeFile(path, settings).AudioDefects!;
            var standalone = AudioDefectScanner.Scan(new AudioFileInfo { FilePath = path, FileName = Path.GetFileName(path) });
            Assert.Equal(AudioDefectStatus.Incomplete, integrated.Status);
            Assert.Equal(AudioDefectStatus.Incomplete, standalone.Status);
            Assert.DoesNotContain(integrated.Findings, finding => finding.AtFileBoundary);
            Assert.DoesNotContain(standalone.Findings, finding => finding.AtFileBoundary);
            Assert.Contains("declared duration", integrated.Details);
            Assert.Contains("declared duration", standalone.Details);
        }
        finally { File.Delete(path); }
    }

    [Theory]
    [InlineData(".flac")]
    [InlineData(".fla")]
    public void TruncatedCompatibilityFlacAliasesNeverPassOrInventFileEdges(string extension)
    {
        string path = Path.Combine(Path.GetTempPath(), "aa-defects-truncated-32bit-" + Guid.NewGuid() + extension);
        try
        {
            File.WriteAllBytes(path, Flac32(declaredFrames: 4800, retainedFrames: 2560));
            var settings = new AnalysisSettingsSnapshot { EnableAudioDefects = true };
            var integrated = AudioAnalyzer.AnalyzeFile(path, settings).AudioDefects!;
            var standalone = AudioDefectScanner.Scan(new AudioFileInfo { FilePath = path, FileName = Path.GetFileName(path) });
            Assert.Equal(AudioDefectStatus.Incomplete, integrated.Status);
            Assert.Equal(AudioDefectStatus.Incomplete, standalone.Status);
            Assert.DoesNotContain(integrated.Findings, finding => finding.AtFileBoundary);
            Assert.DoesNotContain(standalone.Findings, finding => finding.AtFileBoundary);
            Assert.Contains("declared duration", integrated.Details);
            Assert.Contains("declared duration", standalone.Details);
        }
        finally { File.Delete(path); }
    }

    private static byte[] Flac32(int declaredFrames, int retainedFrames)
    {
        using var result = new MemoryStream();
        result.Write("fLaC"u8); result.Write([128, 0, 0, 34]);
        byte[] info = new byte[34];
        BinaryPrimitives.WriteUInt16BigEndian(info, 256); BinaryPrimitives.WriteUInt16BigEndian(info.AsSpan(2), 256);
        BinaryPrimitives.WriteUInt64BigEndian(info.AsSpan(10), (48000UL << 44) | (31UL << 36) | (uint)declaredFrames);
        result.Write(info);
        Span<byte> pcm = stackalloc byte[4];
        for (int start = 0, index = 0; start < retainedFrames; start += 256, index++)
        {
            using var frame = new MemoryStream();
            int count = Math.Min(256, retainedFrames - start);
            frame.Write([255, 248, 96, 8, (byte)index, (byte)(count - 1)]);
            frame.WriteByte((byte)FlacCrc(frame.ToArray(), 8, 7));
            frame.WriteByte(0);
            int sample = start + count == retainedFrames ? 1_500_000_000 : index * 123456789 - 500_000_000;
            BinaryPrimitives.WriteInt32BigEndian(pcm, sample); frame.Write(pcm);
            int crc = FlacCrc(frame.ToArray(), 16, 0x8005);
            frame.WriteByte((byte)(crc >> 8)); frame.WriteByte((byte)crc);
            frame.Position = 0; frame.CopyTo(result);
        }
        return result.ToArray();
    }

    private static int FlacCrc(IEnumerable<byte> bytes, int bits, int polynomial)
    {
        int value = 0, mask = (1 << bits) - 1;
        foreach (byte b in bytes)
        {
            value ^= b << (bits - 8);
            for (int i = 0; i < 8; i++) value = ((value & (1 << (bits - 1))) != 0 ? (value << 1) ^ polynomial : value << 1) & mask;
        }
        return value;
    }

    [Fact]
    public void CancellationPropagates()
    {
        using var cts = new CancellationTokenSource(); cts.Cancel();
        var detector = new AudioDefectContributor(48000, 1, AudioDefectSensitivity.Conservative, cts.Token);
        Assert.Throws<OperationCanceledException>(() => detector.ProcessBlock(new float[16], [], 16, 1));
    }

    [Fact]
    public void PercussionLikeAttacksAndHighFrequencyTonesAreNegativeControls()
    {
        const int rate = 48000;
        var pcm = new float[rate * 2];
        for (int i = 0; i < pcm.Length; i++)
        {
            double time = i / (double)rate, strike = time % .25;
            pcm[i] = (float)(.7 * Math.Sin(2 * Math.PI * 150 * time) * Math.Min(1, strike / .002) * Math.Exp(-strike * 35));
        }
        Assert.Empty(Detect(pcm).Findings);
        var high = Enumerable.Range(0, rate).Select(i => (float)(.4 * Math.Sin(2 * Math.PI * 15000 * i / rate)
            * Math.Min(1, Math.Min(i, rate - 1 - i) / (rate * .02)))).ToArray();
        Assert.Empty(Detect(high).Findings);
    }

    [Fact]
    public void SensitivePresetIncludesWeakerImpulses()
    {
        var pcm = new float[48000]; pcm[24000] = .09f;
        Assert.Empty(Detect(pcm).Findings);
        Assert.Contains(Detect(pcm, sensitivity: AudioDefectSensitivity.Sensitive).Findings, f => f.Kind == AudioDefectKind.ClickPop);
    }

    [Fact]
    public void LongStreamsUseBoundedDetectorStorage()
    {
        var buffer = Enumerable.Range(0, 4096).Select(i => (float)(.3 * Math.Sin(2 * Math.PI * i / 128))).ToArray();
        var warm = new AudioDefectContributor(48000, 1, AudioDefectSensitivity.Conservative);
        warm.ProcessBlock(buffer, [], buffer.Length, 1);
        long allocated = GC.GetAllocatedBytesForCurrentThread();
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var detector = new AudioDefectContributor(48000, 1, AudioDefectSensitivity.Conservative);
        for (int block = 0; block < 1407; block++) detector.ProcessBlock(buffer, [], buffer.Length, 1);
        var result = detector.Finish();
        allocated = GC.GetAllocatedBytesForCurrentThread() - allocated;
        Assert.Empty(result.Findings);
        Assert.True(result.CoverageSeconds > 120);
        Assert.InRange(allocated, 0, 2_000_000);
        Console.WriteLine($"120-second mono detector: {watch.Elapsed.TotalMilliseconds:F0} ms; {allocated} allocated bytes.");
    }

    [Fact]
    public void SequentialAndCompatibilityPathsPublishTheSameDefectTimes()
    {
        string path = Path.Combine(Path.GetTempPath(), "aa-defects-paths-" + Guid.NewGuid() + ".wav");
        bool? previous = SequentialFileAnalysis.Enabled.Value;
        try
        {
            var pcm = Tone(seconds: 3); pcm[24575] = .95f; Array.Clear(pcm, 72575, 240);
            using (var writer = new WaveFileWriter(path, new WaveFormat(48000, 16, 1))) writer.WriteSamples(pcm, 0, pcm.Length);
            var settings = new AnalysisSettingsSnapshot { EnableAudioDefects = true, EnableLufs = true };
            SequentialFileAnalysis.Enabled.Value = true;
            var a = AudioAnalyzer.AnalyzeFile(path, settings);
            SequentialFileAnalysis.Enabled.Value = false;
            var b = AudioAnalyzer.AnalyzeFile(path, settings);
            Assert.Equal(a.AudioDefects!.Findings.Select(f => (f.Kind, f.StartSeconds, f.EndSeconds)), b.AudioDefects!.Findings.Select(f => (f.Kind, f.StartSeconds, f.EndSeconds)));
            Assert.Equal(a.AudioDefects.CoverageSeconds, b.AudioDefects.CoverageSeconds);
            Assert.Equal(a.IntegratedLufs, b.IntegratedLufs);
        }
        finally { SequentialFileAnalysis.Enabled.Value = previous; File.Delete(path); }
    }

    [Fact]
    public void ReportRoundtripCopiesFindingsAndRejectsInvalidTimes()
    {
        var pcm = Tone(); pcm[24000] = .95f;
        var row = new AudioFileInfo { AudioDefects = Detect(pcm) };
        var copy = row.CreateReportCopy();
        Assert.NotSame(row.AudioDefects!.Findings[0].Channels, copy.AudioDefects!.Findings[0].Channels);
        var saved = ReportSnapshotStore.Serialize(new[] { row });
        Assert.Equal(row.AudioDefects.Findings.Length, ReportSnapshotStore.Deserialize(saved)[0].AudioDefects!.Findings.Length);
        row.AudioDefects = row.AudioDefects with { CoverageSeconds = double.NaN };
        Assert.Throws<InvalidDataException>(() => ReportSnapshotStore.Deserialize(ReportSnapshotStore.Serialize(new[] { row })));
    }

    [Fact]
    public void StandaloneAndIntegratedScanningAgreeAndInvalidateChangedSources()
    {
        string path = Path.Combine(Path.GetTempPath(), "aa-defects-" + Guid.NewGuid() + ".wav");
        try
        {
            var pcm = Tone(); pcm[24575] = .95f;
            using (var writer = new WaveFileWriter(path, WaveFormat.CreateIeeeFloatWaveFormat(48000, 1))) writer.WriteSamples(pcm, 0, pcm.Length);
            var settings = new AnalysisSettingsSnapshot { EnableAudioDefects = true };
            var integrated = AudioAnalyzer.AnalyzeFile(path, settings);
            var standalone = AudioDefectScanner.Scan(integrated);
            Assert.NotNull(integrated.AudioDefects);
            Assert.Equal(integrated.AudioDefects.Findings.Select(f => (f.Kind, f.StartSeconds)), standalone.Findings.Select(f => (f.Kind, f.StartSeconds)));
            Assert.True(AudioDefectScanner.IsCurrent(integrated));
            var waveform = AudioDefectScanner.ReadWaveform(integrated);
            Assert.InRange(waveform.Minimum.Length, 1, 16384);
            Assert.Equal(1, waveform.DurationSeconds);
            File.SetLastWriteTimeUtc(path, File.GetLastWriteTimeUtc(path).AddSeconds(2));
            Assert.False(AudioDefectScanner.IsCurrent(integrated));
            Assert.NotEqual(settings.CacheFingerprint, (settings with { AudioDefectSensitivity = AudioDefectSensitivity.Sensitive }).CacheFingerprint);
        }
        finally { File.Delete(path); }
    }
}
