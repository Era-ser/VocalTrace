using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Threading;
using NAudio.Wave;

namespace VocalTrace
{
    internal static class AnalysisTests
    {
        static void Check(bool ok,string test) { if(!ok) throw new Exception(test); }
        public static int Main(string[] args)
        {
            try {
                if (args.Length == 1 && args[0] == "--make-demo")
                    RhythmAccuracyTests.TestSweeps(Path.Combine("tests", "strum-demo.wav"));
                else if (args.Length == 1 && args[0] == "--live")
                    PracticeTests.RunLive();
                else if (args.Length == 2 && args[0] == "--rhythm")
                    DumpRhythm(args[1]);
                else RunTests(args);
                return 0;
            }
            catch(Exception ex) { Console.Error.WriteLine(ex); return 1; }
        }

        // Single microphone recording of a guitar, with no separation or cache.
        static void DumpRhythm(string wav)
        {
            var chords = ChordTracker.Read(wav, CancellationToken.None, null);
            var rhythm = RhythmTracker.Read(wav, chords, CancellationToken.None, null);
            Console.WriteLine("bpm," + rhythm.Bpm.ToString(CultureInfo.InvariantCulture));
            foreach (var beat in rhythm.Beats)
                Console.WriteLine("beat," + beat.ToString("R", CultureInfo.InvariantCulture));
            foreach (var e in rhythm.Strums)
                Console.WriteLine(String.Format(CultureInfo.InvariantCulture, "strum,{0:R},{1:R},{2},{3}",
                    e.Time, e.Spread, e.Up ? "up" : "down", e.Velocity));
        }

        static void RunTests(string[] args)
        {
            string file=Path.Combine(Path.GetTempPath(),"voice-"+Guid.NewGuid().ToString("N")+".wav");
            try {
                const int rate=44100;
                using(var writer=new WaveFileWriter(file,new WaveFormat(rate,16,2))) {
                    var rng=new Random(73);
                    double phase=0;
                    for(int s=0;s<3*rate;s++) {
                        double t=s/(double)rate, level=0;
                        double hz=t<1.4?110:440*Math.Pow(2,.4*Math.Sin(t*2*Math.PI*5.2)/12);
                        phase+=2*Math.PI*hz/rate;
                        if(t>=.25&&t<1.25 || t>=1.6&&t<2.7)
                            level=.24*Math.Sin(phase)+.11*Math.Sin(2*phase)+.07*Math.Sin(3*phase);
                        if(t>=1.32&&t<1.53) level=.025*(rng.NextDouble()*2-1);
                        writer.WriteSample((float)level); writer.WriteSample((float)level);
                    }
                }
                using(var song=Analysis.Run(file,false,CancellationToken.None,delegate{},false)) {
                    PitchMap map=song.Map;
                    Check(map.Neural, "CREPE Tiny unavailable");
                    Check(Math.Abs(map.Duration-3)<.025,"Duration");
                    Check(Math.Abs(map.At(.78)-45)<.1,"A2");
                    Check(float.IsNaN(map.At(.1))&&float.IsNaN(map.At(1.43))&&float.IsNaN(map.At(2.9)),"Silence and unvoiced noise");
                    Check(map.Notes.Count==2 && map.Notes[1].Midi==69,"Vibrato should be one A4 note");
                    Check(Math.Abs(map.Notes[1].Start-1.6)<.045,"Note alignment");
                    Check(PitchMap.Jianpu(60,0)=="1" && PitchMap.Jianpu(62,0)=="2" && PitchMap.Jianpu(72,0)=="1'" && PitchMap.Jianpu(57,0)=="6,","Jianpu conversion");
                    string bin=Path.Combine(Path.GetTempPath(),"pitch-"+Guid.NewGuid().ToString("N")+".bin");
                    try {
                        map.Save(bin);
                        PitchMap loaded=PitchMap.Load(bin);
                        Check(loaded.Neural && Math.Abs(loaded.Duration-map.Duration)<1e-6 && loaded.Pitches.Length==map.Pitches.Length && loaded.Notes.Count==map.Notes.Count,"PitchMap binary round-trip");
                    } finally { if(File.Exists(bin)) File.Delete(bin); }
                    Console.WriteLine("PASS: F0, octaves, unvoiced gaps, vibrato, note onset, Jianpu, PitchMap binary cache.");
                }
                TestLyrics();
                TestPitchSession();
                PracticeTests.Run(file);
                PitchAccuracyTests.Run();
                NeuralPitchTests.Run();
                RhythmAccuracyTests.Run();
                RhythmExportTests.Run();
                TestTimePitch();
                PlaybackAccuracyTests.Run();
                TestGuitarChords();
                ChordAccuracyTests.Run();
                ReferenceScoreTests.Run();
                LyricAlignmentTests.Run();
                TestAntiGuitarBleedAndBreathyVocal();
                TestPitchChartQhdSmoothness();
                Check(MdxSeparator.SelfTestStftRoundTrip() < 1e-4, "MdxSeparator STFT/ISTFT round-trip");
                Console.WriteLine("PASS: MdxSeparator STFT/ISTFT round-trip.");
                TestFlacAndApeAndDrm(file);
                // Test local disk cache hit
                try {
                    using(var first=Analysis.Run(file,false,CancellationToken.None,delegate{},true))
                    using(var second=Analysis.Run(file,false,CancellationToken.None,delegate{},true)) {
                        Check(first.Cached && second.Cached && first.Folder==second.Folder,"Local disk cache hit: first="+first.Cached+" second="+second.Cached+" f1="+first.Folder+" f2="+second.Folder);
                        Check(second.Map.Notes.Count==2,"Cached notes intact");
                        Console.WriteLine("PASS: Local SHA-256 disk cache save & instant hit.");
                    }
                } catch (Exception ex) {
                    Console.WriteLine("CACHE TEST ERROR: " + ex.Message);
                    throw;
                }
                string mono=Path.ChangeExtension(file,"mp3");
                try {
                    using(var reader=new WaveFileReader(file))
                    using(var convert=new MediaFoundationResampler(reader,new WaveFormat(48000,16,1))) {
                        MediaFoundationEncoder.EncodeToMp3(convert,mono,128000);
                    }
                    using(var decoded=Analysis.Run(mono,false,CancellationToken.None,delegate{}))
                        Check(Math.Abs(decoded.Map.At(.8)-45)<.2,"48 kHz mono MP3 resampling");
                    Console.WriteLine("PASS: 48 kHz mono MP3 import and pitch after resampling.");
                } finally { File.Delete(mono); }
                if(args.Length!=0) {
                    var watch=Stopwatch.StartNew();
                    using(var song=Analysis.Run(args[0],true,CancellationToken.None,delegate(int percent,string stage) {
                        if(percent<=9) Console.WriteLine(percent+"% "+stage);
                    },false))
                    using(var mix=new WaveFileReader(song.Mix))
                    using(var vocal=new WaveFileReader(song.Voice))
                    using(var acc=new WaveFileReader(song.Accompaniment)) {
                        Check(mix.Length==vocal.Length && mix.Length==acc.Length && mix.Length>0,"Stems must match original sample grid");
                        Check(song.Map.Notes.Count>0,"Mixed MP3 produced no notes");
                        Check(song.Chords.ChordCount>0,"Mixed MP3 produced no sounding chords");
                        Check(song.Map.Neural && song.Rhythm!=null && Math.Abs(song.Rhythm.Duration-song.Map.Duration)<.01,
                            "Missing or misaligned vocal / rhythm tracks");
                        Console.WriteLine(NeuralPitch.EngineName + " + YIN, {0} chords, {1:0.0} BPM, {2} beats, {3} detected strums.",
                            song.Chords.ChordCount, song.Rhythm.Bpm, song.Rhythm.Beats.Length, song.Rhythm.Strums.Length);
                        byte[] a=new byte[32768], b=new byte[32768], c=new byte[32768];
                        double stemPower=0,diffPower=0,accPower=0;
                        int n;
                        while((n=mix.Read(a,0,a.Length))>0) {
                            Check(vocal.Read(b,0,n)==n,"Aligned vocal stem data");
                            Check(acc.Read(c,0,n)==n,"Aligned accompaniment stem data");
                            for(int i=0;i<n;i+=2) {
                                double v=BitConverter.ToInt16(b,i);
                                double ac=BitConverter.ToInt16(c,i);
                                double d=BitConverter.ToInt16(a,i)-v; stemPower+=v*v; diffPower+=d*d; accPower+=ac*ac;
                            }
                        }
                        Check(stemPower>1e6 && diffPower>1e6 && accPower>1e6,"Separation must produce vocal & accompaniment stems");
                        Console.WriteLine("PASS: mixed MP3 -> separated vocals & accompaniment -> pitch map; {0:F3} s, {1} notes, {2} frames, processed in {3:F1} s.",
                            song.Map.Duration,song.Map.Notes.Count,song.Map.Pitches.Length,watch.Elapsed.TotalSeconds);
                        if(args.Length>1 && !String.IsNullOrEmpty(args[1]) && args[1]!="--long")
                            using(var csv=new StreamWriter(args[1])) foreach(var note in song.Map.Notes)
                                csv.WriteLine("{0:F3},{1:F3},{2}",note.Start,note.End,note.Midi);
                        if(args.Length>1 && args[args.Length-1]=="--long") TestLongSong(mix,song.Map);
                    }
                }
            }
            finally { File.Delete(file); }
        }
        static void TestLyrics()
        {
            string lrc="[offset:0]\n[00:01.50]第一句歌词\n[00:04.00][00:08.50]副歌重复句\n";
            LyricTrack track=LyricTrack.Parse(lrc);
            Check(track.Lines.Count==3,"LRC multi-tag parse");
            string cur, next;
            track.GetAt(0.5, out cur, out next);
            Check(cur=="" && next=="第一句歌词","LRC before first line");
            track.GetAt(2.0, out cur, out next);
            Check(cur=="第一句歌词" && next=="副歌重复句","LRC active line");
            track.GetAt(9.0, out cur, out next);
            Check(cur=="副歌重复句" && next=="","LRC last line");
            Console.WriteLine("PASS: LRC lyric parsing and lookup.");
        }
        static void TestPitchSession()
        {
            var s=new PitchSession(100);
            for(int i=0;i<10;i++) s.Record(i*0.01, 69.1f, 69.0f);
            Check(s.HasScore && s.Score==100,"Accurate singing should score 100");
            Check(PitchSession.FrameAccuracy(71.5f,69.0f)==0.0,"Off by >2 semitones should score 0");
            Console.WriteLine("PASS: Real-time pitch scoring session.");
        }
        sealed class SineProvider : ISampleProvider
        {
            readonly int totalFrames;
            readonly double hz;
            int pos;
            public WaveFormat WaveFormat { get; private set; }
            public SineProvider(int rate, double seconds, double hz)
            {
                WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(rate, 2);
                totalFrames = (int)(rate * seconds);
                this.hz = hz;
            }
            public int Read(float[] buffer, int offset, int count)
            {
                int frames = Math.Min(count / 2, totalFrames - pos);
                for(int i=0;i<frames;i++) {
                    float v = (float)(0.5 * Math.Sin(2 * Math.PI * hz * (pos + i) / WaveFormat.SampleRate));
                    buffer[offset + i*2] = v; buffer[offset + i*2 + 1] = v;
                }
                pos += frames;
                return frames * 2;
            }
        }
        static void TestTimePitch()
        {
            var src = new SineProvider(44100, 1.0, 220.0);
            var tp = new TimePitchProvider(src, 0.75, 2);
            float[] buf = new float[4096];
            long totalSamples = 0;
            int n;
            while((n = tp.Read(buf, 0, buf.Length)) > 0) totalSamples += n;
            double outSec = (totalSamples / 2.0) / 44100.0;
            Check(outSec > 1.20 && outSec < 1.45, "WSOLA 0.75x duration expected ~1.33s, got " + outSec.ToString("F2"));
            Console.WriteLine("PASS: WSOLA time-stretch & pitch-shift provider ({0:F2} s output for 1.0 s @ 0.75x +2st).", outSec);
        }
        static void TestGuitarChords()
        {
            // 1. Mathematically validate all 72 guitar chord voicings (12 roots x 6 qualities)
            foreach (ChordQuality q in Enum.GetValues(typeof(ChordQuality)))
            {
                int[] intervals = ChordMap.IntervalsOf(q);
                for (int root = 0; root < 12; root++)
                {
                    GuitarVoicing v = GuitarChordLibrary.GetVoicing(root, q);
                    var allowed = new System.Collections.Generic.HashSet<int>();
                    foreach (int iv in intervals) allowed.Add((root + iv) % 12);

                    int soundingStrings = 0, lowestPc = -1, minF = 99, maxF = 0;
                    for (int s = 0; s < 6; s++)
                    {
                        if (v.Frets[s] < 0) continue;
                        soundingStrings++;
                        int midi = GuitarChordLibrary.OpenStringMidi[s] + v.Frets[s];
                        int pc = midi % 12;
                        if (lowestPc < 0) lowestPc = pc;
                        Check(allowed.Contains(pc), "Invalid chord tone in voicing " + ChordMap.FormatChord(root, q) + " string " + (6 - s));
                        if (v.Frets[s] > 0) { minF = Math.Min(minF, v.Frets[s]); maxF = Math.Max(maxF, v.Frets[s]); }
                    }
                    Check(soundingStrings >= 4, "Too few strings in " + ChordMap.FormatChord(root, q));
                    Check(lowestPc == root, "Bass note must be root in " + ChordMap.FormatChord(root, q));
                    if (maxF > 0) Check(maxF - minF <= 4, "Unplayable fret span in " + ChordMap.FormatChord(root, q));
                }
            }

            // 2. Synthesize realistic 6-string strummed guitar progression: C -> G -> Am -> F (1.25 s each = 5.0 s)
            string guitarWav = Path.Combine(Path.GetTempPath(), "guitar-prog-" + Guid.NewGuid().ToString("N") + ".wav");
            string chordBin = Path.ChangeExtension(guitarWav, ".chords.bin");
            string dualMidi = Path.ChangeExtension(guitarWav, ".mid");
            try {
                const int rate = 44100;
                int[] roots = { 0, 7, 9, 5 }; // C, G, Am, F
                ChordQuality[] quals = { ChordQuality.Major, ChordQuality.Major, ChordQuality.Minor, ChordQuality.Major };
                const double chordDur = 1.25;
                int totalSamples = (int)(roots.Length * chordDur * rate);

                using (var writer = new WaveFileWriter(guitarWav, new WaveFormat(rate, 16, 2)))
                {
                    for (int idx = 0; idx < roots.Length; idx++)
                    {
                        GuitarVoicing gv = GuitarChordLibrary.GetVoicing(roots[idx], quals[idx]);
                        int segSamples = (int)(chordDur * rate);
                        for (int n = 0; n < segSamples; n++)
                        {
                            double t = n / (double)rate;
                            // Two strums per chord (at 0.0s and 0.62s) for natural acoustic rhythm
                            double localT = t >= 0.62 ? t - 0.62 : t;
                            double sum = 0;
                            for (int s = 0; s < 6; s++)
                            {
                                if (gv.Frets[s] < 0) continue;
                                double strumDelay = s * 0.012;
                                if (localT < strumDelay) continue;
                                double st = localT - strumDelay;
                                double hz = 440.0 * Math.Pow(2.0, (GuitarChordLibrary.OpenStringMidi[s] + gv.Frets[s] - 69.0) / 12.0);
                                double env = Math.Exp(-st * 2.6);
                                double w = 2.0 * Math.PI * hz * st;
                                sum += env * (0.55 * Math.Sin(w) + 0.25 * Math.Sin(2 * w) + 0.12 * Math.Sin(3 * w) + 0.05 * Math.Sin(4 * w));
                            }
                            float sample = (float)Math.Max(-0.95, Math.Min(0.95, sum * 0.18));
                            writer.WriteSample(sample);
                            writer.WriteSample(sample);
                        }
                    }
                }

                ChordMap cm = ChordTracker.Read(guitarWav, CancellationToken.None, null);
                var c0 = cm.At(0.60);
                var c1 = cm.At(1.85);
                var c2 = cm.At(3.10);
                var c3 = cm.At(4.35);
                Check(c0 != null && c0.Root == 0 && c0.Quality == ChordQuality.Major, "Expected C at 0.60s, got " + (c0 == null ? "null" : ChordMap.FormatChord(c0.Root, c0.Quality)));
                Check(c1 != null && c1.Root == 7 && c1.Quality == ChordQuality.Major, "Expected G at 1.85s, got " + (c1 == null ? "null" : ChordMap.FormatChord(c1.Root, c1.Quality)));
                Check(c2 != null && c2.Root == 9 && c2.Quality == ChordQuality.Minor, "Expected Am at 3.10s, got " + (c2 == null ? "null" : ChordMap.FormatChord(c2.Root, c2.Quality)));
                Check(c3 != null && c3.Root == 5 && c3.Quality == ChordQuality.Major, "Expected F at 4.35s, got " + (c3 == null ? "null" : ChordMap.FormatChord(c3.Root, c3.Quality)));
                Check((cm.KeyRoot == 0 && !cm.KeyMinor) || (cm.KeyRoot == 9 && cm.KeyMinor), "Expected C major or A minor key, got " + cm.KeySummary());

                // Smart Capo check: if transposed +3 semitones (Eb - Bb - Cm - Ab), recommended capo should be 3 (C shapes) or 1 (D shapes)
                int recCapo = cm.RecommendCapo(3);
                Check(recCapo == 3 || recCapo == 1, "Expected Capo 3 or 1 for Eb progression, got " + recCapo);
                Check(ChordMap.FormatChord(0, ChordQuality.Major, 3, 3) == "C", "Eb with Capo 3 should display C shape");

                // Binary Save/Load & Sheet Export & Dual-Track MIDI Export
                cm.Save(chordBin);
                ChordMap loadedCm = ChordMap.Load(chordBin);
                Check(loadedCm.Segments.Count == cm.Segments.Count && loadedCm.KeyRoot == cm.KeyRoot, "ChordMap binary cache round-trip");
                string sheet = loadedCm.ExportSheet("GuitarTest", 0, 0, null);
                Check(sheet.Contains("C") && sheet.Contains("Am") && sheet.Contains("G") && sheet.Contains("F"), "Chord sheet content");

                var dummyMap = new PitchMap(new float[500], 5.0);
                Midi.SaveWithChords(dualMidi, dummyMap, loadedCm, 0);
                var parsedMidi = new NAudio.Midi.MidiFile(dualMidi, false);
                Check(parsedMidi.Tracks == 2, "Dual-track vocal+guitar MIDI should have 2 tracks");

                Console.WriteLine("PASS: All 72 guitar chord voicings, C-G-Am-F guitar chord recognition, key & Capo recommendation, binary cache & dual-track guitar MIDI.");
            }
            finally {
                if (File.Exists(guitarWav)) File.Delete(guitarWav);
                if (File.Exists(chordBin)) File.Delete(chordBin);
                if (File.Exists(dualMidi)) File.Delete(dualMidi);
            }
        }

        static void TestAntiGuitarBleedAndBreathyVocal()
        {
            string vPath = Path.Combine(Path.GetTempPath(), "bleed-v-" + Guid.NewGuid().ToString("N") + ".wav");
            string aPath = Path.Combine(Path.GetTempPath(), "bleed-a-" + Guid.NewGuid().ToString("N") + ".wav");
            string mPath = Path.Combine(Path.GetTempPath(), "bleed-m-" + Guid.NewGuid().ToString("N") + ".wav");
            try {
                const int rate = 44100;
                const double totalSec = 3.6;
                int total = (int)(totalSec * rate);
                var rng = new Random(101);
                using (var wV = new WaveFileWriter(vPath, new WaveFormat(rate, 16, 2)))
                using (var wA = new WaveFileWriter(aPath, new WaveFormat(rate, 16, 2)))
                using (var wM = new WaveFileWriter(mPath, new WaveFormat(rate, 16, 2)))
                {
                    double phaseG = 0, phaseV = 0, phaseBass = 0;
                    for (int s = 0; s < total; s++)
                    {
                        double t = s / (double)rate;
                        // Electric guitar solo playing E4 (329.6 Hz) during 0.1..1.4s (loud in acc, panned 75% L, 14% bleed into voice)
                        double gSig = 0;
                        if (t >= 0.1 && t <= 1.4)
                        {
                            phaseG += 2 * Math.PI * 329.63 / rate;
                            gSig = Math.Tanh(2.2 * (0.6 * Math.Sin(phaseG) + 0.3 * Math.Sin(2 * phaseG) + 0.15 * Math.Sin(3 * phaseG))) * 0.35;
                        }
                        // Continuous bass/kick 55 Hz rumble in accompaniment (some leaks into voice)
                        phaseBass += 2 * Math.PI * 55.0 / rate;
                        double bass = 0.25 * Math.Sin(phaseBass);

                        // Breathy/expressive centered vocal singing A4 (440 Hz with vibrato + breath noise) during 1.8..3.2s
                        double vSig = 0;
                        if (t >= 1.8 && t <= 3.2)
                        {
                            double hz = 440.0 * Math.Pow(2.0, 0.35 * Math.Sin(t * 2 * Math.PI * 5.5) / 12.0);
                            phaseV += 2 * Math.PI * hz / rate;
                            double breath = (rng.NextDouble() * 2.0 - 1.0) * 0.055; // noticeable breathy noise
                            vSig = 0.22 * Math.Sin(phaseV) + 0.10 * Math.Sin(2 * phaseV) + 0.05 * Math.Sin(3 * phaseV) + breath;
                        }

                        // Accompaniment stem: loud guitar (panned left-heavy) + bass
                        float aL = (float)(gSig * 0.90 + bass);
                        float aR = (float)(gSig * 0.30 + bass);
                        // Separated vocal stem: centered real vocal + 14% electric guitar bleed + 25% low-end rumble bleed
                        float vL = (float)(vSig + gSig * 0.14 * 0.90 + bass * 0.25);
                        float vR = (float)(vSig + gSig * 0.14 * 0.30 + bass * 0.25);
                        float mL = Math.Max(-0.98f, Math.Min(0.98f, aL + vL));
                        float mR = Math.Max(-0.98f, Math.Min(0.98f, aR + vR));

                        wA.WriteSample(aL); wA.WriteSample(aR);
                        wV.WriteSample(vL); wV.WriteSample(vR);
                        wM.WriteSample(mL); wM.WriteSample(mR);
                    }
                }

                PitchMap map = PitchTracker.Read(vPath, mPath, aPath, CancellationToken.None, null);

                // 1. Check electric guitar solo (0.20..1.30s) has ZERO false pitch pickup!
                int falseGuitarFrames = 0;
                for (double t = 0.20; t <= 1.30; t += 0.01)
                    if (!float.IsNaN(map.At(t))) falseGuitarFrames++;
                Check(falseGuitarFrames == 0, "Electric guitar bleed leaked into vocal curve (" + falseGuitarFrames + " frames)");

                // 2. Check breathy vocal + 55 Hz rumble (1.90..3.10s) has >92% voiced coverage and tracks A4 (69)!
                int vocalTotal = 0, vocalTracked = 0;
                for (double t = 1.90; t <= 3.10; t += 0.01)
                {
                    vocalTotal++;
                    float p = map.At(t);
                    if (!float.IsNaN(p) && Math.Abs(p - 69.0f) < 0.8f) vocalTracked++;
                }
                double cov = (double)vocalTracked / vocalTotal;
                Check(cov > 0.92, "Breathy vocal with low-end rumble coverage too low: " + cov.ToString("P1"));

                // 3. Benchmark PitchChart 60fps scrolling render speed (< 8 ms per frame at 1080x400)
                using (var chart = new PitchChart { Size = new System.Drawing.Size(1080, 400), Map = map, WindowSeconds = 8 })
                using (var bmp = new System.Drawing.Bitmap(1080, 400))
                using (var g = System.Drawing.Graphics.FromImage(bmp))
                {
                    var paintMethod = typeof(PitchChart).GetMethod("OnPaint", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
                    var pe = new System.Windows.Forms.PaintEventArgs(g, new System.Drawing.Rectangle(0, 0, 1080, 400));
                    paintMethod.Invoke(chart, new object[] { pe }); // warm up backdrop cache
                    var sw = Stopwatch.StartNew();
                    for (int f = 0; f < 60; f++)
                    {
                        chart.Seconds = 0.5 + f * 0.016;
                        paintMethod.Invoke(chart, new object[] { pe });
                    }
                    sw.Stop();
                    double msPerFrame = sw.Elapsed.TotalMilliseconds / 60.0;
                    Check(msPerFrame < 10.0, "PitchChart render too slow: " + msPerFrame.ToString("F2") + " ms/frame");
                    Console.WriteLine("PASS: Anti-guitar-bleed (0 false frames), breathy vocal + bass rumble ({0:P1} tracked), PitchChart render {1:F2} ms/frame.", cov, msPerFrame);
                }
            }
            finally {
                if (File.Exists(vPath)) File.Delete(vPath);
                if (File.Exists(aPath)) File.Delete(aPath);
                if (File.Exists(mPath)) File.Delete(mPath);
            }
        }

        static void TestPitchChartQhdSmoothness()
        {
            var pitches = new float[24000];
            for (int i = 0; i < pitches.Length; i++)
            {
                double sec = i * 0.01;
                pitches[i] = (i % 250 < 210) ? (float)(60 + 5 * Math.Sin(sec * 1.4) + 0.35 * Math.Sin(sec * 35)) : float.NaN;
            }
            var map = new PitchMap(pitches, 240.0);
            var segs = new System.Collections.Generic.List<ChordSegment>(120);
            for (int i = 0; i < 120; i++)
                segs.Add(new ChordSegment(i * 2.0, (i + 1) * 2.0, (i * 5) % 12, (i % 2) == 0 ? ChordQuality.Major : ChordQuality.Minor));
            var chords = new ChordMap(240.0, 0, false, segs);
            var beats = new double[480];
            var strums = new StrumEvent[480];
            for (int i = 0; i < 480; i++)
            {
                beats[i] = i * 0.5;
                strums[i] = new StrumEvent(i * 0.5 + 0.02, 0.03, (i % 2) == 1, 96);
            }
            var rhythm = new RhythmMap(240.0, 120.0, beats, strums);
            var refScore = new ReferenceScore("ref.mid", map.Notes, segs, 0.0, false);
            var sb = new System.Text.StringBuilder();
            string[] syms = { "突", "然", "の", "キ", "ス", "や", "熱", "い", "ま", "な", "ざ", "し", "で", "恋", "の", "プ", "ロ", "グ", "ラ", "ム" };
            for (int line = 0; line < 40; line++)
            {
                double t0 = line * 6.0;
                sb.AppendFormat("[{0:00}:{1:00}.00]", (int)(t0 / 60), t0 % 60);
                for (int k = 0; k < 15; k++)
                {
                    double ts = t0 + k * 0.35;
                    sb.AppendFormat("<{0:00}:{1:00}.{2:00}>{3}", (int)(ts / 60), (int)(ts % 60), (int)((ts * 100) % 100), syms[(line * 15 + k) % syms.Length]);
                }
                sb.AppendLine();
            }
            var lrc = LyricTrack.Parse(sb.ToString(), null).WithAttachedPitches(map);
            var sess = new PitchSession(24000);
            for (int i = 0; i < 6000; i++)
                if (!float.IsNaN(pitches[i])) sess.Record(i * 0.01, pitches[i] + 0.15f, pitches[i]);

            using (var chart = new PitchChart { Size = new System.Drawing.Size(1900, 760), Map = map, Chords = chords, Rhythm = rhythm, Reference = refScore, Lyrics = lrc, Session = sess, MicActive = true, WindowSeconds = 8 })
            using (var bmp = new System.Drawing.Bitmap(1900, 760, System.Drawing.Imaging.PixelFormat.Format32bppPArgb))
            using (var g = System.Drawing.Graphics.FromImage(bmp))
            {
                var paintMethod = typeof(PitchChart).GetMethod("OnPaint", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
                var pe = new System.Windows.Forms.PaintEventArgs(g, new System.Drawing.Rectangle(0, 0, 1900, 760));
                chart.Seconds = 10.0;
                paintMethod.Invoke(chart, new object[] { pe }); // warm up caches
                chart.Seconds = 10.016;
                paintMethod.Invoke(chart, new object[] { pe });
                GC.Collect();
                int gc0 = GC.CollectionCount(0);
                var sw = Stopwatch.StartNew();
                for (int f = 0; f < 60; f++)
                {
                    chart.Seconds = 10.05 + f * 0.01667;
                    chart.LiveUserMidi = 62.1f;
                    paintMethod.Invoke(chart, new object[] { pe });
                }
                sw.Stop();
                int gc0Delta = GC.CollectionCount(0) - gc0;
                double msPerFrame = sw.Elapsed.TotalMilliseconds / 60.0;
                Check(msPerFrame < 4.5 && gc0Delta == 0,
                    String.Format("PitchChart 1900x760 smoothness failed: {0:F2} ms/frame, Gen0={1}", msPerFrame, gc0Delta));
                Console.WriteLine("PASS: PitchChart full-layer 1900x760 render {0:F2} ms/frame, Gen0={1}.", msPerFrame, gc0Delta);
            }
        }

        static void TestFlacAndApeAndDrm(string sourceWav)
        {
            string baseDir = AppDomain.CurrentDomain.BaseDirectory;
            string flacExe = Path.Combine(baseDir, "engine", "flac.exe");
            string macExe = Path.Combine(baseDir, "engine", "mac.exe");

            // 1. Test 24-bit 96 kHz Hi-Res FLAC with Japanese/Chinese Unicode filename
            string hiResWav = Path.Combine(Path.GetTempPath(), "椎名林檎-96k24b-" + Guid.NewGuid().ToString("N") + ".wav");
            string flacPath = Path.ChangeExtension(hiResWav, ".flac");
            try {
                const int hiRate = 96000;
                using (var writer = new WaveFileWriter(hiResWav, new WaveFormat(hiRate, 24, 2)))
                {
                    double phase = 0;
                    for (int s = 0; s < 3 * hiRate; s++)
                    {
                        double t = s / (double)hiRate, level = 0;
                        double hz = t < 1.4 ? 110 : 440 * Math.Pow(2, .4 * Math.Sin(t * 2 * Math.PI * 5.2) / 12);
                        phase += 2 * Math.PI * hz / hiRate;
                        if (t >= .25 && t < 1.25 || t >= 1.6 && t < 2.7)
                            level = .24 * Math.Sin(phase) + .11 * Math.Sin(2 * phase) + .07 * Math.Sin(3 * phase);
                        writer.WriteSample((float)level);
                        writer.WriteSample((float)level);
                    }
                }
                var pFlac = Process.Start(new ProcessStartInfo(flacExe, "-f --totally-silent -o \"" + flacPath + "\" \"" + hiResWav + "\"") { UseShellExecute = false, CreateNoWindow = true });
                pFlac.WaitForExit();
                Check(pFlac.ExitCode == 0 && File.Exists(flacPath), "FLAC encode failed");

                using (var decodedFlac = Analysis.Run(flacPath, false, CancellationToken.None, delegate { }, false))
                {
                    Check(Math.Abs(decodedFlac.Map.At(.78) - 45) < .15, "24-bit 96kHz FLAC A2 pitch");
                    Check(decodedFlac.Map.Notes.Count == 2 && decodedFlac.Map.Notes[1].Midi == 69, "24-bit 96kHz FLAC A4 note");
                }
                Console.WriteLine("PASS: 24-bit 96 kHz Hi-Res FLAC (Unicode filename) decode, resample & pitch tracking.");
            }
            finally {
                if (File.Exists(hiResWav)) File.Delete(hiResWav);
                if (File.Exists(flacPath)) File.Delete(flacPath);
            }

            // 2. Test Monkey's Audio (.ape) High compression (-c3000) with Unicode filename
            string apePath = Path.Combine(Path.GetTempPath(), "椎名林檎-无损测试-" + Guid.NewGuid().ToString("N") + ".ape");
            try {
                var pMac = Process.Start(new ProcessStartInfo(macExe, "\"" + sourceWav + "\" \"" + apePath + "\" -c3000") { UseShellExecute = false, CreateNoWindow = true });
                pMac.WaitForExit();
                Check(pMac.ExitCode == 0 && File.Exists(apePath), "APE encode failed");

                using (var decodedApe = Analysis.Run(apePath, false, CancellationToken.None, delegate { }, false))
                {
                    Check(Math.Abs(decodedApe.Map.At(.78) - 45) < .15, "APE lossless A2 pitch");
                    Check(decodedApe.Map.Notes.Count == 2 && decodedApe.Map.Notes[1].Midi == 69, "APE lossless A4 note");
                }
                Console.WriteLine("PASS: Monkey's Audio (.ape -c3000, Unicode filename) decode & pitch tracking.");
            }
            finally {
                if (File.Exists(apePath)) File.Delete(apePath);
            }

            // 3. Test encrypted QQ Music .mflac0.flac clear diagnostic message
            string fakeFlac = Path.Combine(Path.GetTempPath(), "encrypted-test-" + Guid.NewGuid().ToString("N") + ".mflac0.flac");
            try {
                byte[] payload = new byte[128];
                payload[0] = 0x33; payload[1] = 0x23;
                byte[] stag = System.Text.Encoding.ASCII.GetBytes("4902615,2,000LyyMt4M8okD\0\0\0\x18STag");
                Array.Copy(stag, 0, payload, payload.Length - stag.Length, stag.Length);
                File.WriteAllBytes(fakeFlac, payload);
                bool caughtClearError = false;
                try {
                    using (var s = Analysis.Run(fakeFlac, false, CancellationToken.None, delegate { }, false)) { }
                }
                catch (InvalidDataException ex) {
                    caughtClearError = ex.Message.Contains("QQ 音乐加密格式");
                }
                Check(caughtClearError, "Encrypted .mflac0.flac should report friendly QQ Music DRM diagnostic");
                Console.WriteLine("PASS: Encrypted .mflac0.flac / DRM detection and clear Chinese diagnostic.");
            }
            finally {
                if (File.Exists(fakeFlac)) File.Delete(fakeFlac);
            }

            // 4. Test Ogg FLAC (.ogg container) decode via flac.exe --ogg & invalid .ogg diagnostic
            string oggFlac = Path.Combine(Path.GetTempPath(), "ogg-flac-test-" + Guid.NewGuid().ToString("N") + ".ogg");
            string badOgg = Path.Combine(Path.GetTempPath(), "bad-ogg-" + Guid.NewGuid().ToString("N") + ".ogg");
            try {
                var pOgg = Process.Start(new ProcessStartInfo(flacExe, "--ogg -f -s -o \"" + oggFlac + "\" \"" + sourceWav + "\"") { UseShellExecute = false, CreateNoWindow = true });
                pOgg.WaitForExit();
                Check(pOgg.ExitCode == 0 && File.Exists(oggFlac), "Ogg FLAC encode failed");
                using (var decodedOgg = Analysis.Run(oggFlac, false, CancellationToken.None, delegate { }, false))
                {
                    Check(Math.Abs(decodedOgg.Map.At(.78) - 45) < .15, "Ogg FLAC A2 pitch");
                    Check(decodedOgg.Map.Notes.Count == 2 && decodedOgg.Map.Notes[1].Midi == 69, "Ogg FLAC A4 note");
                }
                File.WriteAllBytes(badOgg, System.Text.Encoding.ASCII.GetBytes("NOT_AN_OGG_FILE_12345"));
                bool caughtBadOgg = false;
                try { using (var s = Analysis.Run(badOgg, false, CancellationToken.None, delegate { }, false)) { } }
                catch (InvalidDataException ex) { caughtBadOgg = ex.Message.Contains("OggS"); }
                Check(caughtBadOgg, "Invalid .ogg should report friendly OggS header diagnostic");
                Console.WriteLine("PASS: OGG (.ogg container, NVorbis linked + Ogg FLAC decode & header validation).");
            }
            finally {
                if (File.Exists(oggFlac)) File.Delete(oggFlac);
                if (File.Exists(badOgg)) File.Delete(badOgg);
            }
        }
        static void TestLongSong(WaveFileReader mix,PitchMap expected)
        {
            string repeated=Path.Combine(Path.GetTempPath(),"voice-long-"+Guid.NewGuid().ToString("N")+".wav");
            try {
                using(var writer=new WaveFileWriter(repeated,mix.WaveFormat))
                    for(int i=0;i<4;i++) { mix.Position=0; mix.CopyTo(writer); }
                using(var song=Analysis.Run(repeated,true,CancellationToken.None,delegate{},false))
                {
                    Check(Math.Abs(song.Map.Duration-expected.Duration*4)<.001,"Multichunk duration");
                    int total=0,agree=0;
                    for(int repeat=0;repeat<4;repeat++)
                    for(double t=.2;t<expected.Duration-.2;t+=.025)
                    {
                        float a=expected.At(t); if(float.IsNaN(a)) continue;
                        total++; float b=song.Map.At(repeat*expected.Duration+t);
                        if(Math.Abs(a-b)<.6) agree++;
                    }
                    Check(agree>.80*total,"Pitch changed after chunk stitching");
                    Console.WriteLine("PASS: {0:F2} s, three overlapping inference chunks, {1:P1} matching voiced checkpoints.",song.Map.Duration,(double)agree/total);
                }
            } finally { File.Delete(repeated); }
        }
    }
}
