using System;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace VocalTrace
{
    // Small CPU-only binding to the Windows x64 OrtApi v18 ABI shipped in engine/.
    // Slots below are zero-based fields of struct OrtApi in Microsoft's
    // include/onnxruntime/core/session/onnxruntime_c_api.h (v1.18.0).
    internal sealed class CrepeSession : IDisposable
    {
        const int FrameSize = 1024, PitchBins = 360, FloatType = 1;
        const uint ApiVersion = 18;
        // ORT's process-wide logger must finish tearing down before a new env opens.
        static readonly object environmentGate = new object();
        readonly object gate = new object();
        readonly IntPtr api;
        IntPtr library, env, session, memory, allocator, inputName, outputName;

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern IntPtr LoadLibraryEx(string file, IntPtr reserved, uint flags);
        [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
        static extern IntPtr GetProcAddress(IntPtr module, string name);
        [DllImport("kernel32.dll")]
        static extern bool FreeLibrary(IntPtr module);

        // The default Winapi convention matches ORT_API_CALL. size_t is 64 bits here.
        delegate IntPtr GetApiBase();
        delegate IntPtr GetApi(uint version);
        delegate IntPtr GetErrorMessage(IntPtr status);
        delegate void Release(IntPtr obj);
        delegate IntPtr CreateEnv(int level, [MarshalAs(UnmanagedType.LPStr)] string logId, out IntPtr env);
        delegate IntPtr CreateSession(IntPtr env, [MarshalAs(UnmanagedType.LPWStr)] string file,
                                      IntPtr options, out IntPtr session);
        delegate IntPtr CreateHandle(out IntPtr handle);
        delegate IntPtr GetPointer(IntPtr obj, out IntPtr result);
        delegate IntPtr GetCount(IntPtr obj, out ulong count);
        delegate IntPtr GetName(IntPtr session, ulong index, IntPtr allocator, out IntPtr name);
        delegate IntPtr FreeName(IntPtr allocator, IntPtr name);
        delegate IntPtr SetThreads(IntPtr options, int threads);
        delegate IntPtr CreateMemory(int allocatorType, int memoryType, out IntPtr info);
        delegate IntPtr CreateTensor(IntPtr info, IntPtr data, ulong bytes, [In] long[] shape,
                                     ulong rank, int type, out IntPtr value);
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
                throw new InvalidOperationException("CREPE / ONNX Runtime: " + Encoding.UTF8.GetString(bytes));
            }
            finally { Api<Release>(93)(status); }
        }

        public CrepeSession(string modelPath)
        {
            if (IntPtr.Size != 8) throw new PlatformNotSupportedException("CREPE 需要 64 位进程。");
            if (!File.Exists(modelPath)) throw new FileNotFoundException("找不到 CREPE 模型。", modelPath);
            string dll = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "engine", "onnxruntime.dll");
            // Search for dependencies only alongside the DLL and in System32.
            library = LoadLibraryEx(dll, IntPtr.Zero, 0x100 | 0x800);
            if (library == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error());
            IntPtr options = IntPtr.Zero;
            try
            {
                IntPtr table = Bind<GetApiBase>(GetProcAddress(library, "OrtGetApiBase"))();
                api = Bind<GetApi>(Marshal.ReadIntPtr(table))(ApiVersion);
                if (api == IntPtr.Zero) throw new NotSupportedException("ONNX Runtime 版本过低。");
                lock (environmentGate) Check(Api<CreateEnv>(3)(3, "VocalTrace", out env));
                Check(Api<CreateHandle>(10)(out options)); // CreateSessionOptions
                int threads = Math.Max(1, Math.Min(4, Environment.ProcessorCount / 2));
                Check(Api<SetThreads>(24)(options, threads)); // SetIntraOpNumThreads
                Check(Api<CreateSession>(7)(env, Path.GetFullPath(modelPath), options, out session));
                Api<Release>(100)(options);
                options = IntPtr.Zero;

                ulong inputs, outputs;
                Check(Api<GetCount>(30)(session, out inputs));
                Check(Api<GetCount>(31)(session, out outputs));
                if (inputs != 1 || outputs != 1)
                    throw new InvalidDataException("CREPE 模型输入输出数量不匹配。");
                Check(Api<CreateMemory>(69)(1, 0, out memory)); // CPU arena, default memory
                Check(Api<CreateHandle>(78)(out allocator)); // Runtime-owned default allocator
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

        public float[] Run(float[] frames, int count)
        {
            if (frames == null) throw new ArgumentNullException("frames");
            if (count <= 0 || count > frames.Length / FrameSize) throw new ArgumentOutOfRangeException("count");
            lock (gate)
            {
                if (library == IntPtr.Zero) throw new ObjectDisposedException("CrepeSession");
                IntPtr input = IntPtr.Zero, output = IntPtr.Zero, shape = IntPtr.Zero;
                var pin = GCHandle.Alloc(frames, GCHandleType.Pinned);
                try
                {
                    long[] dims = { count, FrameSize };
                    Check(Api<CreateTensor>(49)(memory, pin.AddrOfPinnedObject(), (ulong)count * FrameSize * sizeof(float),
                                                dims, 2, FloatType, out input));
                    Check(Api<Execute>(9)(session, IntPtr.Zero, ref inputName, ref input, 1, ref outputName, 1, ref output));

                    // Never copy a model output into managed memory before checking
                    // its actual element type and dimensions (including the last batch).
                    Check(Api<GetPointer>(65)(output, out shape)); // GetTensorTypeAndShape
                    int type;
                    ulong rank;
                    Check(Api<GetElementType>(60)(shape, out type));
                    Check(Api<GetCount>(61)(shape, out rank));
                    if (type != FloatType || rank != 2) throw new InvalidDataException("CREPE 输出张量类型不匹配。");
                    Check(Api<GetDimensions>(62)(shape, dims, rank));
                    if (dims[0] != count || dims[1] != PitchBins) throw new InvalidDataException("CREPE 输出尺寸不匹配。");
                    IntPtr data;
                    Check(Api<GetPointer>(51)(output, out data)); // GetTensorMutableData
                    var result = new float[count * PitchBins];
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

        void ReleaseName(IntPtr name)
        {
            if (name == IntPtr.Zero) return;
            IntPtr status = Api<FreeName>(76)(allocator, name);
            if (status != IntPtr.Zero) Api<Release>(93)(status);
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
                lock (environmentGate)
                {
                    if (env != IntPtr.Zero) Api<Release>(92)(env);
                }
                FreeLibrary(library);
                library = IntPtr.Zero;
            }
        }
    }
}
