using System;
using System.Diagnostics;
using NAudio.Wave;

namespace VocalTrace
{
    internal static class LiveVocalTests
    {
        const int Rate = 48000, Packet = Rate / 50; // 20 ms packets straddle 25 ms pitch hops.
        static readonly int[] Notes = { 45, 53, 58, 64, 69, 72 };
        enum Mix { Tone, WeakFundamental, Wide, Center, Silence }

        static void Check(bool ok, string message)
        {
            if (!ok) throw new Exception("Live vocal: " + message);
        }

        // One fixed half-second per pitch. Use exactly the same packets for both paths.
        static byte[][] Synthesize(Mix mix, int[] notes)
        {
            var packets = new byte[notes.Length * 25][];
            var stereo = new float[2 * Packet];
            double phase = 0;
            for (int p = 0; p < packets.Length; p++)
            {
                double hz = PitchMap.Hz(notes[p / 25]);
                for (int i = 0; i < Packet; i++)
                {
                    double t = (p * Packet + i) * (2 * Math.PI / Rate);
                    bool mixed = mix == Mix.Wide || mix == Mix.Center;
                    phase += hz * (2 * Math.PI / Rate) * (mixed ? 1 + .009 * Math.Sin(5.3 * t) : 1);
                    double voice = mix == Mix.Silence ? 0 : .11 * Math.Sin(phase);
                    if (mix == Mix.WeakFundamental)
                        voice = .009 * Math.Sin(phase) + .10 * Math.Sin(2 * phase)
                            + .013 * Math.Sin(3 * phase) + .055 * Math.Sin(4 * phase)
                            + .008 * Math.Sin(5 * phase) + .055 * Math.Sin(6 * phase);
                    double left = 0, right = 0;
                    if (mixed)
                    {
                        voice += .065 * Math.Sin(2 * phase + .4) + .048 * Math.Sin(3 * phase)
                            + .036 * Math.Sin(4 * phase + .9) + .023 * Math.Sin(5 * phase);
                        if (mix == Mix.Wide)
                        {
                            // Hard-panned instruments remain loud in (L+R)/2.
                            left = .23 * Math.Sin(147 * t) + .12 * Math.Sin(294 * t);
                            right = .21 * Math.Sin(246.94 * t) + .11 * Math.Sin(369.99 * t);
                        }
                        else
                        {
                            // Identical bass and chord in both channels. No stereo cues.
                            left = right = .085 * Math.Sin(98 * t) + .056 * Math.Sin(196 * t)
                                + .048 * Math.Sin(246.94 * t) + .042 * Math.Sin(293.66 * t);
                        }
                    }
                    stereo[i * 2] = (float)(voice + left);
                    stereo[i * 2 + 1] = (float)(voice + right);
                }
                packets[p] = new byte[stereo.Length * sizeof(float)];
                Buffer.BlockCopy(stereo, 0, packets[p], 0, packets[p].Length);
            }
            return packets;
        }

        sealed class Result
        {
            public int Correct, Missing, Total;
            public double Rtf;
            public double Accuracy { get { return Correct / (double)Total; } }
            public override string ToString()
            {
                return String.Format("{0}/{1} within 50 cents, {2} unvoiced, {3:F4}x RTF",
                    Correct, Total, Missing, Rtf);
            }
        }

        static Result Feed(LoopbackResampler input, LivePitchBuffer buffer, byte[][] packets,
            Mix mix, int[] notes, double start)
        {
            var result = new Result();
            int frames = 0;
            // First complete window ends at 75 ms. The median is reported one hop later.
            double first = start + .075 - PitchTracker.Window / (2.0 * PitchTracker.Rate);
            var watch = new Stopwatch();
            for (int p = 0; p < packets.Length; p++)
            {
                double now = start + (p + 1) * .020;
                watch.Start();
                input.Push(packets[p], packets[p].Length, now);
                watch.Stop();
                LivePitchFrame frame;
                while (buffer.TryRead(out frame))
                {
                    Check(frame.Time >= start && frame.Time <= now && now - frame.Time < .075,
                        "stale, future or delayed frame in " + mix);
                    Check(Math.Abs(frame.Time - first - frames * .025) < .0001,
                        "misaligned, missing or duplicated pitch hop in " + mix);
                    frames++;
                    if (mix == Mix.Silence) Check(float.IsNaN(frame.Midi), "false pitch during silence");
                    if (notes.Length == 1 && mix == Mix.Tone)
                        Check(float.IsNaN(frame.Midi) || Math.Abs(frame.Midi - notes[0]) < .5, "pre-gap pitch leaked");

                    // Score the interior of each note, counting unvoiced frames as misses.
                    double elapsed = frame.Time - start;
                    int index = (int)(elapsed * 2);
                    double offset = elapsed - index * .5;
                    if (offset < .1 || offset >= .4) continue;
                    result.Total++;
                    if (float.IsNaN(frame.Midi)) result.Missing++;
                    else if (Math.Abs(frame.Midi - notes[index]) < .5) result.Correct++;
                }
            }
            result.Rtf = watch.Elapsed.TotalSeconds / (packets.Length * .020);
            Check(frames == notes.Length * 20 - 3 && result.Total == notes.Length * 12,
                "wrong frame count in " + mix);
            return result;
        }

        static void TestSwitch(WaveFormat format)
        {
            int[] notes = { 69, 69, 69 };
            var packets = Synthesize(Mix.Wide, notes);
            var buffer = new LivePitchBuffer();
            var input = new LoopbackResampler(format, buffer, true);
            int frames = 0;
            int[] hits = new int[3];
            for (int i = 0; i < packets.Length; i++)
            {
                buffer.VocalFocus = i < 25 || i >= 50;
                input.Push(packets[i], packets[i].Length, (i+1) * .02);
                LivePitchFrame frame;
                while (buffer.TryRead(out frame))
                {
                    Check(Math.Abs(frame.Time - .0465 - .025 * frames) < .0001, "gap during live toggle");
                    frames++;
                    int section = (int)(frame.Time * 2);
                    if (frame.Time - section * .5 > .1 && Math.Abs(frame.Midi - 69) < .5)
                        hits[section]++;
                }
            }
            Check(frames == 57 && hits[0] >= 12 && hits[1] <= 2 && hits[2] >= 12, "on/off/on toggle");
        }

        // Test an instrumental passage separately: a mask must not simply
        // manufacture a continuous lead by following one string of a chord.
        static void TestBackingOnly()
        {
            var buffer = new LivePitchBuffer();
            int total = 0, voiced = 0;
            using (var file = new WaveFileReader(System.IO.Path.Combine("tests", "strum-demo.wav")))
            {
                var fmt = file.WaveFormat;
                var input = new LoopbackResampler(fmt, buffer, true);
                var data = new byte[fmt.AverageBytesPerSecond / 50];
                int count;
                while ((count = file.Read(data, 0, data.Length)) > 0)
                {
                    input.Push(data, count, file.Position / (double)fmt.AverageBytesPerSecond);
                    LivePitchFrame frame;
                    while (buffer.TryRead(out frame))
                    {
                        total++;
                        if (!float.IsNaN(frame.Midi)) voiced++;
                    }
                }
            }
            Console.WriteLine("Live guitar-only: {0}/{1} frames reported as voiced.", voiced, total);
            Check(total > 300 && voiced < .12 * total, "frequent false pitches on guitar alone");
        }

        static void TestOctaveBelowAccompaniment(WaveFormat format)
        {
            int[] notes = { 69, 69, 69 }; // A4 (440 Hz) vocal
            var packets = new byte[notes.Length * 25][];
            var stereo = new float[2 * Packet];
            double phase = 0, bassPhase = 0;
            double vHz = PitchMap.Hz(69), bHz = PitchMap.Hz(57); // A3 (220 Hz) octave below
            for (int p = 0; p < packets.Length; p++)
            {
                for (int i = 0; i < Packet; i++)
                {
                    double t = (p * Packet + i) * (2 * Math.PI / Rate);
                    phase += vHz * (2 * Math.PI / Rate) * (1 + .007 * Math.Sin(5.1 * t));
                    bassPhase += bHz * (2 * Math.PI / Rate);
                    double voice = .11 * Math.Sin(phase) + .065 * Math.Sin(2 * phase + .3)
                        + .048 * Math.Sin(3 * phase) + .036 * Math.Sin(4 * phase + .7)
                        + .023 * Math.Sin(5 * phase);
                    // Centered octave-below accompaniment with odd harmonics (3, 5, 7)
                    // strong enough to trigger the old unguarded salience > 0.30 check.
                    double bass = .028 * Math.Sin(bassPhase) + .026 * Math.Sin(3 * bassPhase)
                        + .022 * Math.Sin(5 * bassPhase) + .020 * Math.Sin(7 * bassPhase);
                    stereo[i * 2] = stereo[i * 2 + 1] = (float)(voice + bass);
                }
                packets[p] = new byte[stereo.Length * sizeof(float)];
                Buffer.BlockCopy(stereo, 0, packets[p], 0, packets[p].Length);
            }
            var buffer = new LivePitchBuffer();
            var input = new LoopbackResampler(format, buffer, true);
            var res = Feed(input, buffer, packets, Mix.Center, notes, 1);
            Console.WriteLine("Live octave-below acc: {0}", res);
            Check(res.Accuracy >= .90, "octave-below accompaniment hijacked A4 vocal: " + res);
        }

        static void TestQuietPlayback(WaveFormat format)
        {
            var packets = Synthesize(Mix.Wide, Notes);
            var tmp = new float[2 * Packet];
            for (int p = 0; p < packets.Length; p++)
            {
                Buffer.BlockCopy(packets[p], 0, tmp, 0, packets[p].Length);
                for (int i = 0; i < tmp.Length; i++) tmp[i] *= 0.06f; // ~ -34 dBFS quiet playback
                Buffer.BlockCopy(tmp, 0, packets[p], 0, packets[p].Length);
            }
            var buffer = new LivePitchBuffer();
            var input = new LoopbackResampler(format, buffer, true);
            var res = Feed(input, buffer, packets, Mix.Wide, Notes, 1);
            Console.WriteLine("Live quiet Wide: {0}", res);
            Check(res.Rtf < 1 && res.Accuracy >= .75, "quiet playback tracking degraded: " + res);
        }

        static void TestRealAudioSample()
        {
            string path = System.IO.Path.Combine("tests", "audio_example.mp3");
            if (!System.IO.File.Exists(path)) return;
            var buffer = new LivePitchBuffer();
            int total = 0, voiced = 0;
            var watch = new Stopwatch();
            double audioSeconds = 0;
            using (var reader = new AudioFileReader(path))
            {
                var fmt = reader.WaveFormat;
                var input = new LoopbackResampler(fmt, buffer, true);
                int samplesPerPacket = (fmt.SampleRate / 50) * fmt.Channels;
                var floats = new float[samplesPerPacket];
                var bytes = new byte[samplesPerPacket * sizeof(float)];
                int read;
                while ((read = reader.Read(floats, 0, floats.Length)) > 0)
                {
                    int byteCount = read * sizeof(float);
                    Buffer.BlockCopy(floats, 0, bytes, 0, byteCount);
                    audioSeconds += (double)read / (fmt.SampleRate * fmt.Channels);
                    watch.Start();
                    input.Push(bytes, byteCount, audioSeconds);
                    watch.Stop();
                    LivePitchFrame frame;
                    while (buffer.TryRead(out frame))
                    {
                        total++;
                        if (!float.IsNaN(frame.Midi))
                        {
                            Check(frame.Midi >= 30f && frame.Midi <= 100f,
                                "out-of-range MIDI on real audio: " + frame.Midi);
                            voiced++;
                        }
                    }
                }
            }
            double rtf = audioSeconds > 0 ? watch.Elapsed.TotalSeconds / audioSeconds : 0;
            Console.WriteLine("Live real-audio (audio_example.mp3): {0}/{1} voiced, {2:F4}x RTF",
                voiced, total, rtf);
            Check(total > 100 && voiced > 20 && rtf < 0.25,
                String.Format("real audio regression: voiced={0}/{1}, rtf={2:F4}", voiced, total, rtf));
        }

        public static void Run()
        {
            var format = WaveFormat.CreateIeeeFloatWaveFormat(Rate, 2);
            int[] restart = { 57 };
            var afterGap = Synthesize(Mix.Tone, restart);
            foreach (var mix in new[] { Mix.Tone, Mix.WeakFundamental, Mix.Silence, Mix.Center, Mix.Wide })
            {
                var packets = Synthesize(mix, Notes);
                var scores = new Result[2];
                for (int k = 0; k < 2; k++)
                {
                    var buffer = new LivePitchBuffer();
                    var input = new LoopbackResampler(format, buffer, k == 1);
                    scores[k] = Feed(input, buffer, packets, mix, Notes, 1);
                    if (mix == Mix.Tone)
                    {
                        Check(scores[k].Accuracy >= .97, "pure tone regression");
                        var resumed = Feed(input, buffer, afterGap, Mix.Tone, restart, 3 + Notes.Length * .5);
                        Check(resumed.Accuracy >= .90, "failed to recover after a 2 s gap");
                    }
                }
                if (mix == Mix.Silence) continue;
                Console.WriteLine("Live {0}: raw {1}; focus {2}", mix, scores[0], scores[1]);
                if (mix == Mix.WeakFundamental)
                    Check(scores[1].Accuracy >= .95, "octave errors on a weak fundamental");
                if (mix == Mix.Wide || mix == Mix.Center)
                {
                    Check(scores[1].Rtf < 1, "slower than real time on " + mix);
                    Check(scores[1].Accuracy >= .75 && scores[1].Accuracy > scores[0].Accuracy + .25,
                        "insufficient pitch recovery on " + mix);
                }
            }
            TestOctaveBelowAccompaniment(format);
            TestQuietPlayback(format);
            TestRealAudioSample();
            TestSwitch(format);
            TestBackingOnly();
        }
    }
}
