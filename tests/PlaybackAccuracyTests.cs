using System;
using System.Collections.Generic;
using NAudio.Wave;

namespace VocalTrace
{
    internal static class PlaybackAccuracyTests
    {
        const int Rate = 44100;

        sealed class Tone : ISampleProvider
        {
            public WaveFormat WaveFormat { get; private set; }
            readonly int length, chunk;
            readonly double frequency;
            readonly float rightGain;
            int position;

            public Tone(int frames, double hz, float right, int sourceChunk)
            {
                WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(Rate, 2);
                length = frames;
                chunk = sourceChunk;
                frequency = hz;
                rightGain = right;
            }

            public int Read(float[] buffer, int offset, int count)
            {
                int n = Math.Min(Math.Min(count / 2, chunk), length - position);
                for (int i = 0; i < n; i++)
                {
                    float v = (float)(0.5 * Math.Sin(2 * Math.PI * frequency * position++ / Rate));
                    buffer[offset++] = v;
                    buffer[offset++] = rightGain * v;
                }
                return 2 * n;
            }
        }

        static float[] Render(double hz, double speed, int semitones, float right = 1,
            int frames = Rate, int inputChunk = 4096, int outputChunk = 997)
        {
            var src = new Tone(frames, hz, right, inputChunk);
            var playback = new TimePitchProvider(src, speed, semitones);
            var samples = new List<float>();
            var block = new float[outputChunk * 2 + 4];
            block[1] = block[block.Length - 2] = 2;
            int n;
            while ((n = playback.Read(block, 2, outputChunk * 2)) > 0)
            {
                if (block[1] != 2 || block[block.Length - 2] != 2 || n % 2 != 0 ||
                    n > outputChunk * 2 || samples.Count > 2 * frames + 4096)
                    throw new Exception("Playback buffer bounds");
                for (int i = 2; i < 2 + n; i += 2)
                {
                    if (float.IsNaN(block[i]) || Math.Abs(block[i]) > 1 ||
                        Math.Abs(block[i + 1] - right * block[i]) > 1e-5)
                        throw new Exception("Pitch-shifted channels must remain phase-aligned");
                    samples.Add(block[i]);
                }
            }
            return samples.ToArray();
        }

        // RMS relative to the input sine, excluding WSOLA startup and release.
        static double Gain(float[] samples)
        {
            int trim = samples.Length / 8;
            double power = 0;
            for (int i = trim; i < samples.Length - trim; i++) power += samples[i] * samples[i];
            return Math.Sqrt(power * 8 / (samples.Length - 2 * trim));
        }

        public static void Run()
        {
            // +6 semitones puts 12 kHz below Nyquist and 18 kHz above it.
            float[] treble = Render(12000, 1, 6, 0);
            float[] folded = Render(18000, 1, 6);
            float[] voice = Render(440, 0.75, -5, -1);
            double inBand = Gain(treble), alias = Gain(folded);
            int crossings = 0;
            int from = voice.Length / 8, to = voice.Length - from;
            for (int i = from + 1; i < to; i++)
                if (voice[i - 1] < 0 && voice[i] >= 0) crossings++;
            double hz = crossings * (double)Rate / (to - from);
            float[] shortClip = Render(800, 1, 3, 1, 350, 71, 7);
            Console.WriteLine("Playback: +6 st 12 kHz gain {0:F3}, 18 kHz alias {1:F1} dB, " +
                "anti-phase A4 at 0.75x -5 st {2:F1} Hz ({3} frames), short clip {4} frames.",
                inBand, 20 * Math.Log10(alias), hz, voice.Length, shortClip.Length);
            if (Math.Abs(inBand - 1) > 0.04 || alias > 0.01)
                throw new Exception("Pitch shifting should retain treble and reject out-of-band tones");
            if (Math.Abs(hz - 440 * Math.Pow(2, -5.0 / 12)) > 2 || Gain(voice) < 0.95)
                throw new Exception("Incorrect pitch or level on anti-phase stereo");
            if (treble.Length != Rate || folded.Length != Rate || voice.Length != Rate * 4 / 3 ||
                shortClip.Length != 350 || Gain(shortClip) < 0.5)
                throw new Exception("Lost or repeated samples at EOF");
            float[] slow = Render(330, 0.6, 0, 1, 8820, 71, 79);
            if (slow.Length != 14700 || Gain(slow) < 0.9 || Render(330, 0.6, 0, 1, 922).Length != 1537)
                throw new Exception("Speed-only playback must handle short reads");
            float[] bypass = Render(330, 1, 0, 1, 1025, 41, 13);
            if (bypass.Length != 1025) throw new Exception("Bypass changed duration");
            for (int i = 0; i < bypass.Length; i++)
                if (bypass[i] != (float)(0.5 * Math.Sin(2 * Math.PI * 330 * i / Rate)))
                    throw new Exception("Normal playback must be bit-identical");
            Console.WriteLine("PASS: pitch shift, band limiting, stereo phase, speed and tail length.");
            TestPlaybackClockSmoothness();
        }

        static void TestPlaybackClockSmoothness()
        {
            const double bytesPerSec = 44100.0 * 4.0;
            const double hwStep = 0.025; // 25 ms quantized waveOut buffer reports
            foreach (double fps in new[] { 60.0, 144.0 })
            foreach (double speed in new[] { 0.75, 1.0, 1.25 })
            {
                var clock = new PlaybackClock(10.0, speed);
                double dt = 1.0 / fps;
                double nominal = dt * speed;
                double prev = -1, maxJitter = 0, maxDrift = 0;
                int frozen = 0, backward = 0;
                int frames = (int)(5.0 * fps);
                for (int i = 0; i < frames; i++)
                {
                    double wall = i * dt;
                    double trueHwTime = Math.Floor(wall / hwStep) * hwStep;
                    long hwBytes = (long)Math.Round(trueHwTime * bytesPerSec);
                    double p = clock.Sample(hwBytes, bytesPerSec, wall);
                    if (trueHwTime >= hwStep && i > (int)(0.06 * fps))
                    {
                        if (prev >= 0)
                        {
                            double dp = p - prev;
                            if (dp <= 1e-6) frozen++;
                            if (dp < -1e-6) backward++;
                            double jitter = Math.Abs(dp - nominal) / nominal;
                            if (jitter > maxJitter) maxJitter = jitter;
                        }
                        double drift = Math.Abs(p - (10.0 + wall * speed));
                        if (drift > maxDrift) maxDrift = drift;
                        prev = p;
                    }
                }
                if (frozen != 0 || backward != 0 || maxJitter >= 0.15 || maxDrift >= 0.020)
                    throw new Exception(String.Format(
                        "PLL clock jitter/drift at {0}Hz {1}x: frozen={2} back={3} jitter={4:P1} drift={5:F1}ms",
                        fps, speed, frozen, backward, maxJitter, maxDrift * 1000));
            }
            Console.WriteLine("PASS: PLL PlaybackClock smooth across 60/144 Hz and 0.75x/1.0x/1.25x (0 frozen, 0 backward, <15% jitter, <20ms drift).");
        }
    }
}
