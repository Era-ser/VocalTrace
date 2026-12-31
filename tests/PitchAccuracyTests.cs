using System;
using System.IO;
using System.Threading;
using NAudio.Wave;

namespace VocalTrace
{
    internal static class PitchAccuracyTests
    {
        static readonly double[] Voice = { 1, .45, .30, .20, .12, .09 };
        static readonly double[] Rich = { .25, .55, 1, .87, .95, .60, .70, .52, .40, .35, .31, .26, .21, .18 };
        static readonly double[] Weak = { .09, 1, .13, .55, .08, .55, .01, .30 };

        static double Harmonics(double[] amplitudes, double phase, double hz)
        {
            double sum = 0;
            for (int h = 0; h < amplitudes.Length && hz * (h + 1) < 5500; h++)
                sum += amplitudes[h] * Math.Sin(phase * (h + 1) + Math.Sqrt(h) * 6.2);
            return sum;
        }

        // Chromatic C2..D6. Leave 50 ms silence at each edge, score the middle
        // 300 ms of each note. Missing frames count as errors, just like octave errors.
        static int Scale(string file, double[] amplitudes, bool quiet)
        {
            const int rate = 12000;
            double phase = 0;
            var rng = new Random(18);
            using (var w = new WaveFileWriter(file, new WaveFormat(rate, 16, 1)))
            {
                for (int note = 36; note <= 86; note++)
                {
                    double hz = PitchMap.Hz(note);
                    for (int n = 0; n < rate / 2; n++)
                    {
                        double t = n / (double)rate;
                        phase += hz * (2 * Math.PI / rate);
                        double sample = Harmonics(amplitudes, phase, hz);
                        if (quiet) sample = (sample + .16 * (2 * rng.NextDouble() - 1)) * (note % 2 == 0 ? .024 : 1);
                        double level = Math.Max(0, Math.Min(1, Math.Min(t - .05, .45 - t) * 100));
                        w.WriteSample((float)(level * sample * .1));
                    }
                }
            }
            var map = PitchTracker.Read(file, null, CancellationToken.None, null);
            int correct = 0;
            for (int note = 36; note <= 86; note++)
                for (int i = 10; i < 40; i++)
                    if (Math.Abs(map.Pitches[(note - 36) * 50 + i] - note) < .5) correct++;
            return correct;
        }

        // 250 ms notes at 44.1 kHz. Alternate true octave jumps without rests,
        // or combine random pitches and vibrato with 25% of a sustained G triad.
        static int Phrase(string file, string accompaniment, bool bleed)
        {
            const int rate = 44100, length = rate / 4;
            double phase = 0;
            var rng = new Random(20815);
            var expected = new double[52 * 25];
            using (var w = new WaveFileWriter(file, new WaveFormat(rate, 16, 1)))
            using (var a = new WaveFileWriter(accompaniment, new WaveFormat(rate, 16, 1)))
            {
                for (int i = 0; i < 52; i++)
                {
                    double note = bleed ? 39 + rng.NextDouble() * 43 : 56 + (i % 2) * 12;
                    for (int n = 0; n < length; n++)
                    {
                        double t = (i * length + n) / (double)rate;
                        double midi = note + (bleed ? .32 : .05) * Math.Sin(t * 2 * Math.PI * 5.5);
                        double hz = PitchMap.Hz(midi);
                        phase += hz * (2 * Math.PI / rate);
                        if (n % 441 == 0) expected[i * 25 + n / 441] = midi;
                        double sample = Harmonics(Voice, phase, hz) + (bleed ? .14 : .05) * (2 * rng.NextDouble() - 1);
                        if (bleed)
                        {
                            double guitar = .43 * Math.Sin(2 * Math.PI * 196 * t) + .29 * Math.Sin(2 * Math.PI * 246.94 * t)
                                + .32 * Math.Sin(2 * Math.PI * 293.66 * t);
                            a.WriteSample((float)(guitar * .4));
                            sample *= Math.Max(0, Math.Min(1, Math.Min(n - 200, length - n - 300) / 400.0));
                            sample += guitar;
                        }
                        w.WriteSample((float)(sample * .1));
                    }
                }
            }
            var map = PitchTracker.Read(file, null, bleed ? accompaniment : null, CancellationToken.None, null);
            int correct = 0;
            for (int i = 0; i < expected.Length; i++)
                if (i % 25 >= 4 && i % 25 < 21 && Math.Abs(map.Pitches[i] - expected[i]) < .5) correct++;
            return correct;
        }

        public static void Run()
        {
            string file = Path.Combine(Path.GetTempPath(), "pitch-regression-" + Guid.NewGuid().ToString("N") + ".wav");
            string accompaniment = Path.ChangeExtension(file, ".acc.wav");
            try
            {
                int normal = Scale(file, Voice, false), rich = Scale(file, Rich, false);
                int weak = Scale(file, Weak, false), quiet = Scale(file, Voice, true);
                int octaves = Phrase(file, accompaniment, false), bleed = Phrase(file, accompaniment, true);
                var frame = new float[PitchTracker.Window];
                var diff = new double[PitchTracker.MaxLag + 1];
                var norm = new double[PitchTracker.MaxLag + 1];
                int live = 0;
                foreach (double hz in new double[] { 110, 165, 220, 330, 440, 523.25 })
                {
                    for (int i = 0; i < frame.Length; i++)
                        frame[i] = (float)(.1 * Harmonics(Weak, i * hz * 2 * Math.PI / PitchTracker.Rate, hz));
                    float midi = PitchTracker.Estimate(frame, diff, norm);
                    if (Math.Abs(midi - (69 + 12 * Math.Log(hz / 440, 2))) < .15) live++;
                }
                Console.WriteLine("Synthetic F0 within 50 cents: normal {0}, rich {1}, weak fundamental {2}, " +
                    "quiet {3} / 1530 each; octaves {4}, backing bleed {5} / 884 each. Live weak F0 within 15 cents: {6}/6.",
                    normal, rich, weak, quiet, octaves, bleed, live);
                if (normal < 1515 || rich < 1515 || weak < 1515 || quiet < 1515 || octaves < 870 || bleed < 870 || live != 6)
                    throw new Exception("Synthetic F0 tracking regression");
                TestFormantAttack(file);
                TestRelease();
            }
            finally
            {
                File.Delete(file);
                File.Delete(accompaniment);
            }
        }

        static void TestRelease()
        {
            var curve = new float[65];
            for (int i = 0; i < curve.Length; i++) curve[i] = i < 22 || i >= 35 ? 60 : float.NaN;
            // An unstable octave spike at release vs a real short, high note.
            for (int i = 0; i < 8; i++)
            {
                curve[22+i] = 72 - i * .65f;
                curve[57+i] = 72;
            }
            var map = new PitchMap(curve, .65);
            if (!float.IsNaN(map.At(.25)) || map.At(.60) != 72)
                throw new Exception("Unstable release or lost stable short octave");
        }

        // A vowel can start with a strong 4th and 5th harmonic and little energy
        // at the fundamental. Include an upward scoop and a noisy, rising envelope.
        static void TestFormantAttack(string file)
        {
            const int rate = 12000;
            var rng = new Random(405);
            double phase = 0;
            using (var w = new WaveFileWriter(file, new WaveFormat(rate, 16, 1)))
            {
                for (int note = 52; note <= 64; note++)
                for (int i = 0; i < rate / 2; i++)
                {
                    double t = i / (double)rate;
                    double hz = PitchMap.Hz(note + Math.Min(1, t * 6));
                    phase += 2 * Math.PI * hz / rate;
                    double onsetNoise = .3 + .8*Math.Max(0, 1 - t/.20);
                    double x = .06*Math.Sin(phase) + .1*Math.Sin(3*phase) + Math.Sin(4*phase)
                        + .75*Math.Sin(5*phase) + onsetNoise*(rng.NextDouble() - .5);
                    double env = Math.Max(0, Math.Min(1, Math.Min(t, .44-t) * 9));
                    w.WriteSample((float)(.24 * x * env));
                }
            }
            var map = PitchTracker.Read(file, null, CancellationToken.None, null);
            int correct = 0;
            for (int note = 52; note <= 64; note++)
                for (int f = 4; f < 17; f++)
                    if (Math.Abs(map.Pitches[50*(note-52)+f] - note - .06*f) < .5) correct++;
            Console.WriteLine("Strong 4th/5th harmonic during gliding attacks: {0}/169 within 50 cents.", correct);
            if (correct < 160) throw new Exception("Formant attack mistaken for high sung pitch");
        }
    }
}
