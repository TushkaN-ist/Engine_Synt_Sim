using System;
using System.Collections.Generic;
using System.Threading;

namespace RpmSynth.Editor
{
    internal static class MultiSweepMerger
    {
        private const int Bands = EngineResidualNoise.BandCount;
        private const int Bins = EngineSoundData.NoisePhaseBins;
        private const int MechanicalBins = EngineSoundData.MechanicalPhaseBins;
        private const double Tau = Math.PI * 2;

        // Represent a source at a requested speed, even when the sweeps have different key spacings.
        private readonly struct Frame
        {
            public readonly EngineSoundData Data;
            public readonly int Left;
            public readonly float Mix;
            public int Nearest => Mix < .5f ? Left : Left + 1;

            public Frame(EngineSoundData data, float rpm)
            {
                Data = data;
                var keys = data.Rpm;
                int i = Array.BinarySearch(keys, rpm);
                Left = Math.Min(keys.Length - 2, i < 0 ? ~i - 1 : i);
                Mix = (rpm - keys[Left]) / (keys[Left + 1] - keys[Left]);
            }

            public float Read(float[] values, int stride, int index = 0)
            {
                int pos = Left * stride + index;
                return Mix == 1 ? values[pos + stride] : values[pos] + Mix * (values[pos + stride] - values[pos]);
            }
        }

        public static EngineSoundData Merge(EngineSoundData[] parts, float[][] quality, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (parts == null || parts.Length == 0 || parts[0] == null || quality?.Length != parts.Length)
                throw new ArgumentException("Supply an analyzed sweep and quality scores for each selection.");

            int harmonics = 0;
            var keys = new SortedSet<float>();
            for (int p = 0; p < parts.Length; p++)
            {
                var d = parts[p];
                if (d == null || d.RevolutionsPerCycle != parts[0].RevolutionsPerCycle ||
                    d.Rpm == null || d.Rpm.Length < 2 || d.Harmonics < 1 || quality[p]?.Length != d.Rpm.Length)
                    throw new ArgumentException("Use sweeps with the same engine cycle and a quality score for each RPM key.");
                int n = d.Rpm.Length;
                void Check(float[] values, int stride, bool optional = true)
                {
                    if (optional && values == null) return;
                    if (values?.Length != (long)n * stride)
                        throw new ArgumentException("A sweep contains an incomplete audio layer.");
                }
                Check(d.Cosine, d.Harmonics, false);
                Check(d.Sine, d.Harmonics, false);
                Check(d.Residual, 3, false);
                Check(d.MechanicalEnvelope, MechanicalBins);
                Check(d.ResidualSpectrum, Bands);
                Check(d.ResidualModulation, 2 * Bins);
                Check(d.FocusedResidualModulation, Bins);
                Check(d.BandResidualModulation, Bands * Bins);
                Check(d.ResonantAttacks, EngineAttackData.Stride);
                Check(d.Partials, 2);
                if ((d.ResidualSpectrum == null) != (parts[0].ResidualSpectrum == null))
                    throw new ArgumentException("Reanalyze the sweeps with the same noise model before merging.");
                harmonics = Math.Max(harmonics, d.Harmonics);
                for (int i = 0; i < n; i++)
                {
                    float speed = d.Rpm[i], score = quality[p][i];
                    if (!(speed > 0 && speed <= EngineSoundSynth.MaximumSupportedRpm && score >= 0 && score <= 1)
                        || (i > 0 && speed <= d.Rpm[i - 1]))
                        throw new ArgumentException("Sweep keys must have increasing RPM and quality in the range 0–1.");
                    keys.Add(speed);
                }
            }

            var sorted = (EngineSoundData[])parts.Clone();
            Array.Sort(sorted, (a, b) => a.Rpm[0].CompareTo(b.Rpm[0]));
            float end = sorted[0].Rpm[sorted[0].Rpm.Length - 1];
            foreach (var d in sorted)
            {
                if (d.Rpm[0] - end > Math.Max(150, Math.Min(400, .1f * end)))
                    throw new ArgumentException($"No sweep covers {end:F0}–{d.Rpm[0]:F0} RPM. Select overlapping ranges.");
                end = Math.Max(end, d.Rpm[d.Rpm.Length - 1]);
            }
            var rpm = SelectKeys(keys, parts, token);
            float[] Layer(int stride, Predicate<EngineSoundData> present) =>
                Array.Exists(parts, present) ? new float[checked(rpm.Length * stride)] : null;
            int size = checked(rpm.Length * harmonics);
            var output = new EngineSoundData(parts[0].RevolutionsPerCycle, harmonics, rpm,
                new float[size], new float[size], new float[rpm.Length * 3],
                Layer(MechanicalBins, d => d.MechanicalEnvelope != null),
                Layer(Bands, d => d.ResidualSpectrum != null),
                Layer(EngineAttackData.Stride, d => d.ResonantAttacks != null),
                Layer(2 * Bins, d => d.ResidualModulation != null),
                Layer(Bins, d => d.FocusedResidualModulation != null),
                Layer(Bands * Bins, d => d.BandResidualModulation != null),
                Layer(2, d => d.Partials != null));

            var owner = new int[rpm.Length];
            for (int k = 0; k < rpm.Length; k++)
            {
                token.ThrowIfCancellationRequested();
                float best = -1;
                for (int p = 0; p < parts.Length; p++)
                {
                    if (!Covers(parts[p], rpm[k])) continue;
                    float score = new Frame(parts[p], rpm[k]).Read(quality[p], 1);
                    if (score <= best) continue;
                    owner[k] = p;
                    best = score;
                }
            }

            // Fade only at handoffs. Never borrow data outside a sweep's measured range.
            var weights = new float[parts.Length];
            var shifts = new int?[parts.Length];
            int previous = -1, handoff = -3;
            for (int k = 0; k < rpm.Length; k++)
            {
                token.ThrowIfCancellationRequested();
                Array.Clear(weights, 0, weights.Length);
                float total = 0;
                for (int j = Math.Max(0, k - 2); j <= Math.Min(rpm.Length - 1, k + 2); j++)
                {
                    int p = owner[j];
                    if (!Covers(parts[p], rpm[k])) continue;
                    // An isolated bad frame must not leak back through the crossfade.
                    float q = new Frame(parts[p], rpm[k]).Read(quality[p], 1);
                    float weight = (3 - Math.Abs(j - k)) * (.05f + q * q);
                    weights[p] += weight;
                    total += weight;
                }
                int main = owner[k];
                for (int p = 0; p < parts.Length; p++)
                    if (weights[p] > weights[main]) main = p;
                var primary = new Frame(parts[main], rpm[k]);
                shifts[main] ??= k == 0 ? 0 : Align(primary, output, k - 1);
                int shift = shifts[main].Value;
                Blend(primary, output, k, shift, weights[main] / total);
                CopyEvents(primary, output, k, shift);
                for (int p = 0; p < parts.Length; p++)
                {
                    if (p == main || weights[p] == 0) continue;
                    var source = new Frame(parts[p], rpm[k]);
                    shifts[p] ??= Align(source, output, k);
                    Blend(source, output, k, shifts[p].Value, weights[p] / total);
                }
                if (previous != main && k > 0) handoff = k;
                if (k - handoff < 3) LimitPhaseStep(output, k);
                if (handoff == k && output.Partials != null)
                {
                    int i = k * 2;
                    float a = output.Partials[i - 2], b = output.Partials[i];
                    // Unrelated partials must fade through silence instead of gliding in pitch.
                    if (a > 0 && b > 0 && Math.Abs(a - b) > .5f)
                        output.Partials[i] = output.Partials[i + 1] = 0;
                }
                previous = main;
            }
            return output;
        }

        private static bool Covers(EngineSoundData data, float rpm) =>
            rpm >= data.Rpm[0] && rpm <= data.Rpm[data.Rpm.Length - 1];

        // A shared crank shift can leave individual higher orders in opposition.
        // Follow the same 60 degree phase limit as the single-sweep analyzer.
        private static void LimitPhaseStep(EngineSoundData d, int key)
        {
            int first = key * d.Harmonics;
            for (int i = first; i < first + d.Harmonics; i++)
            {
                int j = i - d.Harmonics;
                double a = d.Cosine[j], b = d.Sine[j], x = d.Cosine[i], y = d.Sine[i];
                double from = a * a + b * b, to = x * x + y * y;
                if (from < 1e-18 || to < 1e-18 || a * x + b * y >= .5 * Math.Sqrt(from * to)) continue;
                double scale = Math.Sqrt(to / from);
                double sin = (a * y < b * x ? -1 : 1) * Math.Sin(Tau / 6);
                d.Cosine[i] = (float)((.5 * a - sin * b) * scale);
                d.Sine[i] = (float)((.5 * b + sin * a) * scale);
            }
        }

        // Keep real source keys and all range endpoints. Downsample densely overlapping
        // gears first so profile memory stays bounded as more gears are added.
        private static float[] SelectKeys(SortedSet<float> keys, EngineSoundData[] parts, CancellationToken token)
        {
            const int limit = 320;
            // Nearly coincident keys from different gears can turn a crossfade
            // into a jump within a fraction of one RPM. Keep at least the finest
            // source resolution while removing those redundant pairs.
            float minimumStep = 8;
            var selected = new SortedSet<float>();
            foreach (var d in parts)
            {
                selected.Add(d.Rpm[0]);
                selected.Add(d.Rpm[d.Rpm.Length - 1]);
                for (int i = 1; i < d.Rpm.Length; i++)
                    minimumStep = Math.Min(minimumStep, .4f * (d.Rpm[i] - d.Rpm[i - 1]));
            }
            if (selected.Count > limit)
                throw new ArgumentException("Select fewer sweeps to keep the profile within 320 RPM keys.");
            var distances = new float[keys.Count];
            for (int i = 0; i < distances.Length; i++) distances[i] = float.MaxValue;
            void Include(float speed)
            {
                int index = 0;
                foreach (float key in keys)
                {
                    distances[index] = Math.Min(distances[index], Math.Abs(speed - key));
                    index++;
                }
            }
            foreach (float speed in selected) Include(speed);
            while (selected.Count < limit && selected.Count < keys.Count)
            {
                token.ThrowIfCancellationRequested();
                float best = -1, candidate = 0;
                int i = 0;
                foreach (float key in keys)
                {
                    if (distances[i] > best) { best = distances[i]; candidate = key; }
                    i++;
                }
                if (best < minimumStep) break;
                selected.Add(candidate);
                Include(candidate);
            }
            var rpm = new float[selected.Count];
            selected.CopyTo(rpm);
            return rpm;
        }

        // Find a single crank angle per take. Changing it at every key would move transients.
        private static int Align(Frame source, EngineSoundData target, int key)
        {
            int count = Math.Min(32, source.Data.Harmonics);
            double best = double.NegativeInfinity;
            int shift = 0;
            for (int step = 0; step < Bins; step++)
            {
                double score = 0;
                for (int h = 0; h < count; h++)
                {
                    int i = key * target.Harmonics + h;
                    double angle = Tau * step * (h + 1) / Bins;
                    double a = source.Read(source.Data.Cosine, source.Data.Harmonics, h);
                    double b = source.Read(source.Data.Sine, source.Data.Harmonics, h);
                    score += (a * target.Cosine[i] + b * target.Sine[i]) * Math.Cos(angle)
                        + (b * target.Cosine[i] - a * target.Sine[i]) * Math.Sin(angle);
                }
                if (score > best) { best = score; shift = step; }
            }
            return shift;
        }

        private static void Blend(Frame source, EngineSoundData target, int key, int shift, float weight)
        {
            var d = source.Data;
            for (int h = 0; h < d.Harmonics; h++)
            {
                int i = key * target.Harmonics + h;
                double a = source.Read(d.Cosine, d.Harmonics, h), b = source.Read(d.Sine, d.Harmonics, h);
                double angle = Tau * shift * (h + 1) / Bins;
                double c = Math.Cos(angle), s = Math.Sin(angle);
                double x = a * c + b * s, y = b * c - a * s;
                // Interpolate magnitudes separately so opposite phases cannot erase an order.
                double u = target.Cosine[i], v = target.Sine[i];
                double length = Math.Sqrt(u * u + v * v);
                if (length > 1e-12)
                {
                    double scale = 1 + weight * Math.Sqrt(x * x + y * y) / length;
                    target.Cosine[i] = (float)(u * scale);
                    target.Sine[i] = (float)(v * scale);
                }
                else
                {
                    target.Cosine[i] = (float)(x * weight);
                    target.Sine[i] = (float)(y * weight);
                }
            }

            void Mix(float[] src, float[] dst, int stride, int bins = 1, float fallback = 0)
            {
                if (dst == null) return;
                int rotation = shift * bins / Bins;
                for (int i = 0; i < stride; i++)
                {
                    int index = i + rotation;
                    if (i % bins + rotation >= bins) index -= bins;
                    dst[key * stride + i] += weight * (src == null ? fallback : source.Read(src, stride, index));
                }
            }
            Mix(d.Residual, target.Residual, 3);
            Mix(d.ResidualSpectrum, target.ResidualSpectrum, Bands);
            Mix(d.MechanicalEnvelope, target.MechanicalEnvelope, MechanicalBins, MechanicalBins);
            Mix(d.ResidualModulation, target.ResidualModulation, 2 * Bins, Bins, 1);
            Mix(d.FocusedResidualModulation, target.FocusedResidualModulation, Bins, Bins, 1);
            Mix(d.BandResidualModulation, target.BandResidualModulation, Bands * Bins, Bins, 1);
        }

        // Attack slots and fractional orders can represent unrelated sounds across takes.
        // Select an intact event, leaving interpolation between keys to the renderer.
        private static void CopyEvents(Frame source, EngineSoundData target, int key, int shift)
        {
            if (target.Partials != null && source.Data.Partials != null)
                Array.Copy(source.Data.Partials, 2 * source.Nearest, target.Partials, 2 * key, 2);
            if (target.ResonantAttacks == null) return;
            var attacks = source.Data.ResonantAttacks;
            for (int slot = 0; slot < EngineAttackData.Slots; slot++)
            {
                int index = slot * (EngineAttackData.Samples + 1);
                int i = source.Nearest * EngineAttackData.Stride + index;
                int j = key * EngineAttackData.Stride + index;
                target.ResonantAttacks[j] = -1;
                if (attacks == null || attacks[i] < 0) continue;
                float phase = attacks[i] - (float)shift / Bins;
                target.ResonantAttacks[j] = phase < 0 ? phase + 1 : phase;
                Array.Copy(attacks, i + 1, target.ResonantAttacks, j + 1, EngineAttackData.Samples);
            }
        }
    }
}
