using System;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace VocalTrace
{
    /// <summary>
    /// CPU-only ONNX Runtime (OrtApi v18) runner for SwiftF0 (lars76/swift-f0, MIT, 135 KB).
    /// Takes raw 16 kHz mono float32 waveform and outputs pitch_hz (float64) + confidence (float32)
    /// at hop=256 samples (16 ms per frame).
    /// </summary>
    internal sealed class SwiftF0Session : IDisposable
    {
        internal const int SampleRate = 16000;
        internal const int Hop = 256;
        internal const double FramePeriod = (double)Hop / SampleRate; // 0.016 s
        internal const float DefaultFmin = 46.875f;
        internal const float DefaultFmax = 1280.0f;
        const int FloatType = 1;
        const int DoubleType = 11;
        const uint ApiVersion = 18;

        internal static readonly string DefaultModel =
            Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "models", "swift-f0.onnx");
        internal static bool Available { get { return File.Exists(DefaultModel); } }

        static readonly object environmentGate = new object();
        readonly object gate = new object();
        readonly IntPtr api;
        IntPtr library, env, session, memory, allocator;
        IntPtr[] inputNames = new IntPtr[3];
        IntPtr[] outputNames = new IntPtr[2];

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
        delegate IntPtr ExecuteMulti(IntPtr session, IntPtr options,
            [In] IntPtr[] inNames, [In] IntPtr[] inValues, ulong inCount,
            [In] IntPtr[] outNames, ulong outCount, [Out] IntPtr[] outValues);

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
                throw new InvalidOperationException("SwiftF0 / ONNX Runtime: " + Encoding.UTF8.GetString(bytes));
            }
            finally { Api<Release>(93)(status); }
        }

        public SwiftF0Session(string modelPath = null)
        {
            modelPath = modelPath ?? DefaultModel;
            if (IntPtr.Size != 8) throw new PlatformNotSupportedException("SwiftF0 需要 64 位进程。");
            if (!File.Exists(modelPath)) throw new FileNotFoundException("找不到 SwiftF0 模型。", modelPath);
            string dll = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "engine", "onnxruntime.dll");
            library = LoadLibraryEx(dll, IntPtr.Zero, 0x100 | 0x800);
            if (library == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error());
            IntPtr options = IntPtr.Zero;
            try
            {
                IntPtr table = Bind<GetApiBase>(GetProcAddress(library, "OrtGetApiBase"))();
                api = Bind<GetApi>(Marshal.ReadIntPtr(table))(ApiVersion);
                if (api == IntPtr.Zero) throw new NotSupportedException("ONNX Runtime 版本过低。");
                lock (environmentGate) Check(Api<CreateEnv>(3)(3, "VocalTraceSwiftF0", out env));
                Check(Api<CreateHandle>(10)(out options));
                int threads = Math.Max(1, Math.Min(4, Environment.ProcessorCount / 2));
                Check(Api<SetThreads>(24)(options, threads));
                Check(Api<CreateSession>(7)(env, Path.GetFullPath(modelPath), options, out session));
                Api<Release>(100)(options);
                options = IntPtr.Zero;

                ulong ni, no;
                Check(Api<GetCount>(30)(session, out ni));
                Check(Api<GetCount>(31)(session, out no));
                if (ni != 3 || no != 2) throw new InvalidDataException("SwiftF0 模型输入输出数量不匹配。");
                Check(Api<CreateMemory>(69)(1, 0, out memory));
                Check(Api<CreateHandle>(78)(out allocator));
                for (ulong i = 0; i < 3; i++) Check(Api<GetName>(36)(session, i, allocator, out inputNames[i]));
                for (ulong i = 0; i < 2; i++) Check(Api<GetName>(37)(session, i, allocator, out outputNames[i]));
            }
            catch
            {
                if (options != IntPtr.Zero) Api<Release>(100)(options);
                Dispose();
                throw;
            }
        }

        public void Run(float[] audio16k, float fmin, float fmax, out double[] pitchHz, out float[] confidence)
        {
            lock (gate)
            {
                if (library == IntPtr.Zero) throw new ObjectDisposedException("SwiftF0Session");
                var fminArr = new float[] { fmin };
                var fmaxArr = new float[] { fmax };
                var inVals = new IntPtr[3];
                var outVals = new IntPtr[2];
                IntPtr shapeP = IntPtr.Zero, shapeC = IntPtr.Zero;
                var hA = GCHandle.Alloc(audio16k, GCHandleType.Pinned);
                var hMin = GCHandle.Alloc(fminArr, GCHandleType.Pinned);
                var hMax = GCHandle.Alloc(fmaxArr, GCHandleType.Pinned);
                try
                {
                    long[] aDims = { 1, audio16k.Length };
                    long[] sDims = new long[0];
                    Check(Api<CreateTensor>(49)(memory, hA.AddrOfPinnedObject(), (ulong)audio16k.Length * sizeof(float), aDims, 2, FloatType, out inVals[0]));
                    Check(Api<CreateTensor>(49)(memory, hMin.AddrOfPinnedObject(), sizeof(float), sDims, 0, FloatType, out inVals[1]));
                    Check(Api<CreateTensor>(49)(memory, hMax.AddrOfPinnedObject(), sizeof(float), sDims, 0, FloatType, out inVals[2]));

                    Check(Api<ExecuteMulti>(9)(session, IntPtr.Zero, inputNames, inVals, 3, outputNames, 2, outVals));

                    Check(Api<GetPointer>(65)(outVals[0], out shapeP));
                    int pType; ulong pRank;
                    Check(Api<GetElementType>(60)(shapeP, out pType));
                    Check(Api<GetCount>(61)(shapeP, out pRank));
                    long[] pDims = new long[pRank];
                    Check(Api<GetDimensions>(62)(shapeP, pDims, pRank));
                    int frames = checked((int)pDims[pRank - 1]);
                    pitchHz = new double[frames];
                    IntPtr pData;
                    Check(Api<GetPointer>(51)(outVals[0], out pData));
                    if (pType == DoubleType)
                    {
                        Marshal.Copy(pData, pitchHz, 0, frames);
                    }
                    else if (pType == FloatType)
                    {
                        var tmp = new float[frames];
                        Marshal.Copy(pData, tmp, 0, frames);
                        for (int i = 0; i < frames; i++) pitchHz[i] = tmp[i];
                    }
                    else throw new InvalidDataException("SwiftF0 pitch dtype mismatch.");

                    Check(Api<GetPointer>(65)(outVals[1], out shapeC));
                    int cType; ulong cRank;
                    Check(Api<GetElementType>(60)(shapeC, out cType));
                    Check(Api<GetCount>(61)(shapeC, out cRank));
                    confidence = new float[frames];
                    IntPtr cData;
                    Check(Api<GetPointer>(51)(outVals[1], out cData));
                    if (cType == FloatType)
                    {
                        Marshal.Copy(cData, confidence, 0, frames);
                    }
                    else if (cType == DoubleType)
                    {
                        var tmp = new double[frames];
                        Marshal.Copy(cData, tmp, 0, frames);
                        for (int i = 0; i < frames; i++) confidence[i] = (float)tmp[i];
                    }
                    else throw new InvalidDataException("SwiftF0 confidence dtype mismatch.");
                }
                finally
                {
                    if (shapeP != IntPtr.Zero) Api<Release>(99)(shapeP);
                    if (shapeC != IntPtr.Zero) Api<Release>(99)(shapeC);
                    for (int i = 0; i < 2; i++) if (outVals[i] != IntPtr.Zero) Api<Release>(96)(outVals[i]);
                    for (int i = 0; i < 3; i++) if (inVals[i] != IntPtr.Zero) Api<Release>(96)(inVals[i]);
                    hA.Free(); hMin.Free(); hMax.Free();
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
                for (int i = 0; i < 3; i++) ReleaseName(inputNames[i]);
                for (int i = 0; i < 2; i++) ReleaseName(outputNames[i]);
                if (memory != IntPtr.Zero) Api<Release>(94)(memory);
                if (session != IntPtr.Zero) Api<Release>(95)(session);
                lock (environmentGate) { if (env != IntPtr.Zero) Api<Release>(92)(env); }
                FreeLibrary(library);
                library = IntPtr.Zero;
            }
        }
    }
}
