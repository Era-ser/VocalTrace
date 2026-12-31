using System;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace VocalTrace
{
    /// <summary>
    /// CPU-only ONNX Runtime (OrtApi v18) runner for RMVPE singing-pitch estimator
    /// (models\rmvpe_int8_static.onnx: DeepU-Net + BiGRU -> 360-bin pitch salience at 10 ms hop).
    /// Also produces exact librosa-compatible HTK/Slaney 128-band log-mel spectrograms at 16 kHz.
    /// </summary>
    internal sealed class RmvpeSession : IDisposable
    {
        internal const int SampleRate = 16000;
        internal const int Nfft = 1024;
        internal const int Hop = 160;
        internal const int HalfBins = Nfft / 2 + 1; // 513
        internal const int MelBins = 128;
        internal const int PitchBins = 360;
        internal const double Fmin = 30.0;
        internal const double Fmax = 8000.0;
        const int FloatType = 1;
        const uint ApiVersion = 18;

        internal static readonly string DefaultModel =
            Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "models", "rmvpe_int8_static.onnx");
        internal static bool Available { get { return File.Exists(DefaultModel); } }

        static readonly object environmentGate = new object();
        static readonly float[] Hann = BuildHann();
        static readonly float[][] MelFilter = BuildMelFilter();
        static readonly int[] BitRev = BuildBitRev(Nfft);
        static readonly double[] CosTbl = BuildTrig(Nfft, true);
        static readonly double[] SinTbl = BuildTrig(Nfft, false);

        static float[] BuildHann()
        {
            var w = new float[Nfft];
            for (int i = 0; i < Nfft; i++)
                w[i] = (float)(0.5 * (1.0 - Math.Cos(2.0 * Math.PI * i / Nfft)));
            return w;
        }
        static double HzToMelHtk(double hz) { return 2595.0 * Math.Log10(1.0 + hz / 700.0); }
        static double MelToHzHtk(double mel) { return 700.0 * (Math.Pow(10.0, mel / 2595.0) - 1.0); }

        // Exact librosa.filters.mel(sr=16000, n_fft=1024, n_mels=128, fmin=30, fmax=8000, htk=True, norm='slaney')
        static float[][] BuildMelFilter()
        {
            double mMin = HzToMelHtk(Fmin), mMax = HzToMelHtk(Fmax);
            var fpts = new double[MelBins + 2];
            for (int i = 0; i < fpts.Length; i++)
                fpts[i] = MelToHzHtk(mMin + (mMax - mMin) * i / (MelBins + 1));

            var basis = new float[MelBins][];
            for (int m = 0; m < MelBins; m++)
            {
                basis[m] = new float[HalfBins];
                double f0 = fpts[m], f1 = fpts[m + 1], f2 = fpts[m + 2];
                double dLo = f1 - f0, dHi = f2 - f1;
                double norm = 2.0 / (f2 - f0); // Slaney area normalization
                for (int k = 0; k < HalfBins; k++)
                {
                    double freq = k * (double)SampleRate / Nfft;
                    double lo = (freq - f0) / dLo;
                    double hi = (f2 - freq) / dHi;
                    double val = Math.Max(0.0, Math.Min(lo, hi)) * norm;
                    basis[m][k] = (float)val;
                }
            }
            return basis;
        }
        static int[] BuildBitRev(int n)
        {
            var br = new int[n];
            int bits = 0;
            while ((1 << bits) < n) bits++;
            for (int i = 0; i < n; i++)
            {
                int r = 0, x = i;
                for (int b = 0; b < bits; b++) { r = (r << 1) | (x & 1); x >>= 1; }
                br[i] = r;
            }
            return br;
        }
        static double[] BuildTrig(int n, bool isCos)
        {
            var t = new double[n / 2];
            for (int i = 0; i < n / 2; i++)
            {
                double ang = -2.0 * Math.PI * i / n;
                t[i] = isCos ? Math.Cos(ang) : Math.Sin(ang);
            }
            return t;
        }
        static void Fft1024(double[] re, double[] im)
        {
            for (int i = 0; i < Nfft; i++)
            {
                int j = BitRev[i];
                if (i < j)
                {
                    double tr = re[i]; re[i] = re[j]; re[j] = tr;
                    double ti = im[i]; im[i] = im[j]; im[j] = ti;
                }
            }
            for (int len = 2; len <= Nfft; len <<= 1)
            {
                int half = len >> 1;
                int step = Nfft / len;
                for (int i = 0; i < Nfft; i += len)
                {
                    int tw = 0;
                    for (int j = 0; j < half; j++)
                    {
                        double wr = CosTbl[tw], wi = SinTbl[tw];
                        int u = i + j, v = u + half;
                        double tr = wr * re[v] - wi * im[v];
                        double ti = wr * im[v] + wi * re[v];
                        re[v] = re[u] - tr; im[v] = im[u] - ti;
                        re[u] += tr;        im[u] += ti;
                        tw += step;
                    }
                }
            }
        }

        // Computes [1, 128, paddedFrames] log-mel matching RMVPE's PyTorch MelSpectrogram (center=True, reflect pad)
        internal static float[] ExtractLogMel(float[] audio, int start, int length, out int trueFrames, out int paddedFrames)
        {
            trueFrames = 1 + length / Hop;
            paddedFrames = ((trueFrames + 31) / 32) * 32;
            var mel = new float[MelBins * paddedFrames];
            const int half = Nfft / 2; // 512
            var re = new double[Nfft];
            var im = new double[Nfft];
            var mag = new float[HalfBins];

            for (int t = 0; t < trueFrames; t++)
            {
                int origin = t * Hop - half;
                for (int n = 0; n < Nfft; n++)
                {
                    int s = origin + n;
                    if (length > 1)
                    {
                        while (s < 0 || s >= length)
                        {
                            if (s < 0) s = -s;
                            if (s >= length) s = 2 * (length - 1) - s;
                        }
                    }
                    else s = 0;
                    re[n] = audio[start + s] * Hann[n];
                    im[n] = 0.0;
                }
                Fft1024(re, im);
                for (int k = 0; k < HalfBins; k++)
                    mag[k] = (float)Math.Sqrt(re[k] * re[k] + im[k] * im[k]);

                for (int m = 0; m < MelBins; m++)
                {
                    float[] w = MelFilter[m];
                    double sum = 0.0;
                    for (int k = 0; k < HalfBins; k++)
                        if (w[k] > 0f) sum += w[k] * mag[k];
                    mel[m * paddedFrames + t] = (float)Math.Log(sum < 1e-5 ? 1e-5 : sum);
                }
            }
            // Pad remaining frames up to multiple of 32 by reflecting (matching RVC rmvpe.py)
            if (paddedFrames > trueFrames)
            {
                for (int m = 0; m < MelBins; m++)
                {
                    int row = m * paddedFrames;
                    for (int t = trueFrames; t < paddedFrames; t++)
                    {
                        int src = 2 * (trueFrames - 1) - t;
                        if (src < 0) src = 0;
                        mel[row + t] = mel[row + src];
                    }
                }
            }
            return mel;
        }

        // ==================== ONNX RUNTIME BINDING (OrtApi v18) ====================
        readonly object gate = new object();
        readonly IntPtr api;
        IntPtr library, env, session, memory, allocator, inputName, outputName;

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern IntPtr LoadLibraryEx(string file, IntPtr reserved, uint flags);
        [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
        static extern IntPtr GetProcAddress(IntPtr module, string name);
        [DllImport("kernel32.dll")]
        static extern bool FreeLibrary(IntPtr module);

        delegate IntPtr GetApiBase();
        delegate IntPtr GetApi(uint version);
        delegate IntPtr GetErrorMessage(IntPtr status);
        delegate void Release(IntPtr obj);
        delegate IntPtr CreateEnv(int level, [MarshalAs(UnmanagedType.LPStr)] string logId, out IntPtr env);
        delegate IntPtr CreateSession(IntPtr env, [MarshalAs(UnmanagedType.LPWStr)] string file, IntPtr options, out IntPtr session);
        delegate IntPtr CreateHandle(out IntPtr handle);
        delegate IntPtr GetPointer(IntPtr obj, out IntPtr result);
        delegate IntPtr GetCount(IntPtr obj, out ulong count);
        delegate IntPtr GetName(IntPtr session, ulong index, IntPtr allocator, out IntPtr name);
        delegate IntPtr FreeName(IntPtr allocator, IntPtr name);
        delegate IntPtr SetThreads(IntPtr options, int threads);
        delegate IntPtr CreateMemory(int allocatorType, int memoryType, out IntPtr info);
        delegate IntPtr CreateTensor(IntPtr info, IntPtr data, ulong bytes, [In] long[] shape, ulong rank, int type, out IntPtr value);
        delegate IntPtr GetElementType(IntPtr info, out int type);
        delegate IntPtr GetDimensions(IntPtr info, [Out] long[] shape, ulong rank);
        delegate IntPtr Execute(IntPtr session, IntPtr options, ref IntPtr inputName, ref IntPtr input,
                                ulong inputs, ref IntPtr outputName, ulong outputs, ref IntPtr output);

        static T Bind<T>(IntPtr function) where T : class
        {
            if (function == IntPtr.Zero) throw new EntryPointNotFoundException(typeof(T).Name);
            return (T)(object)Marshal.GetDelegateForFunctionPointer(function, typeof(T));
        }
        T Api<T>(int slot) where T : class { return Bind<T>(Marshal.ReadIntPtr(api, slot * IntPtr.Size)); }
        void Check(IntPtr status)
        {
            if (status == IntPtr.Zero) return;
            try
            {
                IntPtr message = Api<GetErrorMessage>(2)(status);
                int length = 0;
                while (length < 4096 && Marshal.ReadByte(message, length) != 0) length++;
                var bytes = new byte[length];
                Marshal.Copy(message, bytes, 0, length);
                throw new InvalidOperationException("RMVPE / ONNX Runtime: " + Encoding.UTF8.GetString(bytes));
            }
            finally { Api<Release>(93)(status); }
        }

        public RmvpeSession(string modelPath = null)
        {
            modelPath = modelPath ?? DefaultModel;
            if (IntPtr.Size != 8) throw new PlatformNotSupportedException("RMVPE 需要 64 位进程。");
            if (!File.Exists(modelPath)) throw new FileNotFoundException("找不到 RMVPE 模型。", modelPath);
            string dll = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "engine", "onnxruntime.dll");
            library = LoadLibraryEx(dll, IntPtr.Zero, 0x100 | 0x800);
            if (library == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error());
            IntPtr options = IntPtr.Zero;
            try
            {
                IntPtr table = Bind<GetApiBase>(GetProcAddress(library, "OrtGetApiBase"))();
                api = Bind<GetApi>(Marshal.ReadIntPtr(table))(ApiVersion);
                if (api == IntPtr.Zero) throw new NotSupportedException("ONNX Runtime 版本过低。");
                lock (environmentGate) Check(Api<CreateEnv>(3)(3, "VocalTraceRMVPE", out env));
                Check(Api<CreateHandle>(10)(out options));
                int threads = Math.Max(1, Math.Min(4, Environment.ProcessorCount / 2));
                Check(Api<SetThreads>(24)(options, threads));
                Check(Api<CreateSession>(7)(env, Path.GetFullPath(modelPath), options, out session));
                Api<Release>(100)(options);
                options = IntPtr.Zero;

                ulong inputs, outputs;
                Check(Api<GetCount>(30)(session, out inputs));
                Check(Api<GetCount>(31)(session, out outputs));
                if (inputs != 1 || outputs != 1)
                    throw new InvalidDataException("RMVPE 模型输入输出数量不匹配。");
                Check(Api<CreateMemory>(69)(1, 0, out memory));
                Check(Api<CreateHandle>(78)(out allocator));
                Check(Api<GetName>(36)(session, 0, allocator, out inputName));
                Check(Api<GetName>(37)(session, 0, allocator, out outputName));
            }
            catch
            {
                if (options != IntPtr.Zero) Api<Release>(100)(options);
                Dispose();
                throw;
            }
        }

        // Runs RMVPE on a [1, 128, paddedFrames] log-mel and returns [trueFrames * 360] salience.
        public float[] RunMel(float[] mel, int paddedFrames, int trueFrames)
        {
            lock (gate)
            {
                if (library == IntPtr.Zero) throw new ObjectDisposedException("RmvpeSession");
                IntPtr input = IntPtr.Zero, output = IntPtr.Zero, shape = IntPtr.Zero;
                var pin = GCHandle.Alloc(mel, GCHandleType.Pinned);
                try
                {
                    long[] dims = { 1, MelBins, paddedFrames };
                    ulong bytes = (ulong)mel.Length * sizeof(float);
                    Check(Api<CreateTensor>(49)(memory, pin.AddrOfPinnedObject(), bytes, dims, 3, FloatType, out input));
                    Check(Api<Execute>(9)(session, IntPtr.Zero, ref inputName, ref input, 1, ref outputName, 1, ref output));
                    Check(Api<GetPointer>(65)(output, out shape));
                    int type; ulong rank;
                    Check(Api<GetElementType>(60)(shape, out type));
                    Check(Api<GetCount>(61)(shape, out rank));
                    if (type != FloatType || rank != 3) throw new InvalidDataException("RMVPE 输出张量类型不匹配。");
                    Check(Api<GetDimensions>(62)(shape, dims, rank));
                    if (dims[0] != 1 || dims[1] < trueFrames || dims[2] != PitchBins)
                        throw new InvalidDataException("RMVPE 输出尺寸不匹配。");
                    IntPtr data;
                    Check(Api<GetPointer>(51)(output, out data));
                    var result = new float[trueFrames * PitchBins];
                    Marshal.Copy(data, result, 0, result.Length);
                    return result;
                }
                finally
                {
                    if (shape != IntPtr.Zero) Api<Release>(99)(shape);
                    if (output != IntPtr.Zero) Api<Release>(96)(output);
                    if (input != IntPtr.Zero) Api<Release>(96)(input);
                    pin.Free();
                }
            }
        }

        // Runs RMVPE on a full 16 kHz mono track using overlapping chunks (8.0 s core + 1.6 s context pad per side)
        // to keep RAM bounded (<120 MB) and cross-chunk consistency near 100% on long songs.
        public void RunAudio(float[] audio16k, int targetFrames, CancellationToken cancel, Action<double> report,
                             float[] midi1, float[] conf1, float[] midi2, float[] conf2,
                             float[] rawSalienceSum1 = null)
        {
            const int CoreFrames = 800; // 8.0 s
            const int PadFrames = 160;  // 1.6 s
            for (int coreStart = 0; coreStart < targetFrames; coreStart += CoreFrames)
            {
                cancel.ThrowIfCancellationRequested();
                int coreEnd = Math.Min(targetFrames, coreStart + CoreFrames);
                int chunkStart = Math.Max(0, coreStart - PadFrames);
                int chunkEnd = Math.Min(targetFrames, coreEnd + PadFrames);
                int chunkFrames = chunkEnd - chunkStart;
                int chunkSamples = Math.Max(Hop, (chunkFrames - 1) * Hop);
                var chunkBuf = new float[chunkSamples];
                int srcStart = chunkStart * Hop;
                if (srcStart < audio16k.Length)
                {
                    int copyLen = Math.Min(chunkSamples, audio16k.Length - srcStart);
                    Array.Copy(audio16k, srcStart, chunkBuf, 0, copyLen);
                }
                int trueFrames, paddedFrames;
                float[] mel = ExtractLogMel(chunkBuf, 0, chunkSamples, out trueFrames, out paddedFrames);
                int needFrames = Math.Min(trueFrames, chunkFrames);
                float[] sal = RunMel(mel, paddedFrames, needFrames);

                int offsetInChunk = coreStart - chunkStart;
                int count = coreEnd - coreStart;
                for (int i = 0; i < count; i++)
                {
                    int cf = offsetInChunk + i;
                    int dst = coreStart + i;
                    if (cf >= needFrames) break;
                    DecodePeaks(sal, cf * PitchBins, dst, midi1, conf1, midi2, conf2, rawSalienceSum1);
                }
                if (report != null) report((double)coreEnd / targetFrames);
                cancel.ThrowIfCancellationRequested();
            }
        }

        internal static void DecodePeaks(float[] sal, int offset, int frame,
                                         float[] midi1, float[] conf1, float[] midi2, float[] conf2,
                                         float[] sum1 = null)
        {
            int peak1 = 0;
            float max1 = sal[offset];
            for (int k = 0; k < PitchBins; k++)
            {
                float v = sal[offset + k];
                if (float.IsNaN(v) || v < -0.01f || v > 1.01f)
                    throw new InvalidDataException("RMVPE 返回了无效的置信度。");
                if (v > max1) { max1 = v; peak1 = k; }
            }
            if (max1 > 1f) max1 = 1f;
            if (max1 < 0f) max1 = 0f;

            double s1 = 0, w1 = 0;
            int lo1 = Math.Max(0, peak1 - 4), hi1 = Math.Min(PitchBins - 1, peak1 + 4);
            for (int k = lo1; k <= hi1; k++)
            {
                float v = sal[offset + k];
                if (v < 0f) v = 0f;
                s1 += v;
                w1 += k * v;
            }
            if (sum1 != null) sum1[frame] = (float)s1;
            if (s1 > 1e-6 && max1 >= 0.02f)
            {
                float m1 = (float)(23.46061466 + 0.2 * w1 / s1);
                if (m1 >= 35.07f && m1 <= 87.49f)
                {
                    midi1[frame] = m1;
                    conf1[frame] = max1;
                }
            }

            if (midi2 == null || conf2 == null) return;
            int peak2 = -1;
            float max2 = 0.03f;
            for (int k = 0; k < PitchBins; k++)
            {
                if (Math.Abs(k - peak1) < 15) continue; // >= 3 semitones away
                float v = sal[offset + k];
                if (v < max2) continue;
                bool isLocal = (k == 0 || v >= sal[offset + k - 1]) && (k == PitchBins - 1 || v >= sal[offset + k + 1]);
                if (isLocal) { max2 = v; peak2 = k; }
            }
            if (peak2 >= 0)
            {
                if (max2 > 1f) max2 = 1f;
                double s2 = 0, w2 = 0;
                int lo2 = Math.Max(0, peak2 - 4), hi2 = Math.Min(PitchBins - 1, peak2 + 4);
                for (int k = lo2; k <= hi2; k++)
                {
                    float v = sal[offset + k];
                    if (v < 0f) v = 0f;
                    s2 += v;
                    w2 += k * v;
                }
                if (s2 > 1e-6)
                {
                    float m2 = (float)(23.46061466 + 0.2 * w2 / s2);
                    if (m2 >= 35.07f && m2 <= 87.49f)
                    {
                        midi2[frame] = m2;
                        conf2[frame] = max2;
                    }
                }
            }
        }

        void ReleaseName(IntPtr name)
        {
            if (name == IntPtr.Zero) return;
            IntPtr st = Api<FreeName>(76)(allocator, name);
            if (st != IntPtr.Zero) Api<Release>(93)(st);
        }

        public void Dispose()
        {
            lock (gate)
            {
                if (library == IntPtr.Zero) return;
                ReleaseName(inputName);
                ReleaseName(outputName);
                if (memory != IntPtr.Zero) Api<Release>(94)(memory);
                if (session != IntPtr.Zero) Api<Release>(95)(session);
                lock (environmentGate) { if (env != IntPtr.Zero) Api<Release>(92)(env); }
                FreeLibrary(library);
                library = IntPtr.Zero;
            }
        }
    }
}
