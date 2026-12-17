using System;
using System.Collections.Generic;
using System.Threading;

namespace RpmSynth.Editor
{
    internal static class MultiSweepAnalyzer
    {
        public const float DefaultPadding = .1f;

        public static SweepAnalyzer.Result Analyze(float[] mono, int sampleRate, int cylinders, int revolutions,
            float minimum, float maximum, CancellationToken token, int trackingHarmonic = 0, float[] shifts = null,
            int referenceHarmonic = 0, SweepAnalyzer.RpmAnchor[] guides = null, float padding = DefaultPadding)
        {
            token.ThrowIfCancellationRequested();
            if (sampleRate < 8000 || mono.Length < sampleRate * .8)
                throw new ArgumentException("Select at least 0.8 seconds at 8 kHz or higher.");
            if (!(padding >= 0 && padding <= 1))
                throw new ArgumentException("Shift padding must be between 0 and 1 second.");
            if (shifts == null)
                shifts = MultiSweepDetector.Detect(mono, sampleRate, revolutions,
                    trackingHarmonic > 0 ? trackingHarmonic : cylinders, minimum, maximum, token);
            if (shifts.Length == 0)
                return SweepAnalyzer.Analyze(mono, sampleRate, cylinders, revolutions, minimum, maximum,
                    token, trackingHarmonic, guidePoints: guides, referenceHarmonic: referenceHarmonic);

            // Validate every cut up front. A guide in a shift must never be silently
            // moved to the first or last frame of an adjacent sweep.
            int count = shifts.Length + 1;
            var starts = new int[count];
            var ends = new int[count];
            ends[count - 1] = mono.Length;
            int guard = (int)Math.Round(padding * sampleRate);
            for (int i = 0; i < shifts.Length; i++)
            {
                if (!(shifts[i] > 0 && shifts[i] < mono.Length / (double)sampleRate))
                    throw new ArgumentException($"Shift {i + 1} must be inside the selection.");
                int center = (int)Math.Round(shifts[i] * sampleRate);
                starts[i + 1] = center + guard;
                ends[i] = center - guard;
            }
            for (int i = 0; i < count; i++)
                if (ends[i] - starts[i] < .8 * sampleRate)
                    throw new ArgumentException($"Sweep {i + 1} needs at least 0.8 s after trimming. Move or remove a shift marker, or reduce shift padding.");

            var localGuides = new List<SweepAnalyzer.RpmAnchor>[count];
            if (guides != null)
                foreach (var guide in guides)
                {
                    int frame = (int)Math.Round(guide.Time * sampleRate);
                    int index = 0;
                    while (index < count - 1 && frame >= starts[index + 1]) index++;
                    if (index < count - 1 && frame >= ends[index])
                        throw new ArgumentException($"A track point or harmonic pair falls inside shift {index + 1}. Move it onto a rising sweep.");
                    if (localGuides[index] == null) localGuides[index] = new List<SweepAnalyzer.RpmAnchor>();
                    localGuides[index].Add(new SweepAnalyzer.RpmAnchor(guide.Time - (float)starts[index] / sampleRate, guide.Rpm));
                }

            var parts = new EngineSoundData[count];
            var quality = new float[count][];
            var times = new List<float>();
            var rpm = new List<float>();
            var strength = new List<float>();
            var display = new List<float[]>();
            var result = new SweepAnalyzer.Result { Shifts = (float[])shifts.Clone(), SweepStarts = new int[count] };
            for (int i = 0; i < count; i++)
            {
                token.ThrowIfCancellationRequested();
                var samples = new float[ends[i] - starts[i]];
                Array.Copy(mono, starts[i], samples, 0, samples.Length);
                SweepAnalyzer.Result part;
                try
                {
                    part = SweepAnalyzer.Analyze(samples, sampleRate, cylinders, revolutions, minimum, maximum,
                        token, trackingHarmonic, guidePoints: localGuides[i]?.ToArray(), referenceHarmonic: referenceHarmonic);
                }
                catch (Exception ex) when (ex is ArgumentException || ex is InvalidOperationException)
                {
                    throw new InvalidOperationException($"Sweep {i + 1} of {count}. {ex.Message}");
                }
                parts[i] = part.Data;
                quality[i] = EvaluateQuality(samples, sampleRate, part);
                result.TrackingOrder = part.TrackingOrder;
                result.TrackingSource = part.TrackingSource;
                result.ReferenceOrder = part.ReferenceOrder;
                result.CorrectedHarmonicJump |= part.CorrectedHarmonicJump;
                result.RecoveredSegments += part.RecoveredSegments;
                result.SpectrogramMaxHz = part.SpectrogramMaxHz;
                result.SweepStarts[i] = times.Count;
                float offset = (float)starts[i] / sampleRate;
                foreach (float time in part.Times) times.Add(time + offset);
                rpm.AddRange(part.TrackedRpm);
                strength.AddRange(part.Strength);
                display.AddRange(part.Spectrogram);
            }
            result.Times = times.ToArray();
            result.TrackedRpm = rpm.ToArray();
            result.Strength = strength.ToArray();
            result.Spectrogram = display.ToArray();
            result.Data = MultiSweepMerger.Merge(parts, quality, token);
            return result;
        }

        // Score the source around each RPM key, before any blending. Prefer a
        // clear, steady ridge with enough clean cycles on either side of the key.
        private static float[] EvaluateQuality(float[] samples, int rate, SweepAnalyzer.Result part)
        {
            var data = part.Data;
            var track = part.TrackedRpm;
            var quality = new float[data.Rpm.Length];
            int frame = 0;
            for (int k = 0; k < quality.Length; k++)
            {
                float rpm = data.Rpm[k];
                while (frame + 1 < track.Length && track[frame + 1] <= rpm) frame++;
                int a = Math.Max(0, frame - 4), b = Math.Min(track.Length - 1, frame + 4);
                double rise = (track[b] - track[a]) / rpm;
                double jitter = Math.Abs(track[b] + track[a] - 2 * track[frame]) / rpm;
                double stability = 1 / (1 + 3 * rise + 12 * jitter);
                double contrast = 0;
                for (int j = a; j <= b; j++) contrast += Math.Max(0, part.Strength[j]);
                contrast = Math.Min(1, contrast / (4 * (b - a + 1)));

                double tonal = 0, noise = 0;
                for (int i = k * data.Harmonics; i < (k + 1) * data.Harmonics; i++)
                    tonal += .5 * (data.Cosine[i] * data.Cosine[i] + data.Sine[i] * data.Sine[i]);
                for (int i = k * EngineResidualNoise.BandCount; i < (k + 1) * EngineResidualNoise.BandCount; i++)
                    noise += data.ResidualSpectrum[i] * data.ResidualSpectrum[i];
                double clarity = tonal / (tonal + noise + 1e-12);

                int center = (int)(part.Times[frame] * rate);
                int radius = (int)(rate * Math.Max(.05, 120.0 * data.RevolutionsPerCycle / rpm));
                int start = Math.Max(0, center - radius), end = Math.Min(samples.Length, center + radius);
                int clipped = 0;
                for (int j = start; j < end; j++)
                    if (Math.Abs(samples[j]) >= .999f) clipped++;
                double clean = 1 / (1 + 80.0 * clipped / (end - start));
                double coverage = (end - start) / (2.0 * radius);
                quality[k] = (float)(coverage * clean * (.4 * clarity + .3 * stability + .3 * contrast));
            }
            return quality;
        }
    }
}
