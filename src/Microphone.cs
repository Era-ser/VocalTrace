using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace VocalTrace
{
    internal sealed class PitchSession
    {
        public const double InTuneCents = 35.0;
        public float[] UserPitches { get; private set; }
        public float LastUserMidi { get; private set; }
        public float LastCentsDelta { get; private set; }
        public bool HasScore { get { return scoredFrames >= 8; } }
        public int Score { get { return scoredFrames == 0 ? 0 : (int)Math.Round(100.0 * scoreSum / scoredFrames); } }
        public int ScoredFrames { get { return scoredFrames; } }

        double scoreSum;
        int scoredFrames;
        int lastIndex = -1;
        float lastRecordedMidi = float.NaN;
        double lastPlaybackStart = double.NaN;
        public double LastSeconds { get; private set; }

        public PitchSession(int frameCount)
        {
            UserPitches = new float[Math.Max(1, frameCount)];
            Reset();
        }

        public void Reset()
        {
            for (int i = 0; i < UserPitches.Length; i++) UserPitches[i] = float.NaN;
            scoreSum = 0;
            scoredFrames = 0;
            BreakPhrase();
        }

        public void BreakPhrase()
        {
            LastUserMidi = LastCentsDelta = float.NaN;
            LastSeconds = lastPlaybackStart = double.NaN;
            lastIndex = -1;
            lastRecordedMidi = float.NaN;
        }

        public static double PitchDeltaCents(float userMidi, float refMidi, bool octaveEquivalent = false)
        {
            if (float.IsNaN(userMidi) || float.IsNaN(refMidi)) return double.NaN;
            double delta = userMidi - refMidi;
            if (octaveEquivalent) delta -= 12.0 * Math.Round(delta / 12.0);
            return delta * 100.0;
        }

        public static double FrameAccuracy(float userMidi, float refMidi, bool octaveEquivalent = false)
        {
            double delta = PitchDeltaCents(userMidi, refMidi, octaveEquivalent);
            if (double.IsNaN(delta)) return double.NaN;
            double cents = Math.Abs(delta);
            if (cents <= InTuneCents) return 1.0;
            if (cents <= 100.0) return 1.0 - 0.6 * (cents - InTuneCents) / (100.0 - InTuneCents);
            if (cents <= 200.0) return 0.4 * (1.0 - (cents - 100.0) / 100.0);
            return 0.0;
        }

        public void RecordFrame(LivePitchFrame frame, double now, double start, double position,
                                double speed, PitchMap map, int transpose)
        {
            if (start != lastPlaybackStart)
            {
                BreakPhrase();
                lastPlaybackStart = start;
            }
            // A seek, AB loop, source change or tempo change starts a new playback clock.
            if (frame.Time < start || frame.Time > now) return;
            double when = position - (now - frame.Time) * speed;
            if (when < 0 || when >= map.Duration) return;
            Record(when, frame.Midi, map.At(when) + transpose);
        }

        public void Record(double songSeconds, float userMidi, float refMidi)
        {
            LastSeconds = songSeconds;
            LastUserMidi = userMidi;
            if (float.IsNaN(userMidi))
            {
                LastCentsDelta = float.NaN;
                lastIndex = -1;
                lastRecordedMidi = float.NaN;
                return;
            }
            int idx = (int)Math.Round(songSeconds / PitchMap.Step);
            if (idx >= 0 && idx < UserPitches.Length)
            {
                // Fill short 1..5 frame gaps between UI/mic ticks when singing continuously forward.
                if (lastIndex >= 0 && idx > lastIndex && idx - lastIndex <= 6 &&
                    !float.IsNaN(lastRecordedMidi) && Math.Abs(userMidi - lastRecordedMidi) < 2.5f)
                {
                    for (int k = lastIndex + 1; k < idx; k++)
                    {
                        float t = (float)(k - lastIndex) / (idx - lastIndex);
                        UserPitches[k] = lastRecordedMidi + (userMidi - lastRecordedMidi) * t;
                    }
                }
                UserPitches[idx] = userMidi;
                lastIndex = idx;
                lastRecordedMidi = userMidi;
            }

            if (!float.IsNaN(refMidi))
            {
                LastCentsDelta = (userMidi - refMidi) * 100f;
                double acc = FrameAccuracy(userMidi, refMidi);
                if (!double.IsNaN(acc))
                {
                    scoreSum += acc;
                    scoredFrames++;
                }
            }
            else
            {
                LastCentsDelta = float.NaN;
            }
        }
    }

    internal struct LivePitchFrame
    {
        public readonly float Midi;
        public readonly double Time;
        public static double Now { get { return (double)Stopwatch.GetTimestamp() / Stopwatch.Frequency; } }
        public LivePitchFrame(float midi, double time) { Midi = midi; Time = time; }
    }

    internal enum LiveInputSource
    {
        Microphone = 0,
        SystemLoopback = 1,
        Dual = 2
    }

    internal sealed class AudioDeviceInfo
    {
        public readonly int WaveInIndex;
        public readonly string DeviceId;
        public readonly string Name;
        public readonly bool IsDefault;

        public AudioDeviceInfo(int waveInIndex, string deviceId, string name, bool isDefault)
        {
            WaveInIndex = waveInIndex;
            DeviceId = deviceId;
            Name = name;
            IsDefault = isDefault;
        }
    }

    // One producer on the audio thread and one consumer on the UI thread.
    internal sealed class LivePitchBuffer
    {
        readonly Queue<LivePitchFrame> pending = new Queue<LivePitchFrame>(32);
        readonly float[] window = new float[PitchTracker.Window];
        readonly double[] diff = new double[PitchTracker.MaxLag + 1];
        readonly double[] norm = new double[PitchTracker.MaxLag + 1];
        LiveVocalSeparator vocals;
        public volatile bool VocalFocus;
        float[] pcmScratch = new float[1024];
        PitchTracker.Biquad highPass = PitchTracker.Biquad.HighPass(PitchTracker.Rate, 85);
        PitchTracker.Biquad lowPass = PitchTracker.Biquad.LowPass(PitchTracker.Rate, 3000);
        LivePitchFrame previous = new LivePitchFrame(float.NaN, double.NaN);
        double lastReceived = double.NaN;
        float older = float.NaN;
        int filled;

        // Called once before loopback capture starts. The microphone never
        // allocates a separator. Only the audio thread touches the DSP state.
        public void ConfigureLoopback(bool vocalFocus)
        {
            vocals = new LiveVocalSeparator();
            VocalFocus = vocalFocus;
        }

        public bool TryRead(out LivePitchFrame frame)
        {
            lock (pending)
            {
                if (pending.Count > 0) { frame = pending.Dequeue(); return true; }
                frame = default(LivePitchFrame);
                return false;
            }
        }

        public void Push(byte[] pcm, int bytes, double received)
        {
            int samples = bytes / 2;
            if (samples <= 0) return;
            if (pcmScratch.Length < samples) pcmScratch = new float[samples];
            for (int i = 0; i < samples; i++)
            {
                short sample = (short)(pcm[2 * i] | (pcm[2 * i + 1] << 8));
                pcmScratch[i] = sample / 32768f;
            }
            PushFloats(pcmScratch, samples, received);
        }

        public void PushFloats(float[] pcm, int count, double received, float[] side = null)
        {
            if (count <= 0) return;
            if (!double.IsNaN(lastReceived) && received - lastReceived > 0.25)
            {
                Array.Clear(window, 0, window.Length);
                filled = 0;
                older = float.NaN;
                previous = new LivePitchFrame(float.NaN, double.NaN);
                highPass = PitchTracker.Biquad.HighPass(PitchTracker.Rate, 85);
                lowPass = PitchTracker.Biquad.LowPass(PitchTracker.Rate, 3000);
                if (vocals != null) vocals.Reset();
            }
            lastReceived = received;

            int shift = Math.Min(count, window.Length);
            Array.Copy(window, shift, window, 0, window.Length - shift);
            double sq = 0;
            for (int i = 0; i < count; i++)
            {
                float v = lowPass.Process(highPass.Process(pcm[i]));
                if (i >= count - shift) window[window.Length - count + i] = v;
                sq += v * v;
            }
            // Keep Side aligned even in raw mode so switching needs no warm-up.
            if (vocals != null && side != null) vocals.AppendSide(side, count);
            filled = Math.Min(window.Length, filled + count);
            if (filled < window.Length) return;
            bool focus = vocals != null && VocalFocus;
            float est = float.NaN;
            if (sq / count > 0.003 * 0.003)
            {
                float[] signal = focus ? vocals.Separate(window, side != null) : window;
                if (signal != null) est = PitchTracker.Estimate(signal, diff, norm);
            }
            if (vocals != null && !focus) vocals.BreakPhrase(true);
            else if (vocals != null && float.IsNaN(est)) vocals.BreakPhrase(false);

            // A three-point median describes the middle window. Use its actual timestamp,
            // including on voiced/unvoiced boundaries where the median is undefined.
            if (!double.IsNaN(previous.Time))
            {
                float mid = previous.Midi;
                if (!float.IsNaN(older) && !float.IsNaN(mid) && !float.IsNaN(est))
                    mid = Math.Max(Math.Min(older, mid), Math.Min(Math.Max(older, mid), est));
                else if (focus && !(Math.Abs(older - mid) < 2.5f || Math.Abs(est - mid) < 2.5f))
                    mid = float.NaN; // Ignore isolated attacks at the edges of a phrase.
                lock (pending)
                {
                    if (pending.Count == 32) pending.Dequeue();
                    pending.Enqueue(new LivePitchFrame(mid, previous.Time));
                }
            }
            older = previous.Midi;
            previous = new LivePitchFrame(est, received - window.Length / (2.0 * PitchTracker.Rate));
        }
    }

    internal sealed class LoopbackResampler
    {
        static readonly Guid SubtypeIeeeFloat = new Guid("00000003-0000-0010-8000-00aa00389b71");
        const int BlockSamples = 300; // 25 ms @ 12 kHz

        readonly LivePitchBuffer target;
        readonly int captureRate;
        readonly int channels;
        readonly int bitsPerSample;
        readonly int bytesPerSample;
        readonly int frameBytes;
        readonly bool isFloat;
        readonly double ratio;

        readonly bool useAntiAlias;
        PitchTracker.Biquad aaMid1, aaMid2;
        PitchTracker.Biquad aaSide1, aaSide2;
        readonly float[] outMid = new float[BlockSamples];
        readonly float[] outSide;
        int outCount;
        double phase;
        float prevMid, prevSide;
        bool hasPrev;
        double lastPacketTime = double.NaN;

        public LoopbackResampler(WaveFormat format, LivePitchBuffer target, bool vocalFocus = false)
        {
            if (format == null) throw new ArgumentNullException("format");
            if (target == null) throw new ArgumentNullException("target");
            this.target = target;
            captureRate = format.SampleRate;
            channels = Math.Max(1, format.Channels);
            if (channels >= 2) outSide = new float[BlockSamples];
            bitsPerSample = format.BitsPerSample;
            bytesPerSample = Math.Max(1, bitsPerSample / 8);
            frameBytes = format.BlockAlign > 0 ? format.BlockAlign : channels * bytesPerSample;
            ratio = (double)captureRate / PitchTracker.Rate;
            useAntiAlias = captureRate > PitchTracker.Rate;

            if (format.Encoding == WaveFormatEncoding.IeeeFloat)
            {
                isFloat = true;
            }
            else if (format.Encoding == WaveFormatEncoding.Extensible)
            {
                var ext = format as WaveFormatExtensible;
                isFloat = (ext != null && ext.SubFormat == SubtypeIeeeFloat);
            }
            else if (format.Encoding == WaveFormatEncoding.Pcm)
            {
                isFloat = false;
            }
            else
            {
                throw new NotSupportedException("不支持的系统音频格式：" + format.Encoding);
            }

            if (!isFloat && bitsPerSample != 16 && bitsPerSample != 24 && bitsPerSample != 32)
                throw new NotSupportedException("不支持的 PCM 位深：" + bitsPerSample + " bit");
            if (isFloat && bitsPerSample != 32)
                throw new NotSupportedException("不支持的浮点位深：" + bitsPerSample + " bit");

            target.ConfigureLoopback(vocalFocus);
            ResetFilters();
        }

        void ResetFilters()
        {
            if (useAntiAlias)
            {
                aaMid1 = PitchTracker.Biquad.LowPass(captureRate, 3600.0);
                aaMid2 = PitchTracker.Biquad.LowPass(captureRate, 3600.0);
                if (outSide != null)
                {
                    aaSide1 = PitchTracker.Biquad.LowPass(captureRate, 3600.0);
                    aaSide2 = PitchTracker.Biquad.LowPass(captureRate, 3600.0);
                }
            }
        }

        float ReadSample(byte[] buffer, int offset)
        {
            if (isFloat)
                return BitConverter.ToSingle(buffer, offset);
            if (bitsPerSample == 16)
                return (short)(buffer[offset] | (buffer[offset + 1] << 8)) / 32768f;
            if (bitsPerSample == 24)
            {
                int v = buffer[offset] | (buffer[offset + 1] << 8) | (buffer[offset + 2] << 16);
                if ((v & 0x800000) != 0) v |= unchecked((int)0xFF000000);
                return v / 8388608f;
            }
            int v32 = buffer[offset] | (buffer[offset + 1] << 8) | (buffer[offset + 2] << 16) | (buffer[offset + 3] << 24);
            return v32 / 2147483648f;
        }

        public void Push(byte[] buffer, int bytesRecorded, double received)
        {
            int frames = bytesRecorded / frameBytes;
            if (frames <= 0) return;

            if (!double.IsNaN(lastPacketTime) && received - lastPacketTime > 0.25)
            {
                outCount = 0;
                phase = 0;
                hasPrev = false;
                ResetFilters();
            }
            lastPacketTime = received;

            bool useSide = outSide != null;
            for (int f = 0; f < frames; f++)
            {
                int baseOff = f * frameBytes;
                float mid, side = 0f;
                if (channels == 1)
                {
                    mid = ReadSample(buffer, baseOff);
                }
                else if (channels == 2)
                {
                    float l = ReadSample(buffer, baseOff);
                    float r = ReadSample(buffer, baseOff + bytesPerSample);
                    mid = 0.5f * (l + r);
                    if (useSide) side = 0.5f * (l - r);
                }
                else
                {
                    float fl = ReadSample(buffer, baseOff);
                    float fr = ReadSample(buffer, baseOff + bytesPerSample);
                    float c = ReadSample(buffer, baseOff + 2 * bytesPerSample);
                    mid = 0.5f * (fl + fr) + 0.5f * c;
                    if (useSide) side = 0.5f * (fl - fr);
                }

                if (useAntiAlias)
                {
                    mid = aaMid2.Process(aaMid1.Process(mid));
                    if (useSide) side = aaSide2.Process(aaSide1.Process(side));
                }

                if (!hasPrev)
                {
                    prevMid = mid;
                    prevSide = side;
                    hasPrev = true;
                    phase = 0.0;
                    continue;
                }

                while (phase <= 1.0)
                {
                    float frac = (float)phase;
                    outMid[outCount] = prevMid + (mid - prevMid) * frac;
                    if (useSide) outSide[outCount] = prevSide + (side - prevSide) * frac;
                    outCount++;
                    if (outCount == BlockSamples)
                    {
                        double blockTime = received - Math.Max(0, frames - 1 - f) / (double)captureRate;
                        target.PushFloats(outMid, BlockSamples, blockTime, outSide);
                        outCount = 0;
                    }
                    phase += ratio;
                }

                phase -= 1.0;
                prevMid = mid;
                prevSide = side;
            }
        }
    }

    internal sealed class MicrophoneMonitor : IDisposable
    {
        readonly object sync = new object();
        WaveInEvent waveIn;
        WasapiLoopbackCapture loopback;
        MMDevice loopbackDevice;
        LivePitchBuffer buffer = new LivePitchBuffer();
        volatile bool active;
        long lastDataTicks;

        public bool Active { get { return active; } }
        public LiveInputSource Source { get; private set; }
        public string ActiveDeviceName { get; private set; }
        public double LastDataTime
        {
            get
            {
                long t = Interlocked.Read(ref lastDataTicks);
                return t == 0 ? 0.0 : (double)t / Stopwatch.Frequency;
            }
        }
        public bool TryRead(out LivePitchFrame frame) { return buffer.TryRead(out frame); }
        public void SetVocalFocus(bool enabled) { buffer.VocalFocus = enabled; }
        public static bool HasMicrophone { get { return WaveInEvent.DeviceCount > 0; } }

        public static List<AudioDeviceInfo> ListMicrophones()
        {
            var list = new List<AudioDeviceInfo>();
            try
            {
                int count = WaveInEvent.DeviceCount;
                for (int i = 0; i < count; i++)
                {
                    var caps = WaveInEvent.GetCapabilities(i);
                    list.Add(new AudioDeviceInfo(i, null, caps.ProductName, i == 0));
                }
            }
            catch { }
            return list;
        }

        public static List<AudioDeviceInfo> ListPlaybackDevices()
        {
            var list = new List<AudioDeviceInfo>();
            try
            {
                using (var enumerator = new MMDeviceEnumerator())
                {
                    string defaultId = null;
                    try
                    {
                        using (var def = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia))
                            defaultId = def.ID;
                    }
                    catch { }
                    var devices = enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active);
                    foreach (var d in devices)
                    {
                        try
                        {
                            list.Add(new AudioDeviceInfo(-1, d.ID, d.FriendlyName, d.ID == defaultId));
                        }
                        finally { d.Dispose(); }
                    }
                }
            }
            catch { }
            return list;
        }

        public void Start(int deviceNumber = 0)
        {
            lock (sync)
            {
                StopInternal();
                if (WaveInEvent.DeviceCount <= 0)
                    throw new InvalidOperationException("未检测到可用的麦克风输入设备。");
                int idx = Math.Max(0, Math.Min(deviceNumber, WaveInEvent.DeviceCount - 1));
                var capture = new LivePitchBuffer();
                string devName = "麦克风";
                try { devName = WaveInEvent.GetCapabilities(idx).ProductName; } catch { }

                var wi = new WaveInEvent {
                    DeviceNumber = idx,
                    WaveFormat = new WaveFormat(PitchTracker.Rate, 16, 1),
                    BufferMilliseconds = 25,
                    NumberOfBuffers = 3
                };
                wi.DataAvailable += delegate(object sender, WaveInEventArgs e) {
                    if (e.BytesRecorded > 0)
                    {
                        double now = LivePitchFrame.Now;
                        Interlocked.Exchange(ref lastDataTicks, Stopwatch.GetTimestamp());
                        capture.Push(e.Buffer, e.BytesRecorded, now);
                    }
                };
                wi.RecordingStopped += delegate {
                    if (waveIn == wi) active = false;
                };
                try {
                    buffer = capture;
                    waveIn = wi;
                    Source = LiveInputSource.Microphone;
                    ActiveDeviceName = devName;
                    Interlocked.Exchange(ref lastDataTicks, 0);
                    active = true;
                    wi.StartRecording();
                }
                catch {
                    active = false;
                    waveIn = null;
                    wi.Dispose();
                    throw;
                }
            }
        }

        public void StartLoopback(string deviceId = null, bool vocalFocus = true)
        {
            lock (sync)
            {
                StopInternal();
                MMDevice dev = null;
                try
                {
                    using (var enumerator = new MMDeviceEnumerator())
                    {
                        if (!string.IsNullOrEmpty(deviceId))
                        {
                            try
                            {
                                var candidate = enumerator.GetDevice(deviceId);
                                if (candidate != null && candidate.State == DeviceState.Active)
                                    dev = candidate;
                                else if (candidate != null)
                                    candidate.Dispose();
                            }
                            catch { }
                        }
                        if (dev == null)
                        {
                            try { dev = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia); }
                            catch { }
                        }
                    }
                }
                catch { }

                if (dev == null)
                    throw new InvalidOperationException("未检测到可用的电脑音频输出设备。");

                var capture = new LivePitchBuffer();
                WasapiLoopbackCapture cap = null;
                try
                {
                    cap = new WasapiLoopbackCapture(dev);
                    var resampler = new LoopbackResampler(cap.WaveFormat, capture, vocalFocus);
                    string devName = dev.FriendlyName;
                    cap.DataAvailable += delegate(object sender, WaveInEventArgs e) {
                        if (e.BytesRecorded > 0)
                        {
                            double now = LivePitchFrame.Now;
                            Interlocked.Exchange(ref lastDataTicks, Stopwatch.GetTimestamp());
                            resampler.Push(e.Buffer, e.BytesRecorded, now);
                        }
                    };
                    cap.RecordingStopped += delegate {
                        if (loopback == cap) active = false;
                    };
                    buffer = capture;
                    loopback = cap;
                    loopbackDevice = dev;
                    Source = LiveInputSource.SystemLoopback;
                    ActiveDeviceName = devName;
                    Interlocked.Exchange(ref lastDataTicks, 0);
                    active = true;
                    cap.StartRecording();
                }
                catch
                {
                    active = false;
                    loopback = null;
                    loopbackDevice = null;
                    if (cap != null) cap.Dispose();
                    dev.Dispose();
                    throw;
                }
            }
        }

        void StopInternal()
        {
            active = false;
            Interlocked.Exchange(ref lastDataTicks, 0);
            if (waveIn != null)
            {
                var old = waveIn;
                waveIn = null;
                try { old.StopRecording(); } catch { }
                old.Dispose();
            }
            if (loopback != null)
            {
                var oldCap = loopback;
                loopback = null;
                try { oldCap.StopRecording(); } catch { }
                oldCap.Dispose();
            }
            if (loopbackDevice != null)
            {
                var oldDev = loopbackDevice;
                loopbackDevice = null;
                try { oldDev.Dispose(); } catch { }
            }
        }

        public void Stop()
        {
            lock (sync)
            {
                StopInternal();
            }
        }

        public void Dispose() { Stop(); }
    }

    internal enum ScaleGuideKind
    {
        Off = 0,
        Major = 1,
        Minor = 2,
        PentatonicMajor = 3,
        PentatonicMinor = 4,
        Chromatic = 5
    }

    internal static class ScaleGuide
    {
        public static readonly string[] RootNames = { "C", "C♯", "D", "D♯", "E", "F", "F♯", "G", "G♯", "A", "A♯", "B" };

        static readonly int[] MajorIntervals = { 0, 2, 4, 5, 7, 9, 11 };
        static readonly string[] MajorDegrees = { "1", "2", "3", "4", "5", "6", "7" };
        static readonly int[] MinorIntervals = { 0, 2, 3, 5, 7, 8, 10 };
        static readonly string[] MinorDegrees = { "1", "2", "♭3", "4", "5", "♭6", "♭7" };
        static readonly int[] PentMajorIntervals = { 0, 2, 4, 7, 9 };
        static readonly string[] PentMajorDegrees = { "1", "2", "3", "5", "6" };
        static readonly int[] PentMinorIntervals = { 0, 3, 5, 7, 10 };
        static readonly string[] PentMinorDegrees = { "1", "♭3", "4", "5", "♭7" };
        static readonly string[] ChromaticDegrees = { "1", "♯1", "2", "♯2", "3", "4", "♯4", "5", "♯5", "6", "♯6", "7" };

        static readonly int MajorMask = BuildMask(MajorIntervals);
        static readonly int MinorMask = BuildMask(MinorIntervals);
        static readonly int PentMajorMask = BuildMask(PentMajorIntervals);
        static readonly int PentMinorMask = BuildMask(PentMinorIntervals);

        static readonly string[] MajorDegMap = BuildDegreeMap(MajorIntervals, MajorDegrees);
        static readonly string[] MinorDegMap = BuildDegreeMap(MinorIntervals, MinorDegrees);
        static readonly string[] PentMajorDegMap = BuildDegreeMap(PentMajorIntervals, PentMajorDegrees);
        static readonly string[] PentMinorDegMap = BuildDegreeMap(PentMinorIntervals, PentMinorDegrees);

        static int BuildMask(int[] intervals)
        {
            int mask = 0;
            for (int i = 0; i < intervals.Length; i++) mask |= (1 << intervals[i]);
            return mask;
        }

        static string[] BuildDegreeMap(int[] intervals, string[] degrees)
        {
            var map = new string[12];
            for (int i = 0; i < 12; i++) map[i] = "";
            for (int i = 0; i < intervals.Length; i++) map[intervals[i]] = degrees[i];
            return map;
        }

        static int NormRoot(int root) { return ((root % 12) + 12) % 12; }

        public static string Name(ScaleGuideKind kind)
        {
            switch (kind)
            {
                case ScaleGuideKind.Major: return "自然大调";
                case ScaleGuideKind.Minor: return "自然小调";
                case ScaleGuideKind.PentatonicMajor: return "大调五声";
                case ScaleGuideKind.PentatonicMinor: return "小调五声";
                case ScaleGuideKind.Chromatic: return "十二半音";
                default: return "关闭";
            }
        }

        public static string ShortTag(ScaleGuideKind kind, int root)
        {
            if (kind == ScaleGuideKind.Off) return "";
            if (kind == ScaleGuideKind.Chromatic) return "十二音";
            string r = RootNames[NormRoot(root)];
            switch (kind)
            {
                case ScaleGuideKind.Major: return r + "大调";
                case ScaleGuideKind.Minor: return r + "小调";
                case ScaleGuideKind.PentatonicMajor: return r + "五声";
                case ScaleGuideKind.PentatonicMinor: return r + "小五声";
                default: return "";
            }
        }

        public static string FullLabel(ScaleGuideKind kind, int root)
        {
            if (kind == ScaleGuideKind.Off) return "关闭音阶参考线";
            if (kind == ScaleGuideKind.Chromatic) return "十二平均律";
            return RootNames[NormRoot(root)] + " " + Name(kind);
        }

        public static bool Contains(ScaleGuideKind kind, int root, int midi)
        {
            if (kind == ScaleGuideKind.Off) return false;
            if (kind == ScaleGuideKind.Chromatic) return true;
            int rel = ((midi - root) % 12 + 12) % 12;
            int mask;
            switch (kind)
            {
                case ScaleGuideKind.Major: mask = MajorMask; break;
                case ScaleGuideKind.Minor: mask = MinorMask; break;
                case ScaleGuideKind.PentatonicMajor: mask = PentMajorMask; break;
                case ScaleGuideKind.PentatonicMinor: mask = PentMinorMask; break;
                default: return false;
            }
            return (mask & (1 << rel)) != 0;
        }

        public static bool IsTonic(ScaleGuideKind kind, int root, int midi)
        {
            if (kind == ScaleGuideKind.Off) return false;
            return ((midi - root) % 12 + 12) % 12 == 0;
        }

        public static string DegreeLabel(ScaleGuideKind kind, int root, int midi)
        {
            if (kind == ScaleGuideKind.Off) return "";
            int rel = ((midi - root) % 12 + 12) % 12;
            switch (kind)
            {
                case ScaleGuideKind.Major: return MajorDegMap[rel];
                case ScaleGuideKind.Minor: return MinorDegMap[rel];
                case ScaleGuideKind.PentatonicMajor: return PentMajorDegMap[rel];
                case ScaleGuideKind.PentatonicMinor: return PentMinorDegMap[rel];
                case ScaleGuideKind.Chromatic: return ChromaticDegrees[rel];
                default: return "";
            }
        }

        public static void EvaluatePitch(float midi, ScaleGuideKind kind, int root,
                                         out int nearestMidi, out double cents, out bool inScale)
        {
            nearestMidi = (int)Math.Round(midi);
            cents = (midi - nearestMidi) * 100.0;
            inScale = (kind == ScaleGuideKind.Off) || Contains(kind, root, nearestMidi);
        }
    }

    internal sealed class LivePitchTrack
    {
        public const double Step = PitchMap.Step;
        public const int MaxFrames = 180000;
        const int InitialCapacity = 6000;

        float[] pitches = new float[InitialCapacity];
        int lastIndex = -1;
        float lastRecordedMidi = float.NaN;
        int validCount;

        public double OriginSeconds { get; private set; }
        public double Duration { get; private set; }
        public int Low { get; private set; }
        public int High { get; private set; }
        public float LastMidi { get; private set; }
        public int VoicedFrames { get; private set; }
        public int Count { get { return validCount; } }
        internal float[] Pitches { get { return pitches; } }

        public LivePitchTrack()
        {
            Reset();
        }

        public void Reset()
        {
            if (pitches.Length != InitialCapacity) pitches = new float[InitialCapacity];
            for (int i = 0; i < pitches.Length; i++) pitches[i] = float.NaN;
            OriginSeconds = 0;
            Duration = 0;
            validCount = 0;
            Low = 48;
            High = 72;
            LastMidi = float.NaN;
            VoicedFrames = 0;
            BreakPhrase();
        }

        public void BreakPhrase()
        {
            lastIndex = -1;
            lastRecordedMidi = float.NaN;
            LastMidi = float.NaN;
        }

        public int IndexOf(double seconds)
        {
            return (int)Math.Round((seconds - OriginSeconds) / Step);
        }

        public float At(double seconds)
        {
            int idx = IndexOf(seconds);
            if (idx < 0 || idx >= validCount) return float.NaN;
            return pitches[idx];
        }

        public float AtNearest(double seconds, double tolerance)
        {
            float exact = At(seconds);
            if (!float.IsNaN(exact) || tolerance <= 0) return exact;
            int center = IndexOf(seconds);
            int maxStep = (int)Math.Ceiling(tolerance / Step);
            for (int d = 1; d <= maxStep; d++)
            {
                if (d * Step > tolerance + 1e-9) break;
                int lo = center - d;
                if (lo >= 0 && lo < validCount && !float.IsNaN(pitches[lo])) return pitches[lo];
                int hi = center + d;
                if (hi >= 0 && hi < validCount && !float.IsNaN(pitches[hi])) return pitches[hi];
            }
            return float.NaN;
        }

        void EnsureIndex(int idx)
        {
            if (idx < pitches.Length) return;
            if (idx >= MaxFrames)
            {
                int half = MaxFrames / 2;
                while (idx >= MaxFrames)
                {
                    if (pitches.Length < MaxFrames)
                    {
                        var grown = new float[MaxFrames];
                        Array.Copy(pitches, grown, pitches.Length);
                        for (int i = pitches.Length; i < MaxFrames; i++) grown[i] = float.NaN;
                        pitches = grown;
                    }
                    Array.Copy(pitches, half, pitches, 0, MaxFrames - half);
                    for (int i = MaxFrames - half; i < MaxFrames; i++) pitches[i] = float.NaN;
                    OriginSeconds += half * Step;
                    lastIndex = lastIndex >= half ? lastIndex - half : -1;
                    if (lastIndex < 0) lastRecordedMidi = float.NaN;
                    validCount = Math.Max(0, validCount - half);
                    idx -= half;
                }
                return;
            }
            int nextSize = pitches.Length;
            while (nextSize <= idx && nextSize < MaxFrames)
                nextSize = Math.Min(MaxFrames, nextSize * 2);
            var resized = new float[nextSize];
            Array.Copy(pitches, resized, pitches.Length);
            for (int i = pitches.Length; i < nextSize; i++) resized[i] = float.NaN;
            pitches = resized;
        }

        public void Record(double seconds, float midi)
        {
            if (seconds < OriginSeconds) return;
            int idx = IndexOf(seconds);
            if (idx < 0) return;
            EnsureIndex(idx);
            idx = IndexOf(seconds);
            if (idx < 0 || idx >= pitches.Length) return;

            if (seconds > Duration) Duration = seconds;
            if (idx + 1 > validCount) validCount = idx + 1;

            if (float.IsNaN(midi))
            {
                pitches[idx] = float.NaN;
                LastMidi = float.NaN;
                lastIndex = -1;
                lastRecordedMidi = float.NaN;
                return;
            }

            if (lastIndex >= 0 && idx > lastIndex && idx - lastIndex <= 6 &&
                !float.IsNaN(lastRecordedMidi) && Math.Abs(midi - lastRecordedMidi) < 2.5f)
            {
                int span = idx - lastIndex;
                for (int k = lastIndex + 1; k < idx; k++)
                {
                    float t = (float)(k - lastIndex) / span;
                    pitches[k] = lastRecordedMidi + (midi - lastRecordedMidi) * t;
                }
            }

            pitches[idx] = midi;
            lastIndex = idx;
            lastRecordedMidi = midi;
            LastMidi = midi;
            VoicedFrames++;

            if (midi < Low + 2) Low = Math.Max(34, (int)Math.Floor(midi) - 2);
            if (midi > High - 2) High = Math.Min(96, (int)Math.Ceiling(midi) + 2);
        }
    }
}
