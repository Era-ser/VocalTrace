using System;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NAudio.Wave;

namespace VocalTrace
{
    /// <summary>
    /// On-device UVR-MDX-NET vocal/accompaniment separator (e.g. Kim_Vocal_2.onnx)
    /// running via DirectML GPU (engine\dml\onnxruntime.dll) with automatic fallback
    /// to CPU (engine\onnxruntime.dll, OrtApi v18, zero Python).
    /// Produces phase-coherent stems matching mix.wav sample-for-sample.
    /// </summary>
    internal sealed class MdxSeparator : IDisposable
    {
        internal const int Rate = 44100;
        internal const int Nfft = 7680;       // 512 * 3 * 5
        internal const int Hop = 1024;
        internal const int HalfBins = Nfft / 2 + 1; // 3841
        internal const int DimF = 3072;
        internal const int DimT = 256;
        internal const int ChunkSamples = Hop * (DimT - 1); // 261,120 samples (~5.921 s)
        internal const int Trim = Nfft / 2;                 // 3,840 samples
        internal const int Fade = 4096;                     // Crossfade overlap between chunks
        internal const int StepSamples = ChunkSamples - 2 * Trim - Fade; // 249,344 samples (~5.654 s)
        internal static int DefaultGpuBatch = 2;
        internal static bool LastUsedGpu { get; private set; }
        internal bool UsingGpu { get; private set; }

        // Default model file placed in models/ (falls back to Spleeter if absent)
        internal static readonly string DefaultModel =
            Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "models", "Kim_Vocal_2.onnx");
        internal static bool Available { get { return File.Exists(DefaultModel); } }

        static int ResolveCpuThreads(bool background)
        {
            int cap = background ? 3 : 6;
            int div = background ? 4 : 2;
            return Math.Max(1, Math.Min(cap, Environment.ProcessorCount / div));
        }

        const int FloatType = 1;
        const uint ApiVersion = 18;
        static readonly object environmentGate = new object();

        // Precomputed periodic Hann window and mixed-radix 7680 = 15 * 512 FFT tables
        static readonly float[] Hann = BuildHann(Nfft);
        static readonly int[] BitRev512 = BuildBitRev(512);
        static readonly double[] Cos512 = BuildTrig(512, true);
        static readonly double[] Sin512 = BuildTrig(512, false);
        // Twiddle tables for W_7680^(k*r), k in [0..511], r in [0..14]
        static readonly double[] TwCosFwd = BuildTwiddle(true);
        static readonly double[] TwSinFwd = BuildTwiddle(false);
        // 15-point DFT matrices (15 x 15)
        static readonly double[] Dft15Cos = BuildDft15(true);
        static readonly double[] Dft15Sin = BuildDft15(false);

        static float[] BuildHann(int n)
        {
            var w = new float[n];
            for (int i = 0; i < n; i++)
                w[i] = (float)(0.5 * (1.0 - Math.Cos(2.0 * Math.PI * i / n)));
            return w;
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
        static double[] BuildTwiddle(bool isCos)
        {
            var t = new double[512 * 15];
            for (int r = 0; r < 15; r++)
            {
                for (int k = 0; k < 512; k++)
                {
                    double ang = -2.0 * Math.PI * r * k / Nfft;
                    t[r * 512 + k] = isCos ? Math.Cos(ang) : Math.Sin(ang);
                }
            }
            return t;
        }
        static double[] BuildDft15(bool isCos)
        {
            var t = new double[15 * 15];
            for (int q = 0; q < 15; q++)
            {
                for (int r = 0; r < 15; r++)
                {
                    double ang = -2.0 * Math.PI * q * r / 15.0;
                    t[q * 15 + r] = isCos ? Math.Cos(ang) : Math.Sin(ang);
                }
            }
            return t;
        }

        // In-place 512-point radix-2 FFT
        static void Fft512(double[] re, double[] im, int offset, bool inverse)
        {
            for (int i = 0; i < 512; i++)
            {
                int j = BitRev512[i];
                if (i < j)
                {
                    double tr = re[offset + i]; re[offset + i] = re[offset + j]; re[offset + j] = tr;
                    double ti = im[offset + i]; im[offset + i] = im[offset + j]; im[offset + j] = ti;
                }
            }
            for (int len = 2; len <= 512; len <<= 1)
            {
                int half = len >> 1;
                int step = 512 / len;
                for (int i = 0; i < 512; i += len)
                {
                    int tw = 0;
                    for (int j = 0; j < half; j++)
                    {
                        double wr = Cos512[tw];
                        double wi = inverse ? -Sin512[tw] : Sin512[tw];
                        int u = offset + i + j;
                        int v = u + half;
                        double tr = wr * re[v] - wi * im[v];
                        double ti = wr * im[v] + wi * re[v];
                        re[v] = re[u] - tr; im[v] = im[u] - ti;
                        re[u] += tr;        im[u] += ti;
                        tw += step;
                    }
                }
            }
        }

        // Mixed-radix N=7680 = 15 * 512 complex FFT/IFFT using caller-owned scratch buffers (thread-safe).
        internal static void Fft7680(double[] inRe, double[] inIm, double[] outRe, double[] outIm,
                                     double[] subRe, double[] subIm, bool inverse)
        {
            // Step 1: 15 strided 512-point FFTs: x_r[m] = x[15*m + r]
            for (int r = 0; r < 15; r++)
            {
                int bOff = r * 512;
                for (int m = 0; m < 512; m++)
                {
                    int src = m * 15 + r;
                    subRe[bOff + m] = inRe[src];
                    subIm[bOff + m] = inIm[src];
                }
                Fft512(subRe, subIm, bOff, inverse);
                // Multiply by twiddle W_7680^(+-r*k)
                if (r > 0)
                {
                    for (int k = 1; k < 512; k++)
                    {
                        double wr = TwCosFwd[bOff + k];
                        double wi = inverse ? -TwSinFwd[bOff + k] : TwSinFwd[bOff + k];
                        double vr = subRe[bOff + k], vi = subIm[bOff + k];
                        subRe[bOff + k] = vr * wr - vi * wi;
                        subIm[bOff + k] = vr * wi + vi * wr;
                    }
                }
            }

            // Step 2: 512 15-point DFTs across r=0..14 -> X[512*q + k]
            double invN = inverse ? (1.0 / Nfft) : 1.0;
            for (int k = 0; k < 512; k++)
            {
                for (int q = 0; q < 15; q++)
                {
                    double sr = 0.0, si = 0.0;
                    int qOff = q * 15;
                    for (int r = 0; r < 15; r++)
                    {
                        double wr = Dft15Cos[qOff + r];
                        double wi = inverse ? -Dft15Sin[qOff + r] : Dft15Sin[qOff + r];
                        double vr = subRe[r * 512 + k];
                        double vi = subIm[r * 512 + k];
                        sr += vr * wr - vi * wi;
                        si += vr * wi + vi * wr;
                    }
                    int dst = q * 512 + k;
                    outRe[dst] = sr * invN;
                    outIm[dst] = si * invN;
                }
            }
        }

        // Fast dual-real STFT for one stereo chunk: packs L + i*R into a single complex FFT!
        static void ComputeChunkStft(float[] padL, float[] padR, float[] modelInput, int dstOffset, int threads)
        {
            const int plane = DimF * DimT;
            var opts = new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, threads) };
            Parallel.For(0, DimT, opts,
                () => new StftScratch(),
                (t, state, sc) =>
                {
                    int start = t * Hop;
                    for (int n = 0; n < Nfft; n++)
                    {
                        float w = Hann[n];
                        sc.inRe[n] = padL[start + n] * w;
                        sc.inIm[n] = padR[start + n] * w;
                    }
                    Fft7680(sc.inRe, sc.inIm, sc.outRe, sc.outIm, sc.subRe, sc.subIm, false);

                    // Unpack two real FFTs from Z = L + i*R:
                    //   L[k] = 0.5 * (Z[k] + conj(Z[N-k]))
                    //   R[k] = -0.5i * (Z[k] - conj(Z[N-k]))
                    for (int k = 0; k < DimF; k++)
                    {
                        int nk = k == 0 ? 0 : (Nfft - k);
                        double zr = sc.outRe[k], zi = sc.outIm[k];
                        double znr = sc.outRe[nk], zni = sc.outIm[nk];
                        double lr = 0.5 * (zr + znr);
                        double li = 0.5 * (zi - zni);
                        double rr = 0.5 * (zi + zni);
                        double ri = 0.5 * (znr - zr);
                        int idx = dstOffset + k * DimT + t;
                        modelInput[idx] = (float)lr;
                        modelInput[plane + idx] = (float)li;
                        modelInput[2 * plane + idx] = (float)rr;
                        modelInput[3 * plane + idx] = (float)ri;
                    }
                    return sc;
                },
                sc => { });
        }

        // Fast dual-real ISTFT for one stereo chunk: packs L + i*R into a single inverse complex FFT!
        static void ComputeChunkIstft(float[] modelOutput, int srcOffset, float[] outL, float[] outR, float[] normOut,
                                      float[][] frameL, float[][] frameR, int threads)
        {
            const int plane = DimF * DimT;
            var opts = new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, threads) };
            Parallel.For(0, DimT, opts,
                () => new StftScratch(),
                (t, state, sc) =>
                {
                    Array.Clear(sc.inRe, 0, Nfft);
                    Array.Clear(sc.inIm, 0, Nfft);
                    // Pack Z[k] = L[k] + i * R[k] for k in [0..DimF-1]; bins DimF..HalfBins-1 remain 0.
                    // For negative freqs (N-k): Z[N-k] = conj(L[k]) + i * conj(R[k])
                    for (int k = 0; k < DimF; k++)
                    {
                        int idx = srcOffset + k * DimT + t;
                        double lr = modelOutput[idx];
                        double li = modelOutput[plane + idx];
                        double rr = modelOutput[2 * plane + idx];
                        double ri = modelOutput[3 * plane + idx];
                        sc.inRe[k] = lr - ri;
                        sc.inIm[k] = li + rr;
                        if (k > 0)
                        {
                            int nk = Nfft - k;
                            sc.inRe[nk] = lr + ri;
                            sc.inIm[nk] = -li + rr;
                        }
                    }
                    Fft7680(sc.inRe, sc.inIm, sc.outRe, sc.outIm, sc.subRe, sc.subIm, true);
                    float[] dstL = frameL[t];
                    float[] dstR = frameR[t];
                    for (int n = 0; n < Nfft; n++)
                    {
                        float w = Hann[n];
                        dstL[n] = (float)sc.outRe[n] * w;
                        dstR[n] = (float)sc.outIm[n] * w;
                    }
                    return sc;
                },
                sc => { });

            Array.Clear(outL, 0, outL.Length);
            Array.Clear(outR, 0, outR.Length);
            Array.Clear(normOut, 0, normOut.Length);
            for (int t = 0; t < DimT; t++)
            {
                int start = t * Hop;
                float[] srcL = frameL[t];
                float[] srcR = frameR[t];
                for (int n = 0; n < Nfft; n++)
                {
                    float w = Hann[n];
                    outL[start + n] += srcL[n];
                    outR[start + n] += srcR[n];
                    normOut[start + n] += w * w;
                }
            }
            for (int i = 0; i < outL.Length; i++)
            {
                float d = normOut[i];
                if (d > 1e-6f)
                {
                    float inv = 1.0f / d;
                    outL[i] *= inv;
                    outR[i] *= inv;
                }
                else
                {
                    outL[i] = 0f;
                    outR[i] = 0f;
                }
            }
        }

        sealed class StftScratch
        {
            public readonly double[] inRe = new double[Nfft];
            public readonly double[] inIm = new double[Nfft];
            public readonly double[] outRe = new double[Nfft];
            public readonly double[] outIm = new double[Nfft];
            public readonly double[] subRe = new double[Nfft];
            public readonly double[] subIm = new double[Nfft];
        }

        // Round-trip self-test for STFT -> ISTFT identity (called by AnalysisTests)
        internal static double SelfTestStftRoundTrip()
        {
            var padL = new float[ChunkSamples + Nfft];
            var padR = new float[ChunkSamples + Nfft];
            for (int i = 0; i < ChunkSamples; i++)
            {
                double t = i / (double)Rate;
                // Keep all components <= 14 kHz (below DimF=3072 cutoff at 17.64 kHz)
                padL[Trim + i] = (float)(0.35 * Math.Sin(2 * Math.PI * 440 * t) + 0.20 * Math.Sin(2 * Math.PI * 1320 * t) + 0.10 * Math.Sin(2 * Math.PI * 9500 * t));
                padR[Trim + i] = (float)(0.35 * Math.Sin(2 * Math.PI * 330 * t) + 0.15 * Math.Sin(2 * Math.PI * 2200 * t) + 0.10 * Math.Sin(2 * Math.PI * 14000 * t));
            }
            var buf = new float[4 * DimF * DimT];
            ComputeChunkStft(padL, padR, buf, 0, ResolveCpuThreads(false));
            var outL = new float[ChunkSamples + Nfft];
            var outR = new float[ChunkSamples + Nfft];
            var norm = new float[ChunkSamples + Nfft];
            var frameL = new float[DimT][];
            var frameR = new float[DimT][];
            for (int t = 0; t < DimT; t++) { frameL[t] = new float[Nfft]; frameR[t] = new float[Nfft]; }
            ComputeChunkIstft(buf, 0, outL, outR, norm, frameL, frameR, ResolveCpuThreads(false));
            double err = 0;
            for (int i = Trim; i < ChunkSamples - Trim; i++)
            {
                double dL = Math.Abs(outL[Trim + i] - padL[Trim + i]);
                double dR = Math.Abs(outR[Trim + i] - padR[Trim + i]);
                if (dL > err) err = dL;
                if (dR > err) err = dR;
            }
            return err;
        }

        // ==================== ONNX RUNTIME BINDING (OrtApi v18) ====================
        readonly object gate = new object();
        IntPtr api;
        IntPtr dmlLibrary, library, env, session, memory, allocator, inputName, outputName;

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
        delegate IntPtr SetExecutionMode(IntPtr options, int mode);
        delegate IntPtr NoArgOptions(IntPtr options);
        delegate IntPtr AppendDmlProvider(IntPtr options, int deviceId);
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
        T Api<T>(int slot) where T : class
        {
            return Bind<T>(Marshal.ReadIntPtr(api, slot * IntPtr.Size));
        }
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
                throw new InvalidOperationException("MDX-Net / ONNX Runtime: " + Encoding.UTF8.GetString(bytes));
            }
            finally { Api<Release>(93)(status); }
        }

        public MdxSeparator(string modelPath = null, bool preferGpu = true)
        {
            modelPath = modelPath ?? DefaultModel;
            if (IntPtr.Size != 8) throw new PlatformNotSupportedException("MDX-Net 需要 64 位进程。");
            if (!File.Exists(modelPath)) throw new FileNotFoundException("找不到 MDX-Net 模型。", modelPath);

            string baseDir = AppDomain.CurrentDomain.BaseDirectory;
            string dmlDir = Path.Combine(baseDir, "engine", "dml");
            string dmlOrtDll = Path.Combine(dmlDir, "onnxruntime.dll");
            string dmlDll = Path.Combine(dmlDir, "DirectML.dll");
            int cpuThreads = ResolveCpuThreads(Thread.CurrentThread.Priority == ThreadPriority.BelowNormal);

            if (preferGpu && File.Exists(dmlOrtDll) && File.Exists(dmlDll))
            {
                try
                {
                    InitRuntime(modelPath, dmlOrtDll, dmlDll, true, cpuThreads);
                    UsingGpu = true;
                    return;
                }
                catch
                {
                    // Transparent fallback to standard CPU engine\onnxruntime.dll
                    ReleaseResources();
                }
            }

            string cpuDll = Path.Combine(baseDir, "engine", "onnxruntime.dll");
            try
            {
                InitRuntime(modelPath, cpuDll, null, false, cpuThreads);
                UsingGpu = false;
            }
            catch
            {
                ReleaseResources();
                throw;
            }
        }

        void InitRuntime(string modelPath, string ortDll, string directMlPath, bool useDml, int cpuThreads)
        {
            if (useDml)
            {
                // Preload sibling DirectML.dll explicitly so ORT's delay-loaded dependency binds to engine\dml\.
                dmlLibrary = LoadLibraryEx(directMlPath, IntPtr.Zero, 0x100 | 0x800);
                if (dmlLibrary == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error());
            }
            library = LoadLibraryEx(ortDll, IntPtr.Zero, 0x100 | 0x800);
            if (library == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error());

            IntPtr options = IntPtr.Zero;
            try
            {
                IntPtr appendDmlFn = IntPtr.Zero;
                if (useDml)
                {
                    appendDmlFn = GetProcAddress(library, "OrtSessionOptionsAppendExecutionProvider_DML");
                    if (appendDmlFn == IntPtr.Zero)
                        throw new EntryPointNotFoundException("OrtSessionOptionsAppendExecutionProvider_DML");
                }

                IntPtr table = Bind<GetApiBase>(GetProcAddress(library, "OrtGetApiBase"))();
                api = Bind<GetApi>(Marshal.ReadIntPtr(table))(ApiVersion);
                if (api == IntPtr.Zero) throw new NotSupportedException("ONNX Runtime 版本过低。");
                lock (environmentGate) Check(Api<CreateEnv>(3)(3, "VocalTraceMDX", out env));
                Check(Api<CreateHandle>(10)(out options));

                if (useDml)
                {
                    // Required by DirectML EP (verified OrtApi v18+ slots from onnxruntime_c_api.h:
                    // DisableMemPattern = 17, SetSessionExecutionMode = 13, ORT_SEQUENTIAL = 0).
                    Check(Api<NoArgOptions>(17)(options));
                    Check(Api<SetExecutionMode>(13)(options, 0));
                    Check(Bind<AppendDmlProvider>(appendDmlFn)(options, 0));
                }
                else
                {
                    Check(Api<SetThreads>(24)(options, cpuThreads));
                }

                Check(Api<CreateSession>(7)(env, Path.GetFullPath(modelPath), options, out session));
                Api<Release>(100)(options);
                options = IntPtr.Zero;

                ulong inputs, outputs;
                Check(Api<GetCount>(30)(session, out inputs));
                Check(Api<GetCount>(31)(session, out outputs));
                if (inputs != 1 || outputs != 1)
                    throw new InvalidDataException("MDX-Net 模型输入输出数量不匹配。");
                Check(Api<CreateMemory>(69)(1, 0, out memory));
                Check(Api<CreateHandle>(78)(out allocator));
                Check(Api<GetName>(36)(session, 0, allocator, out inputName));
                Check(Api<GetName>(37)(session, 0, allocator, out outputName));
            }
            catch
            {
                if (options != IntPtr.Zero && api != IntPtr.Zero) Api<Release>(100)(options);
                throw;
            }
        }

        void RunModel(float[] inputSpec, float[] outputSpec, int batch)
        {
            lock (gate)
            {
                if (library == IntPtr.Zero) throw new ObjectDisposedException("MdxSeparator");
                const int chunkLen = 4 * DimF * DimT;
                if (batch < 1 || inputSpec.Length < batch * chunkLen || outputSpec.Length < batch * chunkLen)
                    throw new ArgumentOutOfRangeException("batch");
                IntPtr input = IntPtr.Zero, output = IntPtr.Zero, shape = IntPtr.Zero;
                var pin = GCHandle.Alloc(inputSpec, GCHandleType.Pinned);
                try
                {
                    long[] dims = { batch, 4, DimF, DimT };
                    ulong bytes = (ulong)(batch * chunkLen) * sizeof(float);
                    Check(Api<CreateTensor>(49)(memory, pin.AddrOfPinnedObject(), bytes, dims, 4, FloatType, out input));
                    Check(Api<Execute>(9)(session, IntPtr.Zero, ref inputName, ref input, 1, ref outputName, 1, ref output));
                    Check(Api<GetPointer>(65)(output, out shape));
                    int type; ulong rank;
                    Check(Api<GetElementType>(60)(shape, out type));
                    Check(Api<GetCount>(61)(shape, out rank));
                    if (type != FloatType || rank != 4) throw new InvalidDataException("MDX-Net 输出张量类型不匹配。");
                    Check(Api<GetDimensions>(62)(shape, dims, rank));
                    if (dims[0] != batch || dims[1] != 4 || dims[2] != DimF || dims[3] != DimT)
                        throw new InvalidDataException("MDX-Net 输出尺寸不匹配。");
                    IntPtr data;
                    Check(Api<GetPointer>(51)(output, out data));
                    Marshal.Copy(data, outputSpec, 0, batch * chunkLen);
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

        static void FillMirroredPad(float[] mixL, float[] mixR, int totalFrames, int chunkIdx, float[] padL, float[] padR)
        {
            int coreStart = chunkIdx * StepSamples;
            int chunkOrigin = coreStart - Trim;
            int padLen = ChunkSamples + Nfft;
            for (int i = 0; i < padLen; i++)
            {
                int src = chunkOrigin - Trim + i;
                if (totalFrames > 1)
                {
                    while (src < 0 || src >= totalFrames)
                    {
                        if (src < 0) src = -src;
                        if (src >= totalFrames) src = 2 * (totalFrames - 1) - src;
                    }
                }
                else src = 0;
                padL[i] = mixL[src];
                padR[i] = mixR[src];
            }
        }

        static void AccumulateChunk(float[] outL, float[] outR, float[] vocalL, float[] vocalR, float[] vocalW,
                                    int totalFrames, int coreValid, int numChunks, int chunkIdx)
        {
            int coreStart = chunkIdx * StepSamples;
            int copyLen = Math.Min(coreValid, totalFrames - coreStart);
            if (copyLen <= 0) return;
            for (int i = 0; i < copyLen; i++)
            {
                int dst = coreStart + i;
                float w = 1.0f;
                if (chunkIdx > 0 && i < Fade)
                    w = 0.5f * (1.0f - (float)Math.Cos(Math.PI * (i + 0.5) / Fade));
                else if (chunkIdx + 1 < numChunks && i >= coreValid - Fade)
                {
                    int tail = coreValid - 1 - i;
                    w = 0.5f * (1.0f - (float)Math.Cos(Math.PI * (tail + 0.5) / Fade));
                }
                vocalL[dst] += outL[Trim + Trim + i] * w;
                vocalR[dst] += outR[Trim + Trim + i] * w;
                vocalW[dst] += w;
            }
        }

        static void PrepareBatch(float[] mixL, float[] mixR, int totalFrames, int firstChunk, int validCount,
                                 int batchSize, float[] padL, float[] padR, float[] specIn, int stftThreads,
                                 CancellationToken cancel)
        {
            const int chunkSpecLen = 4 * DimF * DimT;
            for (int i = 0; i < validCount; i++)
            {
                cancel.ThrowIfCancellationRequested();
                FillMirroredPad(mixL, mixR, totalFrames, firstChunk + i, padL, padR);
                ComputeChunkStft(padL, padR, specIn, i * chunkSpecLen, stftThreads);
            }
            if (validCount < batchSize)
                Array.Clear(specIn, validCount * chunkSpecLen, (batchSize - validCount) * chunkSpecLen);
        }

        static void FinishBatch(float[] specOut, int firstChunk, int validCount, int coreValid, int numChunks,
                                int totalFrames, float[] vocalL, float[] vocalR, float[] vocalW,
                                float[] outL, float[] outR, float[] normBuf, float[][] frameL, float[][] frameR,
                                int stftThreads, CancellationToken cancel)
        {
            const int chunkSpecLen = 4 * DimF * DimT;
            for (int i = 0; i < validCount; i++)
            {
                cancel.ThrowIfCancellationRequested();
                ComputeChunkIstft(specOut, i * chunkSpecLen, outL, outR, normBuf, frameL, frameR, stftThreads);
                AccumulateChunk(outL, outR, vocalL, vocalR, vocalW, totalFrames, coreValid, numChunks, firstChunk + i);
            }
        }

        public static void Separate(string mixPath, string voicePath, string accPath,
                                    CancellationToken cancel, Action<int, string> progress,
                                    string modelPath = null, float compensate = 1.009f,
                                    bool preferGpu = true, int maxGpuBatch = 0)
        {
            modelPath = modelPath ?? DefaultModel;
            int stftThreads = ResolveCpuThreads(Thread.CurrentThread.Priority == ThreadPriority.BelowNormal);
            progress(9, "正在加载 UVR-MDX-NET 高精度人声分离模型");
            MdxSeparator sep = new MdxSeparator(modelPath, preferGpu);
            LastUsedGpu = sep.UsingGpu;
            try
            {
                using (var reader = new WaveFileReader(mixPath))
                {
                    if (reader.WaveFormat.SampleRate != Rate || reader.WaveFormat.Channels != 2 || reader.WaveFormat.BitsPerSample != 16)
                        throw new InvalidDataException("MDX-Net 输入需为 44.1kHz 16-bit 立体声 WAV。");
                    int totalFrames = checked((int)(reader.Length / 4));
                    var mixL = new float[totalFrames];
                    var mixR = new float[totalFrames];
                    var rawBuf = new byte[65536];
                    int fPos = 0, got;
                    while ((got = reader.Read(rawBuf, 0, rawBuf.Length)) > 0)
                    {
                        cancel.ThrowIfCancellationRequested();
                        int frames = got / 4;
                        for (int i = 0; i < frames; i++)
                        {
                            short l = (short)(rawBuf[i * 4] | (rawBuf[i * 4 + 1] << 8));
                            short r = (short)(rawBuf[i * 4 + 2] | (rawBuf[i * 4 + 3] << 8));
                            mixL[fPos] = l / 32768f;
                            mixR[fPos] = r / 32768f;
                            fPos++;
                        }
                    }

                    const int chunkSpecLen = 4 * DimF * DimT;
                    int coreValid = ChunkSamples - 2 * Trim;
                    int numChunks = totalFrames <= coreValid ? 1 : 1 + (totalFrames - coreValid + StepSamples - 1) / StepSamples;
                    int desiredBatch = sep.UsingGpu ? (maxGpuBatch > 0 ? maxGpuBatch : DefaultGpuBatch) : 1;
                    int activeBatch = Math.Max(1, Math.Min(desiredBatch, numChunks));
                    int numBatches = (numChunks + activeBatch - 1) / activeBatch;

                    var padL = new float[ChunkSamples + Nfft];
                    var padR = new float[ChunkSamples + Nfft];
                    var outL = new float[ChunkSamples + Nfft];
                    var outR = new float[ChunkSamples + Nfft];
                    var normBuf = new float[ChunkSamples + Nfft];
                    var frameL = new float[DimT][];
                    var frameR = new float[DimT][];
                    for (int t = 0; t < DimT; t++) { frameL[t] = new float[Nfft]; frameR[t] = new float[Nfft]; }

                    var vocalL = new float[totalFrames];
                    var vocalR = new float[totalFrames];
                    var vocalW = new float[totalFrames];

                    if (sep.UsingGpu && numBatches >= 2)
                    {
                        // Double-buffered CPU/GPU pipeline: while GPU runs batch b, CPU executes
                        // ISTFT+accumulate(b-1) and mirror-pad+STFT(b+1) with zero shared buffer contention.
                        var specInA = new float[activeBatch * chunkSpecLen];
                        var specInB = new float[activeBatch * chunkSpecLen];
                        var specOutA = new float[activeBatch * chunkSpecLen];
                        var specOutB = new float[activeBatch * chunkSpecLen];
                        float[] curIn = specInA, nextIn = specInB;
                        float[] curOut = specOutA, prevOut = specOutB;
                        float[] singleIn = null, singleOut = null;

                        int first0 = 0;
                        int count0 = Math.Min(activeBatch, numChunks);
                        PrepareBatch(mixL, mixR, totalFrames, first0, count0, activeBatch, padL, padR, curIn, stftThreads, cancel);

                        int prevFirst = -1, prevCount = 0;
                        for (int b = 0; b < numBatches; b++)
                        {
                            cancel.ThrowIfCancellationRequested();
                            int first = b * activeBatch;
                            int validCount = Math.Min(activeBatch, numChunks - first);
                            int nextFirst = (b + 1) * activeBatch;
                            int nextCount = b + 1 < numBatches ? Math.Min(activeBatch, numChunks - nextFirst) : 0;

                            progress(10 + (int)(68.0 * first / numChunks),
                                String.Format(sep.UsingGpu ? "正在用 MDX-Net (GPU) 精分人声与伴奏  ·  第 {0} / {1} 段"
                                                           : "正在用 MDX-Net 精分人声与伴奏  ·  第 {0} / {1} 段",
                                    first + 1, numChunks));

                            int capPrevFirst = prevFirst, capPrevCount = prevCount;
                            float[] capPrevOut = prevOut, capNextIn = nextIn;
                            Task cpuTask = null;
                            if (capPrevCount > 0 || nextCount > 0)
                            {
                                cpuTask = Task.Run(() =>
                                {
                                    if (capPrevCount > 0)
                                        FinishBatch(capPrevOut, capPrevFirst, capPrevCount, coreValid, numChunks,
                                            totalFrames, vocalL, vocalR, vocalW, outL, outR, normBuf, frameL, frameR, stftThreads, cancel);
                                    if (nextCount > 0)
                                        PrepareBatch(mixL, mixR, totalFrames, nextFirst, nextCount, activeBatch, padL, padR, capNextIn, stftThreads, cancel);
                                });
                            }

                            Exception gpuErr = null;
                            try
                            {
                                RunBatchWithFallback(ref sep, modelPath, curIn, curOut, activeBatch, validCount,
                                    ref singleIn, ref singleOut, cancel);
                            }
                            catch (Exception ex) { gpuErr = ex; }

                            if (cpuTask != null)
                            {
                                try { cpuTask.GetAwaiter().GetResult(); }
                                catch { if (gpuErr == null) throw; }
                            }
                            if (gpuErr != null)
                                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(gpuErr).Throw();

                            prevFirst = first;
                            prevCount = validCount;
                            float[] tmpIn = curIn; curIn = nextIn; nextIn = tmpIn;
                            float[] tmpOut = curOut; curOut = prevOut; prevOut = tmpOut;
                        }

                        if (prevCount > 0)
                            FinishBatch(prevOut, prevFirst, prevCount, coreValid, numChunks,
                                totalFrames, vocalL, vocalR, vocalW, outL, outR, normBuf, frameL, frameR, stftThreads, cancel);
                    }
                    else
                    {
                        var specIn = new float[activeBatch * chunkSpecLen];
                        var specOut = new float[activeBatch * chunkSpecLen];
                        float[] singleIn = null, singleOut = null;

                        for (int b = 0; b < numBatches; b++)
                        {
                            cancel.ThrowIfCancellationRequested();
                            int first = b * activeBatch;
                            int validCount = Math.Min(activeBatch, numChunks - first);
                            progress(10 + (int)(68.0 * first / numChunks),
                                String.Format(sep.UsingGpu ? "正在用 MDX-Net (GPU) 精分人声与伴奏  ·  第 {0} / {1} 段"
                                                           : "正在用 MDX-Net 精分人声与伴奏  ·  第 {0} / {1} 段",
                                    first + 1, numChunks));
                            PrepareBatch(mixL, mixR, totalFrames, first, validCount, activeBatch, padL, padR, specIn, stftThreads, cancel);
                            cancel.ThrowIfCancellationRequested();
                            RunBatchWithFallback(ref sep, modelPath, specIn, specOut, activeBatch, validCount,
                                ref singleIn, ref singleOut, cancel);
                            cancel.ThrowIfCancellationRequested();
                            FinishBatch(specOut, first, validCount, coreValid, numChunks,
                                totalFrames, vocalL, vocalR, vocalW, outL, outR, normBuf, frameL, frameR, stftThreads, cancel);
                        }
                    }

                    // Write phase-coherent 16-bit stereo WAVs with exact byte length matching mix.wav
                    var fmt = new WaveFormat(Rate, 16, 2);
                    var vBytes = new byte[65536];
                    var aBytes = new byte[65536];
                    using (var vw = new WaveFileWriter(voicePath, fmt))
                    using (var aw = new WaveFileWriter(accPath, fmt))
                    {
                        int idx = 0;
                        while (idx < totalFrames)
                        {
                            int batch = Math.Min(16384, totalFrames - idx);
                            for (int i = 0; i < batch; i++)
                            {
                                int k = idx + i;
                                float invW = vocalW[k] > 1e-6f ? (1.0f / vocalW[k]) : 0f;
                                float vl = vocalL[k] * invW * compensate;
                                float vr = vocalR[k] * invW * compensate;
                                float al = mixL[k] - vl;
                                float ar = mixR[k] - vr;

                                WriteInt16(vBytes, i * 4, vl);
                                WriteInt16(vBytes, i * 4 + 2, vr);
                                WriteInt16(aBytes, i * 4, al);
                                WriteInt16(aBytes, i * 4 + 2, ar);
                            }
                            vw.Write(vBytes, 0, batch * 4);
                            aw.Write(aBytes, 0, batch * 4);
                            idx += batch;
                        }
                    }
                    progress(79, "人声与伴奏分离完成");
                }
            }
            finally
            {
                if (sep != null) sep.Dispose();
            }
        }

        static void RunBatchWithFallback(ref MdxSeparator sep, string modelPath, float[] specIn, float[] specOut,
                                         int activeBatch, int validCount, ref float[] singleIn, ref float[] singleOut,
                                         CancellationToken cancel)
        {
            const int chunkSpecLen = 4 * DimF * DimT;
            if (!sep.UsingGpu)
            {
                // In CPU fallback mode after mid-song switch, activeBatch may still exceed 1.
                if (activeBatch == 1)
                {
                    sep.RunModel(specIn, specOut, 1);
                    return;
                }
                if (singleIn == null) { singleIn = new float[chunkSpecLen]; singleOut = new float[chunkSpecLen]; }
                for (int i = 0; i < validCount; i++)
                {
                    cancel.ThrowIfCancellationRequested();
                    Buffer.BlockCopy(specIn, i * chunkSpecLen * sizeof(float), singleIn, 0, chunkSpecLen * sizeof(float));
                    sep.RunModel(singleIn, singleOut, 1);
                    Buffer.BlockCopy(singleOut, 0, specOut, i * chunkSpecLen * sizeof(float), chunkSpecLen * sizeof(float));
                }
                return;
            }

            try
            {
                sep.RunModel(specIn, specOut, activeBatch);
            }
            catch (OperationCanceledException) { throw; }
            catch
            {
                // Retry at batch=1 on GPU (handles VRAM spikes with batch=2/4).
                if (activeBatch > 1)
                {
                    try
                    {
                        if (singleIn == null) { singleIn = new float[chunkSpecLen]; singleOut = new float[chunkSpecLen]; }
                        for (int i = 0; i < validCount; i++)
                        {
                            cancel.ThrowIfCancellationRequested();
                            Buffer.BlockCopy(specIn, i * chunkSpecLen * sizeof(float), singleIn, 0, chunkSpecLen * sizeof(float));
                            sep.RunModel(singleIn, singleOut, 1);
                            Buffer.BlockCopy(singleOut, 0, specOut, i * chunkSpecLen * sizeof(float), chunkSpecLen * sizeof(float));
                        }
                        return;
                    }
                    catch (OperationCanceledException) { throw; }
                    catch { }
                }

                // Final fallback: dispose GPU session and finish remaining chunks on CPU.
                sep.Dispose();
                sep = new MdxSeparator(modelPath, false);
                LastUsedGpu = false;
                if (activeBatch == 1)
                {
                    sep.RunModel(specIn, specOut, 1);
                    return;
                }
                if (singleIn == null) { singleIn = new float[chunkSpecLen]; singleOut = new float[chunkSpecLen]; }
                for (int i = 0; i < validCount; i++)
                {
                    cancel.ThrowIfCancellationRequested();
                    Buffer.BlockCopy(specIn, i * chunkSpecLen * sizeof(float), singleIn, 0, chunkSpecLen * sizeof(float));
                    sep.RunModel(singleIn, singleOut, 1);
                    Buffer.BlockCopy(singleOut, 0, specOut, i * chunkSpecLen * sizeof(float), chunkSpecLen * sizeof(float));
                }
            }
        }

        static void WriteInt16(byte[] buf, int off, float v)
        {
            if (v > 0.99996f) v = 0.99996f;
            else if (v < -1f) v = -1f;
            short s = (short)Math.Round(v * 32767f);
            buf[off] = (byte)(s & 0xFF);
            buf[off + 1] = (byte)((s >> 8) & 0xFF);
        }

        void ReleaseName(IntPtr name)
        {
            if (name == IntPtr.Zero || api == IntPtr.Zero || allocator == IntPtr.Zero) return;
            IntPtr st = Api<FreeName>(76)(allocator, name);
            if (st != IntPtr.Zero) Api<Release>(93)(st);
        }

        void ReleaseResources()
        {
            if (api != IntPtr.Zero)
            {
                ReleaseName(inputName); inputName = IntPtr.Zero;
                ReleaseName(outputName); outputName = IntPtr.Zero;
                if (memory != IntPtr.Zero) { Api<Release>(94)(memory); memory = IntPtr.Zero; }
                if (session != IntPtr.Zero) { Api<Release>(95)(session); session = IntPtr.Zero; }
                lock (environmentGate) { if (env != IntPtr.Zero) { Api<Release>(92)(env); env = IntPtr.Zero; } }
                allocator = IntPtr.Zero;
                api = IntPtr.Zero;
            }
            if (library != IntPtr.Zero) { FreeLibrary(library); library = IntPtr.Zero; }
            if (dmlLibrary != IntPtr.Zero) { FreeLibrary(dmlLibrary); dmlLibrary = IntPtr.Zero; }
        }

        public void Dispose()
        {
            lock (gate)
            {
                ReleaseResources();
            }
        }
    }
}
