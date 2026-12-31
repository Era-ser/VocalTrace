using System;
using System.Diagnostics;
using System.Threading;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace VocalTrace
{
    /// <summary>
    /// Stereo WSOLA time-stretcher + band-limited sinc resampling for real-time
    /// independent playback speed (0.5x-1.5x) and semitone pitch shift (-6..+6).
    /// </summary>
    internal sealed class TimePitchProvider : ISampleProvider
    {
        readonly ISampleProvider source;
        readonly int channels;
        readonly double speed;
        const int Taps = 64, Phases = 128;
        readonly double pitchRatio;
        readonly float[] kernel, stretchBuf;
        double resamplePos;
        int buffered;
        readonly int frameSize = 1024;
        readonly int hopOut = 512;
        readonly int searchRadius = 256;
        readonly double hopInExact;
        readonly float[] hann;
        readonly float[] inputRing;
        int inputCount;
        bool sourceEnded;
        long inputFrames, stretchedFrames, outputFrames;
        long stretchLimit = long.MaxValue, outputLimit = long.MaxValue;

        readonly float[] overlapBuf;
        int hopRead, hopLength;
        double inputCursor;
        bool hasPrevFrame;
        readonly float[] prevTail;

        public WaveFormat WaveFormat { get { return source.WaveFormat; } }

        public TimePitchProvider(ISampleProvider source, double speed, int semitones)
        {
            this.source = source;
            channels = source.WaveFormat.Channels;
            this.speed = Math.Max(0.5, Math.Min(1.5, speed));
            semitones = Math.Max(-12, Math.Min(12, semitones));
            pitchRatio = Math.Pow(2.0, semitones / 12.0);
            // WSOLA stretches by stretch = pitchRatio / speed, then resampling by pitchRatio
            // yields final pitch = pitchRatio and final speed = speed.
            hopInExact = hopOut * this.speed / pitchRatio;
            if (semitones != 0)
            {
                kernel = BuildKernel(pitchRatio);
                stretchBuf = new float[(hopOut + Taps) * channels];
                buffered = Taps / 2 - 1; // Zero history, centered on the first real sample.
            }

            hann = new float[frameSize];
            for (int i = 0; i < frameSize; i++)
                hann[i] = 0.5f * (1f - (float)Math.Cos(2.0 * Math.PI * i / frameSize));

            inputRing = new float[(frameSize + searchRadius * 2 + 4096) * channels];
            overlapBuf = new float[frameSize * channels];
            prevTail = new float[hopOut * channels];
        }

        // Blackman-windowed sinc. Leave a transition band below the lower Nyquist
        // limit, then normalize each fractional delay for unity gain at DC.
        static float[] BuildKernel(double ratio)
        {
            var weights = new float[(Phases + 1) * Taps];
            double cutoff = 0.94 / Math.Max(1.0, ratio);
            for (int phase = 0; phase <= Phases; phase++)
            {
                double sum = 0;
                for (int k = 0; k < Taps; k++)
                {
                    double x = Math.PI * (k - (Taps / 2 - 1) - (double)phase / Phases);
                    double w = 0.42 + 0.5 * Math.Cos(2 * x / Taps) + 0.08 * Math.Cos(4 * x / Taps);
                    double tap = w * (x == 0 ? cutoff : Math.Sin(cutoff * x) / x);
                    weights[phase * Taps + k] = (float)tap;
                    sum += tap;
                }
                for (int k = 0; k < Taps; k++) weights[phase * Taps + k] /= (float)sum;
            }
            return weights;
        }

        void EnsureInput(int neededFrames)
        {
            if (sourceEnded || inputCount >= neededFrames) return;
            int maxFrames = inputRing.Length / channels;
            int target = Math.Min(maxFrames, Math.Max(neededFrames, inputCount + 2048));
            while (inputCount < neededFrames)
            {
                int read = source.Read(inputRing, inputCount * channels, (target - inputCount) * channels);
                if (read == 0)
                {
                    sourceEnded = true;
                    outputLimit = (long)Math.Round(inputFrames / speed);
                    stretchLimit = kernel == null ? outputLimit : (long)Math.Ceiling(inputFrames * pitchRatio / speed);
                    break;
                }
                inputCount += read / channels;
                inputFrames += read / channels;
            }
        }

        void ConsumeInput(int frames)
        {
            if (frames <= 0) return;
            if (frames >= inputCount) { inputCount = 0; return; }
            int rem = inputCount - frames;
            Buffer.BlockCopy(inputRing, frames * channels * 4, inputRing, 0, rem * channels * 4);
            inputCount = rem;
        }

        bool ProduceStretchHop()
        {
            int idealStart = (int)Math.Round(inputCursor);
            int maxNeeded = Math.Max(idealStart + searchRadius + frameSize + 2,
                (int)Math.Ceiling(inputCursor + hopInExact));
            EnsureInput(maxNeeded);
            if (inputCount == 0 || stretchedFrames >= stretchLimit) return false;
            idealStart = Math.Min(inputCount - 1, idealStart);

            int bestOffset = idealStart;
            if (hasPrevFrame && inputCount >= idealStart + hopOut)
            {
                int lo = Math.Max(0, idealStart - searchRadius);
                int hi = Math.Min(inputCount - hopOut, idealStart + searchRadius);
                double bestScore = Correlate(idealStart);
                // Keep both channels on the same time grid even for out-of-phase stereo.
                for (int pos = lo; pos <= hi; pos += 4)
                {
                    double corr = Correlate(pos);
                    if (corr > bestScore) { bestScore = corr; bestOffset = pos; }
                }
                int fineLo = Math.Max(lo, bestOffset - 3);
                int fineHi = Math.Min(hi, bestOffset + 3);
                for (int pos = fineLo; pos <= fineHi; pos++)
                {
                    double corr = Correlate(pos);
                    if (corr > bestScore) { bestScore = corr; bestOffset = pos; }
                }
            }

            int avail = Math.Min(frameSize, inputCount - bestOffset);

            // Consume the previous hop and overlap-add using complementary Hann halves.
            int hopSamples = hopOut * channels;
            Buffer.BlockCopy(overlapBuf, hopSamples * 4, overlapBuf, 0, hopSamples * 4);
            Array.Clear(overlapBuf, hopSamples, hopSamples);
            for (int i = 0; i < avail; i++)
            {
                float w = stretchedFrames == 0 && i < hopOut ? 1f : hann[i];
                int srcIdx = (bestOffset + i) * channels;
                int dstIdx = i * channels;
                for (int c = 0; c < channels; c++)
                    overlapBuf[dstIdx + c] += inputRing[srcIdx + c] * w;
            }

            // Save natural continuation tail for next frame's WSOLA match
            int tailStart = bestOffset + hopOut;
            int tailLen = Math.Min(hopOut, Math.Max(0, inputCount - tailStart));
            Array.Clear(prevTail, 0, prevTail.Length);
            if (tailLen > 0)
                Buffer.BlockCopy(inputRing, tailStart * channels * 4, prevTail, 0, tailLen * channels * 4);
            hasPrevFrame = tailLen >= hopOut / 2;

            hopRead = 0;
            hopLength = (int)Math.Min(hopOut, stretchLimit - stretchedFrames);
            stretchedFrames += hopLength;

            // Advance input cursor and discard consumed history
            inputCursor += hopInExact;
            int discard = (int)Math.Floor(inputCursor) - searchRadius;
            if (discard > 0)
            {
                ConsumeInput(discard);
                inputCursor -= discard;
            }
            return true;
        }

        double Correlate(int candidatePos)
        {
            double dot = 0, norm = 1e-9;
            for (int i = 0; i < hopOut; i += 2)
            {
                int a = (candidatePos + i) * channels;
                int b = i * channels;
                dot += inputRing[a] * prevTail[b];
                norm += inputRing[a] * inputRing[a];
                if (channels == 2)
                {
                    dot += inputRing[a + 1] * prevTail[b + 1];
                    norm += inputRing[a + 1] * inputRing[a + 1];
                }
            }
            return dot / Math.Sqrt(norm);
        }

        int ReadStretched(float[] buffer, int offset, int frames)
        {
            int copied = 0;
            while (copied < frames)
            {
                if (hopRead == hopLength && !ProduceStretchHop()) break;
                int n = Math.Min(frames - copied, hopLength - hopRead);
                Array.Copy(overlapBuf, hopRead * channels, buffer, offset + copied * channels, n * channels);
                copied += n;
                hopRead += n;
            }
            return copied;
        }

        int ReadResampled(float[] buffer, int offset, int frames)
        {
            int written = 0;
            while (written < frames)
            {
                int first = (int)resamplePos;
                if (first + Taps > buffered)
                {
                    // Retain the filter history and refill in whole WSOLA hops.
                    buffered -= first;
                    Array.Copy(stretchBuf, first * channels, stretchBuf, 0, buffered * channels);
                    resamplePos -= first;
                    first = 0;
                    int n = ReadStretched(stretchBuf, buffered * channels, hopOut);
                    if (n < hopOut)
                        Array.Clear(stretchBuf, (buffered + n) * channels, (hopOut - n) * channels);
                    buffered += hopOut;
                    // The final hop may require zero padding for the filter's right wing.
                    frames = (int)Math.Min(frames, outputLimit - outputFrames);
                    if (written >= frames) break;
                }
                double phase = (resamplePos - first) * Phases;
                int row = (int)phase * Taps;
                float blend = (float)(phase - (int)phase);
                for (int c = 0; c < channels; c++)
                {
                    int src = first * channels + c;
                    float value = 0;
                    for (int j = row; j < row + Taps; j++, src += channels)
                    {
                        float w = kernel[j] + blend * (kernel[j + Taps] - kernel[j]);
                        value += stretchBuf[src] * w;
                    }
                    buffer[offset++] = Math.Max(-1f, Math.Min(1f, value));
                }
                resamplePos += pitchRatio;
                written++;
            }
            return written;
        }

        public int Read(float[] buffer, int offset, int count)
        {
            if (kernel == null && speed == 1) return source.Read(buffer, offset, count);
            int frames = (int)Math.Min(count / channels, outputLimit - outputFrames);
            if (frames <= 0) return 0;
            frames = kernel == null ? ReadStretched(buffer, offset, frames) : ReadResampled(buffer, offset, frames);
            outputFrames += frames;
            return frames * channels;
        }
    }

    // Smooth phase-locked playback clock that interpolates between quantized audio-buffer
    // callbacks using high-resolution wall time (QPC) with gentle rate slewing (no freezes or sawtooth).
    internal sealed class PlaybackClock
    {
        readonly double start, speed;
        double smoothPos, lastWall;
        long lastHwBytes = -1;
        bool hwStarted;

        public PlaybackClock(double start, double speed)
        {
            this.start = start;
            this.speed = speed;
            smoothPos = start;
        }

        public double Sample(long hwBytes, double outputBytesPerSecond, double wallSeconds)
        {
            double hwPos = start + (hwBytes / outputBytesPerSecond) * speed;
            if (!hwStarted)
            {
                if (hwBytes <= 0) { lastWall = wallSeconds; return start; }
                hwStarted = true;
                lastHwBytes = hwBytes;
                lastWall = wallSeconds;
                smoothPos = hwPos;
                return smoothPos;
            }

            double dt = Math.Max(0.0, Math.Min(0.1, wallSeconds - lastWall));
            lastWall = wallSeconds;
            double step = dt * speed;
            double pred = smoothPos + step;
            double scale = Math.Max(1.0, speed);

            if (hwBytes != lastHwBytes)
            {
                lastHwBytes = hwBytes;
                double err = hwPos - pred;
                if (Math.Abs(err) > 0.120 * scale)
                    pred = hwPos; // Large jump / device reset: re-lock cleanly
                else if (Math.Abs(err) > 0.012 * scale)
                    pred += Math.Max(-step * 0.12, Math.Min(step * 0.12, err * 0.10));
            }
            else
            {
                double maxAhead = hwPos + 0.095 * scale;
                if (pred > maxAhead) pred = Math.Max(smoothPos, maxAhead);
            }

            if (pred < smoothPos && smoothPos - pred < 0.120) pred = smoothPos;
            smoothPos = pred;
            return smoothPos;
        }
    }

    internal sealed class Transport : IDisposable
    {
        sealed class Device : IDisposable
        {
            readonly WaveFileReader reader;
            readonly WaveOutEvent output;
            readonly ManualResetEventSlim stopped = new ManualResetEventSlim(false);
            readonly Stopwatch wall = new Stopwatch();
            readonly PlaybackClock clock;
            readonly double start;
            readonly double speed;
            readonly double outputBytesPerSecond;
            bool started;
            public Exception Failure { get; private set; }
            public bool Ended { get { return stopped.IsSet; } }
            public double Position
            {
                get
                {
                    if (!wall.IsRunning) return start;
                    return clock.Sample(output.GetPosition(), outputBytesPerSecond, wall.Elapsed.TotalSeconds);
                }
            }
            public double HardwarePosition
            {
                get { return start + (output.GetPosition() / outputBytesPerSecond) * speed; }
            }
            public Device(string path, double seconds, float gain, double speed, int semitones)
            {
                this.speed = speed;
                reader = new WaveFileReader(path);
                long framePos = (long)(Math.Max(0, seconds) * reader.WaveFormat.SampleRate);
                long bytePos = Math.Min(reader.Length, framePos * reader.WaveFormat.BlockAlign);
                reader.Position = bytePos - (bytePos % reader.WaveFormat.BlockAlign);
                start = reader.Position / (double)reader.WaveFormat.AverageBytesPerSecond;
                clock = new PlaybackClock(start, speed);

                var context = SynchronizationContext.Current;
                try { SynchronizationContext.SetSynchronizationContext(null); output = new WaveOutEvent(); }
                finally { SynchronizationContext.SetSynchronizationContext(context); }
                try {
                    output.DesiredLatency = 75;
                    output.NumberOfBuffers = 3;
                    bool bypass = Math.Abs(speed - 1.0) < 0.001 && semitones == 0;
                    if (bypass)
                    {
                        var provider = new VolumeWaveProvider16(reader) { Volume = gain };
                        outputBytesPerSecond = provider.WaveFormat.AverageBytesPerSecond;
                        output.Init(provider);
                    }
                    else
                    {
                        ISampleProvider sp = reader.ToSampleProvider();
                        sp = new TimePitchProvider(sp, speed, semitones);
                        if (Math.Abs(gain - 1f) > 0.0001f) sp = new VolumeSampleProvider(sp) { Volume = gain };
                        var wave16 = new SampleToWaveProvider16(sp);
                        outputBytesPerSecond = wave16.WaveFormat.AverageBytesPerSecond;
                        output.Init(wave16);
                    }
                    output.PlaybackStopped += delegate(object unused, StoppedEventArgs e) { Failure = e.Exception; stopped.Set(); };
                    output.Play();
                    wall.Start();
                    started = true;
                }
                catch { Dispose(); throw; }
            }
            public void Dispose()
            {
                try {
                    if (started) { output.Stop(); stopped.Wait(); }
                }
                finally { output.Dispose(); reader.Dispose(); stopped.Dispose(); }
            }
        }

        Device active;
        string file;
        double parked, duration;
        double speed = 1.0;
        int transpose = 0;
        readonly float gain;

        public double? LoopStart { get; set; }
        public double? LoopEnd { get; set; }
        public bool LoopActive { get { return LoopStart.HasValue && LoopEnd.HasValue && LoopEnd.Value - LoopStart.Value >= 0.25; } }

        public double Speed
        {
            get { return speed; }
            set {
                double clamped = Math.Max(0.5, Math.Min(1.5, value));
                if (Math.Abs(clamped - speed) < 0.001) return;
                bool resume = Playing;
                Pause(); speed = clamped;
                if (resume && parked < duration) Play();
            }
        }
        public int Transpose
        {
            get { return transpose; }
            set {
                int clamped = Math.Max(-6, Math.Min(6, value));
                if (clamped == transpose) return;
                bool resume = Playing;
                Pause(); transpose = clamped;
                if (resume && parked < duration) Play();
            }
        }

        public Transport(float gain = 1f) { this.gain = gain; }
        public double PlaybackStart { get; private set; }
        public bool Playing { get { return active != null; } }
        public double Position
        {
            get {
                if (active == null) return parked;
                if (!active.Ended) return Math.Max(0, Math.Min(duration, active.Position));
                Exception error = active.Failure;
                parked = error == null ? duration : Math.Min(duration, active.Position);
                Release();
                if (error != null) throw new InvalidOperationException("播放设备中断。" + error.Message, error);
                return parked;
            }
        }
        public void ClearLoop() { LoopStart = null; LoopEnd = null; }
        public bool CheckLoop()
        {
            if (!Playing || !LoopActive) return false;
            if (Position >= LoopEnd.Value)
            {
                Seek(LoopStart.Value);
                if (!Playing) Play(); // Reaching EOF may have released the device.
                return true;
            }
            return false;
        }
        void Release() { if (active != null) { var old = active; active = null; old.Dispose(); } }
        public void Load(string path, double seconds)
        { Release(); file = path; duration = seconds; parked = 0; ClearLoop(); }
        public void SwitchSource(string path)
        {
            bool resume = Playing;
            Pause(); file = path;
            if (resume && parked < duration) Play();
        }
        public void Seek(double seconds)
        {
            bool resume = Playing;
            Release(); parked = Math.Max(0, Math.Min(seconds, duration));
            if (resume && parked < duration) Play();
        }
        public void Play()
        {
            if (file == null || active != null) return;
            if (LoopActive && (parked < LoopStart.Value - 0.05 || parked >= LoopEnd.Value))
                parked = LoopStart.Value;
            else if (parked >= duration) parked = 0;
            active = new Device(file, parked, gain, speed, transpose);
            PlaybackStart = LivePitchFrame.Now;
        }
        public void Pause() { if (active != null) { parked = Math.Max(0, Math.Min(duration, active.Position)); Release(); } }
        public void Dispose() { Release(); file = null; }
    }
}
