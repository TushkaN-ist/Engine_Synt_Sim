using System;
using System.Collections.Generic;
using System.Threading;

namespace RpmSynth.Editor
{
    internal static class MultiSweepDetector
    {
        private const int Size = 2048;
        private const double Margin = .10, MinimumSweep = .80;

        private readonly struct Peak
        {
            public readonly double Hz, Weight;
            public Peak(double hz, double weight) { Hz = hz; Weight = weight; }
        }

        public static float[] Detect(float[] mono, int sampleRate, int revolutions, int trackingOrder,
            float minimum, float maximum, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (mono == null || sampleRate < 8000 || revolutions <= 0 || trackingOrder <= 0 ||
                minimum <= 0 || maximum <= minimum || mono.Length < 2 * (MinimumSweep + Margin) * sampleRate)
                return Array.Empty<float>();

            double scale = trackingOrder / (60.0 * revolutions);
            int decimation = Math.Max(1, sampleRate / 10000);
            double rate = (double)sampleRate / decimation;
            int window = Math.Min(Size, (int)Math.Round(.12 * rate)), hop = (int)Math.Round(.04 * rate);
            var real = new double[Size];
            var imag = new double[Size];
            var hann = new double[window];
            for (int i = 0; i < window; i++) hann[i] = .5 - .5 * Math.Cos(2 * Math.PI * i / window);
            int count = 1 + (mono.Length / decimation - window) / hop;
            var peaks = new Peak[count][];
            for (int frame = 0; frame < count; frame++)
            {
                token.ThrowIfCancellationRequested();
                int start = frame * hop * decimation;
                for (int i = 0; i < window; i++)
                {
                    double value = 0;
                    for (int j = 0; j < decimation; j++) value += mono[start++];
                    real[i] = value * hann[i] / decimation;
                }
                Array.Clear(real, window, Size - window);
                Array.Clear(imag, 0, Size);
                EngineSoundFft.Transform(real, imag);
                peaks[frame] = ReadPeaks(real, imag, rate / Size);
            }

            var scores = new double[count];
            var drops = new double[count, 4];
            for (int i = 8; i < count - 8; i++)
            {
                token.ThrowIfCancellationRequested();
                for (int radius = 2; radius <= 8; radius += 2)
                    drops[i, radius / 2 - 1] = Drop(peaks[i - radius], peaks[i + radius], minimum * scale, maximum * scale);
            }
            for (int i = 0; i < count; i++)
            {
                double time = (i * hop + window * .5) / rate;
                if (time < MinimumSweep + Margin || mono.Length / (double)sampleRate - time < MinimumSweep + Margin) continue;
                token.ThrowIfCancellationRequested();
                // Bracket the change at different durations: a short cut, a lift or a slow shift.
                for (int radius = 2; radius <= 8; radius += 2)
                {
                    double support = 0;
                    for (int j = -1; j <= 1; j++)
                        support += drops[i + j, radius / 2 - 1];
                    if (support > .5 && Rising(peaks, i - radius - 12, i - radius)
                        && Rising(peaks, i + radius, i + radius + 12))
                        scores[i] += support * (1.3 - .1 * radius);
                }
            }

            var result = new List<float>();
            while (true)
            {
                int best = 0;
                for (int i = 1; i < count; i++) if (scores[i] > scores[best]) best = i;
                if (scores[best] < 1.1) break;
                result.Add((float)((best * hop + window * .5) / rate));
                int distance = (int)Math.Ceiling((MinimumSweep + 2 * Margin) * rate / hop);
                for (int i = Math.Max(0, best - distance + 1); i <= Math.Min(count - 1, best + distance - 1); i++) scores[i] = 0;
            }
            result.Sort();
            return result.ToArray();
        }

        private static Peak[] ReadPeaks(double[] real, double[] imag, double binHz)
        {
            int end = Math.Min(Size / 2 - 1, (int)(2500 / binHz));
            double mean = 0;
            for (int k = 0; k <= end; k++)
            {
                real[k] = Math.Sqrt(real[k] * real[k] + imag[k] * imag[k]);
                mean += real[k] / end;
            }
            var list = new List<Peak>();
            double top = 0;
            for (int k = Math.Max(1, (int)(30 / binHz)); k < end; k++)
            {
                double a = real[k - 1], b = real[k], c = real[k + 1];
                if (b < 2 * mean || b < .001 || b <= a || b <= c) continue;
                double shift = .5 * (c - a) / (2 * b - a - c);
                list.Add(new Peak((k + shift) * binHz, b));
                top = Math.Max(top, b);
            }
            list.Sort((a, b) => b.Weight.CompareTo(a.Weight));
            int length = Math.Min(10, list.Count);
            while (length > 0 && list[length - 1].Weight < top * .075) length--;
            var peaks = new Peak[length];
            for (int i = 0; i < length; i++) peaks[i] = new Peak(list[i].Hz, Math.Sqrt(list[i].Weight / top));
            return peaks;
        }

        // A true gear change shifts the full pattern. A different loudest order
        // normally leaves several lines on the original rising trajectory.
        private static double Match(Peak[] a, Peak[] b, double ratio, bool continuity = false)
        {
            double total = 0, sum = 0;
            int matches = 0;
            foreach (var p in a)
            {
                double hz = p.Hz * ratio;
                double tolerance = Math.Max(5, hz * .032);
                double best = 0;
                foreach (var q in b)
                {
                    double delta = Math.Abs(q.Hz - hz);
                    if (delta < tolerance) best = Math.Max(best, Math.Min(p.Weight, q.Weight) * (1 - .5 * delta / tolerance));
                }
                if (best > 0) matches++;
                sum += best;
                total += p.Weight;
            }
            if (matches < 2) return 0;
            // In sparse spectra three continuing lines can outweigh a change of dominant order.
            bool sparse = a.Length <= 7 && b.Length <= 7;
            return sum / total + (continuity && matches >= 3 && sparse ? .3 : 0);
        }

        private static double Drop(Peak[] a, Peak[] b, double low, double high)
        {
            double down = 0, same = Match(a, b, 1);
            for (int i = 0; i < Math.Min(8, a.Length); i++)
            for (int j = 0; j < Math.Min(8, b.Length); j++)
            {
                var p = a[i]; var q = b[j];
                double ratio = q.Hz / p.Hz;
                if (ratio >= .98 && ratio <= 1.42) same = Math.Max(same, Match(a, b, ratio, true));
                if (ratio < .2 || ratio > .87 || p.Hz > high * 4.1 || q.Hz < low * .4) continue;
                down = Math.Max(down, Match(a, b, ratio));
            }
            return down >= .29 && down > same + .04 ? down - .45 * same : 0;
        }

        private static bool Rising(Peak[][] frames, int left, int right)
        {
            var a = frames[left];
            var b = frames[right];
            for (int i = 0; i < Math.Min(8, a.Length); i++)
            for (int j = 0; j < Math.Min(8, b.Length); j++)
            {
                double ratio = b[j].Hz / a[i].Hz;
                if (ratio > 1.013 && ratio < 2.5 && Match(a, b, ratio) >= .30) return true;
            }
            return false;
        }
    }
}

