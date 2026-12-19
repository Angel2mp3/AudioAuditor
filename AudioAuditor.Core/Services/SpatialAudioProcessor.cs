using System;
using NAudio.Wave;

namespace AudioQualityChecker.Services
{
    /// <summary>
    /// Headphone crossfeed. Speakers let each ear hear both channels, the far one slightly later and
    /// duller; headphones don't, which is why hard-panned mixes sound fatiguing and "inside the head".
    /// This feeds a delayed, low-passed copy of each channel into the other ear (Bauer / BS2B style).
    ///
    /// Only the low end is shared: the cutoff is ~700 Hz, as for a head's shadow, so treble stays
    /// untouched and the sound isn't colored. In-phase low frequencies keep unity gain, and treble
    /// passes through unchanged; only the low-frequency difference between the channels is narrowed.
    /// Nothing is clipped or compressed below full scale.
    /// </summary>
    public class SpatialAudioProcessor : ISampleProvider
    {
        /// <summary>Crossfeed levels, in dB below the direct channel, for strengths 0 (Light), 1 (Medium), 2 (Strong).</summary>
        private static readonly double[] FeedDb = { 9.5, 6.0, 4.5 };

        private const double CutoffHz = 700.0;
        private const double InterauralDelaySeconds = 0.00025;
        private const double RampSeconds = 0.02;

        private readonly ISampleProvider _source;
        private volatile bool _enabled;

        private readonly float[] _delayL;
        private readonly float[] _delayR;
        private int _delayPos;
        private readonly float _lpCoeff;
        private readonly float _rampStep;

        // Own-channel and opposite-channel low-pass states.
        private float _selfL, _selfR, _farL, _farR;

        private volatile float _feed;
        private volatile float _direct;
        private int _strength;

        private float _mix;        // 0 = dry, 1 = fully processed; moves by _rampStep per frame
        private bool _wasActive;

        public SpatialAudioProcessor(ISampleProvider source)
        {
            _source = source;
            int sampleRate = source.WaveFormat.SampleRate;

            // The delay line holds exactly the delay, so the slot about to be overwritten is the oldest sample.
            int delaySamples = Math.Max(1, (int)Math.Round(sampleRate * InterauralDelaySeconds));
            _delayL = new float[delaySamples];
            _delayR = new float[delaySamples];

            double rc = 1.0 / (2.0 * Math.PI * CutoffHz);
            double dt = 1.0 / sampleRate;
            _lpCoeff = (float)(dt / (rc + dt));
            _rampStep = (float)(1.0 / (sampleRate * RampSeconds));

            Strength = 1;
        }

        public WaveFormat WaveFormat => _source.WaveFormat;

        public bool Enabled
        {
            get => _enabled;
            set => _enabled = value;
        }

        /// <summary>0 = Light, 1 = Medium, 2 = Strong. Out-of-range values are clamped.</summary>
        public int Strength
        {
            get => _strength;
            set
            {
                _strength = Math.Clamp(value, 0, FeedDb.Length - 1);
                float feed = (float)Math.Pow(10.0, -FeedDb[_strength] / 20.0);
                _feed = feed;
                _direct = 1f / (1f + feed);
            }
        }

        /// <summary>
        /// Clears all delay buffers and filter state. Call on seek so stale audio from the old
        /// position doesn't leak into the new one.
        /// </summary>
        public void ResetBuffers()
        {
            Array.Clear(_delayL);
            Array.Clear(_delayR);
            _delayPos = 0;
            _selfL = _selfR = _farL = _farR = 0f;
        }

        public int Read(float[] buffer, int offset, int count)
        {
            int read = _source.Read(buffer, offset, count);

            bool target = _enabled && _source.WaveFormat.Channels == 2;
            if (!target && _mix <= 0f)
            {
                _wasActive = false;
                return read;
            }

            if (!_wasActive)
            {
                // Coming back from bypass: the filters hold whatever played before it was switched off.
                ResetBuffers();
                _wasActive = true;
            }

            float feed = _feed, direct = _direct, shelf = 1f - direct, a = _lpCoeff;
            float mix = _mix, step = target ? _rampStep : -_rampStep;
            int pos = _delayPos, length = _delayL.Length;

            for (int i = offset; i < offset + read - 1; i += 2)
            {
                float l = buffer[i], r = buffer[i + 1];

                // The opposite ear hears each channel one interaural delay later.
                float delayedL = _delayL[pos], delayedR = _delayR[pos];
                _delayL[pos] = l;
                _delayR[pos] = r;
                if (++pos == length) pos = 0;

                _farL += a * (delayedR - _farL);
                _farR += a * (delayedL - _farR);
                _selfL += a * (l - _selfL);
                _selfR += a * (r - _selfR);

                // Low band: direct + crossfeed, scaled so an in-phase signal keeps its level.
                // High band: restored to unity so treble is not dulled by that scaling.
                float wetL = direct * (l + feed * _farL) + shelf * (l - _selfL);
                float wetR = direct * (r + feed * _farR) + shelf * (r - _selfR);

                mix = Math.Clamp(mix + step, 0f, 1f);
                buffer[i] = Limit(l + (wetL - l) * mix);
                buffer[i + 1] = Limit(r + (wetR - r) * mix);
            }

            _delayPos = pos;
            _mix = mix;
            return read;
        }

        /// <summary>Only guards against going past full scale; everything below passes unchanged.</summary>
        private static float Limit(float sample) => sample > 1f ? 1f : sample < -1f ? -1f : sample;
    }
}
