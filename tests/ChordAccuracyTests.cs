using System;
using System.IO;
using System.Threading;
using NAudio.Wave;

namespace VocalTrace
{
    internal static class ChordAccuracyTests
    {
        const int Rate = 11025;
        const double Length = 0.8;

        public static void Run()
        {
            foreach (int cents in new[] { 0, 43, -36 }) TestChords(cents);
            TestNoisyProgression();
            TestQuietSeventh();
            TestRests();
        }

        static void Check(bool condition, string message)
        {
            if (!condition) throw new Exception(message);
        }

        static void AddString(float[] samples, int onset, int end, double midi, double strength)
        {
            double step = 2 * Math.PI * 440.0 / Rate * Math.Pow(2.0, (midi - 69.0) / 12);
            double env = strength;
            for (int n = onset; n < end; n++)
            {
                double p = step * (n - onset);
                samples[n] += (float)(env * (Math.Sin(p) + .47 * Math.Sin(2 * p)
                    + .29 * Math.Sin(3 * p) + .15 * Math.Sin(4 * p) + .08 * Math.Sin(5 * p)));
                env *= .99976;
            }
        }

        static ChordMap Analyze(float[] samples)
        {
            string path = Path.Combine(Path.GetTempPath(), "chords-" + Guid.NewGuid().ToString("N") + ".wav");
            try
            {
                using (var file = new WaveFileWriter(path, WaveFormat.CreateIeeeFloatWaveFormat(Rate, 1)))
                    file.WriteSamples(samples, 0, samples.Length);
                return ChordTracker.Read(path, CancellationToken.None, null);
            }
            finally { File.Delete(path); }
        }

        static void TestChords(int cents)
        {
            // Twelve roots per quality, ordered by fourths. Each string has a
            // small tuning error on top of the whole recording's offset.
            const int segment = (int)(Rate * Length);
            var samples = new float[72 * segment];
            var rng = new Random(123);
            for (int i = 0; i < 72; ++i)
            {
                int root = (i * 5) % 12;
                ChordQuality quality = (ChordQuality)(i / 12);
                var shape = GuitarChordLibrary.GetVoicing(root, quality);
                for (int s = 0; s < 6; ++s)
                {
                    if (shape.Frets[s] < 0) continue;
                    double midi = GuitarChordLibrary.OpenStringMidi[s] + shape.Frets[s]
                                    + (cents + rng.Next(-4, 5)) / 100.0;
                    AddString(samples, i * segment + (int)(s * .012 * Rate), (i + 1) * segment,
                              midi, .05 + .04 * rng.NextDouble());
                }
            }
            ChordMap map = Analyze(samples);
            int exact = 0, frames = 0;
            for (int i = 0; i < 72; ++i)
            {
                int root = (i * 5) % 12;
                var quality = (ChordQuality)(i / 12);
                var actual = map.At((i + .5) * Length);
                if (actual != null && actual.Root == root && actual.Quality == quality) exact++;
                for (int f = 0; f < 8; f++)
                {
                    var seg = map.At(i * Length + (f + .5) * ChordMap.Step);
                    if (seg != null && seg.Root == root && seg.Quality == quality) frames++;
                }
            }
            string score = string.Format("Synthetic strums at {0:+#;-#;0} cents: {1}/72 centres, {2}/576 frames",
                                         cents, exact, frames);
            Check(exact >= 70 && frames >= 550, score);
            Console.WriteLine("PASS: " + score);
        }

        static void TestNoisyProgression()
        {
            // Independent voicings, including same-root changes with added sevenths.
            int[][] notes = {
                new[] { 48, 55, 64, 67 }, new[] { 48, 55, 59, 64 }, new[] { 48, 55, 58, 64 },
                new[] { 41, 48, 57, 60 }, new[] { 41, 48, 51, 56 }, new[] { 41, 48, 56, 60 },
                new[] { 50, 57, 62, 65 }, new[] { 50, 57, 60, 65 }, new[] { 43, 50, 55, 60 },
                new[] { 43, 50, 55, 59 }, new[] { 43, 50, 53, 59 }, new[] { 48, 55, 64, 67 }
            };
            string[] labels = { "C", "Cmaj7", "C7", "F", "Fm7", "Fm", "Dm", "Dm7", "Gsus4", "G", "G7", "C" };
            var samples = new float[Rate * notes.Length];
            var rng = new Random(7654);
            for (int i = 0; i < notes.Length; i++)
            {
                for (int s = 0; s < notes[i].Length; s++)
                    AddString(samples, i * Rate + (int)(s * .01 * Rate), (i + 1) * Rate,
                              notes[i][s] + rng.NextDouble() * .10 - .05, .06 + .06 * rng.NextDouble());
                for (int n = i * Rate; n < (i + 1) * Rate; n++)
                    samples[n] += (float)(.10 * (rng.NextDouble() - .5));
            }
            var map = Analyze(samples);
            int exact = 0;
            for (int i = 0; i < labels.Length; i++)
            {
                var seg = map.At(i + .6);
                if (seg != null && ChordMap.FormatChord(seg.Root, seg.Quality) == labels[i]) exact++;
            }
            string score = string.Format("Synthetic noisy progression: {0}/12 exact chords", exact);
            Check(exact >= 11, score);
            Console.WriteLine("PASS: " + score);
        }

        // A real equal-tempered minor seventh sits about 31 cents above the
        // seventh harmonic of the bass. Do not subtract it with the overtone.
        static void TestQuietSeventh()
        {
            var samples = new float[Rate * 12];
            for (int i = 0; i < 12; i++)
            {
                int root = 40 + i % 6;
                int[] notes = { root, root + 7, root + 16, root + 34 };
                double[] levels = { .36, .15, .14, .075 };
                for (int j = 0; j < notes.Length; j++)
                {
                    double hz = i >= 6 && j == 3 ? 7 * PitchMap.Hz(root) : PitchMap.Hz(notes[j]);
                    for (int n = 0; n < Rate; n++)
                        samples[i * Rate + n] += (float)(levels[j]*Math.Sin(2*Math.PI*hz*n/Rate));
                }
            }
            var map = Analyze(samples);
            int hits = 0;
            for (int i = 0; i < 6; i++)
            {
                var seg = map.At(i + .5);
                if (seg != null && seg.Root == 4+i && seg.Quality == ChordQuality.Dom7) hits++;
                var harmonic = map.At(i + 6.5);
                Check(harmonic != null && harmonic.Root == 4+i && harmonic.Quality == ChordQuality.Major,
                      "Bass harmonic identified as a dominant seventh");
            }
            Console.WriteLine("Quiet seventh over loud bass: {0}/6 dominant sevenths.", hits);
            Check(hits >= 5, "Seventh lost to bass harmonics");
        }

        static void TestRests()
        {
            var samples = new float[Rate * 245];
            var rng = new Random(56);
            for (int n = 0; n < Rate; n++) samples[n] = (float)(.05 * (rng.NextDouble() - .5));
            AddString(samples, Rate, 2 * Rate, 52, .15);
            foreach (int midi in new[] { 48, 52, 55, 60, 64 })
                AddString(samples, 242 * Rate, 243 * Rate, midi, .08);
            foreach (int midi in new[] { 43, 47, 50, 55, 59, 67 })
                AddString(samples, 243 * Rate, 244 * Rate, midi, .08);
            var map = Analyze(samples);
            Check(map.At(.5).IsRest && map.At(1.5).IsRest, "Noise or isolated note labelled as a chord");
            Check(map.At(241.95).IsRest && map.At(242.05).Root == 0 && map.At(242.95).Root == 0 &&
                  map.At(243.05).Root == 7 && map.At(243.95).Root == 7 && map.At(244.05).IsRest,
                  "C-G and silence alignment after four minutes");
            Console.WriteLine("PASS: Noise, isolated note, C-G and silence boundaries at 4 minutes.");
        }
    }
}
