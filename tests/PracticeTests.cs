using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Windows.Forms;
using NAudio.Midi;
using NAudio.Wave;

namespace VocalTrace
{
    internal static class PracticeTests
    {
        static void Check(bool ok, string message)
        {
            if (!ok) throw new Exception(message);
        }

        public static void Run(string source)
        {
            RunLive();
            TestExport();
            TestCacheUpgrade(source);
        }

        public static void RunLive()
        {
            TestLiveFrames();
            TestLoopbackResamplerAndSilenceReset();
            LiveVocalTests.Run();
            TestScaleGuideAndLiveTrack();
            TestDualLiveMode();
        }

        static void TestLiveFrames()
        {
            // Deliver quiet A3 in 25 ms blocks. A slower display may receive several
            // observations per tick. Faster displays must not score a frame twice.
            var buffer = new LivePitchBuffer();
            int block = PitchTracker.Rate / 40;
            byte[] pcm = new byte[2 * block];
            for (int i = 0; i < 15; i++)
            {
                for (int n = 0; n < block; n++)
                {
                    double phase = (i * block + n) * 2 * Math.PI * 220 / PitchTracker.Rate;
                    short value = (short)(280 * Math.Sin(phase) + 80 * Math.Sin(2 * phase));
                    pcm[2*n] = (byte)value;
                    pcm[2*n+1] = (byte)(value >> 8);
                }
                buffer.Push(pcm, pcm.Length, (i + 1) / 40.0);
            }
            int frames = 0;
            LivePitchFrame frame;
            double lastTime = 0;
            while (buffer.TryRead(out frame))
            {
                Check(Math.Abs(frame.Midi - 57) < .12, "Quiet microphone A3");
                Check(frame.Time > lastTime, "Out-of-order microphone frames");
                lastTime = frame.Time;
                frames++;
            }
            Check(frames == 15 - (int)Math.Ceiling(PitchTracker.Window / (double)block), "Extra or missing observations");
            Check(Math.Abs(lastTime - (14/40.0 - PitchTracker.Window / (2.0*PitchTracker.Rate))) < 1e-8,
                  "Timestamp must describe the centre of the median window");
            Check(!buffer.TryRead(out frame), "The UI should not re-score a previous frame");

            var reference = new float[100];
            for (int i = 0; i < reference.Length; i++) reference[i] = i < 50 ? 55 : 60;
            var map = new PitchMap(reference, 1);
            var session = new PitchSession(100);
            // A3 just before the note changed, read 80 ms later at 0.75x, transposed +2.
            session.RecordFrame(new LivePitchFrame(57, 1.92), 2, 1, .53, .75, map, 2);
            Check(Math.Abs(session.LastSeconds - .47) < 1e-8 && session.Score == 100 &&
                  session.UserPitches[47] == 57 && session.LastCentsDelta == 0, "Speed / transpose alignment");
            session.RecordFrame(new LivePitchFrame(57, 1.99), 2.1, 2.05, .2, 1, map, 2);
            Check(session.ScoredFrames == 1 && float.IsNaN(session.LastUserMidi), "Stale frame after seek");
            session.RecordFrame(new LivePitchFrame(float.NaN, 2.09), 2.1, 2.05, .2, 1, map, 2);
            Check(session.ScoredFrames == 1, "Silence changed score");
            Console.WriteLine("PASS: timestamped microphone frames, quiet A3, speed, transposition, seek and silence.");
        }

        static List<int> Notes(MidiFile midi, int track)
        {
            var notes = new List<int>();
            foreach (var e in midi.Events[track])
            {
                var on = e as NoteOnEvent;
                if (on == null || on.Velocity == 0) continue;
                Check(on.OffEvent != null && on.OffEvent.AbsoluteTime > on.AbsoluteTime, "Note off");
                notes.Add(on.NoteNumber);
            }
            return notes;
        }

        static void TestExport()
        {
            string file = Path.Combine(Path.GetTempPath(), "practice-" + Guid.NewGuid().ToString("N") + ".mid");
            try
            {
                var pitches = new float[100];
                for (int i = 0; i < pitches.Length; i++) pitches[i] = 60;
                var map = new PitchMap(pitches, 1);
                var rest = new ChordSegment(0, .25, -1, ChordQuality.Major);
                var c = new ChordSegment(.25, 1, 0, ChordQuality.Major);
                var chords = new ChordMap(1, 0, false, new List<ChordSegment> { rest, c });
                Check(chords.ChordCount == 1 && chords.NextAfter(0) == c, "Rest and next chord");
                Check(ChordMap.FormatChord(9, ChordQuality.Minor, 0, 0, true, 0) == "Am (6m)", "Relative minor");
                Midi.SaveWithChords(file, map, chords, 3, 3);
                var dual = new MidiFile(file, true);
                Check(dual.Tracks == 2 && Notes(dual, 0)[0] == 63, "Transposed vocal melody");
                Check(String.Join(",", Notes(dual, 1)) == "51,55,58,63,67", "C shape with capo 3");
                Midi.SaveMelody(file, map, -4);
                Check(Notes(new MidiFile(file, true), 0)[0] == 56, "Transposed single-track export");
                Midi.SaveWithChords(file, map, new ChordMap(1, 0, false, new List<ChordSegment> { rest }), 3, 3);
                var single = new MidiFile(file, true);
                Check(single.Tracks == 1 && Notes(single, 0)[0] == 63, "Rest-only guitar fallback");
                Console.WriteLine("PASS: MIDI vocal transposition, capo fingering, empty guitar track and Jianpu degrees.");
            }
            finally { File.Delete(file); }
        }

        static void TestCacheUpgrade(string source)
        {
            string folder = Path.Combine(Path.GetTempPath(), "vt-upgrade-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(folder);
            try
            {
                string mix = Path.Combine(folder, "mix.wav");
                File.Copy(source, mix);
                DateTime written = File.GetLastWriteTimeUtc(mix);
                File.WriteAllText(Path.Combine(folder, "ready.flag"), "v2");
                File.WriteAllText(Path.Combine(folder, "pitch_v3.bin"), "old");
                File.WriteAllText(Path.Combine(folder, "chords.bin"), "old");
                using (var loaded = Analysis.TryLoadCache(source, false, folder, CancellationToken.None, delegate {}))
                    Check(loaded != null && loaded.Map.Notes.Count == 2 && loaded.Chords != null, "Upgrade cached WAV");
                string pitch = Path.Combine(folder, Analysis.PitchCache);
                string chords = Path.Combine(folder, Analysis.ChordCache);
                string rhythm = Path.Combine(folder, Analysis.RhythmCacheFile);
                Check(File.Exists(pitch) && File.Exists(chords) && File.Exists(rhythm), "Versioned maps");
                var modified = File.GetLastWriteTimeUtc(pitch);
                var chordTime = File.GetLastWriteTimeUtc(chords);
                File.WriteAllText(rhythm, "bad");
                using (var repaired = Analysis.TryLoadCache(source, false, folder, CancellationToken.None, delegate {}))
                    Check(repaired != null && repaired.Map.Neural && RhythmCache.Read(rhythm).Duration > 2.9 &&
                        File.GetLastWriteTimeUtc(chords) == chordTime, "Independent rhythm cache repair");
                File.WriteAllText(chords, "bad");
                using (var repaired = Analysis.TryLoadCache(source, false, folder, CancellationToken.None, delegate {}))
                    Check(repaired != null && ChordMap.Load(chords).Duration > 2.9, "Repair truncated chord map");
                Check(File.GetLastWriteTimeUtc(mix) == written && File.GetLastWriteTimeUtc(pitch) == modified,
                      "Repaired the wrong files");
                bool cancelled = false;
                try { Analysis.TryLoadCache(source, false, folder, new CancellationToken(true), delegate {}); }
                catch (OperationCanceledException) { cancelled = true; }
                Check(cancelled, "Cancellation was swallowed on a cache hit");
                Console.WriteLine("PASS: old-cache migration, independent map repair and cancellation.");
            }
            finally
            {
                foreach (var path in Directory.GetFiles(folder)) File.Delete(path);
                Directory.Delete(folder);
            }
        }

        static void TestScaleGuideAndLiveTrack()
        {
            // Scale membership, tonic, degree labels & pitch evaluation
            Check(!ScaleGuide.Contains(ScaleGuideKind.Off, 0, 60), "Off scale should return false");
            Check(ScaleGuide.Contains(ScaleGuideKind.Major, 0, 60) && ScaleGuide.IsTonic(ScaleGuideKind.Major, 0, 72), "C major tonic");
            Check(!ScaleGuide.Contains(ScaleGuideKind.Major, 0, 61) && ScaleGuide.Contains(ScaleGuideKind.Major, 0, 64), "C major degrees");
            Check(ScaleGuide.DegreeLabel(ScaleGuideKind.Major, 7, 74) == "5", "G major 5th = D");
            Check(ScaleGuide.Contains(ScaleGuideKind.Minor, 9, 60) && ScaleGuide.DegreeLabel(ScaleGuideKind.Minor, 9, 60) == "♭3", "A minor b3 = C");
            Check(!ScaleGuide.Contains(ScaleGuideKind.PentatonicMajor, 0, 65) && ScaleGuide.Contains(ScaleGuideKind.PentatonicMajor, 0, 67), "C major pentatonic");
            Check(ScaleGuide.Contains(ScaleGuideKind.PentatonicMinor, 9, 67) && !ScaleGuide.Contains(ScaleGuideKind.PentatonicMinor, 9, 65), "A minor pentatonic");
            Check(ScaleGuide.Contains(ScaleGuideKind.Chromatic, 3, 61), "Chromatic contains all notes");

            int nearest; double cents; bool inScale;
            ScaleGuide.EvaluatePitch(69.12f, ScaleGuideKind.Major, 0, out nearest, out cents, out inScale);
            Check(nearest == 69 && Math.Abs(cents - 12.0) < 0.05 && inScale, "A4 +12c in C major");
            ScaleGuide.EvaluatePitch(61.0f, ScaleGuideKind.Major, 0, out nearest, out cents, out inScale);
            Check(nearest == 61 && !inScale, "C#4 out of C major");

            // LivePitchTrack 10ms buffering, continuity bridging, BreakPhrase, auto-range & Reset
            var track = new LivePitchTrack();
            Check(track.Low == 48 && track.High == 72, "Default vocal range C3..C5");
            track.Record(0.10, 60f);
            track.Record(0.14, 60.4f); // 4-frame gap bridged
            Check(!float.IsNaN(track.At(0.12)) && Math.Abs(track.At(0.12) - 60.2f) < 0.05f, "Continuity gap fill");
            track.BreakPhrase();
            track.Record(0.18, 62f);
            Check(float.IsNaN(track.At(0.16)), "BreakPhrase must prevent bridging across silence");
            track.Record(0.25, 45f); // A2 -> expands Low
            track.Record(0.30, 76f); // E5 -> expands High
            Check(track.Low <= 43 && track.High >= 78, "Auto-range should expand to cover A2..E5");
            track.Reset();
            Check(track.Count == 0 && track.Duration == 0 && track.Low == 48 && track.High == 72, "Reset restores initial state");

            // LiveMode PitchChart render smoothness & zero-GC check without a song loaded
            for (int i = 0; i < 600; i++)
            {
                float m = 60f + (float)(5.0 * Math.Sin(i * 0.08));
                track.Record(i * LivePitchTrack.Step, (i % 45 < 5) ? float.NaN : m);
            }
            using (var chart = new PitchChart {
                Size = new Size(1600, 700),
                LiveMode = true,
                LiveTrack = track,
                ScaleKind = ScaleGuideKind.Major,
                ScaleRoot = 0,
                MicActive = true,
                Map = null
            })
            using (var bmp = new Bitmap(1600, 700, System.Drawing.Imaging.PixelFormat.Format32bppPArgb))
            using (var g = Graphics.FromImage(bmp))
            {
                var pe = new PaintEventArgs(g, new Rectangle(0, 0, 1600, 700));
                MethodInfo paint = typeof(PitchChart).GetMethod("OnPaint", BindingFlags.Instance | BindingFlags.NonPublic);
                // Warm up backdrop & caches
                chart.Seconds = 5.0; chart.LiveUserMidi = 64.1f;
                paint.Invoke(chart, new object[] { pe });
                chart.Seconds = 5.02; chart.LiveUserMidi = 64.1f;
                paint.Invoke(chart, new object[] { pe });

                GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
                int gc0 = GC.CollectionCount(0);
                var sw = Stopwatch.StartNew();
                for (int f = 0; f < 60; f++)
                {
                    chart.Seconds = 5.04 + f * 0.01667;
                    chart.LiveUserMidi = 64.1f;
                    paint.Invoke(chart, new object[] { pe });
                }
                sw.Stop();
                int gc0Delta = GC.CollectionCount(0) - gc0;
                double msPerFrame = sw.Elapsed.TotalMilliseconds / 60.0;
                Check(msPerFrame < 4.5 && gc0Delta == 0,
                    String.Format("LiveMode PitchChart 1600x700 smoothness failed: {0:F2} ms/frame, Gen0={1}", msPerFrame, gc0Delta));
                Console.WriteLine("PASS: ScaleGuide, LivePitchTrack & LiveMode PitchChart 1600x700 render {0:F2} ms/frame, Gen0={1}.", msPerFrame, gc0Delta);
            }
        }

        static void TestLoopbackResamplerAndSilenceReset()
        {
            // 1. 48 kHz Stereo IEEE Float32: 440 Hz vocal + 10 kHz out-of-band sine (anti-aliasing test)
            {
                var buf = new LivePitchBuffer();
                var fmt = WaveFormat.CreateIeeeFloatWaveFormat(48000, 2);
                var rs = new LoopbackResampler(fmt, buf, false);
                int chunkFrames = 960; // 20 ms @ 48 kHz
                byte[] pkt = new byte[chunkFrames * fmt.BlockAlign];
                int sampleIdx = 0;
                for (int c = 0; c < 15; c++)
                {
                    for (int i = 0; i < chunkFrames; i++)
                    {
                        double t = sampleIdx++ / 48000.0;
                        float s = (float)(0.22 * Math.Sin(2 * Math.PI * 440.0 * t) + 0.14 * Math.Sin(2 * Math.PI * 10000.0 * t));
                        byte[] b = BitConverter.GetBytes(s);
                        int off = i * 8;
                        Array.Copy(b, 0, pkt, off, 4);
                        Array.Copy(b, 0, pkt, off + 4, 4);
                    }
                    rs.Push(pkt, pkt.Length, (c + 1) * 0.020);
                }
                LivePitchFrame last = default(LivePitchFrame);
                int count = 0;
                LivePitchFrame f;
                while (buf.TryRead(out f)) { last = f; count++; }
                Check(count >= 4 && Math.Abs(last.Midi - 69f) < 0.15f,
                    "48kHz float32 loopback + 10kHz anti-alias failed: count=" + count + " midi=" + last.Midi);
            }

            // 2. 44.1 kHz Stereo 16-bit PCM: 220 Hz (A3 = 57)
            {
                var buf = new LivePitchBuffer();
                var fmt = new WaveFormat(44100, 16, 2);
                var rs = new LoopbackResampler(fmt, buf, false);
                int chunkFrames = 882; // 20 ms @ 44.1 kHz
                byte[] pkt = new byte[chunkFrames * fmt.BlockAlign];
                int sampleIdx = 0;
                for (int c = 0; c < 15; c++)
                {
                    for (int i = 0; i < chunkFrames; i++)
                    {
                        double t = sampleIdx++ / 44100.0;
                        short s = (short)(0.25 * 32767.0 * Math.Sin(2 * Math.PI * 220.0 * t));
                        int off = i * 4;
                        pkt[off] = (byte)s; pkt[off + 1] = (byte)(s >> 8);
                        pkt[off + 2] = (byte)s; pkt[off + 3] = (byte)(s >> 8);
                    }
                    rs.Push(pkt, pkt.Length, (c + 1) * 0.020);
                }
                LivePitchFrame last = default(LivePitchFrame);
                int count = 0;
                LivePitchFrame f;
                while (buf.TryRead(out f)) { last = f; count++; }
                Check(count >= 4 && Math.Abs(last.Midi - 57f) < 0.15f,
                    "44.1kHz PCM16 loopback failed: count=" + count + " midi=" + last.Midi);
            }

            // 3. 96 kHz Stereo WaveFormatExtensible (IEEE Float subformat): 329.63 Hz (E4 = 64)
            {
                var buf = new LivePitchBuffer();
                var fmt = new WaveFormatExtensible(96000, 32, 2);
                var rs = new LoopbackResampler(fmt, buf, false);
                int chunkFrames = 1920; // 20 ms @ 96 kHz
                byte[] pkt = new byte[chunkFrames * fmt.BlockAlign];
                int sampleIdx = 0;
                for (int c = 0; c < 15; c++)
                {
                    for (int i = 0; i < chunkFrames; i++)
                    {
                        double t = sampleIdx++ / 96000.0;
                        float s = (float)(0.22 * Math.Sin(2 * Math.PI * 329.6276 * t));
                        byte[] b = BitConverter.GetBytes(s);
                        int off = i * 8;
                        Array.Copy(b, 0, pkt, off, 4);
                        Array.Copy(b, 0, pkt, off + 4, 4);
                    }
                    rs.Push(pkt, pkt.Length, (c + 1) * 0.020);
                }
                LivePitchFrame last = default(LivePitchFrame);
                int count = 0;
                LivePitchFrame f;
                while (buf.TryRead(out f)) { last = f; count++; }
                Check(count >= 4 && Math.Abs(last.Midi - 64f) < 0.15f,
                    "96kHz Extensible float32 loopback failed: count=" + count + " midi=" + last.Midi);
            }

            // 4. Mid-Side vocal focus: out-of-phase wide stereo suppressed, centered vocal tracked
            {
                var fmt = WaveFormat.CreateIeeeFloatWaveFormat(48000, 2);
                int chunkFrames = 960;
                byte[] pkt = new byte[chunkFrames * fmt.BlockAlign];

                var bufWide = new LivePitchBuffer();
                var rsWide = new LoopbackResampler(fmt, bufWide, true);
                int sIdx = 0;
                for (int c = 0; c < 15; c++)
                {
                    for (int i = 0; i < chunkFrames; i++)
                    {
                        double t = sIdx++ / 48000.0;
                        float s = (float)(0.25 * Math.Sin(2 * Math.PI * 440.0 * t));
                        byte[] bL = BitConverter.GetBytes(s);
                        byte[] bR = BitConverter.GetBytes(-s);
                        int off = i * 8;
                        Array.Copy(bL, 0, pkt, off, 4);
                        Array.Copy(bR, 0, pkt, off + 4, 4);
                    }
                    rsWide.Push(pkt, pkt.Length, (c + 1) * 0.020);
                }
                LivePitchFrame f;
                int wideCount = 0;
                while (bufWide.TryRead(out f))
                {
                    Check(float.IsNaN(f.Midi), "VocalFocus should suppress hard-panned out-of-phase stereo");
                    wideCount++;
                }
                Check(wideCount >= 4, "VocalFocus wide test should still emit NaN frames");

                var bufCenter = new LivePitchBuffer();
                var rsCenter = new LoopbackResampler(fmt, bufCenter, true);
                sIdx = 0;
                for (int c = 0; c < 15; c++)
                {
                    for (int i = 0; i < chunkFrames; i++)
                    {
                        double t = sIdx++ / 48000.0;
                        float s = (float)(0.25 * Math.Sin(2 * Math.PI * 440.0 * t));
                        byte[] b = BitConverter.GetBytes(s);
                        int off = i * 8;
                        Array.Copy(b, 0, pkt, off, 4);
                        Array.Copy(b, 0, pkt, off + 4, 4);
                    }
                    rsCenter.Push(pkt, pkt.Length, (c + 1) * 0.020);
                }
                LivePitchFrame lastC = default(LivePitchFrame);
                int cCount = 0;
                while (bufCenter.TryRead(out f)) { lastC = f; cCount++; }
                Check(cCount >= 4 && Math.Abs(lastC.Midi - 69f) < 0.15f,
                    "VocalFocus should track centered vocal A4: midi=" + lastC.Midi);
            }

            // 5. WASAPI silence gap reset (>0.25s): A4 before gap, C4 after 2s gap with zero stale A4 bleed
            {
                var buf = new LivePitchBuffer();
                var fmt = WaveFormat.CreateIeeeFloatWaveFormat(48000, 2);
                var rs = new LoopbackResampler(fmt, buf, false);
                int chunkFrames = 960;
                byte[] pkt = new byte[chunkFrames * fmt.BlockAlign];
                int sIdx = 0;
                for (int c = 0; c < 15; c++)
                {
                    for (int i = 0; i < chunkFrames; i++)
                    {
                        double t = sIdx++ / 48000.0;
                        float s = (float)(0.22 * Math.Sin(2 * Math.PI * 440.0 * t));
                        byte[] b = BitConverter.GetBytes(s);
                        int off = i * 8;
                        Array.Copy(b, 0, pkt, off, 4);
                        Array.Copy(b, 0, pkt, off + 4, 4);
                    }
                    rs.Push(pkt, pkt.Length, (c + 1) * 0.020);
                }
                LivePitchFrame f;
                while (buf.TryRead(out f)) { }

                // 2.0s silence gap -> feed C4 (261.6256 Hz = MIDI 60)
                sIdx = 0;
                for (int c = 0; c < 15; c++)
                {
                    for (int i = 0; i < chunkFrames; i++)
                    {
                        double t = sIdx++ / 48000.0;
                        float s = (float)(0.22 * Math.Sin(2 * Math.PI * 261.6256 * t));
                        byte[] b = BitConverter.GetBytes(s);
                        int off = i * 8;
                        Array.Copy(b, 0, pkt, off, 4);
                        Array.Copy(b, 0, pkt, off + 4, 4);
                    }
                    rs.Push(pkt, pkt.Length, 2.30 + (c + 1) * 0.020);
                }
                int postCount = 0;
                LivePitchFrame lastPost = default(LivePitchFrame);
                while (buf.TryRead(out f))
                {
                    Check(float.IsNaN(f.Midi) || Math.Abs(f.Midi - 60f) < 0.25f,
                        "Stale pitch leaked across WASAPI silence gap: midi=" + f.Midi);
                    lastPost = f;
                    postCount++;
                }
                Check(postCount >= 4 && Math.Abs(lastPost.Midi - 60f) < 0.15f,
                    "Post-gap C4 tracking failed: count=" + postCount + " midi=" + lastPost.Midi);
            }

            // 6. Device enumeration smoke test
            var playDevs = MicrophoneMonitor.ListPlaybackDevices();
            var micDevs = MicrophoneMonitor.ListMicrophones();
            Check(playDevs != null && micDevs != null, "Device enumeration returned null");
            Console.WriteLine("PASS: LoopbackResampler (48k float32+AA, 44.1k PCM16, 96k Extensible, VocalFocus, silence reset) & device enum.");
        }

        static void TestDualLiveMode()
        {
            Check(Enum.IsDefined(typeof(LiveInputSource), LiveInputSource.Dual), "LiveInputSource.Dual missing");

            var refTrack = new LivePitchTrack();
            var micTrack = new LivePitchTrack();
            for (int i = 0; i < 400; i++)
            {
                double t = i * LivePitchTrack.Step;
                float r = (i < 280) ? 69.0f : float.NaN; // A4 loopback, then silent tail
                float u;
                if (i < 160) u = 69.08f + (float)(0.08 * Math.Sin(i * 0.15)); // In-tune (+8c +-8c)
                else if (i < 280) u = 69.65f;                                  // Sharp (+65c)
                else u = 72.0f;                                                // Mic-only C5 (Sky)
                refTrack.Record(t, r);
                micTrack.Record(t, u);
            }

            double inTuneAcc = PitchSession.FrameAccuracy(69.08f, 69.0f);
            double sharpAcc = PitchSession.FrameAccuracy(69.65f, 69.0f);
            Check(inTuneAcc > 0.99 && sharpAcc < 0.80, "Dual FrameAccuracy sanity failed: in=" + inTuneAcc + " sharp=" + sharpAcc);

            // Octave equivalence delta & accuracy checks
            Check(Math.Abs(PitchSession.PitchDeltaCents(57.10f, 69.0f, false) + 1190.0) < 0.05, "Raw delta -1190c");
            Check(PitchSession.FrameAccuracy(57.10f, 69.0f, false) == 0.0, "Raw octave accuracy should be 0");
            Check(Math.Abs(PitchSession.PitchDeltaCents(57.10f, 69.0f, true) - 10.0) < 0.05, "Octave-eq delta +10c");
            Check(PitchSession.FrameAccuracy(57.10f, 69.0f, true) == 1.0, "Octave-eq A3+10c vs A4 should score 1");
            Check(Math.Abs(PitchSession.PitchDeltaCents(80.85f, 69.0f, true) + 15.0) < 0.05, "Octave-eq delta -15c");
            Check(PitchSession.FrameAccuracy(80.85f, 69.0f, true) == 1.0, "Octave-eq A5-15c vs A4 should score 1");
            Check(PitchSession.FrameAccuracy(63.0f, 69.0f, true) == 0.0, "Octave-eq tritone should score 0");

            using (var chart = new PitchChart())
            using (var bmp = new Bitmap(1600, 700, System.Drawing.Imaging.PixelFormat.Format32bppPArgb))
            using (var g = Graphics.FromImage(bmp))
            {
                chart.Size = new Size(1600, 700);
                chart.LiveMode = true;
                chart.LiveDualMode = true;
                chart.LiveTrack = micTrack;
                chart.LiveRefTrack = refTrack;
                chart.LiveUserMidi = 69.10f;
                chart.LiveRefMidi = 69.0f;
                chart.LiveDualScore = 92;
                chart.ScaleKind = ScaleGuideKind.Major;
                chart.ScaleRoot = 0;
                chart.Seconds = 3.9;
                var pe = new PaintEventArgs(g, new Rectangle(0, 0, 1600, 700));
                var onPaint = typeof(Control).GetMethod("OnPaint", BindingFlags.Instance | BindingFlags.NonPublic);
                for (int i = 0; i < 10; i++)
                {
                    chart.Seconds = 3.5 + i * 0.04;
                    onPaint.Invoke(chart, new object[] { pe });
                }
                int g0Before = GC.CollectionCount(0);
                var sw = Stopwatch.StartNew();
                for (int i = 0; i < 120; i++)
                {
                    chart.Seconds = 2.0 + i * 0.016;
                    onPaint.Invoke(chart, new object[] { pe });
                }
                sw.Stop();
                int g0Delta = GC.CollectionCount(0) - g0Before;
                double meanMs = sw.Elapsed.TotalMilliseconds / 120.0;
                Check(meanMs < 6.0, "Dual live PitchChart render too slow: " + meanMs.ToString("F2") + " ms/frame");
                Check(g0Delta == 0, "Dual live PitchChart allocated GC Gen0=" + g0Delta);
                Console.WriteLine("PASS: Dual live mode (loopback diamond/gold band + mic circle/thin line) 1600x700 render " + meanMs.ToString("F2") + " ms/frame, Gen0=" + g0Delta + ".");

                // Single-to-dual transition cache refresh & wide deviation formatting
                chart.LiveDualMode = false;
                chart.LiveVocalFocus = true;
                chart.LiveUserMidi = 69.05f;
                onPaint.Invoke(chart, new object[] { pe });
                var centsField = typeof(PitchChart).GetField("cachedLiveCents", BindingFlags.Instance | BindingFlags.NonPublic);
                chart.LiveDualMode = true;
                chart.LiveUserMidi = 72.5f; // +3.5st above A4
                chart.LiveRefMidi = 69.0f;
                onPaint.Invoke(chart, new object[] { pe });
                Check((string)centsField.GetValue(chart) == "+3.5st",
                    "Dual wide deviation cache/format failed: " + centsField.GetValue(chart));
                chart.LiveUserMidi = 81.0f; // +12st above A4
                onPaint.Invoke(chart, new object[] { pe });
                Check((string)centsField.GetValue(chart) == "+12st",
                    "Dual octave deviation format failed: " + centsField.GetValue(chart));

                // Octave-equivalent display & zero-GC check
                chart.LiveDualOctaveEquiv = true;
                chart.LiveUserMidi = 57.15f; // A3 + 15c vs A4 -> +15c
                chart.LiveRefMidi = 69.0f;
                onPaint.Invoke(chart, new object[] { pe });
                Check((string)centsField.GetValue(chart) == "+15¢",
                    "Dual octave-equiv cents format failed: " + centsField.GetValue(chart));
                int g0EqBefore = GC.CollectionCount(0);
                for (int i = 0; i < 60; i++)
                {
                    chart.Seconds = 2.0 + i * 0.016;
                    onPaint.Invoke(chart, new object[] { pe });
                }
                Check(GC.CollectionCount(0) - g0EqBefore == 0, "Dual octave-equiv render allocated GC Gen0");
            }

            // LivePitchTrack.AtNearest across unbridged >= 2.5 semitone jump
            var jumpTrack = new LivePitchTrack();
            jumpTrack.Record(0.10, 60f);
            jumpTrack.Record(0.14, 65f); // >= 2.5 st jump, 0.11..0.13 remain NaN
            Check(Math.Abs(jumpTrack.AtNearest(0.10, 0.030) - 60f) < 0.01f, "AtNearest exact hit");
            Check(Math.Abs(jumpTrack.AtNearest(0.12, 0.030) - 60f) < 0.01f, "AtNearest 20ms neighbor hit");
            Check(float.IsNaN(jumpTrack.AtNearest(0.20, 0.030)), "AtNearest must return NaN beyond tolerance");

            // Dual mic latency alignment helper
            double aligned = Studio.AlignDualMicTime(5.0, 10.0, 9.95, 100);
            Check(Math.Abs(aligned - 4.85) < 1e-9, "AlignDualMicTime 100ms shift failed: " + aligned);
            double early = Studio.AlignDualMicTime(0.05, 10.0, 9.95, 100);
            Check(early < 0.0, "AlignDualMicTime should go negative before t=0: " + early);

            // Studio.ToggleLivePause must toggle seek.Enabled (false -> true -> false)
            // Run on an STA thread because Studio enables OLE drag-and-drop.
            Exception staError = null;
            var sta = new Thread((ThreadStart)delegate {
                try
                {
                    using (var ui = new Studio(null, 0f))
                    {
                        const BindingFlags bf = BindingFlags.Instance | BindingFlags.NonPublic;
                        var seekCtrl = (Control)typeof(Studio).GetField("seek", bf).GetValue(ui);
                        typeof(Studio).GetField("liveMode", bf).SetValue(ui, true);
                        typeof(Studio).GetField("livePaused", bf).SetValue(ui, false);
                        var updateActions = typeof(Studio).GetMethod("UpdateActions", bf);
                        var togglePause = typeof(Studio).GetMethod("ToggleLivePause", bf);
                        updateActions.Invoke(ui, null);
                        Check(!seekCtrl.Enabled, "seek should be disabled while live running");
                        togglePause.Invoke(ui, null);
                        Check(seekCtrl.Enabled, "seek should be enabled while live frozen");
                        togglePause.Invoke(ui, null);
                        Check(!seekCtrl.Enabled, "seek should be disabled after live resume");
                        typeof(Studio).GetField("liveMode", bf).SetValue(ui, false);

                        // Dual octave-equivalent menu toggle & live score recalculation
                        var chartCtrl = (PitchChart)typeof(Studio).GetField("chart", bf).GetValue(ui);
                        var lTrack = (LivePitchTrack)typeof(Studio).GetField("liveTrack", bf).GetValue(ui);
                        var rTrack = (LivePitchTrack)typeof(Studio).GetField("loopbackTrack", bf).GetValue(ui);
                        lTrack.Reset(); rTrack.Reset();
                        for (int i = 0; i < 40; i++)
                        {
                            double t = i * 0.025;
                            lTrack.Record(t, 57.05f); // A3 (+5c)
                            rTrack.Record(t, 69.00f); // A4
                        }
                        typeof(Studio).GetField("liveMode", bf).SetValue(ui, true);
                        typeof(Studio).GetField("liveSource", bf).SetValue(ui, LiveInputSource.Dual);
                        typeof(Studio).GetMethod("BuildLiveMenu", bf).Invoke(ui, null);
                        var liveMenu = (ContextMenuStrip)typeof(Studio).GetField("liveMenu", bf).GetValue(ui);
                        var octItem = (ToolStripMenuItem)liveMenu.Items["DualOctaveEquivalent"];
                        Check(octItem != null && !octItem.Checked, "DualOctaveEquivalent menu item missing or default on");
                        octItem.PerformClick();
                        Check(chartCtrl.LiveDualOctaveEquiv && chartCtrl.LiveDualScore == 100,
                            "Octave-equiv on should recalculate score=100, got " + chartCtrl.LiveDualScore);
                        octItem.PerformClick();
                        Check(!chartCtrl.LiveDualOctaveEquiv && chartCtrl.LiveDualScore == 0,
                            "Octave-equiv off should recalculate score=0, got " + chartCtrl.LiveDualScore);
                        typeof(Studio).GetField("liveMode", bf).SetValue(ui, false);
                    }
                }
                catch (Exception ex) { staError = ex; }
            });
            sta.SetApartmentState(ApartmentState.STA);
            sta.Start();
            sta.Join();
            if (staError != null) throw staError;
            Console.WriteLine("PASS: Dual live regression checks (AtNearest, AlignDualMicTime, wide cents cache, ToggleLivePause seek.Enabled).");
        }
    }
}
