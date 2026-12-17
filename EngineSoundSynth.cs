using System;
using System.Runtime.CompilerServices;

namespace RpmSynth
{
    public sealed class EngineSoundData
    {
        public const int MechanicalPhaseBins = 128;
        public const int NoisePhaseBins = 128;
        public readonly int RevolutionsPerCycle;
        public readonly int Harmonics;
        public readonly float[] Rpm, Cosine, Sine, Residual;
        public readonly float[] MechanicalEnvelope;
        public readonly float[] ResidualSpectrum;
        public readonly float[] ResonantAttacks;
        public readonly float[] ResidualModulation;
        public readonly float[] FocusedResidualModulation;
        public readonly float[] BandResidualModulation;
        // Optional interleaved fractional order and peak amplitude at each RPM key.
        public readonly float[] Partials;

        public EngineSoundData(int revolutionsPerCycle, int harmonics, float[] rpm, float[] cosine,
            float[] sine, float[] residual, float[] mechanicalEnvelope = null, float[] residualSpectrum = null,
            float[] resonantAttacks = null, float[] residualModulation = null, float[] focusedResidualModulation = null,
            float[] bandResidualModulation = null, float[] partials = null)
        {
            RevolutionsPerCycle = revolutionsPerCycle;
            Harmonics = harmonics;
            Rpm = rpm;
            Cosine = cosine;
            Sine = sine;
            Residual = residual;
            MechanicalEnvelope = mechanicalEnvelope;
            ResidualSpectrum = residualSpectrum;
            ResonantAttacks = resonantAttacks;
            ResidualModulation = residualModulation;
            FocusedResidualModulation = focusedResidualModulation;
            BandResidualModulation = bandResidualModulation;
            Partials = partials != null && partials.Length == rpm.Length * 2 ? partials : null;
        }

        public EngineSoundData RemapRpm(float minimum, float maximum)
        {
            if (!(minimum >= 150 && maximum >= minimum + 150 && maximum <= EngineSoundSynth.MaximumSupportedRpm))
                throw new ArgumentException("Set the saved RPM range between 150 and 30,000 RPM, with at least 150 RPM between the limits.");

            if (Rpm == null || Rpm.Length < 2 || !(Rpm[Rpm.Length - 1] > Rpm[0]))
                throw new InvalidOperationException("The profile needs at least two distinct RPM points.");

            var mapped = new float[Rpm.Length];
            mapped[0] = minimum;
            mapped[mapped.Length - 1] = maximum;
            double originalSpan = (double)Rpm[Rpm.Length - 1] - Rpm[0];
            for (int i = 1; i < mapped.Length - 1; i++)
            {
                double position = ((double)Rpm[i] - Rpm[0]) / originalSpan;
                mapped[i] = (float)(minimum + position * ((double)maximum - minimum));
                if (mapped[i] <= mapped[i - 1] || mapped[i] >= maximum)
                    throw new ArgumentException("The saved RPM range is too narrow for this profile.");
            }
            return new EngineSoundData(RevolutionsPerCycle, Harmonics, mapped, Cosine, Sine, Residual,
                MechanicalEnvelope, ResidualSpectrum, ResonantAttacks, ResidualModulation, FocusedResidualModulation,
                BandResidualModulation, Partials);
        }
    }

    public sealed class EngineSoundSynth
    {
        internal const int TableLength = 512;
        public const float DefaultPlaybackGain = 0.8f;
        public const float MinimumLoopRpm = 100;
        public const float MaximumSupportedRpm = 30000;
        private readonly float[] rpmKeys, residual;
        private readonly float fallbackRpm;
        private readonly float[][] tables;
        private readonly float[] mechanicalEnvelope;
        private readonly float[] residualSpectrum;
        private readonly float[] residualModulation;
        private readonly float[] focusedResidualModulation;
        private readonly float[] bandResidualModulation;
        private readonly float[] resonantAttacks;
        private readonly float[] partials;
        private double partialPhase;
        private readonly EngineResidualNoise coloredNoise;
        private readonly float defaultBackgroundTrimDb;
        private bool trimInitialized;
        private readonly int lastRecordedKey;
        private readonly double cyclesPerRpmSample, smoothing, rpmSmoothing;
        private readonly double cyclesPerRpm;
        private readonly float lowFilter, midFilter;
        private readonly int tableSize;
        private int key;
        private double phase, currentRpm;
        private float currentLoad = 1f, currentGain, currentTexture, lowNoise, midNoise, variation;
        private float currentMechanical, mechanicalNoise;
        private float currentAttacks;
        private readonly float mechanicalFilter;
        private uint random = 0xA341316Cu;

        public EngineSoundSynth(EngineSoundData profile, int sampleRate, float initialRpm, bool interactive = false,
            float defaultBackgroundTrimDb = 0f)
            : this(new PreparedProfile(profile, sampleRate), initialRpm, interactive, defaultBackgroundTrimDb)
        {
        }

        // Players using the same profile can share tables while keeping independent DSP state.
        internal sealed class PreparedProfile
        {
            internal readonly EngineSoundData Data;
            internal readonly int SampleRate;
            internal readonly float[] Keys, Residual, Attacks, Spectrum;
            internal readonly float[][] Tables;

            internal PreparedProfile(EngineSoundData data, int sampleRate)
            {
                Data = data;
                SampleRate = sampleRate;
                Keys = ExtendKeys(data.Rpm);
                var repaired = new HarmonicRepair(data);
                Spectrum = repaired.Levels;
                Tables = BuildTables(data, repaired, Keys, sampleRate, out Residual);
                Attacks = EngineAttackData.ForSampleRate(GetResonantAttacks(data), sampleRate);
            }
        }

        internal EngineSoundSynth(PreparedProfile prepared, float initialRpm, bool interactive, float defaultBackgroundTrimDb)
        {
            var profile = prepared.Data;
            int sampleRate = prepared.SampleRate;
            rpmKeys = prepared.Keys;
            mechanicalEnvelope = GetMechanicalEnvelope(profile);
            residualSpectrum = prepared.Spectrum;
            residualModulation = GetResidualModulation(profile);
            focusedResidualModulation = GetFocusedModulation(profile);
            bandResidualModulation = GetBandModulation(profile);
            resonantAttacks = prepared.Attacks;
            partials = profile.Partials;
            this.defaultBackgroundTrimDb = defaultBackgroundTrimDb;
            if (residualSpectrum != null)
            {
                coloredNoise = new EngineResidualNoise(sampleRate);
                coloredNoise.SetBackgroundTrim(defaultBackgroundTrimDb, immediate: true);
            }
            lastRecordedKey = profile.Rpm.Length - 1;
            tables = prepared.Tables;
            residual = prepared.Residual;
            tableSize = tables[0].Length - 1;
            fallbackRpm = profile.Rpm[0];
            currentRpm = PlaybackRpm(fallbackRpm, initialRpm);
            cyclesPerRpm = 1.0 / (60.0 * profile.RevolutionsPerCycle);
            cyclesPerRpmSample = cyclesPerRpm / sampleRate;
            smoothing = 1.0 - Math.Exp(-1.0 / (0.035 * sampleRate));
            rpmSmoothing = interactive ? 1.0 - Math.Exp(-1.0 / (0.012 * sampleRate)) : smoothing;
            lowFilter = (float)(1.0 - Math.Exp(-2.0 * Math.PI * 250 / sampleRate));
            midFilter = (float)(1.0 - Math.Exp(-2.0 * Math.PI * 1400 / sampleRate));
            mechanicalFilter = MechanicalFilter(sampleRate);
        }

        public void Render(float[] mono, float rpm, float load, float gain, float texture, float mechanicalDetail = 1f,
            float resonantDetail = 1f, float? backgroundTrimDb = null)
        {
            double targetRpm = PlaybackRpm(fallbackRpm, rpm);
            load = Unit(load);
            gain = Unit(gain);
            texture = Unit(texture);
            mechanicalDetail = DetailGain(mechanicalDetail);
            resonantDetail = DetailGain(resonantDetail);
            if (coloredNoise != null)
            {
                coloredNoise.SetBackgroundTrim(backgroundTrimDb ?? defaultBackgroundTrimDb, immediate: !trimInitialized);
                trimInitialized = true;
            }

            bool hasColoredNoise = coloredNoise != null;
            for (int i = 0; i < mono.Length; i++)
            {
                currentRpm += (targetRpm - currentRpm) * rpmSmoothing;
                currentLoad += (load - currentLoad) * (float)smoothing;
                currentGain += (gain - currentGain) * (float)smoothing;
                currentTexture += (texture - currentTexture) * (float)smoothing;
                while (key < rpmKeys.Length - 2 && currentRpm > rpmKeys[key + 1]) key++;
                while (key > 0 && currentRpm < rpmKeys[key]) key--;
                float mix = (float)((currentRpm - rpmKeys[key]) / (rpmKeys[key + 1] - rpmKeys[key]));
                double position = phase * tableSize;
                int index = (int)position;
                float fraction = (float)(position - index);
                var left = tables[key];
                var right = tables[key + 1];
                float tone = Lerp(Lerp(left[index], left[index + 1], fraction),
                    Lerp(right[index], right[index + 1], fraction), mix);

                // Filter one white-noise source into the same bands the analyzer measures.
                random ^= random << 13;
                random ^= random >> 17;
                random ^= random << 5;
                float white = (random >> 8) * (2f / 16777216f) - 1f;
                variation += 0.001f * (white - variation);
                int a = Math.Max(0, Math.Min(lastRecordedKey, key - 4));
                int b = Math.Min(lastRecordedKey, Math.Max(0, key - 3));
                if (partials != null)
                {
                    float amplitude = ReadPartial(partials, a, b, mix, out float order);
                    double step = order * currentRpm * cyclesPerRpmSample;
                    if (amplitude > 0 && step < .48)
                        tone += amplitude * Unit((float)((.48 - step) / .08)) * (float)Math.Sin(2 * Math.PI * partialPhase);
                    partialPhase += step;
                    if (partialPhase >= 1) partialPhase -= Math.Floor(partialPhase);
                }
                float below = BelowRange(fallbackRpm, (float)currentRpm);
                float noise;
                float shapedAttack = 0;
                if (hasColoredNoise)
                {
                    // Texture 0.5 reproduces the measured residual level.
                    noise = 2 * RenderResidual(coloredNoise, residualSpectrum, residualModulation, focusedResidualModulation,
                        bandResidualModulation, a, b, mix, phase, random, below, out shapedAttack);
                }
                else
                {
                    lowNoise += lowFilter * (white - lowNoise);
                    midNoise += midFilter * (white - midNoise);
                    int band = key * 3;
                    float low = Lerp(residual[band], residual[band + 3], mix);
                    float mid = Lerp(residual[band + 1], residual[band + 4], mix);
                    float high = Lerp(residual[band + 2], residual[band + 5], mix);
                    noise = 11f * low * lowNoise + 6f * mid * (midNoise - lowNoise)
                        + 1.9f * high * (white - midNoise);
                }
                noise *= ResidualGain(below);
                float detail = 0;
                if (mechanicalEnvelope != null)
                {
                    currentMechanical += (mechanicalDetail - currentMechanical) * (float)smoothing;
                    if (!hasColoredNoise) mechanicalNoise += mechanicalFilter * (white - mechanicalNoise);
                    float envelope = ReadEnvelope(mechanicalEnvelope, a, b, mix, phase);
                    float excitation = hasColoredNoise ? shapedAttack : (white - mechanicalNoise) * 2f;
                    detail = envelope * excitation * currentMechanical;
                }
                if (resonantAttacks != null)
                {
                    currentAttacks += (resonantDetail - currentAttacks) * (float)smoothing;
                    double frequency = currentRpm * cyclesPerRpm;
                    float attacks = ReadAttacks(resonantAttacks, a, b, mix, phase, frequency);
                    detail += attacks * currentAttacks;
                }
                float sample = (tone * (1f + currentTexture * variation * 1.5f)
                    + noise * currentTexture * (0.35f + 0.65f * currentLoad) + detail)
                    * currentGain * (0.45f + 0.55f * currentLoad) * Unit((float)currentRpm / 100f);
                mono[i] = Math.Max(-1f, Math.Min(1f, sample));
                phase += currentRpm * cyclesPerRpmSample * (1.0 + currentTexture * 0.035 * variation);
                // The maximum playback RPM advances by less than one cycle at audio sample rates.
                if (phase >= 1) phase -= Math.Floor(phase);
            }
        }

        public static float[] RenderLoop(EngineSoundData data, float rpm, float seconds, int sampleRate,
            float mechanicalDetail = 1f, float texture = 0.5f, float resonantDetail = 1f,
            float backgroundTrimDb = 0f)
        {
            if (sampleRate < 8000 || sampleRate > 192000 || !(seconds > 0 && seconds <= 30))
                throw new ArgumentOutOfRangeException(nameof(seconds), "Use 8–192 kHz and a duration up to 30 seconds.");
            rpm = PlaybackRpm(data.Rpm[0], rpm);
            if (rpm < MinimumLoopRpm)
                throw new ArgumentOutOfRangeException(nameof(rpm), "WAV loops require at least 100 RPM.");
            double frequency = rpm / (60.0 * data.RevolutionsPerCycle);
            int cycles = Math.Max(1, (int)Math.Round(seconds * frequency));
            int length = (int)Math.Round(cycles * sampleRate / frequency);
            float timbreRpm = Math.Max(data.Rpm[0], Math.Min(data.Rpm[data.Rpm.Length - 1], rpm));
            int key = Array.BinarySearch(data.Rpm, timbreRpm);
            key = key < 0 ? ~key - 1 : Math.Min(key, data.Rpm.Length - 2);
            float mix = (timbreRpm - data.Rpm[key]) / (data.Rpm[key + 1] - data.Rpm[key]);
            GetExtension(data.Rpm, rpm, out float below, out float above);
            var repaired = new HarmonicRepair(data);
            float[] table = BuildTable(data, repaired, key, mix, (double)cycles * sampleRate / length, sampleRate, below, above);
            var audio = new float[length];
            var envelope = GetMechanicalEnvelope(data);
            float attackGain = DetailGain(resonantDetail);
            var attacks = attackGain > 0 ? EngineAttackData.ForSampleRate(GetResonantAttacks(data), sampleRate) : null;
            double loopFrequency = (double)cycles * sampleRate / length;
            float partial = 0;
            int partialCycles = 0;
            if (data.Partials != null)
            {
                partial = ReadPartial(data.Partials, key, key + 1, mix, out float order);
                // Use a whole number of periods so the auxiliary oscillator wraps with the loop.
                partialCycles = (int)Math.Round(order * cycles);
                partial *= Unit((float)((.48 - (double)partialCycles / length) / .08));
            }
            var spectrum = repaired.Levels;
            var modulation = GetResidualModulation(data);
            var focused = GetFocusedModulation(data);
            var bandPower = GetBandModulation(data);
            float noiseGain = Unit(texture) * ResidualGain(below);
            float detailGain = DetailGain(mechanicalDetail);
            var coloredNoise = spectrum != null && (noiseGain > 0 || (envelope != null && detailGain > 0))
                ? new EngineResidualNoise(sampleRate) : null;
            coloredNoise?.SetBackgroundTrim(backgroundTrimDb, immediate: true);
            float filter = MechanicalFilter(sampleRate), filtered = 0;
            // Warm the filter with the end of the same noise sequence so the WAV wraps cleanly.
            if (envelope != null && detailGain > 0 && coloredNoise == null)
                for (int i = -128; i < 0; i++)
                    filtered += filter * (LoopNoise((i % length + length) % length) - filtered);
            if (coloredNoise != null)
                for (int i = -sampleRate / 4; i < 0; i++)
                {
                    double p = (double)(((long)i * cycles % length + length) % length) / length;
                    RenderResidual(coloredNoise, spectrum, modulation, focused, bandPower, key, key + 1, mix, p,
                        LoopSeed((i % length + length) % length), below, out _);
                }
            for (int i = 0; i < length; i++)
            {
                double cyclePhase = (double)((long)i * cycles % length) / length;
                float sample = Read(table, cyclePhase);
                if (partial > 0) sample += partial * (float)Math.Sin(2 * Math.PI * partialCycles * i / length);
                float shapedAttack = 0;
                if (coloredNoise != null)
                    sample += 2 * noiseGain * RenderResidual(coloredNoise, spectrum, modulation, focused, bandPower, key, key + 1,
                        mix, cyclePhase, LoopSeed(i), below, out shapedAttack);
                if (envelope != null && detailGain > 0)
                {
                    if (coloredNoise == null)
                    {
                        float white = LoopNoise(i);
                        filtered += filter * (white - filtered);
                        shapedAttack = (white - filtered) * 2f;
                    }
                    sample += ReadEnvelope(envelope, key, key + 1, mix, cyclePhase) * shapedAttack * detailGain;
                }
                if (attacks != null)
                    sample += ReadAttacks(attacks, key, key + 1, mix, cyclePhase, loopFrequency) * attackGain;
                audio[i] = sample;
            }
            return audio;
        }

        private static float ReadPartial(float[] pairs, int a, int b, float mix, out float order)
        {
            float left = pairs[2 * a], right = pairs[2 * b];
            // Fade to silence at either end without sweeping down to zero Hz.
            order = left == 0 ? right : right == 0 ? left : Lerp(left, right, mix);
            return Lerp(pairs[2 * a + 1], pairs[2 * b + 1], mix);
        }

        private static float[] GetMechanicalEnvelope(EngineSoundData data) =>
            data.MechanicalEnvelope?.Length == data.Rpm.Length * EngineSoundData.MechanicalPhaseBins
                ? data.MechanicalEnvelope : null;

        private static float[] GetResidualSpectrum(EngineSoundData data) =>
            data.ResidualSpectrum?.Length == data.Rpm.Length * EngineResidualNoise.BandCount
                ? data.ResidualSpectrum : null;

        private static float[] GetResidualModulation(EngineSoundData data) =>
            data.ResidualModulation?.Length == data.Rpm.Length * 2 * EngineSoundData.NoisePhaseBins
                ? data.ResidualModulation : null;

        private static float[] GetFocusedModulation(EngineSoundData data) =>
            data.FocusedResidualModulation?.Length == data.Rpm.Length * EngineSoundData.NoisePhaseBins
                ? data.FocusedResidualModulation : null;

        private static float[] GetBandModulation(EngineSoundData data) =>
            data.BandResidualModulation?.Length == data.Rpm.Length * EngineResidualNoise.BandCount * EngineSoundData.NoisePhaseBins
                ? data.BandResidualModulation : null;

        private static float RenderResidual(EngineResidualNoise noise, float[] levels, float[] modulation,
            float[] focused, float[] bandPower, int a, int b, float mix, double phase, uint seed, float below, out float attack)
        {
            const int bins = EngineSoundData.NoisePhaseBins;
            float focusedPower = focused == null ? -1 : ReadEnvelope(focused, a, b, mix, phase, bins);
            if (bandPower != null)
                return noise.Render(levels, a, b, mix, seed, out attack, focusedPower: focusedPower,
                    bandPower: bandPower, phase: phase, below: below);
            if (modulation == null)
                return noise.Render(levels, a, b, mix, seed, out attack, below: below);
            float body = ReadEnvelope(modulation, a * 2, b * 2, mix, phase, bins);
            float high = ReadEnvelope(modulation, a * 2 + 1, b * 2 + 1, mix, phase, bins);
            return noise.Render(levels, a, b, mix, seed, out attack,
                (float)Math.Sqrt(body), (float)Math.Sqrt(high), focusedPower, below: below);
        }

        private static float[] GetResonantAttacks(EngineSoundData data) =>
            EngineAttackData.HasAttacks(data.ResonantAttacks, data.Rpm.Length) ? data.ResonantAttacks : null;

        private static float ReadAttacks(float[] attacks, int a, int b, float mix, double phase, double frequency)
        {
            float first = EngineAttackData.Read(attacks, a, phase, frequency);
            return a == b ? first : Lerp(first, EngineAttackData.Read(attacks, b, phase, frequency), mix);
        }

        private static float DetailGain(float gain) => float.IsNaN(gain) ? 0 : Math.Max(0, Math.Min(2, gain));

        private static float MechanicalFilter(int rate) => (float)(1 - Math.Exp(-2 * Math.PI * 1600 / rate));

        private static float ReadEnvelope(float[] data, int a, int b, float mix, double phase,
            int bins = EngineSoundData.MechanicalPhaseBins)
        {
            double position = phase * bins;
            int i = (int)position, j = (i + 1) % bins;
            float fraction = (float)(position - i);
            return Lerp(Lerp(data[a * bins + i], data[a * bins + j], fraction),
                Lerp(data[b * bins + i], data[b * bins + j], fraction), mix);
        }

        private static uint LoopSeed(int index)
        {
            unchecked
            {
                uint value = (uint)index + 0x9E3779B9u;
                value = (value ^ (value >> 16)) * 0x21F0AAADu;
                value = (value ^ (value >> 15)) * 0x735A2D97u;
                return value ^ (value >> 15);
            }
        }

        private static float LoopNoise(int index) => (LoopSeed(index) >> 8) * (2f / 16777216f) - 1f;

        private static float[] ExtendKeys(float[] recorded)
        {
            float high = recorded[recorded.Length - 1];
            int extra = Math.Max(0, (int)Math.Ceiling(Math.Log((double)MaximumSupportedRpm / high) / Math.Log(1.125)));
            var keys = new float[recorded.Length + 4 + extra];
            for (int i = 0; i < 4; i++) keys[i] = recorded[0] * i / 4;
            Array.Copy(recorded, 0, keys, 4, recorded.Length);
            for (int i = recorded.Length + 4; i < keys.Length; i++)
                keys[i] = i == keys.Length - 1 ? MaximumSupportedRpm : keys[i - 1] * 1.125f;
            return keys;
        }

        // Short-lived scratch space shared by table preparation and WAV export.
        // Leave the profile untouched and copy only the orders we can repair.
        private sealed class HarmonicRepair
        {
            private const int Bands = EngineResidualNoise.BandCount;
            private readonly EngineSoundData data;
            private readonly int keys, stride;
            private readonly double[] total, power;
            private readonly float[] cosine, sine, spectrum;
            public readonly float[] Levels;

            public HarmonicRepair(EngineSoundData data)
            {
                this.data = data;
                keys = data.Rpm.Length;
                stride = Math.Min(96, data.Harmonics);
                cosine = new float[keys * stride];
                sine = new float[cosine.Length];
                spectrum = GetResidualSpectrum(data);
                Levels = (float[])spectrum?.Clone();
                total = new double[keys];
                power = new double[keys];
                for (int k = 0; k < keys; k++)
                {
                    Array.Copy(data.Cosine, k * data.Harmonics, cosine, k * stride, stride);
                    Array.Copy(data.Sine, k * data.Harmonics, sine, k * stride, stride);
                    for (int h = 0; h < stride; h++) total[k] += OrderPower(k * stride + h);
                }
                for (int h = 0; h < stride; h++)
                {
                    FillGaps(h);
                    ProtectInterpolation(h);
                }
                if (spectrum == null) return;
                SupportFadeIn();
                BalanceOvertones();
            }

            public void Read(int key, int h, float mix, out float a, out float b)
            {
                bool repaired = h < stride;
                int width = repaired ? stride : data.Harmonics;
                int index = key * width + h;
                var c = repaired ? cosine : data.Cosine;
                var s = repaired ? sine : data.Sine;
                a = c[index];
                b = s[index];
                if (mix <= 0) return;
                a = Lerp(a, c[index + width], mix);
                b = Lerp(b, s[index + width], mix);
            }

            private double OrderPower(int i)
            {
                double x = cosine[i], y = sine[i];
                return .5 * (x * x + y * y);
            }

            private static double NoisePower(float[] values, int key)
            {
                int start = key * Bands;
                double sum = 0;
                for (int i = start; i < start + Bands; i++) sum += values[i] * values[i];
                return sum;
            }

            // Only bridge one to three missing keys, within 20% of the left RPM.
            private void FillGaps(int h)
            {
                for (int k = 0; k < keys; k++) power[k] = OrderPower(k * stride + h);
                for (int left = 0; left < keys - 2; left++)
                {
                    // Both ends must carry this order clearly. A one-sided fade,
                    // a long gap or a change of register is not a missing key.
                    if (power[left] < Math.Max(1e-12, .012 * total[left])) continue;
                    int right = left + 1;
                    while (right < keys && right <= left + 4 && power[right] < .25 * power[left]) right++;
                    if (right == left + 1 || right >= keys || right > left + 4 ||
                        power[right] < .012 * total[right] || power[right] > 4 * power[left]) continue;
                    double span = data.Rpm[right] - data.Rpm[left];
                    if (span > .20 * data.Rpm[left]) continue;
                    double weak = Math.Min(power[left], power[right]);
                    int start = left * stride + h, end = right * stride + h;
                    double angle = Math.Atan2(sine[start], cosine[start]);
                    double change = Math.Atan2(sine[end], cosine[end]) - angle;
                    change = Math.Atan2(Math.Sin(change), Math.Cos(change));

                    for (int k = left + 1; k < right; k++)
                    {
                        if (power[k] > weak * .32) continue;
                        double t = (data.Rpm[k] - data.Rpm[left]) / span;
                        double reference = total[left] + t * (total[right] - total[left]);
                        int band = EngineResidualNoise.GetBand((h + 1) * data.Rpm[k] / (60.0 * data.RevolutionsPerCycle));
                        int index = k * Bands + band;
                        double excess = 0;
                        if (band >= 0 && spectrum != null)
                        {
                            double baseline = Math.Max(spectrum[left * Bands + band], spectrum[right * Bands + band]);
                            excess = spectrum[index] * spectrum[index] - baseline * baseline;
                        }
                        // Preserve natural notches unless the line vanishes, tonal
                        // power falls, or energy appears in the same noise band.
                        if (power[k] > .025 * weak && total[k] > .72 * reference && excess < .15 * weak) continue;
                        double target = Math.Sqrt(power[left]) * (1 - t) + Math.Sqrt(power[right]) * t;
                        double restored = Math.Min(1.5 * weak, target * target) * .85;
                        double phase = angle + change * t;
                        int i = k * stride + h;
                        cosine[i] = (float)(Math.Sqrt(2 * restored) * Math.Cos(phase));
                        sine[i] = (float)(Math.Sqrt(2 * restored) * Math.Sin(phase));
                        double added = restored - power[k];
                        power[k] = restored;

                        // Only reclaim excess energy once, even if several orders
                        // share a band. Never push the floor below its neighbors.
                        if (excess > 0)
                        {
                            double original = spectrum[index] * spectrum[index];
                            double remaining = Levels[index] * Levels[index] - added;
                            Levels[index] = (float)Math.Sqrt(Math.Max(original - excess, remaining));
                        }
                    }
                    left = right - 1;
                }
            }

            private void ProtectInterpolation(int h)
            {
                // At a phase difference above 120 degrees a linear crossfade
                // can lose more than half the amplitude. Approach the next
                // measured phase in steps of at most 60 degrees until rejoined.
                const double sin60 = .8660254037844386;
                bool rejoining = false;
                for (int k = 1; k < keys; k++)
                {
                    int i = k * stride + h, j = i - stride;
                    double a = cosine[j], b = sine[j], x = cosine[i], y = sine[i];
                    double norm = Math.Sqrt(power[k - 1] * power[k]);
                    double limit = rejoining ? norm : -norm;
                    rejoining = norm > 1e-12 && norm >= .01 * Math.Sqrt(total[k - 1] * total[k])
                        && a * x + b * y < limit;
                    if (!rejoining) continue;
                    double scale = Math.Sqrt(power[k] / power[k - 1]);
                    double sin = a * y < b * x ? -sin60 : sin60;
                    cosine[i] = (float)((.5 * a - sin * b) * scale);
                    sine[i] = (float)((.5 * b + sin * a) * scale);
                }
            }

            private void SupportFadeIn()
            {
                // If a recording begins in a fade-in, the first analysis window can
                // contain mostly silence. Support only orders already audible there.
                if (keys >= 3 && total[0] > 1e-12 &&
                    total[0] < .2 * Math.Min(total[1], total[2]) && data.Rpm[2] <= 1.12 * data.Rpm[0] &&
                    NoisePower(spectrum, 0) < .25 * Math.Min(NoisePower(spectrum, 1), NoisePower(spectrum, 2)))
                {
                    for (int h = 0; h < stride; h++)
                    {
                        if (OrderPower(h) < .01 * total[0]) continue;
                        double a = OrderPower(stride + h), b = OrderPower(2 * stride + h);
                        if (a < .015 * total[1] || b < .015 * total[2]) continue;
                        double gain = Math.Min(2.5, Math.Sqrt(.4 * Math.Min(a, b) / OrderPower(h)));
                        if (gain <= 1) continue;
                        cosine[h] *= (float)gain;
                        sine[h] *= (float)gain;
                    }
                }
            }

            // A bass-heavy profile can sound like hiss when the fundamental
            // falls below the speaker's range. Reinforce existing overtones
            // with power from the midrange residual and bass, keeping total power.
            private void BalanceOvertones()
            {
                int firstBand = EngineResidualNoise.GetBand(180), lastBand = EngineResidualNoise.GetBand(1000);
                var weights = new double[stride];
                for (int k = 0; k < keys; k++)
                {
                    if (total[k] <= 1e-12) continue;
                    int first = k * stride;
                    double hz = data.Rpm[k] / (60.0 * data.RevolutionsPerCycle);
                    double low = 0, upper = 0, background = 0, tone = 0;
                    for (int h = 0; h < stride; h++)
                    {
                        int i = first + h;
                        double energy = OrderPower(i);
                        double frequency = hz * (h + 1);
                        tone += energy;
                        low += energy * Unit((float)((95 - frequency) / 30));
                        weights[h] = SmoothStep((float)((frequency - 90) / 100)) *
                            SmoothStep((float)((1100 - frequency) / 350));
                        upper += energy * weights[h];
                    }
                    double bass = SmoothStep((float)((low / tone - .35) / .4));
                    if (bass == 0 || upper < .001 * tone) continue;
                    for (int band = firstBand; band <= lastBand; band++)
                    {
                        double noise = Levels[k * Bands + band];
                        background += noise * noise;
                    }
                    double noisePower = NoisePower(Levels, k);
                    if (noisePower <= 1e-12) continue;
                    double strength = bass * SmoothStep((float)((2.5 - upper / noisePower) / 2));
                    double transfer = strength * Math.Min(.12 * tone, .8 * upper);
                    if (transfer <= 0) continue;
                    double fromNoise = Math.Min(transfer, .4 * strength * background);
                    double normalize = (tone + fromNoise) / (tone + transfer);
                    for (int h = 0; h < stride; h++)
                    {
                        float gain = (float)Math.Sqrt(normalize * (1 + transfer * weights[h] / upper));
                        cosine[first + h] *= gain;
                        sine[first + h] *= gain;
                    }
                    if (fromNoise <= 0) continue;
                    float attenuation = (float)Math.Sqrt(1 - fromNoise / background);
                    for (int band = firstBand; band <= lastBand; band++)
                        Levels[k * Bands + band] *= attenuation;
                }
            }
        }

        private static float[][] BuildTables(EngineSoundData data, HarmonicRepair repaired, float[] keys,
            int sampleRate, out float[] noise)
        {
            var result = new float[keys.Length][];
            noise = new float[keys.Length * 3];
            int size = GetTableSize(data.Harmonics);
            var real = new double[size];
            var imag = new double[size];
            for (int i = 0; i < result.Length; i++)
            {
                int recorded = Math.Max(0, Math.Min(data.Rpm.Length - 1, i - 4));
                double highestFrequency = keys[Math.Min(i + 1, result.Length - 1)]
                    / (60.0 * data.RevolutionsPerCycle);
                GetExtension(data.Rpm, keys[i], out float below, out float above);
                Array.Clear(real, 0, size);
                Array.Clear(imag, 0, size);
                result[i] = BuildTable(data, repaired, recorded, 0, highestFrequency * 1.002, sampleRate, below, above, real, imag);
                noise[i * 3] = data.Residual[recorded * 3] * (1f + 0.10f * below);
                noise[i * 3 + 1] = data.Residual[recorded * 3 + 1] * (1f - 0.15f * below + 0.10f * above);
                noise[i * 3 + 2] = data.Residual[recorded * 3 + 2] * (1f - 0.35f * below + 0.20f * above);
            }
            return result;
        }

        private static void GetExtension(float[] recorded, float rpm, out float below, out float above)
        {
            float high = recorded[recorded.Length - 1];
            below = BelowRange(recorded[0], rpm);
            above = SmoothStep((rpm - high) / (0.65f * high));
        }

        private static float BelowRange(float minimum, float rpm) =>
            rpm >= minimum ? 0f : SmoothStep((minimum - rpm) / (0.75f * minimum));

        // Offset about 2 dB of harmonic level loss below the first key.
        // Keep texture unchanged because it also sets the phase and amplitude variation.
        private static float ResidualGain(float below) => 1f - .20f * below;

        private static float SmoothStep(float x)
        {
            x = Unit(x);
            return x * x * (3 - 2 * x);
        }

        private static int GetTableSize(int harmonics)
        {
            int size = TableLength;
            while (size < harmonics * 4) size <<= 1;
            return size;
        }

        private static float[] BuildTable(EngineSoundData data, HarmonicRepair repaired, int key, float mix,
            double frequency, int rate, float below, float above)
        {
            int size = GetTableSize(data.Harmonics);
            return BuildTable(data, repaired, key, mix, frequency, rate, below, above, new double[size], new double[size]);
        }

        private static float[] BuildTable(EngineSoundData data, HarmonicRepair repaired, int key, float mix,
            double frequency, int rate, float below, float above, double[] real, double[] imag)
        {
            int size = real.Length;
            var table = new float[size + 1];
            for (int h = 1; h <= data.Harmonics && h * frequency < rate * 0.48; h++)
            {
                repaired.Read(key, h - 1, mix, out float a, out float b);
                float taper = Unit((float)((rate * 0.48 - h * frequency) / (rate * 0.08)));
                // Retain the pulse at low RPM and soften the upper orders at high RPM.
                float upperOrders = h / (h + 12f);
                taper *= (1f - 0.30f * below) * (1f + 0.24f * below * upperOrders)
                    * (1f - 0.30f * above * upperOrders);
                real[h] = a * taper * 0.5;
                real[size - h] = real[h];
                imag[h] = -b * taper * 0.5;
                imag[size - h] = -imag[h];
            }
            EngineSoundFft.Transform(real, imag, inverse: true);
            for (int i = 0; i < size; i++) table[i] = (float)real[i];
            table[size] = table[0];
            return table;
        }

        private static float Read(float[] table, double phase)
        {
            double position = phase * (table.Length - 1);
            int index = (int)position;
            return Lerp(table[index], table[index + 1], (float)(position - index));
        }

        private static float PlaybackRpm(float fallback, float rpm)
        {
            if (float.IsNaN(rpm) || float.IsInfinity(rpm)) return fallback;
            return Math.Max(0, Math.Min(MaximumSupportedRpm, rpm));
        }

        private static float Unit(float x) => float.IsNaN(x) ? 0 : Math.Max(0, Math.Min(1, x));
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static float Lerp(float a, float b, float mix) => a + (b - a) * mix;
    }
}
