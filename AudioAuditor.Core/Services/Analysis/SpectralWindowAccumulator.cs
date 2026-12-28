using AudioQualityChecker.Abstractions;
using AudioQualityChecker.Models;
using static AudioQualityChecker.Services.AudioAnalyzer;

namespace AudioQualityChecker.Services.Analysis;

internal sealed class SpectralWindowAccumulator
{
    private readonly IAnalysisSettings settings;
    private readonly int sampleRate, channels;
    private const int spectrumSize = FftSize / 2;
    private readonly double[] avgSpectrum = new double[spectrumSize];
    private readonly double[] real = new double[FftSize], imag = new double[FftSize], segmentMax = new double[spectrumSize];
    private readonly double[] magnitude = new double[spectrumSize];
    private readonly double[] window = SpectralHann;
    private long clippingSamples, totalSamplesRead, stereoSamples;
    private int validSegments;
    private int edgeWindows;
    private const int EdgeHz = 20000, GuardHz = 200;
    private const float QuietPeak = 1f / 32; // About -30 dBFS, independent of clipping reporting.
    private float maxAbsSample;
    private const int PeakHistBins = 1000;
    private const float PeakHistMin = 0.5f, PeakHistScale = PeakHistBins / (1.0f - PeakHistMin);
    private readonly int[]? peakHistogram;
    private readonly bool trackStereo;
    private double corrLR, corrLL, corrRR;
    internal SpectralWindowAccumulator(int rate, int channelCount, IAnalysisSettings snapshot)
    {
        sampleRate = rate;
        channels = channelCount;
        settings = snapshot;
        peakHistogram = settings.EnableClippingDetection ? new int[PeakHistBins] : null;
        trackStereo = channels == 2 && settings.EnableFakeStereoDetection;
    }

    internal void Process(float[] readBuf)
    {
        for (int i = 0; i < FftSize; i++)
        {
            for (int ch = 0; ch < channels; ch++)
            {
                float sample = readBuf[i * channels + ch];
                float absSample = Math.Abs(sample);
                if (settings.EnableClippingDetection)
                {
                    if (absSample >= ClippingThreshold)
                        clippingSamples++;
                    if (absSample >= PeakHistMin && absSample < 1.0f)
                    {
                        int bin = (int)((absSample - PeakHistMin) * PeakHistScale);
                        if (bin >= PeakHistBins)
                            bin = PeakHistBins - 1;
                        peakHistogram![bin]++;
                    }
                }

                if (absSample > maxAbsSample)
                    maxAbsSample = absSample;
                totalSamplesRead++;
            }

            if (trackStereo)
            {
                float left = readBuf[i * 2];
                float right = readBuf[i * 2 + 1];
                corrLR += (double)left * right;
                corrLL += (double)left * left;
                corrRR += (double)right * right;
                stereoSamples++;
            }
        }

        // Transform each channel separately and keep the strongest bin across them,
        // rather than folding the channels down to (L+R)/2 first. A mono sum cancels
        // anti-correlated content, which can carve a hole in the spectrum that exists in
        // neither channel — and a hole above ~20 kHz is exactly what now reads as an
        // encoder lowpass. Taking the per-bin max means a frequency counts as present if
        // any channel has it, so stereo phase can no longer manufacture a fake verdict.
        Array.Clear(segmentMax, 0, spectrumSize);
        for (int ch = 0; ch < channels; ch++)
        {
            for (int i = 0; i < FftSize; i++)
            {
                real[i] = readBuf[i * channels + ch] * window[i];
                imag[i] = 0.0;
            }

            AnalysisFft4096(real, imag);
            BpmMagnitudes(real, imag, magnitude);
            for (int i = 0; i < spectrumSize; i++)
                if (magnitude[i] > segmentMax[i])
                    segmentMax[i] = magnitude[i];
        }

        for (int i = 0; i < spectrumSize; i++)
            avgSpectrum[i] += segmentMax[i];
        if (sampleRate is 88200 or 96000 && maxAbsSample <= QuietPeak && HasPersistentEdgeSample(segmentMax, sampleRate))
            edgeWindows++;
        validSegments++;
    }

    // Compare narrow bands on either side of the bandwidth allowance before averaging.
    // A transient or a long fade must not establish a persistent edge.
    private static bool HasPersistentEdgeSample(double[] bins, int rate)
    {
        int center = (int)Math.Round((double)EdgeHz * FftSize / rate);
        int width = GuardHz * FftSize / rate;
        double below = 0, above = 0;
        for (int i = 0; i < width; i++)
        {
            below += bins[center - 2 * width + i];
            above += bins[center + width + i];
        }
        return above > 0 && below >= 10 * above; // 20 dB magnitude difference.
    }

    internal void Complete(AudioFileInfo info)
    {
        if (validSegments == 0)
        {
            info.Status = AudioStatus.Unknown;
            info.ErrorMessage = "No valid audio segments";
            return;
        }

        for (int i = 0; i < spectrumSize; i++)
            avgSpectrum[i] /= validSegments;
        if (totalSamplesRead > 0 && settings.EnableClippingDetection)
        {
            info.ClippingNotChecked = false;
            info.ClippingSamples = clippingSamples;
            info.ClippingPercentage = (double)clippingSamples / totalSamplesRead * 100.0;
            info.HasClipping = info.ClippingPercentage > 0.01;
            info.MaxSampleLevel = maxAbsSample;
            info.MaxSampleLevelDb = maxAbsSample > 1e-10 ? 20.0 * Math.Log10(maxAbsSample) : -200;
            if (!info.HasClipping && maxAbsSample > 0.5f && maxAbsSample < ClippingThreshold)
            {
                float scaledThreshold = maxAbsSample * 0.9999f;
                int scaledBin = Math.Max(0, (int)((scaledThreshold - PeakHistMin) * PeakHistScale));
                if (scaledBin < PeakHistBins)
                {
                    long scaledClipSamples = 0;
                    for (int b = scaledBin; b < PeakHistBins; b++)
                        scaledClipSamples += peakHistogram![b];
                    if (totalSamplesRead > 0)
                    {
                        double pct = (double)scaledClipSamples / totalSamplesRead * 100.0;
                        if (pct > 0.01)
                        {
                            info.HasScaledClipping = true;
                            info.ScaledClippingPercentage = pct;
                        }
                    }
                }
            }
        }

        int rawCutoff = MeasureCutoff(avgSpectrum, sampleRate, out double wallDropDb, out var relativeDb);
        info.EffectiveFrequency = rawCutoff;
        info.CutoffDropDb = wallDropDb;
        info.AnalysisSampleRate = sampleRate;
        bool reportResolution = settings.EnableBitDepthAnalysis && sampleRate > 48000;
        bool review = validSegments == AnalysisSegments && edgeWindows * 10 >= validSegments * 9
            && maxAbsSample <= QuietPeak && CanReviewQuietEdge(info.BitsPerSample, sampleRate, rawCutoff, wallDropDb);
        int wall = 0;
        double drop = 0;
        if ((reportResolution || review) && relativeDb != null)
            wall = FindSpectralWall(relativeDb, (double)sampleRate / FftSize, spectrumSize, out drop);
        info.QuietEdge = review && Math.Abs(wall - EdgeHz) <= GuardHz
            ? new AudioFileInfo.QuietEdgeEvidence(wall, drop, edgeWindows) : null;
        if (reportResolution)
        {
            var evidence = info.Resolution ?? new ResolutionEvidence { DeclaredBits = info.BitsPerSample };
            evidence.SpectralWallHz = wall;
            evidence.SpectralWallDropDb = drop;
            info.Resolution = evidence;
        }
        if (settings.EnableFakeStereoDetection) info.FakeStereoNotChecked = false;
        if (settings.EnableFakeStereoDetection && trackStereo && stereoSamples > 0 && corrLL > 0 && corrRR > 0)
        {
            double denom = Math.Sqrt(corrLL * corrRR);
            double correlation = denom > 1e-10 ? corrLR / denom : 0;
            info.StereoCorrelation = Math.Round(correlation, 4);
            if (correlation >= 0.9999)
            {
                info.IsFakeStereo = true;
                info.FakeStereoType = "Mono Duplicate";
            }
            else if (correlation >= 0.995)
            {
                info.IsFakeStereo = true;
                info.FakeStereoType = "Near-Mono";
            }
        }

        bool isLossless = IsLosslessFile(info);
        string codec = CodecFamily(info);
        bool fullBand = isLossless && IsFullBandLossless(info.EffectiveFrequency, info.CutoffDropDb, sampleRate);
        int estimated = EstimateBitrateFromCutoff(info.EffectiveFrequency, sampleRate, fullBand, codec);
        if (isLossless)
        {
            int cutoff = info.EffectiveFrequency;
            if (fullBand)
            {
                if ((info.Extension is ".mka" or ".webm") && info.ReportedBitrate > 0)
                    info.ActualBitrate = info.ReportedBitrate;
                else if (info.DurationSeconds > 0 && info.FileSizeBytes > 0)
                    info.ActualBitrate = (int)(info.FileSizeBytes * 8.0 / info.DurationSeconds / 1000.0);
                else
                {
                    int bitsPerSample = info.BitsPerSample > 0 ? info.BitsPerSample : 16;
                    int ch = info.Channels > 0 ? info.Channels : 2;
                    info.ActualBitrate = sampleRate * bitsPerSample * ch / 1000;
                }
            }
            else if (cutoff <= 0 || estimated <= 32)
            {
                if ((info.Extension is ".mka" or ".webm") && info.ReportedBitrate > 0)
                    info.ActualBitrate = info.ReportedBitrate;
                else if (info.DurationSeconds > 0 && info.FileSizeBytes > 0)
                    info.ActualBitrate = (int)(info.FileSizeBytes * 8.0 / info.DurationSeconds / 1000.0);
                else
                {
                    int bitsPerSample = info.BitsPerSample > 0 ? info.BitsPerSample : 16;
                    int ch = info.Channels > 0 ? info.Channels : 2;
                    info.ActualBitrate = sampleRate * bitsPerSample * ch / 1000;
                }
            }
            else
            {
                info.ActualBitrate = estimated;
            }
        }
        else
        {
            info.EstimatedSourceBitrate = estimated;
            if (info.ReportedBitrate > 0)
            {
                double ratio = (double)estimated / info.ReportedBitrate;
                if (ratio >= 0.70 && ratio <= 1.30)
                {
                    info.ActualBitrate = info.ReportedBitrate;
                }
                else if (estimated < info.ReportedBitrate)
                {
                    int trustCutoffLimit;
                    if (estimated <= 64)
                        trustCutoffLimit = 11000;
                    else if (estimated <= 96)
                        trustCutoffLimit = 12500;
                    else
                        trustCutoffLimit = 14000;
                    if (info.EffectiveFrequency < trustCutoffLimit)
                        info.ActualBitrate = estimated;
                    else
                        info.ActualBitrate = info.ReportedBitrate;
                }
                else
                {
                    info.ActualBitrate = info.ReportedBitrate;
                }
            }
            // The cutoff says nothing reliable about AC-3 or DTS, so give their real average instead.
            else if (info.DurationSeconds > 0 && info.FileSizeBytes > 0 && IsUncalibratedLossy(info))
            {
                info.ReportedBitrate = info.ActualBitrate = (int)Math.Round(info.FileSizeBytes * 8.0 / info.DurationSeconds / 1000.0);
            }
            else
            {
                info.ActualBitrate = estimated;
            }
        }
    }
}
