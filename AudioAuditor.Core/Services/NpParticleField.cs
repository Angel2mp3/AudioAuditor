using System;
using System.Collections.Generic;

namespace AudioQualityChecker.Services
{
    /// <summary>What a <see cref="NpParticleFrame"/> represents, and therefore how it is drawn.</summary>
    public enum NpParticleKind
    {
        Star,
        RainDrop,
        SnowFlake,
        Leaf,
        Bubble,
        Caustic,
        Seaweed,
        ShootingStar,
        Fish,
        LightningFlash
    }

    /// <summary>
    /// One particle as it should be drawn this frame. Every field is in canvas pixels; the view
    /// never recomputes motion, it only paints.
    ///
    /// Which fields carry meaning depends on <see cref="Kind"/>:
    /// <list type="bullet">
    /// <item>Star / SnowFlake / Bubble — X, Y, Width (= Height), Opacity, ColorIndex, Glow.</item>
    /// <item>RainDrop — X, Y (streak head), Width (horizontal slant), Height (length), Thickness.</item>
    /// <item>Leaf — X, Y, Width, Height, Rotation about the shape centre, ColorIndex.</item>
    /// <item>Caustic — X, Y, Width, Height, Opacity. Drawn skewed; see <see cref="CausticSkewDegrees"/>.</item>
    /// <item>Seaweed — X, Y, Width, Height, Rotation about (PivotX, PivotY), Opacity.</item>
    /// <item>ShootingStar — X, Y, Width (tail length), Height (head size), Thickness, Rotation
    ///       about (PivotX, PivotY), Opacity.</item>
    /// <item>Fish — X, Y, Width, Height, Opacity, Flip.</item>
    /// <item>LightningFlash — Opacity only; it covers the whole canvas.</item>
    /// </list>
    /// </summary>
    public struct NpParticleFrame
    {
        public NpParticleKind Kind;
        public double X;
        public double Y;
        public double Width;
        public double Height;
        public double Thickness;
        public double Rotation;
        public double PivotX;
        public double PivotY;
        public double Opacity;
        public int ColorIndex;
        public bool Glow;
        public bool Flip;
    }

    /// <summary>
    /// Every knob the particle field reads, clamped once at the boundary. Building this through
    /// <see cref="FromSettings"/> is the only place the clamp helpers are applied, so a caller
    /// cannot accidentally feed the field a value wider than the one the shared
    /// <c>options.txt</c> would keep — the drift that bit <c>CrossfadeDuration</c> in Stage B1.
    /// </summary>
    public sealed record NpParticleOptions(
        double StarDensity,
        double ShootingStarDensity,
        bool ShootingStarsEnabled,
        double RainIntensity,
        bool LightningEnabled,
        double LightningAmount,
        double SnowDensity,
        double SnowflakeAmount,
        double BubbleDensity,
        double CausticIntensity,
        bool FishEnabled,
        bool SeaweedEnabled,
        double Speed,
        int PaletteCount)
    {
        public static NpParticleOptions FromSettings(int paletteCount) => new(
            NowPlayingSettings.ClampNpStarDensity(NowPlayingSettings.NpStarDensity),
            NowPlayingSettings.ClampNpShootingStarDensity(NowPlayingSettings.NpShootingStarDensity),
            NowPlayingSettings.NpShootingStarsEnabled,
            NowPlayingSettings.ClampNpRainIntensity(NowPlayingSettings.NpRainIntensity),
            NowPlayingSettings.NpRainLightningEnabled,
            NowPlayingSettings.ClampNpRainLightningAmount(NowPlayingSettings.NpRainLightningAmount),
            NowPlayingSettings.ClampNpSnowDensity(NowPlayingSettings.NpSnowDensity),
            NowPlayingSettings.ClampNpSnowflakeAmount(NowPlayingSettings.NpSnowflakeAmount),
            NowPlayingSettings.ClampNpUnderwaterBubbleDensity(NowPlayingSettings.NpUnderwaterBubbleDensity),
            NowPlayingSettings.ClampNpUnderwaterCausticIntensity(NowPlayingSettings.NpUnderwaterCausticIntensity),
            NowPlayingSettings.NpUnderwaterFishEnabled,
            NowPlayingSettings.NpUnderwaterSeaweedEnabled,
            NowPlayingSettings.ClampNpBackgroundAnimationSpeed(NowPlayingSettings.NpBackgroundAnimationSpeed),
            Math.Max(1, paletteCount));
    }

    /// <summary>
    /// The Now Playing background particle simulation, ported from the WPF build's
    /// <c>Windows/NpColors.Animations.cs</c> and <c>Windows/NpColors.Underwater.cs</c>.
    ///
    /// WPF gives every particle its own <c>AnimationClock</c> and pauses the clocks to freeze the
    /// field. Avalonia has no clock equivalent, and hundreds of animated visual-tree children per
    /// frame is its slow path, so this build inverts the arrangement: the motion is a closed-form
    /// function of one accumulated time value, and the view draws the result in a single pass.
    ///
    /// Two WPF problems disappear as a consequence, and must not be reintroduced:
    /// <list type="bullet">
    /// <item>There is no "re-Begin snaps the transform back to From" hazard (the visible
    ///       "particles fly sideways" on a slider or track change), because nothing is ever begun —
    ///       <see cref="Advance"/> only adds to a clock.</item>
    /// <item>Freezing is simply not calling <see cref="Advance"/>. State is untouched, so a thaw
    ///       resumes exactly where it stopped.</item>
    /// </list>
    ///
    /// Every count, duration and bound below is WPF's, not a re-derived one. The two builds share
    /// <c>options.txt</c>, so a value this side accepts but WPF truncates would be written back
    /// truncated on the next Windows run.
    ///
    /// Not thread-safe; it is owned by the UI thread, like the WPF original.
    /// </summary>
    public sealed class NpParticleField
    {
        /// <summary>The five particle modes. "Off" and "Color Drift" never reach this class.</summary>
        public static bool IsParticleMode(string? mode) =>
            mode is "Stars" or "Rain" or "Snow" or "Leaves" or "Underwater";

        /// <summary>
        /// Canvas opacity per mode, from <c>NpColors.Animations.cs:439-445</c>. The whole layer is
        /// dimmed rather than each particle, exactly as WPF does it.
        /// </summary>
        public static double CanvasOpacity(string? mode) => mode switch
        {
            "Rain" => 0.62,
            "Leaves" => 0.64,
            "Underwater" => 0.72,
            _ => 0.58
        };

        /// <summary>Caustic light shafts are drawn through this X-skew, as WPF's SkewTransform(-18, 0).</summary>
        public const double CausticSkewDegrees = -18.0;

        // ─── Field state ───

        private readonly List<Particle> _particles = new();
        private readonly List<Transient> _transients = new();
        private readonly List<NpParticleFrame> _frames = new();
        private Random _rng = new();

        private string _mode = "Off";
        private double _width;
        private double _height;
        private NpParticleOptions _options = NpParticleOptions.FromSettings(1);
        private double _elapsed;

        // Sporadic spawners. WPF gives each its own DispatcherTimer; here they are countdowns in
        // seconds, decremented by Advance, which is one fewer moving part and freezes for free.
        private double _shootingStarCountdown = double.PositiveInfinity;
        private double _lightningCountdown = double.PositiveInfinity;
        private double _fishCountdown = double.PositiveInfinity;

        public string Mode => _mode;
        public double Width => _width;
        public double Height => _height;

        /// <summary>Seconds of simulated motion since the last <see cref="Rebuild"/>.</summary>
        public double Elapsed => _elapsed;

        /// <summary>
        /// The current frame. Valid until the next <see cref="Advance"/> or <see cref="Rebuild"/>;
        /// the view paints straight from it rather than copying.
        /// </summary>
        public IReadOnlyList<NpParticleFrame> Frames => _frames;

        /// <summary>
        /// Discards the field and seeds a new one. <paramref name="seed"/> makes the layout
        /// reproducible, which is what lets the tests assert counts and bounds.
        /// </summary>
        public void Rebuild(string? mode, double width, double height, NpParticleOptions options, int? seed = null)
        {
            _particles.Clear();
            _transients.Clear();
            _frames.Clear();
            _elapsed = 0;
            _mode = mode ?? "Off";
            _width = Math.Max(1, width);
            _height = Math.Max(1, height);
            _options = options;
            _rng = seed.HasValue ? new Random(seed.Value) : new Random();

            _shootingStarCountdown = double.PositiveInfinity;
            _lightningCountdown = double.PositiveInfinity;
            _fishCountdown = double.PositiveInfinity;

            switch (_mode)
            {
                case "Rain":
                    BuildRain();
                    // A first strike fairly soon, so the effect is visible without a long wait.
                    if (options.LightningEnabled && options.LightningAmount > 0.001)
                        _lightningCountdown = 2.5 + _rng.NextDouble() * 6.0;
                    break;
                case "Snow":
                    BuildSnow();
                    break;
                case "Leaves":
                    BuildLeaves();
                    break;
                case "Underwater":
                    BuildCaustics();
                    BuildBubbles();
                    if (options.SeaweedEnabled)
                        BuildSeaweed();
                    if (options.FishEnabled)
                        _fishCountdown = 2.5 + _rng.NextDouble() * 5.0;
                    break;
                case "Stars":
                    BuildStarfield();
                    if (options.ShootingStarsEnabled)
                        _shootingStarCountdown = 0.5 + _rng.NextDouble() * 2.2;
                    break;
            }

            RenderFrame();
        }

        /// <summary>
        /// Advances the simulation by <paramref name="seconds"/> and refreshes <see cref="Frames"/>.
        /// Not calling this is how the field freezes; state is never reset here.
        /// </summary>
        public void Advance(double seconds)
        {
            if (seconds <= 0 || _particles.Count == 0 && _transients.Count == 0 && !HasSpawner())
            {
                if (seconds > 0) _elapsed += seconds;
                RenderFrame();
                return;
            }

            // A stalled frame must not teleport the field across the canvas, so cap the step at
            // a quarter second — the same reasoning behind WPF's per-clock pause on resize.
            _elapsed += Math.Min(seconds, 0.25);
            AdvanceSpawners(Math.Min(seconds, 0.25));
            AdvanceTransients(Math.Min(seconds, 0.25));
            RenderFrame();
        }

        private bool HasSpawner() =>
            !double.IsPositiveInfinity(_shootingStarCountdown) ||
            !double.IsPositiveInfinity(_lightningCountdown) ||
            !double.IsPositiveInfinity(_fishCountdown);

        // ─── Particle definitions ───

        // One wide struct rather than a type per effect: it is private, each builder fills only the
        // fields its motion uses, and a shared shape keeps Render a single switch.
        private struct Particle
        {
            public NpParticleKind Kind;
            public double X0, Y0;
            public double W, H;
            public double Thickness;
            public int ColorIndex;
            public bool Glow;
            public double Opacity;
            // WPF gives some particles both an element Opacity and a fill alpha, which composite
            // together. The view paints from one flat opacity, so the fill alpha rides here and is
            // multiplied in after the pulse — otherwise those particles come out too bright.
            public double OpacityScale;

            public bool Animated;

            public double FallPx, FallSeconds, FallDelay;   // one-way looping travel
            public bool RiseUp;                             // bubbles travel toward negative Y
            public double SwayAmp, SwaySeconds, SwayDelay;  // eased ping-pong on X
            public double SpinSeconds, SpinDelay;           // 0..360 loop
            public double SwayDegrees;                      // seaweed: eased ping-pong rotation
            public double PivotX, PivotY;
            public double PulseLow, PulseHigh, PulseSeconds, PulseDelay;
            public double DriftX, DriftY, DriftSeconds;     // stars: slow two-axis wander
        }

        private struct Transient
        {
            public NpParticleKind Kind;
            public double Age, Lifetime;
            public double X0, Y0;
            public double W, H;
            public double Thickness;
            public double Rotation, PivotX, PivotY;
            public double TravelX, TravelY;
            public double BobAmp, BobSeconds;
            public double Peak;
            public bool Flip;
            public bool EaseInTravel;   // shooting stars accelerate; fish drift linearly
        }

        // ─── Builders, one per mode ───

        private void BuildStarfield()
        {
            int starCount = (int)Math.Clamp(_width * _height / 9000.0 * _options.StarDensity, 32, 320);

            // Cap perpetual motion: only a bounded subset twinkles, and a smaller subset of those
            // drifts. The rest are painted once at a fixed opacity so the field stays dense.
            int maxAnimated = Math.Min(starCount, Math.Max(96, (int)(starCount * 0.72)));
            int maxDrift = Math.Min(maxAnimated, Math.Max(40, (int)(starCount * 0.28)));

            for (int i = 0; i < starCount; i++)
            {
                bool bright = _rng.NextDouble() < 0.14;
                double size = bright
                    ? 2.6 + _rng.NextDouble() * 3.6
                    : 0.7 + _rng.NextDouble() * 2.6;
                bool animate = i < maxAnimated || _rng.NextDouble() < 0.35;
                bool drift = animate && (i < maxDrift || _rng.NextDouble() < 0.18);
                double driftSpeed = drift ? 8 + _rng.NextDouble() * 22 : 0;
                double dimA = 0.10 + _rng.NextDouble() * 0.18;
                double brightA = (bright ? 0.78 : 0.45) + _rng.NextDouble() * 0.24;
                double pulseSeconds = (1.5 + _rng.Next(3200) / 1000.0) / Speed;
                double pulseDelay = _rng.Next(3200) / 1000.0 / Speed;

                var p = new Particle
                {
                    Kind = NpParticleKind.Star,
                    X0 = _rng.NextDouble() * _width,
                    Y0 = _rng.NextDouble() * _height,
                    W = size,
                    H = size,
                    ColorIndex = _rng.Next(_options.PaletteCount),
                    Glow = bright,
                    Animated = animate,
                    // Static stars sit at a mid opacity so they read well without any motion.
                    Opacity = animate ? dimA : Math.Min(0.52, (dimA + brightA) * 0.65),
                    // Bright stars are filled with the fully opaque glow brush; the rest carry a
                    // random fill alpha on top of their opacity, exactly as WPF composites them.
                    OpacityScale = bright ? 1.0 : (150 + _rng.Next(95)) / 255.0,
                    PulseLow = dimA,
                    PulseHigh = brightA,
                    PulseSeconds = pulseSeconds,
                    PulseDelay = pulseDelay
                };

                if (driftSpeed > 0)
                {
                    p.DriftX = (_rng.NextDouble() - 0.5) * driftSpeed;
                    p.DriftY = (_rng.NextDouble() - 0.5) * driftSpeed;
                    p.DriftSeconds = (16.0 + _rng.Next(14000) / 1000.0) / Speed;
                }

                _particles.Add(p);
            }
        }

        private void BuildRain()
        {
            int dropCount = (int)Math.Clamp(_width / 8.0 * _options.RainIntensity, 30, 260);
            double wind = -7 - _rng.NextDouble() * 5; // one slant for the whole field

            for (int i = 0; i < dropCount; i++)
            {
                double len = 12 + _rng.NextDouble() * 26;
                double thick = 0.8 + _rng.NextDouble() * 1.1;
                double depth = _rng.NextDouble();       // 0 far .. 1 near
                double startY = -_rng.NextDouble() * _height - len;
                double fallSeconds = (1.5 - depth * 0.8) / Math.Max(0.35, Speed);

                _particles.Add(new Particle
                {
                    Kind = NpParticleKind.RainDrop,
                    X0 = _rng.NextDouble() * (_width + 80) - 40,
                    Y0 = startY,
                    W = wind * 0.4,                     // static slant, baked into the geometry
                    H = len,
                    Thickness = thick,
                    Opacity = (60 + depth * 130) / 255.0,
                    Animated = true,
                    FallPx = _height + len + 60 - startY,
                    FallSeconds = fallSeconds,
                    FallDelay = _rng.NextDouble() * fallSeconds
                });
            }
        }

        private void BuildSnow()
        {
            int flakeCount = (int)Math.Clamp(_width * _height / 11000.0 * _options.SnowDensity, 28, 360);

            for (int i = 0; i < flakeCount; i++)
            {
                double depth = _rng.NextDouble();
                double size = (1.6 + depth * 4.0) * (0.7 + _options.SnowflakeAmount * 0.6);
                double startY = -_rng.NextDouble() * _height - size;
                double fallSeconds = (9.0 - depth * 4.2) / Math.Max(0.35, Speed);

                _particles.Add(new Particle
                {
                    Kind = NpParticleKind.SnowFlake,
                    X0 = _rng.NextDouble() * _width,
                    Y0 = startY,
                    W = size,
                    H = size,
                    ColorIndex = _rng.Next(_options.PaletteCount),
                    Glow = true,
                    Opacity = (120 + depth * 120) / 255.0,
                    Animated = true,
                    FallPx = _height + size + 50 - startY,
                    FallSeconds = fallSeconds,
                    FallDelay = _rng.NextDouble() * fallSeconds,
                    SwayAmp = 14 + _rng.NextDouble() * 30,
                    SwaySeconds = (2.6 + _rng.Next(2600) / 1000.0) / Math.Max(0.35, Speed),
                    SwayDelay = _rng.Next(3000) / 1000.0
                });
            }
        }

        private void BuildLeaves()
        {
            // Leaf density deliberately reads NpSnowDensity, as WPF does — there is no separate key.
            int leafCount = (int)Math.Clamp(_width * _height / 14500.0 * _options.SnowDensity, 24, 260);

            for (int i = 0; i < leafCount; i++)
            {
                double depth = _rng.NextDouble();
                double widthPx = 7 + depth * 9;
                double heightPx = 4 + depth * 6;
                double alpha = 120 + depth * 105;
                double startY = -_rng.NextDouble() * _height - heightPx;
                double speed = Math.Max(0.35, Speed);
                double fallSeconds = (10.5 - depth * 4.7) / speed;
                double delaySeconds = _rng.Next(5000) / 1000.0;

                _particles.Add(new Particle
                {
                    Kind = NpParticleKind.Leaf,
                    X0 = _rng.NextDouble() * _width,
                    Y0 = startY,
                    W = widthPx,
                    H = heightPx,
                    ColorIndex = _rng.Next(_options.PaletteCount),
                    Opacity = alpha / 255.0,
                    // WPF puts the same alpha on both the leaf's fill and its Opacity, so the two
                    // multiply. Keeping that here is what makes far leaves recede the same amount.
                    OpacityScale = alpha / 255.0,
                    Animated = true,
                    FallPx = _height + heightPx + 80 - startY,
                    FallSeconds = fallSeconds,
                    FallDelay = _rng.NextDouble() * fallSeconds,
                    SwayAmp = 24 + _rng.NextDouble() * 52,
                    SwaySeconds = (2.2 + _rng.Next(3200) / 1000.0) / speed,
                    SwayDelay = delaySeconds,
                    SpinSeconds = (1.8 + _rng.Next(2600) / 1000.0) / speed,
                    SpinDelay = delaySeconds * 0.5
                });
            }
        }

        private void BuildCaustics()
        {
            if (_options.CausticIntensity <= 0.001) return;

            const int shafts = 4;
            double shaftWidth = Math.Max(120, _width / 3.2);

            for (int i = 0; i < shafts; i++)
            {
                double hold = 0.45 + _rng.NextDouble() * 0.4;
                _particles.Add(new Particle
                {
                    Kind = NpParticleKind.Caustic,
                    X0 = _width / shafts * i - shaftWidth * 0.25,
                    Y0 = -_height * 0.3,
                    W = shaftWidth,
                    H = _height * 1.6,
                    Opacity = hold,
                    Animated = true,
                    SwayAmp = 40 + _rng.NextDouble() * 60,
                    SwaySeconds = (14.0 + _rng.Next(10000) / 1000.0) / Math.Max(0.35, Speed),
                    PulseLow = hold * 0.25,
                    PulseHigh = hold,
                    PulseSeconds = (7.0 + _rng.Next(6000) / 1000.0) / Math.Max(0.35, Speed),
                    PulseDelay = _rng.Next(6000) / 1000.0
                });
            }
        }

        private void BuildBubbles()
        {
            int bubbleCount = (int)Math.Clamp(_width * _height / 13000.0 * _options.BubbleDensity, 24, 300);

            for (int i = 0; i < bubbleCount; i++)
            {
                double depth = _rng.NextDouble();               // 0 far .. 1 near
                bool hero = _rng.NextDouble() < 0.08;           // a few big ones
                double size = hero ? 7 + _rng.NextDouble() * 7 : 1.8 + depth * 4.5;
                // Start scattered through the water so the field is populated immediately rather
                // than rising from an empty bottom.
                double startY = _rng.NextDouble() * _height + size;
                double riseSeconds = (11.0 - depth * 5.0) / Math.Max(0.35, Speed);

                _particles.Add(new Particle
                {
                    Kind = NpParticleKind.Bubble,
                    X0 = _rng.NextDouble() * _width,
                    Y0 = startY,
                    W = size,
                    H = size,
                    Glow = true,
                    Opacity = (70 + depth * 110) / 255.0,
                    Animated = true,
                    RiseUp = true,
                    FallPx = startY + size + 40,
                    FallSeconds = riseSeconds,
                    FallDelay = _rng.NextDouble() * riseSeconds,
                    SwayAmp = 6 + _rng.NextDouble() * 16,
                    SwaySeconds = (1.8 + _rng.Next(2400) / 1000.0) / Math.Max(0.35, Speed),
                    SwayDelay = _rng.Next(2600) / 1000.0
                });
            }
        }

        private void BuildSeaweed()
        {
            int fronds = (int)Math.Clamp(_width / 220.0, 3, 6);

            for (int i = 0; i < fronds; i++)
            {
                double frondHeight = _height * (0.28 + _rng.NextDouble() * 0.22);
                double frondWidth = 14 + _rng.NextDouble() * 14;

                _particles.Add(new Particle
                {
                    Kind = NpParticleKind.Seaweed,
                    X0 = _width / fronds * (i + 0.5) + (_rng.NextDouble() - 0.5) * 60,
                    Y0 = _height - frondHeight,
                    W = frondWidth,
                    H = frondHeight,
                    Opacity = 0.55 + _rng.NextDouble() * 0.25,
                    Animated = true,
                    // Pinned at the base so it sways like seaweed rather than pivoting mid-frond.
                    PivotX = frondWidth * 0.5,
                    PivotY = frondHeight,
                    SwayDegrees = 4 + _rng.NextDouble() * 5,
                    SwaySeconds = (3.6 + _rng.Next(2800) / 1000.0) / Math.Max(0.35, Speed),
                    SwayDelay = _rng.Next(3000) / 1000.0
                });
            }
        }

        // ─── Sporadic spawners ───

        private double Speed => Math.Max(0.35, _options.Speed);

        private void AdvanceSpawners(double dt)
        {
            if (!double.IsPositiveInfinity(_shootingStarCountdown))
            {
                _shootingStarCountdown -= dt;
                if (_shootingStarCountdown <= 0)
                {
                    SpawnShootingStar();
                    // A dense sky occasionally throws two at once, as WPF does.
                    if (_options.ShootingStarDensity > 2.4 && _rng.NextDouble() < 0.4)
                        SpawnShootingStar();

                    double mean = Math.Clamp(
                        11.0 / Math.Max(0.25, _options.ShootingStarDensity) / Math.Max(0.4, _options.Speed),
                        0.9, 22.0);
                    _shootingStarCountdown = mean * (0.45 + _rng.NextDouble() * 1.1);
                }
            }

            if (!double.IsPositiveInfinity(_lightningCountdown))
            {
                _lightningCountdown -= dt;
                if (_lightningCountdown <= 0)
                {
                    SpawnLightning();
                    double mean = Math.Clamp(16.0 / Math.Max(0.05, _options.LightningAmount), 4.5, 90.0);
                    _lightningCountdown = mean * (0.5 + _rng.NextDouble() * 1.2);
                }
            }

            if (!double.IsPositiveInfinity(_fishCountdown))
            {
                _fishCountdown -= dt;
                if (_fishCountdown <= 0)
                {
                    SpawnFish();
                    double mean = Math.Clamp(18.0 / Math.Max(0.4, _options.Speed), 8.0, 30.0);
                    _fishCountdown = mean * (0.6 + _rng.NextDouble() * 1.0);
                }
            }
        }

        private void SpawnShootingStar()
        {
            double length = 120 + _rng.NextDouble() * 160;
            double thickness = 1.3 + _rng.NextDouble() * 1.6;
            double headSize = thickness * (3.0 + _rng.NextDouble() * 1.4);
            double angle = 16 + _rng.NextDouble() * 20;     // downward-right
            double meteorW = length + headSize * 2;
            double meteorH = headSize * 5;
            double travelX = _width * (0.55 + _rng.NextDouble() * 0.5);

            _transients.Add(new Transient
            {
                Kind = NpParticleKind.ShootingStar,
                Lifetime = (1.5 + _rng.Next(1400) / 1000.0) / Math.Max(0.4, _options.Speed),
                X0 = _rng.NextDouble() * _width * 0.7 - meteorW * 0.3,
                Y0 = _rng.NextDouble() * _height * 0.45 - meteorH,
                W = length,
                H = headSize,
                Thickness = thickness,
                Rotation = angle,
                PivotX = length,
                PivotY = headSize * 2.5,
                TravelX = travelX,
                TravelY = travelX * (0.42 + _rng.NextDouble() * 0.18),
                EaseInTravel = true
            });
        }

        private void SpawnLightning() =>
            _transients.Add(new Transient
            {
                Kind = NpParticleKind.LightningFlash,
                Lifetime = 0.82,
                Peak = 0.34 + _rng.NextDouble() * 0.22
            });

        private void SpawnFish()
        {
            bool leftToRight = _rng.NextDouble() < 0.5;
            double scale = 0.7 + _rng.NextDouble() * 0.8;
            double fishW = 26 * scale;
            double fishH = 13 * scale;
            double startX = leftToRight ? -fishW - 20 : _width + 20;
            double endX = leftToRight ? _width + fishW + 20 : -fishW - 40;

            _transients.Add(new Transient
            {
                Kind = NpParticleKind.Fish,
                Lifetime = (14.0 + _rng.Next(8000) / 1000.0) / Math.Max(0.4, _options.Speed),
                X0 = startX,
                Y0 = _height * (0.2 + _rng.NextDouble() * 0.6),
                W = fishW,
                H = fishH,
                TravelX = endX - startX,
                BobAmp = 6,
                BobSeconds = 2.2 / Math.Max(0.4, _options.Speed),
                Flip = !leftToRight
            });
        }

        private void AdvanceTransients(double dt)
        {
            for (int i = _transients.Count - 1; i >= 0; i--)
            {
                var t = _transients[i];
                t.Age += dt;
                if (t.Age >= t.Lifetime)
                {
                    _transients.RemoveAt(i);
                    continue;
                }
                _transients[i] = t;
            }
        }

        // ─── Frame assembly ───

        private void RenderFrame()
        {
            _frames.Clear();

            foreach (var p in _particles)
                _frames.Add(RenderParticle(p));

            foreach (var t in _transients)
                _frames.Add(RenderTransient(t));
        }

        private NpParticleFrame RenderParticle(in Particle p)
        {
            var f = new NpParticleFrame
            {
                Kind = p.Kind,
                X = p.X0,
                Y = p.Y0,
                Width = p.W,
                Height = p.H,
                Thickness = p.Thickness,
                Opacity = p.Opacity,
                ColorIndex = p.ColorIndex,
                Glow = p.Glow,
                PivotX = p.PivotX,
                PivotY = p.PivotY
            };

            if (!p.Animated)
            {
                if (p.OpacityScale > 0) f.Opacity *= p.OpacityScale;
                return f;
            }

            if (p.FallSeconds > 0)
            {
                double travel = p.FallPx * Loop(_elapsed, p.FallDelay, p.FallSeconds);
                f.Y += p.RiseUp ? -travel : travel;
            }

            if (p.SwayAmp > 0 && p.SwaySeconds > 0)
                f.X += p.SwayAmp * PingPongSigned(_elapsed, p.SwayDelay, p.SwaySeconds);

            if (p.SwayDegrees > 0 && p.SwaySeconds > 0)
                f.Rotation = p.SwayDegrees * PingPongSigned(_elapsed, p.SwayDelay, p.SwaySeconds);

            if (p.SpinSeconds > 0)
            {
                f.Rotation = 360.0 * Loop(_elapsed, p.SpinDelay, p.SpinSeconds);
                f.PivotX = p.W * 0.5;
                f.PivotY = p.H * 0.5;
            }

            if (p.PulseSeconds > 0)
            {
                // WPF's bright-star ceiling is 0.78 + 0.24, i.e. 1.02, which the framework silently
                // clamps when it composites. Clamping here keeps that behaviour explicit rather
                // than handing the renderer an out-of-range opacity.
                f.Opacity = Math.Clamp(
                    p.PulseLow + (p.PulseHigh - p.PulseLow) * PingPong(_elapsed, p.PulseDelay, p.PulseSeconds),
                    0.0, 1.0);
            }

            if (p.DriftSeconds > 0)
            {
                // WPF drives the two axes on different durations (Y is 1.3× X), which is what keeps
                // the wander from collapsing into a straight diagonal.
                f.X += p.DriftX * PingPong(_elapsed, 0, p.DriftSeconds);
                f.Y += p.DriftY * PingPong(_elapsed, 0, p.DriftSeconds * 1.3);
            }

            if (p.OpacityScale > 0) f.Opacity *= p.OpacityScale;

            return f;
        }

        private static NpParticleFrame RenderTransient(in Transient t)
        {
            double progress = t.Lifetime > 0 ? Math.Clamp(t.Age / t.Lifetime, 0, 1) : 1;

            var f = new NpParticleFrame
            {
                Kind = t.Kind,
                X = t.X0,
                Y = t.Y0,
                Width = t.W,
                Height = t.H,
                Thickness = t.Thickness,
                Rotation = t.Rotation,
                PivotX = t.PivotX,
                PivotY = t.PivotY,
                Flip = t.Flip
            };

            switch (t.Kind)
            {
                case NpParticleKind.ShootingStar:
                {
                    double eased = progress * progress;      // QuadraticEase, EaseIn
                    f.X += t.TravelX * eased;
                    f.Y += t.TravelY * eased;
                    f.Opacity = PiecewiseLinear(progress,
                        stops: [0.0, 0.14, 0.5, 1.0],
                        values: [0.0, 0.95, 0.75, 0.0]);
                    break;
                }
                case NpParticleKind.Fish:
                {
                    f.X += t.TravelX * progress;
                    if (t.BobSeconds > 0)
                        f.Y += t.BobAmp * PingPongSigned(t.Age, 0, t.BobSeconds);
                    f.Opacity = PiecewiseLinear(progress,
                        stops: [0.0, 0.12, 0.88, 1.0],
                        values: [0.0, 0.5, 0.5, 0.0]);
                    break;
                }
                case NpParticleKind.LightningFlash:
                {
                    // Strike, near-dark, secondary flicker, decay — the shape of a real strike.
                    f.Opacity = PiecewiseLinear(progress,
                        stops: [0.0, 0.05, 0.16, 0.24, 1.0],
                        values: [0.0, t.Peak, t.Peak * 0.18, t.Peak * 0.9, 0.0]);
                    break;
                }
            }

            return f;
        }

        // ─── Motion primitives ───

        /// <summary>
        /// Progress 0→1 of a Forever-repeating one-way animation, held at 0 until its delay passes.
        /// </summary>
        private static double Loop(double elapsed, double delay, double period)
        {
            double t = elapsed - delay;
            if (t <= 0 || period <= 0) return 0;
            return t / period - Math.Floor(t / period);
        }

        /// <summary>
        /// 0→1→0 with sine easing, i.e. WPF's <c>AutoReverse</c> + <c>SineEase EaseInOut</c> pair.
        /// One full there-and-back takes 2×<paramref name="period"/>, as it does in WPF.
        /// </summary>
        private static double PingPong(double elapsed, double delay, double period)
        {
            double t = elapsed - delay;
            if (t <= 0 || period <= 0) return 0;
            double phase = t / (period * 2);
            phase -= Math.Floor(phase);
            double linear = phase < 0.5 ? phase * 2 : 2 - phase * 2;
            return (1 - Math.Cos(Math.PI * linear)) / 2;     // SineEase, EaseInOut
        }

        /// <summary>The same ping-pong mapped to -1..1, for animations WPF writes as From=-a To=+a.</summary>
        private static double PingPongSigned(double elapsed, double delay, double period) =>
            PingPong(elapsed, delay, period) * 2 - 1;

        private static double PiecewiseLinear(double t, ReadOnlySpan<double> stops, ReadOnlySpan<double> values)
        {
            if (t <= stops[0]) return values[0];
            for (int i = 1; i < stops.Length; i++)
            {
                if (t > stops[i]) continue;
                double span = stops[i] - stops[i - 1];
                double f = span <= 0 ? 1 : (t - stops[i - 1]) / span;
                return values[i - 1] + (values[i] - values[i - 1]) * f;
            }
            return values[^1];
        }
    }
}
