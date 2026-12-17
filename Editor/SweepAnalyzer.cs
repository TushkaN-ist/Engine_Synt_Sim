using System;
using System.Collections.Generic;
using System.Threading;

namespace RpmSynth.Editor
{
    internal static class SweepAnalyzer
    {
        internal readonly struct RpmAnchor
        {
            public readonly float Time, Rpm;

            public RpmAnchor(float time, float rpm)
            {
                Time = time;
                Rpm = rpm;
            }
        }

        internal enum TrackingOrderSource
        {
            Cylinders,
            RpmAnchors,
            Manual,
            HarmonicPair
        }

        internal sealed class Result
        {
            public EngineSoundData Data;
            public float[] Times, TrackedRpm, Strength;
            public float[] Shifts = Array.Empty<float>();
            public int[] SweepStarts = { 0 };
            public float[][] Spectrogram;
            public float SpectrogramMaxHz;
            public int TrackingOrder;
            public int ReferenceOrder;
            public int SupportingOrder;
            public TrackingOrderSource TrackingSource;
            public bool CorrectedHarmonicJump;
            public int RecoveredSegments;
        }

        private const int CandidateCount = 320;
        private const int SpectrumSize = 4096;
        // Keep enough phase samples to measure short high-frequency attacks near idle.
        private const int AnalysisFftSize = 16384;
        private const int WindowCycles = 4;
        private const int DisplayBins = 128;
        private const int BaseHarmonics = 96, MaximumHarmonics = 1536;
        private const double MaximumHarmonicHz = 8500;
        private const double Tau = 2 * Math.PI;

        public static Result Analyze(float[] mono, int sampleRate, int cylinders, int revolutions,
            float minimum, float maximum, CancellationToken token, int trackingHarmonic = 0,
            RpmAnchor[] anchors = null, RpmAnchor[] guidePoints = null, int referenceHarmonic = 0)
        {
            if (sampleRate < 8000 || mono.Length < sampleRate * 0.8)
                throw new ArgumentException("Use a recording at least 0.8 seconds long with a sample rate of 8 kHz or higher.");

            int decimation = Math.Max(1, sampleRate / 12000);
            double rate = (double)sampleRate / decimation;
            var reduced = new float[mono.Length / decimation];
            for (int i = 0; i < reduced.Length; i++)
            {
                double mean = 0;
                for (int j = 0; j < decimation; j++) mean += mono[i * decimation + j];
                reduced[i] = (float)(mean / decimation);
            }

            int window = Math.Min(SpectrumSize, (int)(rate * 0.09) | 1);
            int hop = (int)(rate * 0.025);
            int frames = (reduced.Length - window) / hop + 1;
            double dt = hop / rate;
            double firstTime = (window - 1) * 0.5 / rate;
            var anchorFrames = GetAnchorFrames(anchors, frames, firstTime, dt);
            var pins = BuildTrackingPins(anchors, anchorFrames, guidePoints, frames, firstTime, dt, minimum, maximum);
            int trackedOrder = trackingHarmonic;
            var trackingSource = referenceHarmonic > 0 ? TrackingOrderSource.HarmonicPair : TrackingOrderSource.Manual;
            if (trackedOrder == 0)
            {
                if (anchors != null)
                    trackedOrder = EstimateOrderAtAnchors(reduced, rate, revolutions, anchors, token);
                trackingSource = trackedOrder > 0 ? TrackingOrderSource.RpmAnchors : TrackingOrderSource.Cylinders;
                if (trackedOrder == 0) trackedOrder = cylinders;
            }
            var speeds = new float[CandidateCount];
            double logRange = Math.Log(maximum / minimum);
            for (int i = 0; i < speeds.Length; i++)
                speeds[i] = (float)(minimum * Math.Exp(logRange * i / (speeds.Length - 1)));
            if (pins.Length > 0)
            {
                var candidates = new SortedSet<float>(speeds);
                foreach (var pin in pins) candidates.Add(pin.Rpm);
                speeds = new float[candidates.Count];
                candidates.CopyTo(speeds);
            }

            var result = new Result
            {
                Times = new float[frames],
                TrackedRpm = new float[frames],
                Strength = new float[frames],
                Spectrogram = new float[frames][],
                TrackingOrder = trackedOrder,
                ReferenceOrder = referenceHarmonic,
                TrackingSource = trackingSource,
                SpectrogramMaxHz = (float)Math.Min(rate / 2, maximum * Math.Max(trackedOrder, cylinders) * 5 / (60 * revolutions))
            };
            var scores = new float[frames, speeds.Length];
            var ridgeEvidence = pins.Length == 0 && referenceHarmonic == 0 ? new float[frames, speeds.Length] : null;
            var parents = new ushort[frames, speeds.Length];
            var frameEnergy = new double[frames];
            var previous = new float[speeds.Length];
            var current = new float[speeds.Length];
            var real = new double[SpectrumSize];
            var imag = new double[SpectrumSize];
            var power = new double[SpectrumSize / 2 + 1];
            double resolution = (double)SpectrumSize / window;
            double peakEnergy = 0;
            int nextPin = 0;
            for (int frame = 0; frame < frames; frame++)
            {
                token.ThrowIfCancellationRequested();
                int start = frame * hop;
                result.Times[frame] = (float)((start + (window - 1) * 0.5) / rate);
                Array.Clear(real, 0, real.Length);
                Array.Clear(imag, 0, imag.Length);
                double energy = 0;
                double mean = 0;
                for (int i = 0; i < window; i++) mean += reduced[start + i];
                mean /= window;
                for (int i = 0; i < window; i++)
                {
                    double value = reduced[start + i] - mean;
                    energy += value * value;
                    real[i] = value * Hann(i, window - 1);
                }
                frameEnergy[frame] = energy / window;
                peakEnergy = Math.Max(peakEnergy, frameEnergy[frame]);
                EngineSoundFft.Transform(real, imag);
                for (int i = 0; i < power.Length; i++)
                    power[i] = Math.Sqrt(real[i] * real[i] + imag[i] * imag[i]);

                var display = new float[DisplayBins];
                for (int i = 0; i < display.Length; i++)
                    display[i] = (float)(20 * Math.Log10(1e-8 + Sample(power,
                        i * result.SpectrogramMaxHz * SpectrumSize / (rate * (DisplayBins - 1))) * 4 / window));
                result.Spectrogram[frame] = display;

                double floor = 0.001;
                for (int i = 1; i < power.Length; i++) floor += power[i] / (power.Length - 1);
                float segmentLow = minimum, segmentHigh = maximum, expected = 0;
                double maxRise = 20000 * dt, velocityScale = 6000;
                int pinned = -1;
                while (nextPin < pins.Length && frame > pins[nextPin].Frame) nextPin++;
                if (nextPin > 0) segmentLow = pins[nextPin - 1].Rpm;
                if (nextPin < pins.Length)
                {
                    segmentHigh = pins[nextPin].Rpm;
                    if (frame == pins[nextPin].Frame) pinned = Array.BinarySearch(speeds, segmentHigh);
                    if (nextPin > 0)
                    {
                        int a = pins[nextPin - 1].Frame, b = pins[nextPin].Frame;
                        expected = segmentLow + (segmentHigh - segmentLow) * (frame - a) / (b - a);
                        double averageRise = (segmentHigh - segmentLow) / (b - a);
                        maxRise = Math.Max(maxRise, 4 * averageRise);
                        velocityScale = Math.Max(velocityScale, averageRise / dt);
                    }
                }
                int first = 0;
                for (int i = 0; i < speeds.Length; i++)
                {
                    current[i] = float.NegativeInfinity;
                    if (pins.Length > 0 && ((pinned >= 0 && i != pinned)
                        || speeds[i] < segmentLow || speeds[i] > segmentHigh)) continue;
                    double firingBin = speeds[i] * trackedOrder * SpectrumSize / (60 * revolutions * rate);
                    float score = CombScore(power, firingBin, floor, resolution, out float ridge);
                    if (ridgeEvidence != null) ridgeEvidence[frame, i] = ridge;
                    if (referenceHarmonic > 0)
                        score += PairEvidence(power, firingBin / trackedOrder, trackedOrder, referenceHarmonic, floor, resolution);
                    if (expected > 0)
                    {
                        // Prefer the expected harmonic without forcing a straight RPM ramp between anchors.
                        double distance = Math.Log(speeds[i] / expected);
                        score -= (float)(22 * distance * distance);
                    }
                    scores[frame, i] = score;
                    if (frame == 0)
                    {
                        current[i] = score;
                        continue;
                    }

                    while (speeds[i] - speeds[first] > maxRise) first++;
                    float best = float.NegativeInfinity;
                    int bestParent = i;
                    for (int j = first; j <= i; j++)
                    {
                        double velocity = (speeds[i] - speeds[j]) / dt / velocityScale;
                        float value = previous[j] - (float)(0.009 * velocity * velocity);
                        if (value <= best) continue;
                        best = value;
                        bestParent = j;
                    }
                    current[i] = score + best;
                    parents[frame, i] = (ushort)bestParent;
                }
                (previous, current) = (current, previous);
            }

            int candidate = 0;
            for (int i = 1; i < speeds.Length; i++)
                if (previous[i] > previous[candidate]) candidate = i;
            if (float.IsNegativeInfinity(previous[candidate]))
                throw new InvalidOperationException("Could not connect the tracking points. Check that RPM rises across the selected section.");
            for (int i = frames - 1; i >= 0; i--)
            {
                result.TrackedRpm[i] = speeds[candidate];
                result.Strength[i] = scores[i, candidate];
                candidate = parents[i, candidate];
            }

            if (peakEnergy < 1e-8)
                throw new InvalidOperationException("The recording is too quiet to analyze.");
            if (ridgeEvidence != null)
                result.CorrectedHarmonicJump = TryCorrectHarmonicJump(result, speeds, scores, ridgeEvidence,
                    parents, reduced, rate, revolutions, dt, token);
            int from = 0, to = frames - 1;
            if (anchorFrames == null)
            {
                int firstRequired = pins.Length == 0 ? to : pins[0].Frame;
                int lastRequired = pins.Length == 0 ? from : pins[pins.Length - 1].Frame;
                while (from < firstRequired && from < to && !Usable(result.Strength[from], frameEnergy[from], peakEnergy)) from++;
                while (to > lastRequired && to > from && !Usable(result.Strength[to], frameEnergy[to], peakEnergy)) to--;
            }
            if (to - from < 8 || result.TrackedRpm[to] - result.TrackedRpm[from] < 100)
                throw new InvalidOperationException("Could not detect an RPM sweep. Check the selected section, cylinder count, and RPM search range.");

            if (pins.Length == 0)
                RefineTrack(result.TrackedRpm, speeds, scores);
            else
                SmoothPinnedTrack(result.TrackedRpm, pins);
            result.RecoveredSegments = RecoverOrderSwitches(result, reduced, rate, revolutions,
                speeds, parents, pins, from, to, dt, token);
            result.CorrectedHarmonicJump |= result.RecoveredSegments > 0;
            RefineHarmonics(result, reduced, rate, revolutions, dt, from, to, pins, token);
            result.Data = Extract(mono, sampleRate, revolutions, result, from, to, dt, token);
            return result;
        }

        private static int[] GetAnchorFrames(RpmAnchor[] anchors, int frames, double firstTime, double dt)
        {
            if (anchors == null) return null;
            if (anchors.Length < 2) throw new ArgumentException("Enter at least two RPM anchors.");
            var indices = new int[anchors.Length];
            indices[indices.Length - 1] = frames - 1;
            for (int i = 1; i < indices.Length; i++)
            {
                if (i < indices.Length - 1)
                    indices[i] = (int)Math.Round((anchors[i].Time - firstTime) / dt);
                if (!(anchors[i].Rpm > anchors[i - 1].Rpm) || indices[i] <= indices[i - 1]
                    || (i < indices.Length - 1 && indices[i] >= frames - 1))
                    throw new ArgumentException("RPM anchors must increase in time and RPM. Keep checkpoints inside the sweep and at least one analysis frame apart.");
            }
            return indices;
        }

        private readonly struct TrackingPin
        {
            public readonly int Frame;
            public readonly float Rpm;

            public TrackingPin(int frame, float rpm)
            {
                Frame = frame;
                Rpm = rpm;
            }
        }

        private static TrackingPin[] BuildTrackingPins(RpmAnchor[] anchors, int[] anchorFrames, RpmAnchor[] guides,
            int frames, double firstTime, double dt, float minimum, float maximum)
        {
            if (anchorFrames == null && (guides == null || guides.Length == 0)) return Array.Empty<TrackingPin>();
            var pins = new List<TrackingPin>();
            if (anchorFrames != null)
                for (int i = 0; i < anchorFrames.Length; i++)
                    pins.Add(new TrackingPin(anchorFrames[i], anchors[i].Rpm));
            if (guides != null)
                foreach (var guide in guides)
                {
                    int frame = Math.Max(0, Math.Min(frames - 1, (int)Math.Round((guide.Time - firstTime) / dt)));
                    pins.Add(new TrackingPin(frame, guide.Rpm));
                }
            pins.Sort((a, b) => a.Frame.CompareTo(b.Frame));
            for (int i = 0; i < pins.Count; i++)
            {
                var pin = pins[i];
                if (!(pin.Rpm >= minimum && pin.Rpm <= maximum))
                    throw new ArgumentException($"A tracking point at {pin.Rpm:F0} RPM is outside the search limits. Adjust the point or the RPM range.");
                if (i == 0) continue;
                if (pin.Frame == pins[i - 1].Frame)
                    throw new ArgumentException("Two tracking points fall on the same analysis frame. Keep points and RPM anchors at least 25 ms apart.");
                if (pin.Rpm < pins[i - 1].Rpm)
                    throw new ArgumentException("Tracking points must follow rising RPM. Check the chosen lines and points.");
            }
            return pins.ToArray();
        }

        private static void SmoothPinnedTrack(float[] rpm, TrackingPin[] pins)
        {
            var raw = (float[])rpm.Clone();
            int next = 0;
            for (int i = 1; i < rpm.Length - 1; i++)
            {
                while (next < pins.Length && pins[next].Frame < i) next++;
                if (next < pins.Length && pins[next].Frame == i) continue;
                rpm[i] = (raw[i - 1] + 2 * raw[i] + raw[i + 1]) * 0.25f;
            }
        }

        private static float PairEvidence(double[] power, double cycleBin, int primaryOrder, int referenceOrder,
            double floor, double resolution)
        {
            // Follow both selected ridges, then use weaker cycle orders as supporting evidence.
            double reference = LineContrast(power, cycleBin * referenceOrder, cycleBin, floor, resolution);
            double support = 0, weight = 0;
            for (int order = 1; order <= 16 && cycleBin * order < power.Length - 2; order++)
            {
                if (order == primaryOrder || order == referenceOrder) continue;
                double w = 1 / Math.Sqrt(order);
                support += w * LineContrast(power, cycleBin * order, cycleBin, floor, resolution);
                weight += w;
            }
            return (float)(.8 * reference + (weight > 0 ? .55 * support / weight : 0));
        }

        private static double LineContrast(double[] power, double center, double spacing, double floor, double resolution)
        {
            if (center < resolution || center >= power.Length - 2) return 0;
            double side = Math.Min(spacing * .45, 1.5 * resolution);
            double background = floor + (Sample(power, center - side) + Sample(power, center + side)) * .35;
            return Math.Log(1 + Sample(power, center) / background);
        }

        private static bool Usable(float strength, double energy, double peak)
            => strength > 1.5f && energy > peak * 0.0008;

        private const int MaximumAutomaticTrackingOrder = 16;
        private const double EstimateWindowSeconds = 0.19;
        private const double AnchorTolerance = 0.03;

        private sealed class OrderSpectrum
        {
            private readonly double[] real = new double[SpectrumSize], imag = new double[SpectrumSize];
            private readonly double[] power = new double[SpectrumSize / 2 + 1];
            private readonly int window;
            private double floor;
            public readonly double BinsPerHz;
            public double Resolution => (double)SpectrumSize / window;

            public OrderSpectrum(double rate)
            {
                window = Math.Min(SpectrumSize, (int)Math.Round(rate * EstimateWindowSeconds));
                BinsPerHz = SpectrumSize / rate;
            }

            public void Read(float[] samples, int center)
            {
                int first = Math.Max(0, Math.Min(samples.Length - window, center - window / 2));
                double mean = 0;
                for (int i = 0; i < window; i++) mean += samples[first + i];
                mean /= window;
                Array.Clear(real, 0, real.Length);
                Array.Clear(imag, 0, imag.Length);
                for (int i = 0; i < window; i++) real[i] = (samples[first + i] - mean) * Hann(i, window - 1);
                EngineSoundFft.Transform(real, imag);
                floor = 0.001;
                for (int i = 0; i < power.Length; i++)
                {
                    power[i] = Math.Sqrt(Power(real, imag, i));
                    if (i != 0) floor += power[i] / (power.Length - 1);
                }
            }

            public float Score(double bin)
                => bin >= Resolution * 2 && bin * 2 < power.Length - 2
                    ? CombScore(power, bin, floor, Resolution) : 0;

            public double RidgeStrength(double bin)
            {
                if (bin < 2 * Resolution || bin >= power.Length - 2) return 0;
                double side = Math.Max(1.3 * Resolution, bin * .025);
                double off = (Sample(power, bin - side) + Sample(power, bin + side)) * .5;
                return Math.Log(1 + Sample(power, bin) / (floor + .32 * off));
            }

            // Count distinct spectral lines instead of giving the loudest ridge a veto.
            // A genuine change of engine speed moves all orders together.
            private readonly double[] peaks = new double[SpectrumSize / 2];
            private readonly double[] weights = new double[SpectrumSize / 2];
            private int count;
            public int PeakCount => count;

            public void FindPeaks()
            {
                double maximum = 0;
                for (int i = 1; i < power.Length; i++) maximum = Math.Max(maximum, power[i]);
                double threshold = Math.Max(4 * floor, .045 * maximum);
                count = 0;
                for (int i = (int)Math.Ceiling(2 * Resolution); i < power.Length - 1; i++)
                {
                    double a = power[i - 1], b = power[i], c = power[i + 1];
                    if (b < threshold || b <= a || b <= c) continue;
                    peaks[count] = i + .5 * (c - a) / (2 * b - a - c);
                    weights[count++] = Math.Min(1, b / (.15 * maximum));
                }
            }

            public double Agreement(double spacing)
            {
                double score = 0, strongest = 0;
                int previous = 0;
                double width = Math.Min(.2, Math.Max(.07, .65 * Resolution / spacing));
                for (int i = 0; i < count; i++)
                {
                    double order = peaks[i] / spacing;
                    int nearest = (int)(order + .5);
                    if (nearest > 48) break;
                    double distance = Math.Abs(order - nearest) / width;
                    if (nearest == 0 || distance >= 1) continue;
                    if (nearest != previous)
                    {
                        score += strongest;
                        strongest = 0;
                        previous = nearest;
                    }
                    strongest = Math.Max(strongest, weights[i] * (1 - distance * distance));
                }
                return score + strongest;
            }
        }

        private static int EstimateOrderAtAnchors(float[] samples, double rate, int revolutions, RpmAnchor[] anchors,
            CancellationToken token)
        {
            var spectrum = new OrderSpectrum(rate);
            var totals = new double[MaximumAutomaticTrackingOrder + 1];
            var nearBest = new int[totals.Length];
            var scores = new float[totals.Length];
            double lastTime = double.NegativeInfinity;
            int observations = 0;
            foreach (var anchor in anchors)
            {
                token.ThrowIfCancellationRequested();
                double time = Math.Max(EstimateWindowSeconds / 2,
                    Math.Min(samples.Length / rate - EstimateWindowSeconds / 2, anchor.Time));
                if (time - lastTime < EstimateWindowSeconds) continue;
                spectrum.Read(samples, (int)Math.Round(time * rate));
                int winner = 1;
                for (int order = 1; order <= MaximumAutomaticTrackingOrder; order++)
                {
                    double bin = anchor.Rpm * order * spectrum.BinsPerHz / (60 * revolutions);
                    scores[order] = float.NegativeInfinity;
                    for (int offset = -2; offset <= 2; offset++)
                    {
                        double candidate = bin * (1 + offset * AnchorTolerance / 2);
                        float score = spectrum.Score(candidate) - .15f * Math.Abs(offset);
                        scores[order] = Math.Max(scores[order], score);
                    }
                    if (scores[order] > scores[winner]) winner = order;
                }
                if (scores[winner] < 2) continue;
                observations++;
                lastTime = time;
                for (int order = 1; order <= MaximumAutomaticTrackingOrder; order++)
                {
                    totals[order] += scores[order];
                    if (scores[order] >= scores[winner] - .45f) nearBest[order]++;
                }
            }

            if (observations < 2) return 0;
            int best = 1;
            for (int order = 2; order <= MaximumAutomaticTrackingOrder; order++)
                if (totals[order] > totals[best]) best = order;
            double runnerUp = double.NegativeInfinity;
            for (int order = 1; order <= MaximumAutomaticTrackingOrder; order++)
                if (order != best) runnerUp = Math.Max(runnerUp, totals[order]);
            double lead = (totals[best] - runnerUp) / observations;
            if (lead < .25 || nearBest[best] * 4 < observations * 3)
                return 0;
            return best;
        }

        private static float CombScore(double[] power, double fundamental, double floor, double resolution)
            => CombScore(power, fundamental, floor, resolution, out _);

        private static float CombScore(double[] power, double fundamental, double floor, double resolution, out float ridge)
        {
            ridge = 0;
            double score = 0, weightSum = 0;
            for (int h = 1; h <= 7 && fundamental * h < power.Length - 2; h++)
            {
                double weight = h == 1 ? 2.7 : 1 / Math.Sqrt(h);
                double center = fundamental * h;
                double side = Math.Min(fundamental * 0.43, Math.Max(resolution * 1.3, center * 0.035));
                double on = Sample(power, center);
                double off = 0.5 * (Sample(power, center - side) + Sample(power, center + side));
                double background = floor + off * 0.32;
                double contrast = Math.Log(1 + on / background);
                if (h == 1) ridge = (float)contrast;
                score += weight * contrast;
                weightSum += weight;
            }
            if (weightSum == 0) return 0;
            double between = (Sample(power, 1.5 * fundamental) + Sample(power, 2.5 * fundamental)) * 0.5;
            double first = Sample(power, fundamental);
            double second = Sample(power, 2 * fundamental);
            double octavePenalty = Math.Log(1 + 0.30 * second / (floor + first));
            return (float)(2 * score / weightSum - 0.45 * Math.Log(1 + between / (floor + first))
                - 0.55 * octavePenalty);
        }

        private static bool TryCorrectHarmonicJump(Result result, float[] speeds, float[,] comb, float[,] ridge,
            ushort[,] parents, float[] samples, double rate, int revolutions, double dt, CancellationToken token)
        {
            var rpm = result.TrackedRpm;
            int window = Math.Max(3, (int)Math.Round(.2 / dt));
            int jump = -1;
            float largestRatio = 1.35f;
            for (int left = window; left + 2 * window < rpm.Length; left++)
            {
                int right = left + window;
                float rise = rpm[right] - rpm[left];
                float neighboringRise = Math.Max(rpm[left] - rpm[left - window], rpm[right + window] - rpm[right]);
                float ratio = rpm[right] / rpm[left];
                if (rise < Math.Max(350, 4 * neighboringRise) || ratio <= largestRatio) continue;

                int lower = Array.BinarySearch(speeds, rpm[left]);
                int higher = Array.BinarySearch(speeds, rpm[right]);
                int weakFrames = 0;
                for (int frame = left + 1; frame < right; frame++)
                {
                    if (rpm[frame] <= rpm[left] + .18f * rise || rpm[frame] >= rpm[right] - .18f * rise) continue;
                    int key = Array.BinarySearch(speeds, rpm[frame]);
                    float sidePeak = Math.Max(ridge[frame, lower], ridge[frame, higher]);
                    if (ridge[frame, key] + .35f < sidePeak) weakFrames++;
                }
                if (weakFrames < 2) continue;
                largestRatio = ratio;
                jump = left;
            }
            if (jump < 0) return false;

            // In a competing-ridge region, require a continuous path and give the
            // observed line more weight than harmonics that also fit its submultiple.
            const float ridgeWeight = 1.3f;
            double relativeRise = .022 * dt / .025;
            double maxRise = 20000 * dt;
            var previous = new float[speeds.Length];
            var current = new float[speeds.Length];
            for (int i = 0; i < speeds.Length; i++) previous[i] = comb[0, i] + ridgeWeight * ridge[0, i];
            for (int frame = 1; frame < rpm.Length; frame++)
            {
                token.ThrowIfCancellationRequested();
                int first = 0;
                for (int i = 0; i < speeds.Length; i++)
                {
                    while (first < i - 1 && speeds[i] - speeds[first] > Math.Min(maxRise, speeds[first] * relativeRise)) first++;
                    float best = float.NegativeInfinity;
                    int bestParent = i;
                    for (int j = first; j <= i; j++)
                    {
                        double velocity = (speeds[i] - speeds[j]) / (dt * 6000);
                        float value = previous[j] - (float)(.009 * velocity * velocity);
                        if (value <= best) continue;
                        best = value;
                        bestParent = j;
                    }
                    current[i] = best + comb[frame, i] + ridgeWeight * ridge[frame, i];
                    parents[frame, i] = (ushort)bestParent;
                }
                (previous, current) = (current, previous);
            }
            int candidate = 0;
            for (int i = 1; i < speeds.Length; i++)
                if (previous[i] > previous[candidate]) candidate = i;
            var replacement = new ushort[rpm.Length];
            double originalEvidence = 0, replacementEvidence = 0;
            for (int frame = rpm.Length - 1; frame >= 0; frame--)
            {
                replacement[frame] = (ushort)candidate;
                int original = Array.BinarySearch(speeds, rpm[frame]);
                originalEvidence += comb[frame, original] + ridgeWeight * ridge[frame, original];
                replacementEvidence += comb[frame, candidate] + ridgeWeight * ridge[frame, candidate];
                candidate = parents[frame, candidate];
            }

            int end = jump + window;
            float before = speeds[replacement[jump]] / rpm[jump];
            float after = speeds[replacement[end]] / rpm[end];
            bool joinsUpperRidge = before >= 1.25f && Math.Abs(after - 1) <= .09f;
            bool joinsLowerRidge = after <= .8f && Math.Abs(before - 1) <= .09f;
            if (!joinsUpperRidge && !joinsLowerRidge) return false;
            // Near the acceptance boundary, check a second order against the two possible paths.
            // This cannot rescue a path with substantially worse spectral support.
            if (replacementEvidence < .96 * originalEvidence)
            {
                if (replacementEvidence < .94 * originalEvidence) return false;
                result.SupportingOrder = FindSupportingOrder(result, speeds, replacement, samples, rate, revolutions,
                    dt, jump, end, token);
                if (result.SupportingOrder == 0) return false;
            }

            for (int frame = 0; frame < rpm.Length; frame++)
            {
                int key = replacement[frame];
                rpm[frame] = speeds[key];
                result.Strength[frame] = comb[frame, key];
                for (int i = 0; i < speeds.Length; i++) comb[frame, i] += ridgeWeight * ridge[frame, i];
            }
            return true;
        }

        private static int FindSupportingOrder(Result result, float[] speeds, ushort[] replacement,
            float[] samples, double rate, int revolutions, double dt, int jumpStart, int jumpEnd, CancellationToken token)
        {
            // Establish the supporting line where the paths agree, then see which path it
            // favors where they diverge. Exact multiples can reinforce an octave error.
            const double minimumStrength = 1.5;
            int firstOrder = Math.Max(1, (result.TrackingOrder + 2) / 3);
            int lastOrder = Math.Min(48, result.TrackingOrder * 3);
            if (firstOrder > lastOrder) return 0;
            var commonHits = new int[lastOrder + 1];
            var supportHits = new int[lastOrder + 1];
            var spectrum = new OrderSpectrum(rate);
            double binsPerRpm = spectrum.BinsPerHz / (60 * revolutions);
            int stride = Math.Max(1, (int)Math.Round(.14 / dt));
            int common = 0, disputed = 0;
            for (int frame = stride; frame < replacement.Length - stride; frame += stride)
            {
                if (frame >= jumpStart - stride && frame <= jumpEnd + stride) continue;
                float oldRpm = result.TrackedRpm[frame], newRpm = speeds[replacement[frame]];
                bool isCommon = Math.Abs(newRpm - oldRpm) <= .06f * oldRpm;
                if (!isCommon && Math.Abs(newRpm - oldRpm) < .24f * oldRpm) continue;
                token.ThrowIfCancellationRequested();
                spectrum.Read(samples, (int)Math.Round(result.Times[frame] * rate));
                if (isCommon) common++;
                else disputed++;
                for (int order = firstOrder; order <= lastOrder; order++)
                {
                    if (order % result.TrackingOrder == 0) continue;
                    double newStrength = spectrum.RidgeStrength(order * newRpm * binsPerRpm);
                    if (newStrength < minimumStrength) continue;
                    if (isCommon) commonHits[order]++;
                    else if (newStrength > spectrum.RidgeStrength(order * oldRpm * binsPerRpm) + .35)
                        supportHits[order]++;
                }
            }
            if (common < 6 || disputed < 6) return 0;
            int best = 0;
            double bestCoverage = 0;
            for (int order = firstOrder; order <= lastOrder; order++)
            {
                double commonCoverage = (double)commonHits[order] / common;
                double disputedCoverage = (double)supportHits[order] / disputed;
                // Require a recognizable line on the shared path and stronger agreement where it matters.
                if (commonCoverage < .55 || disputedCoverage < .65) continue;
                double coverage = Math.Min(commonCoverage, disputedCoverage);
                if (coverage <= bestCoverage) continue;
                best = order;
                bestCoverage = coverage;
            }
            return best;
        }

        // A switch from order h to h+1 looks like a 1/h RPM rise. Check only
        // suspicious sweeps, including ones with manually specified points.
        private static int RecoverOrderSwitches(Result result, float[] samples, double rate, int revolutions,
            float[] speeds, ushort[,] parents, TrackingPin[] pins, int from, int to, double dt, CancellationToken token)
        {
            var rpm = result.TrackedRpm;
            int order = result.TrackingOrder;
            int span = Math.Max(2, (int)Math.Round(.1 / dt));
            var jumps = new List<int>();
            for (int i = from; i + span <= to; i++)
            {
                double rise = rpm[i + span] - rpm[i];
                double adjacent = Math.Max(rpm[i] - rpm[Math.Max(from, i - span)],
                    rpm[Math.Min(to, i + 2 * span)] - rpm[i + span]);
                if (rise * order > .46 * rpm[i] && rise > 2 * adjacent)
                    jumps.Add(i + span / 2);
            }
            if (jumps.Count == 0) return 0;

            var spectrum = new OrderSpectrum(rate);
            double bins = spectrum.BinsPerHz / (60 * revolutions);
            var previous = new double[speeds.Length];
            var current = new double[speeds.Length];
            // Search a second monotone path. Relative velocity makes a jump between
            // the same two orders cost as much near idle as it does near redline.
            var confirmed = new bool[rpm.Length, speeds.Length];
            var locked = new bool[rpm.Length];
            int pin = 0;
            for (int i = from; i <= to; i++)
            {
                token.ThrowIfCancellationRequested();
                while (pin < pins.Length && pins[pin].Frame < i) pin++;
                locked[i] = pin < pins.Length && pins[pin].Frame == i;
                float lower = pin == 0 ? speeds[0] : pins[pin - 1].Rpm;
                float upper = pin == pins.Length ? speeds[speeds.Length - 1] : pins[pin].Rpm;
                spectrum.Read(samples, (int)Math.Round(result.Times[i] * rate));
                spectrum.FindPeaks();
                double original = spectrum.Agreement(rpm[i] * bins);
                // Bound the influence of coincidental matches in a dense spectrum.
                double scale = 6.0 / Math.Max(6, spectrum.PeakCount);
                int first = 0;
                for (int k = 0; k < speeds.Length; k++)
                {
                    float speed = speeds[k];
                    current[k] = double.NegativeInfinity;
                    if (speed < lower || speed > upper || (locked[i] && speed != rpm[i])) continue;
                    double spacing = speed * bins;
                    double offset = Math.Abs(Math.Log(speed / rpm[i]));
                    double support = spectrum.Agreement(spacing);
                    double ridge = spectrum.RidgeStrength(spacing * order);
                    double close = Math.Max(0, 1 - offset * order * 4);
                    double value = support * scale + Math.Min(2.5, ridge) + .25 * (close - offset);
                    // Require at least three distinct orders, plus either an improvement
                    // in agreement or a clear peak on the requested line.
                    confirmed[i, k] = support >= 2.4 && (support > original + .4 || ridge > 1.5);
                    if (i == from)
                    {
                        current[k] = value;
                        continue;
                    }
                    while (first < k && speeds[k] - speeds[first] > 20000 * dt) first++;
                    double best = double.NegativeInfinity;
                    for (int j = first; j <= k; j++)
                    {
                        double rise = (speed - speeds[j]) / speed / dt;
                        double cost = previous[j] - 4 * rise * rise;
                        if (cost <= best) continue;
                        best = cost;
                        parents[i, k] = (ushort)j;
                    }
                    current[k] = best + value;
                }
                (previous, current) = (current, previous);
            }
            int candidate = 0;
            for (int k = 1; k < speeds.Length; k++)
                if (previous[k] > previous[candidate]) candidate = k;
            if (double.IsNegativeInfinity(previous[candidate])) return 0;
            var alternate = new float[rpm.Length];
            var supported = new bool[rpm.Length];
            for (int i = to; i >= from; i--)
            {
                alternate[i] = speeds[candidate];
                supported[i] = confirmed[i, candidate];
                candidate = parents[i, candidate];
            }

            return MergeSupportedSegments(rpm, alternate, supported, locked, jumps, from, to, order, span);
        }

        private static int MergeSupportedSegments(float[] rpm, float[] alternate, bool[] supported,
            bool[] locked, List<int> jumps, int from, int to, int order, int span)
        {
            // Measure disagreement in fractions of the distance to the next order.
            // Short discrepancies also occur when a genuine acceleration gets smoothed.
            int recovered = 0;
            for (int first = from; first <= to; first++)
            {
                if (locked[first] || Math.Abs(rpm[first] / alternate[first] - 1) * order < .15) continue;
                int last = first, divergent = 0;
                int sign = Math.Sign(alternate[first] - rpm[first]);
                for (int i = first; i <= to && i <= last + span; i++)
                {
                    if (locked[i]) break;
                    double offset = (alternate[i] - rpm[i]) / alternate[i] * order;
                    if (Math.Abs(offset) < .15) continue;
                    if (Math.Sign(offset) != sign) break;
                    if (Math.Abs(offset) > .4) divergent++;
                    last = i;
                }

                int left = first, right = last;
                first = last;
                bool edge = left <= from + span || right >= to - span;
                if (divergent < 2 * span && !(edge && right - left >= span)) continue;
                if (!jumps.Exists(j => j >= left - 3 * span && j <= right + 3 * span)) continue;
                int good = 0;
                for (int i = left; i <= right; i++)
                    if (supported[i]) good++;
                if (good < Math.Max(span, (right - left + 1) * .35)) continue;

                // Require a shared stretch next to the switch. A different harmonic
                // for the entire sweep would silently change the RPM scale.
                int shared = 0;
                for (int i = Math.Max(from, left - 3 * span); i <= Math.Min(to, right + 3 * span); i++)
                    if ((i < left || i > right) && Math.Abs(rpm[i] / alternate[i] - 1) * order < .25) shared++;
                if (shared < span) continue;

                // Join without a decrease or a short spur at the edge of the selection.
                while (left > from && !locked[left - 1] && (left <= from + span || rpm[left - 1] > alternate[left])) left--;
                while (right < to && !locked[right + 1] && (right >= to - span || rpm[right + 1] < alternate[right])) right++;
                float minimum = left == from ? alternate[left] : rpm[from];
                float maximum = right == to ? alternate[right] : rpm[to];
                if (maximum - minimum < 100) continue;
                Array.Copy(alternate, left, rpm, left, right - left + 1);
                if (left == from)
                    for (int i = 0; i < from; i++) rpm[i] = minimum;
                if (right == to)
                    for (int i = to + 1; i < rpm.Length; i++) rpm[i] = maximum;
                recovered++;
                first = right;
            }
            return recovered;
        }

        private static void RefineTrack(float[] rpm, float[] speeds, float[,] scores)
        {
            var local = new float[rpm.Length];
            for (int i = 0; i < local.Length; i++)
            {
                int key = Array.BinarySearch(speeds, rpm[i]);
                double level = scores[i, key];
                double sum = 0, weightSum = 0;
                for (int j = Math.Max(0, key - 5); j <= Math.Min(speeds.Length - 1, key + 5); j++)
                {
                    double weight = Math.Exp(5 * (scores[i, j] - level) - 0.115 * (j - key) * (j - key));
                    sum += speeds[j] * weight;
                    weightSum += weight;
                }
                local[i] = (float)(sum / weightSum);
            }
            for (int i = 0; i < rpm.Length; i++)
            {
                float value = 0, weightSum = 0;
                for (int j = Math.Max(0, i - 2); j <= Math.Min(rpm.Length - 1, i + 2); j++)
                {
                    float weight = 3 - Math.Abs(i - j);
                    value += local[j] * weight;
                    weightSum += weight;
                }
                rpm[i] = Math.Max(i == 0 ? 0 : rpm[i - 1], value / weightSum);
            }
        }

        // Check the coarse path against several lines in crank-angle space. This is
        // a small pitch correction, never a new choice of cylinder count or order.
        private static void RefineHarmonics(Result result, float[] samples, double rate, int revolutions,
            double dt, int from, int to, TrackingPin[] pins, CancellationToken token)
        {
            var rpm = result.TrackedRpm;
            var cycles = new double[rpm.Length];
            var delta = new double[rpm.Length];
            var quality = new double[rpm.Length];
            var candidate = (float[])rpm.Clone();
            var window = new OrderWindow();
            double totalImprovement = 0, largestImprovement = 0;
            for (int pass = 0; pass < 2; pass++)
            {
                for (int i = 1; i < cycles.Length; i++)
                    cycles[i] = cycles[i - 1] + (candidate[i - 1] + candidate[i]) * dt / (120 * revolutions);
                for (int i = from + 1; i < to; i++)
                {
                    token.ThrowIfCancellationRequested();
                    if (cycles[i] < 2 || cycles[i] + 2 > cycles[cycles.Length - 1])
                    {
                        delta[i] = 0;
                        continue;
                    }
                    double score = window.Measure(samples, rate, result.Times, cycles, i);
                    if (pass == 0)
                    {
                        quality[i] = score;
                        delta[i] = rpm[i] * window.Correction();
                    }
                    else
                    {
                        // Back off wherever retiming failed to concentrate power at integer orders.
                        double improvement = score - quality[i];
                        totalImprovement += improvement;
                        largestImprovement = Math.Max(largestImprovement, improvement);
                        delta[i] *= Math.Min(1, Math.Max(0, improvement / .005));
                    }
                }
                foreach (var pin in pins) delta[pin.Frame] = 0;
                for (int i = from + 1; i < to; i++)
                    candidate[i] = rpm[i] + (float)((delta[i - 1] + 2 * delta[i] + delta[i + 1]) * .25);
                int left = from;
                foreach (var pin in pins)
                {
                    if (pin.Frame <= from || pin.Frame >= to) continue;
                    candidate[pin.Frame] = rpm[pin.Frame];
                    MakeMonotone(candidate, left, pin.Frame);
                    left = pin.Frame;
                }
                MakeMonotone(candidate, left, to);
            }
            // Avoid rephasing an already clean sweep for a marginal improvement.
            if (totalImprovement > 0 && (totalImprovement / (to - from) >= .002 || largestImprovement >= .04))
                Array.Copy(candidate, rpm, rpm.Length);
        }

        // Pool neighboring violations instead of letting one high estimate push all later frames up.
        private static void MakeMonotone(float[] values, int first, int last)
        {
            for (int i = first + 1; i < last; i++)
            {
                float v = Math.Max(values[first], Math.Min(values[last], values[i]));
                int start = i;
                double sum = v;
                while (start > first + 1 && values[start - 1] > v)
                {
                    float previous = values[start - 1];
                    do { sum += values[--start]; }
                    while (start > first + 1 && values[start - 1] == previous);
                    v = (float)(sum / (i - start + 1));
                }
                for (int j = start; j <= i; j++) values[j] = v;
            }
        }

        private sealed class OrderWindow
        {
            private const int Length = 1024, Spacing = 16, Orders = 32;
            private readonly double[] real = new double[4096], imag = new double[4096], window = new double[Length];
            private readonly double[] shifts = new double[Orders], weights = new double[Orders];

            public OrderWindow()
            {
                for (int i = 0; i < Length; i++) window[i] = Hann(i, Length);
            }

            public double Measure(float[] samples, double rate, float[] time, double[] cycles, int frame)
            {
                int j = frame;
                while (j > 0 && cycles[j] > cycles[frame] - 2) j--;
                for (int i = 0; i < Length; i++)
                {
                    double phase = cycles[frame] - 2 + i * (4.0 / Length);
                    while (j < cycles.Length - 2 && cycles[j + 1] < phase) j++;
                    double mix = (phase - cycles[j]) / (cycles[j + 1] - cycles[j]);
                    double p = (time[j] + mix * (time[j + 1] - time[j])) * rate;
                    real[i] = window[i] * ReadSample(samples, (int)p, p - (int)p);
                }
                Array.Clear(real, Length, real.Length - Length);
                Array.Clear(imag, 0, imag.Length);
                EngineSoundFft.Transform(real, imag);
                double periodic = 0, total = 0;
                for (int bin = Spacing / 2; bin < (Orders + .5) * Spacing; bin += 4)
                {
                    double power = Power(real, imag, bin);
                    if (bin % Spacing == 0) periodic += power;
                    total += power;
                }
                return periodic / (total + 1e-16);
            }

            public double Correction()
            {
                int count = 0;
                double strongest = 0;
                for (int h = 2; h <= Orders; h++)
                {
                    int center = Spacing * h, peak = center;
                    for (int k = center - 6; k <= center + 6; k++)
                        if (Power(real, imag, k) > Power(real, imag, peak)) peak = k;
                    double a = Power(real, imag, peak - 1), b = Power(real, imag, peak), c = Power(real, imag, peak + 1);
                    if (b < 1e-12 || a >= b || c >= b) continue;
                    double shift = (peak - center + .5 * (c - a) / (2 * b - a - c)) / center;
                    if (Math.Abs(shift) > .04) continue;
                    shifts[count] = shift;
                    weights[count] = Math.Sqrt(b);
                    strongest = Math.Max(strongest, weights[count]);
                    count++;
                }
                // Cap each vote so that a single loud or unrelated peak cannot steer the path.
                double total = 0, bestWeight = 0, best = 0;
                for (int i = 0; i < count; i++)
                {
                    weights[i] = weights[i] < .08 * strongest ? 0 : Math.Min(weights[i], .35 * strongest);
                    total += weights[i];
                }
                for (int i = 0; i < count; i++)
                {
                    int votes = 0;
                    double weight = 0, sum = 0;
                    for (int j = 0; j < count; j++)
                    {
                        if (weights[j] == 0 || Math.Abs(shifts[j] - shifts[i]) > .006) continue;
                        votes++;
                        weight += weights[j];
                        sum += shifts[j] * weights[j];
                    }
                    if (votes < 2 || weight <= bestWeight || weight < .6 * total) continue;
                    best = sum / weight;
                    bestWeight = weight;
                }
                return best;
            }
        }

        private static EngineSoundData Extract(float[] samples, int rate, int revolutions, Result result,
            int from, int to, double dt, CancellationToken token)
        {
            var track = result.TrackedRpm;
            var cycles = new double[track.Length];
            double rpmToHz = 1.0 / (60 * revolutions);
            for (int i = 1; i < track.Length; i++)
                cycles[i] = cycles[i - 1] + (track[i - 1] + track[i]) * 0.5 * rpmToHz * dt;

            float minimum = track[from], maximum = track[to];
            double harmonicLimit = Math.Min(MaximumHarmonicHz, rate * 0.44);
            int harmonics = Math.Max(BaseHarmonics, Math.Min(MaximumHarmonics,
                (int)Math.Ceiling(harmonicLimit / (minimum * rpmToHz))));
            int rpmKeys = Math.Max(3, Math.Min(180, (int)Math.Ceiling((maximum - minimum) / 40) + 1));
            // A slow sweep can change timbre substantially within a single 40 RPM interval.
            // Aim for half-overlapping analysis windows, with a bound on profile memory.
            double cycleSpan = cycles[to] - cycles[from];
            int cycleKeys = Math.Min(240, (int)Math.Ceiling(cycleSpan / (WindowCycles * .5)) + 1);
            int keys = Math.Max(rpmKeys, cycleKeys);
            var rpm = new float[keys];
            var cosine = new float[keys * harmonics];
            var sine = new float[cosine.Length];
            var residual = new float[keys * 3];
            var residualSpectrum = new float[keys * EngineResidualNoise.BandCount];
            var modulation = new float[keys * 2 * EngineSoundData.NoisePhaseBins];
            var bandModulation = new float[keys * EngineResidualNoise.BandCount * EngineSoundData.NoisePhaseBins];
            const int phaseBins = EngineSoundData.MechanicalPhaseBins;
            var mechanical = new float[keys * phaseBins];
            var real = new double[AnalysisFftSize];
            var imag = new double[AnalysisFftSize];
            var window = new double[AnalysisFftSize];
            var cycleSamples = new double[AnalysisFftSize];
            var harmonicWave = new double[AnalysisFftSize / WindowCycles];
            var harmonicImag = new double[harmonicWave.Length];
            var attackAnalyzer = new ResonantAttackAnalyzer(harmonicWave.Length, WindowCycles);
            var modulationAnalyzer = new ResidualModulationAnalyzer(harmonicWave.Length, WindowCycles);
            var attacks = new float[keys * EngineAttackData.Stride];
            bool hasAttacks = false;
            var phaseEnergy = new double[WindowCycles * phaseBins];
            var noiseReal = new double[8192];
            var noiseImag = new double[noiseReal.Length];
            var sourceReal = new double[noiseReal.Length];
            var sourceImag = new double[noiseReal.Length];
            var sourcePower = new double[EngineResidualNoise.BandCount];
            var background = new ResidualEstimate(keys);
            for (int i = 0; i < window.Length; i++) window[i] = Hann(i, window.Length);

            int center = from;
            double peak = 0;
            for (int key = 0; key < keys; key++)
            {
                token.ThrowIfCancellationRequested();
                rpm[key] = key == keys - 1 ? maximum : minimum + (maximum - minimum) * key / (keys - 1);
                while (center < to - 1 && track[center + 1] < rpm[key]) center++;
                double mix = track[center + 1] > track[center]
                    ? (rpm[key] - track[center]) / (track[center + 1] - track[center]) : 0;
                double frequency = rpm[key] * rpmToHz;
                double centerCycle = cycles[center] + (track[center] + rpm[key]) * rpmToHz * 0.5 * mix * dt;
                int interval = Math.Max(0, center - 1);
                double firstCycle = centerCycle - WindowCycles * 0.5;
                while (interval > 0 && cycles[interval] > firstCycle) interval--;

                double weight = 0;
                double firstPosition = 0, lastPosition = 0;
                for (int i = 0; i < real.Length; i++)
                {
                    double cycle = firstCycle + (double)i * WindowCycles / real.Length;
                    while (interval < cycles.Length - 2 && cycles[interval + 1] < cycle) interval++;
                    double elapsed;
                    if (cycle < 0)
                        elapsed = cycle / (track[0] * rpmToHz);
                    else if (cycle > cycles[cycles.Length - 1])
                        elapsed = (cycles.Length - 1) * dt
                            + (cycle - cycles[cycles.Length - 1]) / (track[track.Length - 1] * rpmToHz);
                    else
                    {
                        double f = track[interval] * rpmToHz;
                        double slope = (track[interval + 1] * rpmToHz - f) / dt;
                        double delta = cycle - cycles[interval];
                        elapsed = interval * dt + 2 * delta / (f + Math.Sqrt(f * f + 2 * slope * delta));
                    }
                    double position = (result.Times[0] + elapsed) * rate;
                    if (i == 0) firstPosition = position;
                    if (i == real.Length - 1) lastPosition = position;
                    real[i] = 0;
                    imag[i] = 0;
                    cycleSamples[i] = double.NaN;
                    if (position < 0 || position >= samples.Length - 1) continue;
                    int sample = (int)position;
                    cycleSamples[i] = ReadSample(samples, sample, position - sample);
                    real[i] = cycleSamples[i] * window[i];
                    weight += window[i];
                }
                EngineSoundFft.Transform(real, imag);
                for (int h = 1; h <= harmonics && frequency * h < harmonicLimit; h++)
                {
                    int bin = h * WindowCycles;
                    double amplitude = 2 / weight;
                    if (h > BaseHarmonics)
                    {
                        // Reject diffuse noise masquerading as a high harmonic in a short FFT window.
                        double centerPower = Power(real, imag, bin);
                        double floor = (Power(real, imag, bin - 2) + Power(real, imag, bin + 2)) * 0.5;
                        double prominence = Math.Max(0, Math.Min(1, 1 - 2.5 * floor / (centerPower + 1e-20)));
                        amplitude *= prominence * Math.Min(1, (harmonicLimit - frequency * h) / 650);
                    }
                    int index = key * harmonics + h - 1;
                    cosine[index] = (float)(real[bin] * amplitude);
                    sine[index] = (float)(-imag[bin] * amplitude);
                }
                peak = Math.Max(peak, RebuildCycle(cosine, sine, key * harmonics, harmonics, harmonicWave, harmonicImag));
                int phaseShift = key > 0 ? Align(cosine, sine, key, harmonics) : 0;
                modulationAnalyzer.Extract(cycleSamples, harmonicWave, frequency, rate, phaseShift,
                    modulation, bandModulation, key);
                hasAttacks |= attackAnalyzer.Extract(cycleSamples, harmonicWave, frequency, phaseShift, attacks, key);
                ExtractMechanical(cycleSamples, harmonicWave, phaseEnergy, frequency,
                    phaseShift, mechanical, key * phaseBins);
                ExtractNoiseSpectrum(samples, rate, harmonicWave, result.Times[0], track, cycles, dt,
                    rpmToHz, firstCycle, firstPosition, lastPosition, noiseReal, noiseImag, sourceReal,
                    sourceImag, sourcePower, residualSpectrum, key * EngineResidualNoise.BandCount);
                if (firstPosition >= 0 && lastPosition < samples.Length - 1)
                    background.Measure(key, centerCycle, frequency, real, imag, harmonicLimit);
            }
            if (peak < 0.001)
                throw new InvalidOperationException("The selected section has too few prominent harmonics.");
            // Densely overlapping windows already carry a continuous phase reference.
            if (cycleSpan >= (rpmKeys - 1) * (WindowCycles * .5))
                peak = StabilizePhases(cosine, sine, harmonics, harmonicWave, harmonicImag, peak, token);
            float gain = (float)Math.Min(16, 0.76 / peak);
            float[] partials = background.Separate(residualSpectrum, gain);
            for (int i = 0; i < cosine.Length; i++)
            {
                cosine[i] *= gain;
                sine[i] *= gain;
            }
            for (int i = 0; i < residualSpectrum.Length; i++) residualSpectrum[i] *= gain;
            if (hasAttacks)
                for (int offset = 0; offset < attacks.Length; offset += EngineAttackData.Samples + 1)
                    for (int i = 1; i <= EngineAttackData.Samples; i++)
                        attacks[offset + i] = Math.Max(-0.28f, Math.Min(0.28f, attacks[offset + i] * gain));
            bool hasMechanical = false;
            for (int i = 0; i < mechanical.Length; i++)
            {
                mechanical[i] = Math.Min(0.12f, mechanical[i] * gain);
                hasMechanical |= mechanical[i] > 0.001f;
            }
            return new EngineSoundData(revolutions, harmonics, rpm, cosine, sine, residual,
                hasMechanical ? mechanical : null, residualSpectrum, hasAttacks ? attacks : null, modulation,
                bandResidualModulation: bandModulation, partials: partials);
        }

        // A four-cycle Hann transform has nulls halfway between integer orders.
        // Measure those bins before subtracting the reconstructed waveform, so a
        // phase mismatch in that subtraction cannot set the entire noise floor.
        private sealed class ResidualEstimate
        {
            private const int Bands = EngineResidualNoise.BandCount;
            private readonly double[] floor, centers, orders, amplitudes, frequencies;

            public ResidualEstimate(int keys)
            {
                floor = new double[keys * Bands];
                centers = new double[keys];
                orders = new double[keys];
                amplitudes = new double[keys];
                frequencies = new double[keys];
            }

            public void Measure(int key, double cycle, double frequency, double[] real, double[] imag, double limit)
            {
                centers[key] = cycle;
                frequencies[key] = frequency;
                double peak = 0;
                // Skip incomplete bands and very sparse estimates. The other bands
                // retain the original time-domain residual, including transients.
                for (int band = 0; band < Bands && EngineResidualNoise.UpperEdge(band) <= limit; band++)
                {
                    int start = Math.Max(0, (int)Math.Ceiling(EngineResidualNoise.LowerEdge(band) / frequency - .5));
                    int end = (int)Math.Ceiling(EngineResidualNoise.UpperEdge(band) / frequency - .5);
                    if (end > MaximumHarmonics) break;
                    double sum = 0;
                    for (int h = start; h < end; h++)
                    {
                        int bin = h * WindowCycles + WindowCycles / 2;
                        double power = Power(real, imag, bin);
                        sum += power;
                        if (power <= peak || h < 2 || h > BaseHarmonics) continue;
                        // Remove the Hann side bins of adjacent integer orders before
                        // testing a peak, otherwise a strong neighbor hides a real line.
                        double left = SidePower(real, imag, bin - 1, bin - 2);
                        double right = SidePower(real, imag, bin + 1, bin + 2);
                        if (Math.Max(left, right) > .65 * power || Math.Min(left, right) < .06 * power) continue;
                        peak = power;
                        double offset = 2 * (Math.Sqrt(right) - Math.Sqrt(left)) /
                            (Math.Sqrt(left) + 2 * Math.Sqrt(power) + Math.Sqrt(right));
                        orders[key] = (bin + offset) / WindowCycles;
                        amplitudes[key] = 4 * Math.Sqrt(power) / AnalysisFftSize;
                    }
                    // Hann mean square = 3/8. One inter-order sample represents four bins.
                    if (end - start >= 4)
                        floor[key * Bands + band] = Math.Sqrt(sum * (2 * WindowCycles / .375)) / AnalysisFftSize;
                }
            }

            private static double SidePower(double[] real, double[] imag, int bin, int orderBin)
            {
                double a = real[bin] + .5 * real[orderBin];
                double b = imag[bin] + .5 * imag[orderBin];
                return a * a + b * b;
            }

            public float[] Separate(float[] levels, float gain)
            {
                float[] partials = null;
                for (int i = 0; i < orders.Length; i++)
                {
                    if (orders[i] == 0) continue;
                    int band = EngineResidualNoise.GetBand(orders[i] * frequencies[i]);
                    if (band < 0 || amplitudes[i] < .71 * levels[i * Bands + band]) orders[i] = 0;
                }
                for (int first = 0; first < orders.Length; first++)
                {
                    if (orders[first] == 0) continue;
                    int last = first;
                    while (last + 1 < orders.Length && Math.Abs(orders[last + 1] - orders[first]) < .06) last++;
                    // Closely spaced RPM keys may cover virtually the same audio.
                    if (first > 0 && partials != null && partials[2 * (first - 1)] != 0) first++;
                    if (last - first >= 2 && centers[last] - centers[first] >= WindowCycles)
                    {
                        for (int i = first; i <= last; i++)
                        {
                            int band = EngineResidualNoise.GetBand(orders[i] * frequencies[i]);
                            if (band < 0) continue;
                            int index = i * Bands + band;
                            double power = levels[index] * levels[index];
                            // Transfer energy out of the noise band, leaving a diffuse background.
                            double tonal = Math.Min(.8 * power, .5 * amplitudes[i] * amplitudes[i]);
                            partials ??= new float[2 * orders.Length];
                            partials[2 * i] = (float)orders[i];
                            partials[2 * i + 1] = (float)Math.Sqrt(2 * tonal) * gain;
                            levels[index] = (float)Math.Sqrt(power - tonal);
                        }
                    }
                    first = last;
                }
                for (int index = Bands; index < levels.Length - Bands; index++)
                {
                    double estimate = floor[index];
                    float measured = levels[index];
                    if (estimate <= 0 || measured <= estimate * 1.25) continue;
                    // Reduce isolated excess only if BOTH neighboring keys and the
                    // independent floor disagree. Never erase a sustained resonance.
                    double neighbor = Math.Max(levels[index - Bands], levels[index + Bands]);
                    double ceiling = Math.Max(estimate * 1.25, neighbor * 1.25);
                    if (measured > ceiling) levels[index] = (float)Math.Max(.8 * measured, ceiling);
                }
                return partials;
            }
        }

        private static double RebuildCycle(float[] cosine, float[] sine, int offset, int harmonics,
            double[] real, double[] imag)
        {
            Array.Clear(real, 0, real.Length);
            Array.Clear(imag, 0, imag.Length);
            for (int h = 1; h <= harmonics; h++)
            {
                int i = offset + h - 1;
                real[h] = real[real.Length - h] = cosine[i] * .5;
                imag[h] = -sine[i] * .5;
                imag[imag.Length - h] = -imag[h];
            }
            EngineSoundFft.Transform(real, imag, inverse: true);
            double peak = 0;
            foreach (double sample in real) peak = Math.Max(peak, Math.Abs(sample));
            return peak;
        }

        // A common cycle shift aligns the strongest orders, but individual partials can
        // still cancel when adjacent tables are blended. Limit their phase separation
        // to 60 degrees, keeping the measured magnitude at each key. Work on the final
        // coefficients so the residual analyzers still subtract the original waveform.
        private static double StabilizePhases(float[] cosine, float[] sine, int harmonics,
            double[] real, double[] imag, double peak, CancellationToken token)
        {
            double cosLimit = Math.Cos(Tau / 6), sinLimit = Math.Sin(Tau / 6);
            for (int offset = harmonics; offset < cosine.Length; offset += harmonics)
            {
                token.ThrowIfCancellationRequested();
                bool changed = false;
                for (int i = offset; i < offset + harmonics; i++)
                {
                    int previous = i - harmonics;
                    double a = cosine[previous], b = sine[previous];
                    double x = cosine[i], y = sine[i];
                    double priorPower = a * a + b * b, power = x * x + y * y;
                    if (power < 1e-18 || priorPower < 1e-18) continue;
                    if (a * x + b * y >= cosLimit * Math.Sqrt(priorPower * power)) continue;
                    double scale = Math.Sqrt(power / priorPower);
                    double signedSin = a * y < b * x ? -sinLimit : sinLimit;
                    cosine[i] = (float)((cosLimit * a - signedSin * b) * scale);
                    sine[i] = (float)((cosLimit * b + signedSin * a) * scale);
                    changed = true;
                }
                if (!changed) continue;

                // Changing relative phases can raise the peak even at constant power.
                peak = Math.Max(peak, RebuildCycle(cosine, sine, offset, harmonics, real, imag));
            }
            return peak;
        }

        private static double Power(double[] real, double[] imag, int bin) =>
            real[bin] * real[bin] + imag[bin] * imag[bin];

        private static double ReadSample(float[] samples, int i, double fraction)
        {
            double a = samples[i], b = samples[i + 1];
            if (i == 0 || i + 2 >= samples.Length) return a + (b - a) * fraction;
            double before = samples[i - 1], after = samples[i + 2];
            return a + 0.5 * fraction * (b - before + fraction *
                (2 * before - 5 * a + 4 * b - after + fraction * (3 * (a - b) + after - before)));
        }

        private static void ExtractNoiseSpectrum(float[] samples, int rate, double[] periodic, double firstTime,
            float[] rpm, double[] cycles, double dt, double rpmToHz, double firstCycle, double left, double right,
            double[] real, double[] imag, double[] srcReal, double[] srcImag, double[] sourcePower, float[] output, int offset)
        {
            Array.Clear(real, 0, real.Length);
            Array.Clear(imag, 0, imag.Length);
            Array.Clear(srcReal, 0, srcReal.Length);
            Array.Clear(srcImag, 0, srcImag.Length);
            Array.Clear(sourcePower, 0, sourcePower.Length);
            int start = Math.Max(0, (int)Math.Ceiling(Math.Max(left, (left + right - real.Length) * 0.5)));
            int end = Math.Min(samples.Length, Math.Min(start + real.Length, (int)Math.Floor(right) + 1));
            int count = end - start;
            if (count < 8) return;
            double weightSquared = 0;
            int last = cycles.Length - 1;
            for (int n = 0; n < count; n++)
            {
                double t = ((start + n) / (double)rate - firstTime) / dt;
                int i = Math.Min(last, Math.Max(0, (int)Math.Floor(t)));
                double sampleRpm = rpm[i], fraction = t - i;
                if (t > 0 && i < last) sampleRpm += 0.5 * (rpm[i + 1] - rpm[i]) * fraction;
                double phase = cycles[i] + sampleRpm * fraction * dt * rpmToHz - firstCycle;
                double p = (phase - Math.Floor(phase)) * periodic.Length;
                int index = (int)p;
                double tone = periodic[index] + (periodic[(index + 1) % periodic.Length] - periodic[index]) * (p - index);
                double weight = Hann(n, count - 1);
                srcReal[n] = samples[start + n] * weight;
                real[n] = srcReal[n] - tone * weight;
                weightSquared += weight * weight;
            }
            EngineSoundFft.Transform(real, imag);
            EngineSoundFft.Transform(srcReal, srcImag);
            double scale = 2 / (real.Length * weightSquared);
            for (int bin = 1; bin < real.Length * 0.48; bin++)
            {
                int band = EngineResidualNoise.GetBand(bin * (double)rate / real.Length);
                if (band < 0) continue;
                output[offset + band] += (float)(Power(real, imag, bin) * scale);
                sourcePower[band] += Power(srcReal, srcImag, bin) * scale;
            }
            for (int band = 0; band < sourcePower.Length; band++)
                output[offset + band] = (float)Math.Sqrt(Math.Min(output[offset + band], sourcePower[band]));
        }

        private static void ExtractMechanical(double[] samples, double[] periodic, double[] energy,
            double frequency, int shift, float[] output, int offset)
        {
            const int bins = EngineSoundData.MechanicalPhaseBins;
            int samplesPerBin = periodic.Length / bins;
            Array.Clear(energy, 0, energy.Length);
            double filter = 1 - Math.Exp(-Tau * 1600 / (frequency * periodic.Length));
            double smooth = 0;
            int validCycles = 0;
            for (int cycle = 0; cycle < WindowCycles; cycle++)
            {
                int first = cycle * periodic.Length;
                if (double.IsNaN(samples[first]) || double.IsNaN(samples[first + periodic.Length - 1])) continue;
                if (validCycles == 0) smooth = samples[first] - periodic[0];
                for (int i = 0; i < periodic.Length; i++)
                {
                    double residual = samples[first + i] - periodic[i];
                    smooth += filter * (residual - smooth);
                    double high = residual - smooth;
                    energy[validCycles * bins + i / samplesPerBin] += high * high / samplesPerBin;
                }
                validCycles++;
            }
            if (validCycles < 2) return;

            // Fold repeatable residual attacks into one cycle, rejecting spikes found in only one cycle.
            double average = 0;
            for (int i = 0; i < bins; i++)
            {
                double highest = 0, sum = 0;
                for (int cycle = 0; cycle < validCycles; cycle++)
                {
                    double value = energy[cycle * bins + i];
                    sum += value;
                    highest = Math.Max(value, highest);
                }
                energy[i] = (sum - highest) / (validCycles - 1);
                average += energy[i] / bins;
            }
            for (int i = 0; i < bins; i++)
            {
                double position = i + shift * (bins / 256.0);
                int a = (int)position % bins;
                double level = energy[a] + (energy[(a + 1) % bins] - energy[a]) * (position - Math.Floor(position));
                output[offset + i] = (float)Math.Sqrt(Math.Max(0, level - 2.5 * average));
            }
        }

        // Pick a common mechanical phase before morphing between adjacent RPM keys.
        private static int Align(float[] cosine, float[] sine, int key, int harmonics)
        {
            const int phaseBins = 256;
            int offset = key * harmonics;
            double bestScore = double.NegativeInfinity;
            int shift = 0;
            for (int step = 0; step < phaseBins; step++)
            {
                double a = step * Tau / phaseBins;
                double score = 0;
                for (int h = 1; h <= 24; h++)
                {
                    int i = offset + h - 1, j = i - harmonics;
                    double dot = cosine[i] * cosine[j] + sine[i] * sine[j];
                    double cross = sine[i] * cosine[j] - cosine[i] * sine[j];
                    score += dot * Math.Cos(a * h) + cross * Math.Sin(a * h);
                }
                if (score <= bestScore) continue;
                bestScore = score;
                shift = step;
            }
            for (int h = 1; h <= harmonics; h++)
            {
                int i = offset + h - 1;
                double a = shift * h * Tau / phaseBins;
                double cos = Math.Cos(a), sin = Math.Sin(a);
                float previousCos = cosine[i];
                cosine[i] = (float)(previousCos * cos + sine[i] * sin);
                sine[i] = (float)(sine[i] * cos - previousCos * sin);
            }
            return shift;
        }

        private static double Hann(int i, int length) => 0.5 - 0.5 * Math.Cos(Tau * i / length);

        private static double Sample(double[] values, double position)
        {
            if (position < 0 || position >= values.Length - 1) return 0;
            int i = (int)position;
            return values[i] + (values[i + 1] - values[i]) * (position - i);
        }

    }
}
