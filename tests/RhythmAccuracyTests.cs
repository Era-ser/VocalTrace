using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using NAudio.Wave;

namespace VocalTrace
{
    internal static class RhythmAccuracyTests
    {
        const int Rate = 24000;
        static void Check(bool value, string note)
        {
            if (!value) throw new Exception(note);
        }

        static RhythmMap Analyze(float[] samples, ChordMap chords, bool inferChords = false)
        {
            string path = Path.Combine(Path.GetTempPath(), "rhythm-" + Guid.NewGuid().ToString("N") + ".wav");
            try
            {
                using (var w = new WaveFileWriter(path, WaveFormat.CreateIeeeFloatWaveFormat(Rate, 1)))
                    w.WriteSamples(samples, 0, samples.Length);
                if (inferChords)
                {
                    chords = ChordTracker.Read(path, CancellationToken.None, delegate { });
                    int[] roots = { 0, 7, 9, 5 };
                    for (int i = 0; i < roots.Length; i++)
                    {
                        var chord = chords.At(.21 + i * 2);
                        Check(chord != null && chord.Root == roots[i], "Wrong chord at first strum of bar");
                    }
                }
                return RhythmTracker.Read(path, chords, CancellationToken.None, null);
            }
            finally { File.Delete(path); }
        }

        static void Drum(float[] wave, double time, double amp, Random rng)
        {
            int start = (int)Math.Round(time * Rate);
            for (int i = 0; i < Rate / 6 && start + i < wave.Length; i++)
            {
                double t = i / (double)Rate;
                wave[start+i] += (float)(amp * (Math.Exp(-36*t) * Math.Sin(2*Math.PI*68*t)
                    + .7*Math.Exp(-110*t) * (rng.NextDouble()*2-1)));
            }
        }

        static void TestTempo(int bpm)
        {
            var rng = new Random(11);
            const int beats = 17;
            double first = .234, step = 60.0 / bpm, duration = first + beats * step;
            var wave = new float[(int)(duration * Rate)];
            for (int i = 0; i < beats; i++)
                Drum(wave, first + i*step, i % 2 == 0 ? .5 : .3, rng);
            // Even a known chord must not turn the drums into strums.
            var chords = new ChordMap(duration, 0, false,
                new List<ChordSegment> { new ChordSegment(0, duration, 0, ChordQuality.Major) });
            RhythmMap map = Analyze(wave, chords);
            int aligned = 0;
            foreach (var b in map.Beats)
            {
                double beat = (b - first) / step;
                if (Math.Abs(beat - Math.Round(beat))*step < .025) aligned++;
            }
            Console.WriteLine("Click {0} BPM: {1} BPM, {2}/{3} beats within 25 ms, {4} false strums.",
                bpm, map.Bpm, aligned, map.Beats.Length, map.Strums.Length);
            Check(Math.Abs(map.Bpm - bpm) < .5 && aligned == beats && map.Beats.Length == beats, "Beat grid");
            Check(map.Strums.Length == 0, "Drum reported as strum");
        }

        static void Pluck(float[] wave, double time, double stop, double midi, double amp, Random rng)
        {
            int pos = (int)Math.Round(time*Rate), end = Math.Min(wave.Length, (int)(stop*Rate));
            double hz = 440*Math.Pow(2,(midi-69 + .06*rng.NextDouble() - .03)/12);
            double offset = rng.NextDouble();
            for (int n = pos; n < end; n++)
            {
                double t = (n-pos)/(double)Rate, phase = 2*Math.PI*hz*t + offset;
                double level = Math.Min(1, t*800)*Math.Min(1, (end-n)/120.0) * Math.Exp(-4*t);
                wave[n] += (float)(amp*level*(Math.Sin(phase) + .40*Math.Sin(2*phase)
                    + .19*Math.Sin(3*phase) + .11*Math.Sin(4*phase)
                    + .2*Math.Exp(-200*t)*(rng.NextDouble()*2-1)));
            }
        }

        internal static void TestSweeps(string demoPath = null)
        {
            // Two irregular patterns played twice, including upbeats and a missed downbeat.
            const double first = .21, step = .5, duration = 8.6;
            var offsets = new double[] { 0, 1, 1.47, 2.53, 3, 3.56, 4, 4.50, 5, 6, 6.46, 7.52 };
            var notes = new int[][] { new[] { 48,52,55,60,64 }, new[] { 43,47,50,55,59,67 },
                new[] { 45,52,57,60,64 }, new[] { 41,48,53,57,60,65 } };
            var rng = new Random(713);
            var wave = new float[(int)(duration * Rate)];
            var expected = new List<StrumEvent>();
            var segments = new List<ChordSegment>();
            for (int bar = 0; bar < notes.Length; bar++)
            {
                var voicing = notes[bar];
                segments.Add(new ChordSegment(first + bar*4*step, first + (bar+1)*4*step,
                    voicing[0]%12, bar == 2 ? ChordQuality.Minor : ChordQuality.Major));
            }
            for (int i = 0; i < 16; i++) Drum(wave, first + i*step, .17, rng);
            for (int i = 0; i < 2*offsets.Length; i++)
            {
                double beat = 8*(i/offsets.Length) + offsets[i%offsets.Length];
                double start = first + beat*step;
                bool up = beat%1 > .1;
                var strings = notes[(int)(beat/4)];
                double gap = .006 + .006*rng.NextDouble();
                expected.Add(new StrumEvent(start, gap * (strings.Length - 1), up, 0));
                for (int j = 0; j < strings.Length; j++)
                    Pluck(wave, start + j*gap, start + .20, strings[up ? strings.Length-1-j : j],
                        up ? .042 : .073, rng);
            }
            if (demoPath != null)
            {
                using (var w = new WaveFileWriter(demoPath, new WaveFormat(Rate, 16, 1)))
                    w.WriteSamples(wave, 0, wave.Length);
            }
            VerifySweeps("Known chords", Analyze(wave, new ChordMap(duration, 0, false, segments)), expected);
            VerifySweeps("Inferred chords", Analyze(wave, null, true), expected);
        }

        static void VerifySweeps(string scenario, RhythmMap map, List<StrumEvent> expected)
        {
            int hits = 0, directions = 0, widths = 0, transitions = 0;
            int loud = 0, soft = 0, nLoud = 0, nSoft = 0;
            foreach (var refEvent in expected)
            {
                foreach (var actual in map.Strums)
                {
                    if (Math.Abs(actual.Time - refEvent.Time) >= .025) continue;
                    hits++;
                    if (actual.Up == refEvent.Up) directions++;
                    if (Math.Abs(actual.Spread - refEvent.Spread) < .020) widths++;
                    if (Math.Abs((refEvent.Time - .21) / 2 - Math.Round((refEvent.Time - .21) / 2)) < .001) transitions++;
                    if (refEvent.Up) { soft += actual.Velocity; nSoft++; }
                    else { loud += actual.Velocity; nLoud++; }
                    break;
                }
            }
            Console.WriteLine("{0}: tempo {1}, {2}/{3} attacks, {4} directions, {5} spreads, " +
                "{6} extra, {7}/4 bar starts.", scenario, map.Bpm, hits, expected.Count, directions, widths,
                map.Strums.Length-hits, transitions);
            Check(Math.Abs(map.Bpm - 120) < 1.5, "Syncopated tempo");
            Check(hits >= 21 && map.Strums.Length - hits <= 1 && directions >= 20 && widths >= 19, "Strum accuracy");
            Check(transitions == 4, "Missed strum at chord change");
            Check(loud / nLoud - soft / nSoft >= 8, "Strum dynamics");
        }

        static void TestSubdivisions()
        {
            // Accented bass every quarter note with louder chords on offbeats.
            // A raw inter-onset counter can report 180 BPM instead of 90.
            var rng = new Random(57);
            var wave = new float[Rate * 17];
            for (int i = 0; i < 24; i++)
            {
                double t = .18 + i * (60.0 / 90);
                Drum(wave, t, .42, rng);
                foreach (int pitch in new[] { 60, 64, 67 })
                    Pluck(wave, t + 1.0/3, t + .56, pitch, .14, rng);
                if (i % 3 != 0) Pluck(wave, t + .5, t + .62, 72, .07, rng);
            }
            var map = Analyze(wave, null);
            int hits = 0;
            for (int i = 0; i < 24; i++)
                if (Array.Exists(map.Beats, x => Math.Abs(x - .18 - i * (60.0 / 90)) < .06)) hits++;
            Console.WriteLine("Offbeat chords with bass: {0} BPM, {1}/24 beats within 60 ms.", map.Bpm, hits);
            Check(Math.Abs(map.Bpm - 90) < 1 && hits >= 22, "Doubled tempo or wrong beat phase");
        }

        static void TestNonStrums()
        {
            const int duration = 8;
            var rng = new Random(211);
            var chord = new ChordMap(duration, 0, false, new List<ChordSegment> {
                new ChordSegment(0, 6.9, 0, ChordQuality.Major),
                new ChordSegment(6.9, duration, -1, ChordQuality.Major) });
            var pad = new float[Rate * duration];
            var solo = new float[Rate * duration];
            var noise = new float[Rate * duration];
            var blocks = new float[Rate * duration];
            int[] notes = { 48, 52, 55, 60, 64 };
            for (int n = 0; n < pad.Length; n++)
            {
                double t = n / (double)Rate;
                double level = .04 * Math.Min(1, t*8);
                foreach (int midi in notes)
                    pad[n] += (float)(level * Math.Sin(2 * Math.PI * t * 440 * Math.Pow(2, (midi-69) / 12.0)));
                solo[n] += (float)(level * Math.Sin(2 * Math.PI * t * 130.81));
                noise[n] = (float)(.04 * (2*rng.NextDouble() - 1));
            }
            for (int beat = 0; beat < 16; beat++)
            {
                double start = .2 + .5 * beat;
                Drum(pad, start, .35, rng);
                Drum(solo, start, .35, rng);
            }
            // A genuine sweep in a rest must still be ignored.
            for (int i = 0; i < notes.Length; i++)
                Pluck(pad, 7.43 + .010*i, 7.68, notes[i], .09, rng);
            // Neighbouring low strings can beat against one another even
            // though a keyboard player pressed every key at the same time.
            int[] g = { 43, 47, 50, 55, 59, 67 };
            for (int beat = 0; beat < 16; beat++)
            {
                double start = .2 + .5 * beat;
                foreach (int midi in g) Pluck(blocks, start, start + .2, midi, .06, rng);
            }
            var blockMap = Analyze(blocks, new ChordMap(duration, 7, false, new List<ChordSegment> {
                new ChordSegment(0, duration, 7, ChordQuality.Major) }));
            var padMap = Analyze(pad, chord);
            var soloMap = Analyze(solo, chord);
            var noiseMap = Analyze(noise, chord);
            Console.WriteLine("False sweeps: drums with pad {0}, drums with sustained solo {1}, noise {2}, block chords {3}.",
                padMap.Strums.Length, soloMap.Strums.Length, noiseMap.Strums.Length, blockMap.Strums.Length);
            Check(padMap.Strums.Length == 0 && soloMap.Strums.Length == 0 && noiseMap.Strums.Length == 0,
                "Sustained notes or noise mistaken for strum");
            Check(Math.Abs(padMap.Bpm - 120) < 1 && Math.Abs(soloMap.Bpm - 120) < 1, "Drums over sustained notes");
            Check(noiseMap.Bpm == 0, "Spurious beat in noise");
            Check(blockMap.Strums.Length <= 1, "Simultaneous notes mistaken for a sweep");
        }

        public static void Run()
        {
            foreach (int bpm in new[] { 72, 97, 120, 167, 192 }) TestTempo(bpm);
            TestSweeps();
            TestSubdivisions();
            TestNonStrums();
            var silent = Analyze(new float[Rate * 2], null);
            Check(silent.Strums.Length == 0 && silent.Beats.Length == 0 && silent.Bpm == 0, "Silent rhythm");
        }
    }
}
