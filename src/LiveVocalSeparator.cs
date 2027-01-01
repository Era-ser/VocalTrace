using System;
using NAudio.Dsp;

namespace VocalTrace
{
    // Analysis-only separation: reconstruct the current YIN window, never enqueue
    // extra audio or feed a masked window back into the next overlapping frame.
    internal sealed class LiveVocalSeparator
    {
        const int Window = PitchTracker.Window, Bits = 11, Size = 1 << Bits;
        const double BinHz = (double)PitchTracker.Rate / Size;
        const int Top = (int)(3400 / BinHz);
        static readonly float[] Hann = MakeWindow();
        static readonly float[] Tukey = MakeTukey(0.40);

        readonly float[] side = new float[Window], voice = new float[Window];
        readonly float[] binGain = new float[Top + 1];
        readonly Complex[] midFft = new Complex[Size], sideFft = new Complex[Size];
        readonly double[] power = new double[Top + 2], salience = new double[Top + 2];
        PitchTracker.Biquad highPass, lowPass;
        double lastHz;
        int unvoicedStreak;

        public LiveVocalSeparator() { Reset(); }

        static float[] MakeWindow()
        {
            var w = new float[Window];
            for (int i = 0; i < Window; i++)
                w[i] = (float)(.5 - .5 * Math.Cos(2 * Math.PI * i / (Window - 1)));
            return w;
        }

        static float[] MakeTukey(double alpha)
        {
            var w = new float[Window];
            int edge = (int)Math.Round(alpha * (Window - 1) * 0.5);
            for (int i = 0; i < Window; i++)
            {
                if (edge > 0 && i < edge)
                    w[i] = (float)(.5 - .5 * Math.Cos(Math.PI * i / edge));
                else if (edge > 0 && i > Window - 1 - edge)
                    w[i] = (float)(.5 - .5 * Math.Cos(Math.PI * (Window - 1 - i) / edge));
                else
                    w[i] = 1f;
            }
            return w;
        }

        public void Reset()
        {
            Array.Clear(side, 0, Window);
            highPass = PitchTracker.Biquad.HighPass(PitchTracker.Rate, 85);
            lowPass = PitchTracker.Biquad.LowPass(PitchTracker.Rate, 3000);
            BreakPhrase(true);
        }

        public void BreakPhrase(bool immediate = true)
        {
            if (immediate || ++unvoicedStreak >= 3)
            {
                lastHz = 0;
                unvoicedStreak = 0;
            }
        }

        // Match the Mid filtering and sampling grid before comparing bin energies.
        public void AppendSide(float[] samples, int count)
        {
            int shift = Math.Min(count, Window);
            Array.Copy(side, shift, side, 0, Window - shift);
            for (int i = 0; i < count; i++)
            {
                float v = lowPass.Process(highPass.Process(samples[i]));
                if (i >= count - shift) side[Window - count + i] = v;
            }
        }

        static void Transform(float[] samples, float[] win, Complex[] fft)
        {
            Array.Clear(fft, 0, Size);
            for (int i = 0; i < Window; i++) fft[i].X = samples[i] * win[i];
            FastFourierTransform.FFT(true, Bits, fft);
        }

        static double Power(Complex c) { return c.X * c.X + c.Y * c.Y; }

        public float[] Separate(float[] mid, bool stereo)
        {
            Transform(mid, Hann, midFft);
            if (stereo) Transform(side, Hann, sideFft);
            double original = 0, sum = 0, peak = 0;
            for (int k = 1; k <= Top; k++)
            {
                // A wide instrument should only attenuate the bins it occupies.
                double m = Power(midFft[k]), s = stereo ? Power(sideFft[k]) : 0;
                original += m;
                float gain = (float)(Math.Max(0, m - s) / (m + 1.5 * s + 1e-18));
                binGain[k] = gain;
                power[k] = m * gain * gain;
                peak = Math.Max(peak, power[k]);
                sum += power[k];
            }
            // Don't carve a pitched sound out of broadband noise or side leakage.
            if (!(peak >= 1e-9 && peak >= .032 * sum)) return null;

            double candidate = FindLead(peak);
            if (candidate == 0) return null;

            // Keep the original complex amplitudes around the lead's harmonics.
            // Mirror for a real inverse transform. YIN refines pitch on this signal.
            double kept = 0, leadPeak = 0, rival = 0, secondRival = 0;
            for (int k = 1; k <= Top; k++)
            {
                double hz = k * BinHz;
                double harmonic = Math.Max(1, Math.Round(hz / candidate));
                double distance = Math.Abs(hz - harmonic * candidate);
                double width = Math.Min(.44 * candidate, 31 + .012 * hz);
                float mask = (float)Math.Max(0, Math.Min(1, 2 - 2 * distance / width));
                kept += power[k] * mask * mask;
                if (mask > .5) leadPeak = Math.Max(leadPeak, power[k]);
                else if (hz > 110 && power[k] > power[k-1] && power[k] >= power[k+1])
                {
                    // Ignore one competing bass line, but look for polyphony.
                    secondRival = Math.Max(secondRival, Math.Min(rival, power[k]));
                    rival = Math.Max(rival, power[k]);
                }
                binGain[k] *= mask;
            }
            // Leave clean input intact. Weak odd harmonics can be the only clue
            // that YIN needs to disambiguate two octaves.
            if (kept > .93 * original)
            {
                lastHz = candidate;
                unvoicedStreak = 0;
                return mid;
            }

            // An ambiguous chord can sound perfectly periodic *after* masking.
            // Require stronger support for bass-range candidates in a mixture.
            if (kept < .23 * sum || secondRival > .37 * leadPeak ||
                (candidate < 120 && kept < .76 * sum) ||
                (kept < .62 * sum && rival > .8 * leadPeak && peak < .08 * sum))
                return null;

            lastHz = candidate;
            unvoicedStreak = 0;

            // Reconstruct with a flat-top Tukey window to avoid amplifying edge
            // ringing over the long lags used by YIN for low pitches. Reuse sideFft.
            Transform(mid, Tukey, sideFft);
            sideFft[0] = new Complex();
            Array.Clear(sideFft, Top + 1, Size - 2 * Top - 1);
            for (int k = 1; k <= Top; k++)
            {
                float gain = binGain[k];
                sideFft[k].X *= gain;
                sideFft[k].Y *= gain;
                sideFft[Size - k].X = sideFft[k].X;
                sideFft[Size - k].Y = -sideFft[k].Y;
            }
            FastFourierTransform.FFT(false, Bits, sideFft);
            for (int i = 0; i < Window; i++)
                voice[i] = sideFft[i].X / Math.Max(.5f, Tukey[i]);
            return voice;
        }

        double FindLead(double peak)
        {
            // Compress peak levels so a loud bass note cannot drown a series
            // of weaker, equally spaced partials. Spread by one FFT main lobe.
            Array.Clear(salience, 0, salience.Length);
            for (int k = 2; k < Top; k++)
            {
                if (power[k] < .0025 * peak || power[k] < power[k-1] || power[k] <= power[k+1]) continue;
                double level = Math.Pow(power[k] / peak, .32);
                for (int j = Math.Max(1, k - 2); j <= Math.Min(Top, k + 2); j++)
                    salience[j] = Math.Max(salience[j], level * (1 - .12 * (k - j) * (k - j)));
            }

            double best = 0, lead = 0;
            for (int k = 2; k < Top; k++)
            {
                if (power[k] < .01 * peak || power[k] < power[k-1] || power[k] <= power[k+1]) continue;
                double offset = .5 * (power[k+1] - power[k-1]) / (2 * power[k] - power[k-1] - power[k+1]);
                for (int divisor = 1; divisor <= 4; divisor++)
                {
                    double bin = (k + offset) / divisor, hz = bin * BinHz;
                    if (hz < 62 || hz > 1280) continue;
                    double score = Score(bin);
                    if (hz < 165) score *= .42 + .58 * hz / 165;
                    if (lastHz > 0 && Math.Abs(hz - lastHz) < lastHz * .055) score *= 1.15;
                    if (score > best) { best = score; lead = hz; }
                }
            }
            // Rich low vowels can have stronger even harmonics. Check the
            // intervening 3rd, 5th and 7th partials of the octave below, guarded
            // so weak centered bass accompaniment cannot hijack higher vocals.
            double lower = lead / (2 * BinHz);
            if (lead >= 124 && lead < 330 && 7 * lower <= Top &&
                salience[(int)Math.Round(3 * lower)] > .40 &&
                salience[(int)Math.Round(5 * lower)] > .40 &&
                salience[(int)Math.Round(7 * lower)] > .40 &&
                Score(lower) >= .85 * best) return lead / 2;
            return lead;
        }

        double Score(double bin)
        {
            double first = salience[(int)Math.Round(bin)], score = first;
            double prev = first, even = 0, odd = 0;
            for (int h = 2; h <= 12 && h * bin <= Top; h++)
            {
                double level = salience[(int)Math.Round(h * bin)];
                // Adjacent partials distinguish a real harmonic series from
                // unrelated chord tones that happen to share a subharmonic.
                double support = (.45 * level + .75 * Math.Min(prev, level)) / Math.Sqrt(h);
                score += support;
                if ((h & 1) == 0) even += support;
                else odd += support;
                prev = level;
            }
            if (odd < .15 * even) score -= .65 * even;
            return score;
        }
    }
}
