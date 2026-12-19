using System;
using System.Collections.Generic;

namespace AudioQualityChecker.Services
{
    /// <summary>
    /// The Particles visualizer style: a fountain that throws sparks up out of the floor in
    /// proportion to how loud each part of the spectrum is.
    ///
    /// Ported from the WPF build's <c>RenderParticleFountain</c> (<c>Windows/Spectrogram.cs</c>),
    /// which mixes simulation and drawing in one method. Only the simulation lives here — the
    /// same split <see cref="NpParticleField"/> uses, so the counts and the physics can be tested
    /// without a window. Colour is a draw-time concern and stays with the canvas.
    ///
    /// Every constant is WPF's: eight spawn bands over the 64 bars, the 0.15 energy threshold,
    /// gravity of 80 px/s², the horizontal and vertical drag factors, and the 300-particle cap.
    /// </summary>
    public sealed class VizFountainField
    {
        /// <summary>Hard ceiling on live particles, as WPF pools exactly this many elements.</summary>
        public const int MaxParticles = 300;

        private const int SpawnBands = 8;
        private const double SpawnThreshold = 0.15;

        private readonly Random _rng;
        private readonly List<Particle> _particles = new(MaxParticles);

        public VizFountainField(int? seed = null)
            => _rng = seed.HasValue ? new Random(seed.Value) : new Random();

        /// <summary>Live particles, oldest first. Overwritten by <see cref="Advance"/>.</summary>
        public IReadOnlyList<Particle> Particles => _particles;

        /// <summary>Drops every particle. The next <see cref="Advance"/> starts from an empty floor.</summary>
        public void Clear() => _particles.Clear();

        /// <summary>
        /// Spawns from the current spectrum, then moves everything already in flight.
        /// </summary>
        /// <param name="bars">Smoothed 0-1 band energies from <see cref="VisualizerSpectrum"/>.</param>
        /// <param name="width">Canvas width; particles spawn across it and are not clipped to it.</param>
        /// <param name="height">Canvas height; the floor particles are thrown up from.</param>
        /// <param name="dt">
        /// Seconds since the previous frame. WPF hardcodes 1/60 here and so drifts whenever the
        /// scheduler is late; passing the real elapsed time keeps the arcs the same speed on a
        /// display that is not 60 Hz. Capped, so a stalled window does not teleport the field.
        /// </param>
        public void Advance(IReadOnlyList<double> bars, double width, double height, double dt)
        {
            if (bars == null) throw new ArgumentNullException(nameof(bars));
            if (dt <= 0) return;
            if (dt > 0.1) dt = 0.1;

            int numBars = bars.Count;
            if (numBars == 0 || width <= 0 || height <= 0) return;

            for (int sb = 0; sb < SpawnBands; sb++)
            {
                int barStart = sb * numBars / SpawnBands;
                int barEnd = (sb + 1) * numBars / SpawnBands;

                double bandEnergy = 0;
                for (int b = barStart; b < barEnd; b++)
                    bandEnergy = Math.Max(bandEnergy, bars[b]);

                if (bandEnergy <= SpawnThreshold) continue;
                if (_rng.NextDouble() >= bandEnergy * 0.8) continue;
                if (_particles.Count >= MaxParticles) continue;

                double slot = width / SpawnBands;
                _particles.Add(new Particle
                {
                    X = width * ((sb + 0.5) / SpawnBands) + (_rng.NextDouble() - 0.5) * (slot * 0.6),
                    Y = height,
                    VelocityX = (_rng.NextDouble() - 0.5) * 25,
                    VelocityY = -(40 + bandEnergy * 160 + _rng.NextDouble() * 30),
                    Life = 0,
                    MaxLife = 1.8 + bandEnergy * 1.5 + _rng.NextDouble() * 0.8,
                    Band = (barStart + barEnd) / 2
                });
            }

            for (int i = _particles.Count - 1; i >= 0; i--)
            {
                var p = _particles[i];
                p.Life += dt;

                if (p.Life >= p.MaxLife || p.Y > height + 20)
                {
                    _particles.RemoveAt(i);
                    continue;
                }

                p.VelocityY += 80 * dt;  // gentle gravity, so sparks arc instead of plummeting
                p.VelocityX *= 0.992;    // air drag
                p.VelocityY *= 0.998;
                p.X += p.VelocityX * dt;
                p.Y += p.VelocityY * dt;

                _particles[i] = p;
            }
        }

        /// <summary>One spark in flight.</summary>
        public struct Particle
        {
            public double X, Y, VelocityX, VelocityY;
            public double Life, MaxLife;

            /// <summary>Bar index this spark came from; drives its colour.</summary>
            public int Band;

            /// <summary>0 at spawn, 1 at the end of its life.</summary>
            public readonly double LifeFraction => MaxLife > 0 ? Life / MaxLife : 1;

            /// <summary>Fades in over the first 15% of the life, then out across the rest.</summary>
            public readonly double Alpha
            {
                get
                {
                    double f = LifeFraction;
                    double a = f < 0.15 ? f / 0.15 : 1.0 - (f - 0.15) / 0.85;
                    return Math.Clamp(a, 0, 1);
                }
            }

            /// <summary>Diameter in pixels: 8 at spawn, shrinking to 4.</summary>
            public readonly double Size => 4 + (1 - LifeFraction) * 4;
        }
    }
}
