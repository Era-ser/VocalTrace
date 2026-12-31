using System;
using System.Collections.Generic;
using System.Threading;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using NAudio.Dsp;

namespace VocalTrace
{
    internal sealed class StrumEvent
    {
        public readonly double Time, Spread; // First string onset and total sweep in seconds.
        public readonly bool Up;
        public readonly int Velocity;

        public StrumEvent(double time, double spread, bool up, int velocity)
        {
            Time = time;
            Spread = spread;
            Up = up;
            Velocity = velocity;
        }
    }

    internal sealed class RhythmMap
    {
        public readonly double Duration, Bpm;
        public readonly double[] Beats;
        public readonly StrumEvent[] Strums;

        public RhythmMap(double duration, double bpm, double[] beats, StrumEvent[] strums)
        {
            Duration = duration;
            Bpm = bpm;
            Beats = beats;
            Strums = strums;
        }
    }

    internal static class RhythmTracker
    {
        const int Rate = 12000, Hop = 60, Frames = Rate / Hop;
        const int Pad = Rate / 4;
        static readonly float[] AttackWindow = Hann(512), SustainWindow = Hann(1200);
        static readonly float[] BassWindow = Hann(720);

        static float[] Hann(int length)
        {
            var window = new float[length];
            for (int i = 0; i < length; ++i)
                window[i] = (float)(.5 - .5 * Math.Cos(i * 2 * Math.PI / length));
            return window;
        }

        sealed class Attack
        {
            public int Frame;
            public double Weight, Bass;
        }

        public static RhythmMap Read(string path, ChordMap chords, CancellationToken cancel, Action<double> report)
        {
            cancel.ThrowIfCancellationRequested();
            using (var file = new WaveFileReader(path))
            {
                double duration = file.Length / (double)file.WaveFormat.AverageBytesPerSecond;
                ISampleProvider audio = file.ToSampleProvider();
                if (audio.WaveFormat.Channels == 2)
                    audio = new StereoToMonoSampleProvider(audio) { LeftVolume = .5f, RightVolume = .5f };
                if (audio.WaveFormat.SampleRate != Rate)
                    audio = new WdlResamplingSampleProvider(audio, Rate);
                int count = (int)Math.Ceiling(duration * Frames);
                // Zero pad for centred attack windows and post-attack measurements.
                var samples = new float[count * Hop + 2 * Pad];
                int pos = Pad;
                while (pos < samples.Length - Pad)
                {
                    cancel.ThrowIfCancellationRequested();
                    int n = audio.Read(samples, pos, Math.Min(samples.Length - Pad - pos, 8192));
                    if (n <= 0) break;
                    pos += n;
                }
                var attacks = FindAttacks(samples, count, cancel, report);
                var strums = FindStrums(samples, attacks, chords, duration, cancel, report);
                double bpm;
                var beats = TrackBeats(attacks, count, cancel, out bpm);
                if (report != null) report(1);
                return new RhythmMap(duration, bpm, beats, strums);
            }
        }

        // Spectral flux in three frequency bands. The guitar band gets its own
        // peak detector so a kick or snare cannot mask a softer off-beat strum.
        static List<Attack> FindAttacks(float[] samples, int count, CancellationToken cancel, Action<double> report)
        {
            var all = new double[count];
            var mid = new double[count];
            var bassFlux = new double[count];
            var fft = new Complex[512];
            var previous = new double[240];
            for (int f = 0; f < count; f++)
            {
                if ((f & 255) == 0)
                {
                    cancel.ThrowIfCancellationRequested();
                    if (report != null) report(.05 + .55 * f / count);
                }
                int left = Pad + f * Hop - fft.Length / 2;
                for (int i = 0; i < fft.Length; i++)
                {
                    fft[i].X = samples[left + i] * AttackWindow[i];
                    fft[i].Y = 0;
                }
                FastFourierTransform.FFT(true, 9, fft);
                double bass = 0, guitar = 0, high = 0;
                for (int b = 2; b < previous.Length; b++)
                {
                    double power = fft[b].X * fft[b].X + fft[b].Y * fft[b].Y;
                    double magnitude = Math.Sqrt(power);
                    double rise = Math.Max(0, magnitude - previous[b]);
                    previous[b] = magnitude;
                    if (b >= 3 && b < 7) bassFlux[f] += rise;
                    if (b < 5) bass += rise;
                    else if (b < 42) guitar += rise;
                    else high += rise;
                }
                mid[f] = guitar;
                all[f] = 1.4 * bass + guitar + .45 * high;
            }
            var attacks = new List<Attack>();
            PickPeaks(all, attacks);
            PickPeaks(mid, attacks);
            attacks.Sort((a,b) => a.Frame.CompareTo(b.Frame));
            var merged = new List<Attack>();
            foreach (var a in attacks)
            {
                int last = merged.Count - 1;
                if (last < 0 || a.Frame - merged[last].Frame >= 15) merged.Add(a);
                else if (a.Weight > merged[last].Weight) merged[last] = a;
            }
            foreach (var a in merged)
                for (int k = Math.Max(0, a.Frame - 5); k <= Math.Min(count - 1, a.Frame + 5); k++)
                    a.Bass += bassFlux[k];
            return merged;
        }

        static void PickPeaks(double[] flux, List<Attack> attacks)
        {
            int n = flux.Length;
            if (n == 0) return;
            var smooth = new double[n];
            double maximum = 0;
            for (int f = 0; f < n; f++)
            {
                for (int k = Math.Max(0, f - 5); k <= Math.Min(n - 1, f + 5); ++k)
                    smooth[f] += (6 - Math.Abs(f - k)) * flux[k];
                maximum = Math.Max(maximum, smooth[f]);
            }
            if (maximum < .0002) return;
            for (int f = 0; f < n; ++f)
            {
                double value = smooth[f];
                if (value < maximum * .012 || (f > 0 && value <= smooth[f-1])
                    || (f + 1 < n && value < smooth[f+1])) continue;
                double mean = 0;
                int lo = Math.Max(0, f - 40), hi = Math.Min(n - 1, f + 40);
                for (int i = lo; i <= hi; ++i) mean += smooth[i];
                mean /= hi - lo + 1;
                if (value <= mean * 1.5) continue;
                attacks.Add(new Attack { Frame = f, Weight = Math.Sqrt((value-mean) / maximum) });
            }
        }

        // Detect a sweep from the order in which *different* sustained chord
        // tones attack. Beat positions are never used to synthesize events.
        struct Tone
        {
            public int Note;
            public double Offset, Level;
            public double Omega, Phase, Amplitude;
        }

        static StrumEvent[] FindStrums(float[] samples, List<Attack> attacks, ChordMap chords,
                                       double duration, CancellationToken cancel, Action<double> report)
        {
            if (chords == null || chords.ChordCount == 0) return new StrumEvent[0];
            var result = new List<StrumEvent>();
            var fft = new Complex[2048];
            var spectrum = new double[100];
            var env = new double[37];
            var quadrature = new double[37];
            var tones = new List<Tone>();
            for (int i = 0; i < attacks.Count; i++)
            {
                if ((i & 31) == 0)
                {
                    cancel.ThrowIfCancellationRequested();
                    if (report != null) report(.6 + .32 * i / attacks.Count);
                }
                var a = attacks[i];
                double t = a.Frame / (double)Frames;
                var chord = chords.At(Math.Min(duration - 1e-6, t + .045));
                if (chord == null || chord.IsRest) continue;
                int center = Pad + a.Frame * Hop;
                Array.Clear(fft, 0, fft.Length);
                for (int k = 0; k < SustainWindow.Length; k++)
                    fft[k].X = samples[center + k] * SustainWindow[k];
                FastFourierTransform.FFT(true, 11, fft);
                double sum = 0, max = 0;
                for (int k = 11; k < spectrum.Length; k++)
                {
                    double m = spectrum[k] = Math.Sqrt(fft[k].X * fft[k].X + fft[k].Y * fft[k].Y);
                    sum += m;
                    max = Math.Max(max, m);
                }
                if (max < .0001) continue;
                double floor = Math.Max(.08 * max, 1.3 * sum / (spectrum.Length - 11));
                tones.Clear();
                int[] intervals = ChordMap.IntervalsOf(chord.Quality);
                for (int k = 13; k < spectrum.Length - 1; k++)
                {
                    double m = spectrum[k];
                    if (m < floor || m <= spectrum[k-1] || m < spectrum[k+1]) continue;
                    double delta = .5 * (spectrum[k+1] - spectrum[k-1]) / (2*m - spectrum[k-1] - spectrum[k+1]);
                    double hz = (k + delta) * Rate / fft.Length;
                    double midi = 69 + 12 * Math.Log(hz / 440, 2);
                    int note = (int)Math.Round(midi);
                    if (Array.IndexOf(intervals, (note - chord.Root) % 12) < 0) continue;
                    Tone tone;
                    if (MeasureTone(samples, center, note, hz, env, quadrature, out tone)) tones.Add(tone);
                }
                double start, width;
                bool up;
                if (!Sweep(tones, out start, out width, out up)) continue;
                if (!SupportsSweep(samples, center, tones, ref start, width, up)) continue;
                if (t + start < chord.Start - .055) continue;
                double time = Math.Max(chord.Start, t + start);
                if (time >= chord.End || time + width > duration) continue;
                if (result.Count > 0 && time - result[result.Count-1].Time < .075) continue;
                result.Add(new StrumEvent(time, width, up, (int)Math.Round(25 + 95 * a.Weight)));
                a.Frame = Math.Min((int)Math.Ceiling(duration * Frames) - 1, (int)Math.Round(time * Frames));
            }
            return result.ToArray();
        }

        // Goertzel projection at the actual peak frequency. The long window
        // separates close bass strings, the shorter one resolves treble attacks.
        static bool MeasureTone(float[] samples, int center, int note, double hz, double[] env, double[] quad, out Tone tone)
        {
            tone = new Tone();
            double omega = 2 * Math.PI * hz / Rate;
            double c = 2 * Math.Cos(omega), s = Math.Sin(omega);
            float[] window = hz < 180 ? BassWindow : AttackWindow;
            double totalX = 0, totalY = 0;
            for (int t = 0; t < env.Length; ++t)
            {
                int pos = center + (t - 16) * Hop - window.Length / 2;
                double a = 0, b = 0;
                for (int k = 0; k < window.Length; ++k)
                {
                    double next = samples[pos + k] * window[k] + c * a - b;
                    b = a;
                    a = next;
                }
                double x = a - .5*c*b, y = s*b;
                double angle = omega * Hop * (t-16);
                env[t] = (x * Math.Cos(angle) + y * Math.Sin(angle)) / window.Length;
                quad[t] = (y * Math.Cos(angle) - x * Math.Sin(angle)) / window.Length;
                if (t >= 21 && t <= 32) { totalX += env[t]; totalY += quad[t]; }
            }
            // Retain only the part coherent with the ringing note. A drum hit
            // and a previously ringing string can otherwise shift the onset.
            double norm = Math.Sqrt(totalX * totalX + totalY * totalY);
            if (norm < .0012) return false;
            for (int t = 0; t < env.Length; ++t) env[t] = (env[t]*totalX + quad[t]*totalY) / norm;
            // Compare steady levels either side of the transient. A kick over
            // a sustained chord can briefly cancel a string then expose it again.
            double baseline = 0;
            for (int t = 0; t < 9; ++t) baseline += env[t];
            if (norm / 12 < 1.35 * baseline / 9) return false;
            int riseAt = 0;
            double rise = 0;
            for (int t = 4; t <= 28; t++)
            {
                double diff = env[t+2] - env[t-2];
                if (diff > rise) { rise = diff; riseAt = t; }
            }
            if (riseAt == 0) return false;
            double before = (env[riseAt-4] + env[riseAt-3] + env[riseAt-2]) / 3;
            double after = (env[riseAt+3] + env[riseAt+5] + env[riseAt+7]) / 3;
            if (after < 1.25 * before || rise < .27 * after || after < .0001) return false;
            // Undo the Hann gain and Goertzel phase shift. Apply the same
            // moving-average high pass used below to suppress kick/bass bleed.
            double gain = 1 - Math.Sin(34*omega) / (17 * Math.Sin(2*omega));
            tone = new Tone {
                Note = note, Offset = (riseAt - 16) / (double)Frames, Level = Math.Min(after - before, after),
                Omega = omega, Phase = Math.Atan2(totalY, totalX) - omega*(window.Length / 2 - 1),
                Amplitude = norm / 3 * gain
            };
            return true;
        }

        // Even simultaneous chord tones can appear staggered because close
        // bass notes interfere. Compare the waveform predicted by the sweep
        // with the best simultaneous attack, permitting +/-8 ms of alignment.
        static bool SupportsSweep(float[] samples, int center, List<Tone> tones,
                                  ref double start, double width, bool up)
        {
            int lo = tones[0].Note, hi = tones[tones.Count-1].Note;
            var partial = new double[5];
            var fit = new double[5];
            double block = 0, bestBlock = 0;
            for (int t = (int)((start + width + .015)*Rate); t >= (start - .015)*Rate; t -= 4)
            {
                // At 3 kHz, subtract a centred 17-sample moving average.
                double y = samples[center+t], all = 0;
                for (int k = -8; k <= 8; k++) y -= samples[center+t+k*4] / 17.0;
                Array.Clear(partial, 0, partial.Length);
                foreach (var tone in tones)
                {
                    double x = tone.Amplitude * Math.Cos(tone.Omega*t + tone.Phase);
                    all += x;
                    double onset = Rate * (start + width * (up ? hi - tone.Note : tone.Note - lo) / (hi - lo));
                    for (int j = 0; j < fit.Length; ++j)
                        if (t >= onset + (j - 2)*48) partial[j] += x;
                }
                // Reduction in squared residual against silence, y^2 - (y-x)^2.
                block += all * (2*y - all);
                bestBlock = Math.Max(bestBlock, block);
                for (int j = 0; j < fit.Length; ++j) fit[j] += partial[j] * (2*y - partial[j]);
            }
            int best = 0;
            for (int j = 1; j < fit.Length; j++) if (fit[j] > fit[best]) best = j;
            start += (best - 2) * .004;
            return fit[best] > 1.01 * bestBlock;
        }

        static bool Sweep(List<Tone> tones, out double start, out double width, out bool up)
        {
            start = width = 0;
            up = false;
            if (tones.Count < 3) return false;
            // A string also lights up its overtones. Downweighting alone can
            // flip the fitted slope, especially for the treble-first upstroke.
            for (int i = tones.Count - 1; i > 0; --i)
            {
                for (int j = 0; j < i; ++j)
                {
                    int interval = tones[i].Note - tones[j].Note;
                    if ((interval == 12 || interval == 19 || interval == 24 || interval == 28)
                        && tones[i].Level < .7 * tones[j].Level
                        && Math.Abs(tones[i].Offset - tones[j].Offset) < .011)
                    {
                        tones.RemoveAt(i);
                        break;
                    }
                }
            }
            if (tones.Count < 3) return false;
            // Robust line fit: a close bass string can be masked by a kick.
            // Choose the most coherent group before estimating its direction.
            double best = 0, rate = 0, intercept = 0, weight = 0;
            foreach (var tone in tones) weight += tone.Level;
            for (int i = 0; i < tones.Count; ++i)
            for (int j = i + 1; j < tones.Count; ++j)
            {
                int diff = tones[j].Note - tones[i].Note;
                if (diff < 6) continue;
                double m = (tones[j].Offset - tones[i].Offset) / diff;
                double b = tones[i].Offset - m * tones[i].Note;
                double fit = 0;
                foreach (var tone in tones)
                {
                    double d = Math.Abs(tone.Offset - m*tone.Note - b);
                    if (d < .015) fit += tone.Level * (1 - d*d/.000225);
                }
                if (fit > best) { best = fit; rate = m; intercept = b; }
            }
            if (best < .55 * weight) return false;
            int lo = 100, hi = 0, count = 0;
            double sw = 0, sx = 0, sy = 0, sxx = 0, sxy = 0, syy = 0;
            int classes = 0, mask = 0;
            foreach (var t in tones)
            {
                if (Math.Abs(t.Offset - rate*t.Note - intercept) > .014) continue;
                count++;
                lo = Math.Min(lo, t.Note);
                hi = Math.Max(hi, t.Note);
                int bit = 1 << (t.Note % 12);
                if ((mask & bit) == 0) { classes++; mask |= bit; }
                double w = t.Level;
                sw += w; sx += w*t.Note; sy += w*t.Offset;
                sxx += w*t.Note*t.Note; sxy += w*t.Note*t.Offset; syy += w*t.Offset*t.Offset;
            }
            if (hi - lo < 7 || classes < 2 || (classes < 3 && count < 4)) return false;
            double cov = sxy - sx*sy/sw, xx = sxx - sx*sx/sw, yy = syy - sy*sy/sw;
            if (xx <= 0 || yy <= 0 || cov*cov < .48 * xx*yy) return false;
            double slope = cov / xx;
            width = Math.Abs(slope) * (hi - lo);
            if (width < .008 || width > .100) return false;
            up = slope < 0;
            start = sy/sw + slope * ((up ? hi : lo) - sx/sw);
            return true;
        }

        // Syncopated eighths and sixteenths can outnumber the main beats.
        // Compare the phase coherence of all three pulse trains. Accumulate
        // magnitudes in short windows so rubato need not maintain phase for
        // the entire song. Keep the interval estimate for sparse / weak input.
        static double SubdivisionPeriod(List<Attack> attacks, double estimate, CancellationToken cancel)
        {
            if (attacks.Count < 16) return estimate;
            int first = attacks[0].Frame, length = attacks[attacks.Count-1].Frame - first;
            if (length < 5 * Frames) return estimate;
            int regular = 0;
            for (int i = 1; i < attacks.Count; i++)
                if (Math.Abs(attacks[i].Frame - attacks[i-1].Frame - estimate) < .1 * estimate) regular++;
            bool evenSpacing = regular >= .8 * (attacks.Count - 1);
            if (evenSpacing && estimate >= 80) return estimate;
            double best = 0, average = 0, result = estimate;
            int trials = 0;
            for (int step = 275; step <= 1000; step++)
            {
                if (step % 32 == 0) cancel.ThrowIfCancellationRequested();
                double tempo = .2 * step, omega = 2 * Math.PI * tempo / (60 * Frames);
                double total = 0;
                for (int i = 0; i < attacks.Count;)
                {
                    int start = attacks[i].Frame;
                    double x = 0, y = 0, x2 = 0, y2 = 0, x4 = 0, y4 = 0;
                    while (i < attacks.Count && attacks[i].Frame - start < 16 * Frames)
                    {
                        var a = attacks[i++];
                        double angle = omega * (a.Frame - start);
                        double c = Math.Cos(angle), s = Math.Sin(angle);
                        double c2 = c*c - s*s, s2 = 2*c*s;
                        x += a.Weight*c; y += a.Weight*s;
                        x2 += a.Weight*c2; y2 += a.Weight*s2;
                        x4 += a.Weight*(c2*c2 - s2*s2); y4 += a.Weight*2*c2*s2;
                    }
                    total += Math.Sqrt(x*x+y*y) + .7*Math.Sqrt(x2*x2+y2*y2) + .5*Math.Sqrt(x4*x4+y4*y4);
                }
                double log = Math.Log(tempo / 112);
                double score = total * Math.Exp(-1.5 * log * log);
                if (score > best) { best = score; result = 60 * Frames / tempo; }
                average += score;
                trials++;
            }
            double period = !evenSpacing && best > 2 * average / trials ? result : estimate;
            // With nearly even eighth notes, only halve a fast estimate if
            // the low-frequency attacks consistently mark alternate pulses.
            if (period < 80)
            {
                double x = 0, y = 0, sum = 0, peak = 0;
                foreach (var a in attacks)
                {
                    double angle = Math.PI * (a.Frame - first) / period;
                    x += a.Bass * Math.Cos(angle);
                    y += a.Bass * Math.Sin(angle);
                    sum += a.Bass;
                    peak = Math.Max(peak, a.Bass);
                }
                if (sum > 6 * peak && Math.Sqrt(x*x+y*y) > .65 * sum) period *= 2;
            }
            return period;
        }

        static double[] TrackBeats(List<Attack> attacks, int count, CancellationToken cancel, out double bpm)
        {
            bpm = 0;
            if (attacks.Count < 4) return new double[0];
            attacks.Sort((a,b) => a.Frame.CompareTo(b.Frame));
            // Weighted onset-interval histogram. Reward recurring intervals
            // over several beats without assuming that every onset is a beat.
            const int min = 60, max = 220, harmonics = 8, extent = max * harmonics + 6 + harmonics;
            var histogram = new double[extent];
            var pulse = new double[count];
            double mean = 0, bassSum = 0;
            for (int i = 0; i < attacks.Count; ++i)
            {
                if ((i & 255) == 0) cancel.ThrowIfCancellationRequested();
                var a = attacks[i];
                pulse[a.Frame] = Math.Max(pulse[a.Frame], a.Weight);
                mean += a.Weight;
                bassSum += a.Bass;
                for (int j = i - 1; j >= 0; j--)
                {
                    int d = a.Frame - attacks[j].Frame;
                    if (d >= extent) break;
                    histogram[d] += a.Weight * attacks[j].Weight;
                }
            }
            mean /= attacks.Count;
            // Bass accents help disambiguate a loud offbeat from the main
            // pulse. Keep their emphasis out of strum timing and velocity.
            foreach (var a in attacks)
                pulse[a.Frame] += .75 * mean * Math.Min(3, a.Bass * attacks.Count / (bassSum + 1e-7));
            double best = 0, average = 0;
            double period = 0;
            // A quarter-frame step avoids favouring the half-tempo alias
            // when the true period falls between two frames.
            for (double p = min; p <= max; p += .25)
            {
                double score = 0;
                for (int beat = 1; beat <= harmonics; beat++)
                {
                    int radius = 5 + beat;
                    double center = p * beat;
                    for (int k = (int)center - radius + 1; k < center + radius; k++)
                        score += histogram[k] * (1 - Math.Abs(k - center) / radius) / beat;
                }
                double log = Math.Log(p / 100.0);
                score *= Math.Exp(-.35 * log * log);
                if (score > best) { best = score; period = p; }
                average += score;
            }
            if (period == 0 || best < 1.65 * average / ((max - min) * 4 + 1)) return new double[0];
            period = SubdivisionPeriod(attacks, period, cancel);

            // Dynamic programming permits a little local drift. Silent or
            // syncopated beats can be interpolated between supported pulses.
            var cumulative = new double[count];
            var previous = new int[count];
            int end = 0;
            for (int f = 0; f < count; f++)
            {
                if ((f & 1023) == 0) cancel.ThrowIfCancellationRequested();
                double prior = 0;
                int from = -1;
                for (int p = Math.Max(0, f - (int)(period * 1.25)); p <= f - period * .75; p++)
                {
                    double error = (f - p - period) / period;
                    double v = cumulative[p] - 150 * error * error;
                    if (v > prior) { prior = v; from = p; }
                }
                cumulative[f] = prior + pulse[f];
                previous[f] = from;
                if (cumulative[f] > cumulative[end]) end = f;
            }
            var path = new List<int>();
            int hits = 0;
            for (int i = end; i >= 0; i = previous[i])
            {
                path.Add(i);
                if (pulse[i] >= .45 * mean) hits++;
            }
            if (hits < 4 || hits < .43 * path.Count) return new double[0];
            path.Reverse();
            var times = new double[path.Count];
            double xy = 0, xx = 0;
            for (int i = 0; i < path.Count; i++)
            {
                times[i] = path[i] / (double)Frames;
                double x = i - (path.Count - 1) * .5;
                xy += x * times[i];
                xx += x * x;
            }
            bpm = Math.Round(60 * xx / xy, 1);
            return times;
        }
    }
}
