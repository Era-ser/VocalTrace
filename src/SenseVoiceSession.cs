using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace VocalTrace
{
    /// <summary>
    /// Offline multilingual CTC speech/singing encoder using Alibaba SenseVoiceSmall (int8 ONNX)
    /// running directly on the bundled engine\onnxruntime.dll (CPU, zero Python or extra DLLs).
    /// Supports Chinese, Japanese, English, Cantonese, and Korean CTC Forced Alignment and transcription.
    /// </summary>
    internal sealed class SenseVoiceSession : IDisposable
    {
        internal const int SampleRate = 16000;
        internal const int BlankId = 0;
        const int FrameLen = 400; // 25 ms
        const int FrameShift = 160; // 10 ms
        const int FftSize = 512;
        const int NumMelBins = 80;
        const int PrefixFrames = 4; // [language, event, emotion, text_norm]
        const int FloatType = 1;
        const int Int32Type = 6;
        const uint ApiVersion = 18;

        internal static readonly string ModelDir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "models", "sense-voice");
        internal static readonly string ModelPath = Path.Combine(ModelDir, "model.int8.onnx");
        internal static readonly string TokensPath = Path.Combine(ModelDir, "tokens.txt");
        internal static bool Available { get { return File.Exists(ModelPath) && File.Exists(TokensPath); } }

        static readonly object environmentGate = new object();
        readonly object gate = new object();
        readonly IntPtr api;
        IntPtr library, env, session, memory, allocator;
        IntPtr[] inputNames = new IntPtr[4];
        IntPtr outputName;

        readonly int lfrM = 7, lfrN = 6;
        readonly float[] negMean;
        readonly float[] invStddev;
        readonly int langAuto = 0, langZh = 3, langEn = 4, langYue = 7, langJa = 11, langKo = 12, withoutItn = 15;
        readonly int vocabSize = 25055;
        readonly string[] idToToken;
        readonly Dictionary<string, int> tokenToId = new Dictionary<string, int>(StringComparer.Ordinal);
        readonly Dictionary<string, int> lowerTokenToId = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        static float[] hammingWindow;
        static float[][] melFilters;
        static readonly object frontendGate = new object();

        public double FrameDurationSec { get { return lfrN * 0.010; } } // 0.060s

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
                throw new InvalidOperationException("SenseVoice / ONNX Runtime: " + Encoding.UTF8.GetString(bytes));
            }
            finally { Api<Release>(93)(status); }
        }

        public SenseVoiceSession(string modelPath = null, string tokensPath = null)
        {
            modelPath = modelPath ?? ModelPath;
            tokensPath = tokensPath ?? TokensPath;
            if (IntPtr.Size != 8) throw new PlatformNotSupportedException("SenseVoice 需要 64 位进程。");
            if (!File.Exists(modelPath)) throw new FileNotFoundException("找不到 SenseVoice 模型文件。", modelPath);
            if (!File.Exists(tokensPath)) throw new FileNotFoundException("找不到 SenseVoice 词表文件。", tokensPath);

            EnsureFrontendTables();

            // 1. Parse embedded ONNX metadata (CMVN neg_mean / inv_stddev, LFR, language IDs)
            Dictionary<string, string> meta = ReadOnnxMetadataProps(modelPath);
            int tmpInt;
            if (TryGetMetaInt(meta, "lfr_window_size", out tmpInt) && tmpInt > 0) lfrM = tmpInt;
            if (TryGetMetaInt(meta, "lfr_window_shift", out tmpInt) && tmpInt > 0) lfrN = tmpInt;
            if (TryGetMetaInt(meta, "lang_auto", out tmpInt)) langAuto = tmpInt;
            if (TryGetMetaInt(meta, "lang_zh", out tmpInt)) langZh = tmpInt;
            if (TryGetMetaInt(meta, "lang_en", out tmpInt)) langEn = tmpInt;
            if (TryGetMetaInt(meta, "lang_yue", out tmpInt)) langYue = tmpInt;
            if (TryGetMetaInt(meta, "lang_ja", out tmpInt)) langJa = tmpInt;
            if (TryGetMetaInt(meta, "lang_ko", out tmpInt)) langKo = tmpInt;
            if (TryGetMetaInt(meta, "without_itn", out tmpInt)) withoutItn = tmpInt;
            if (TryGetMetaInt(meta, "vocab_size", out tmpInt) && tmpInt > 0) vocabSize = tmpInt;

            string nmStr, isStr;
            if (!meta.TryGetValue("neg_mean", out nmStr) || !meta.TryGetValue("inv_stddev", out isStr))
                throw new InvalidDataException("SenseVoice ONNX 缺少 CMVN 元数据 (neg_mean / inv_stddev)。");
            negMean = ParseFloatList(nmStr);
            invStddev = ParseFloatList(isStr);
            if (negMean.Length != NumMelBins * lfrM || invStddev.Length != NumMelBins * lfrM)
                throw new InvalidDataException("SenseVoice CMVN 维度不匹配。");

            // 2. Load tokens.txt
            string[] lines = File.ReadAllLines(tokensPath, Encoding.UTF8);
            idToToken = new string[Math.Max(vocabSize, lines.Length)];
            for (int i = 0; i < lines.Length; i++)
            {
                string ln = lines[i];
                int sp = ln.LastIndexOf(' ');
                if (sp <= 0) continue;
                string tok = ln.Substring(0, sp);
                int id;
                if (!int.TryParse(ln.Substring(sp + 1).Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out id)) continue;
                if (id >= 0 && id < idToToken.Length) idToToken[id] = tok;
                if (!tokenToId.ContainsKey(tok)) tokenToId[tok] = id;
                if (!lowerTokenToId.ContainsKey(tok)) lowerTokenToId[tok] = id;
            }

            // 3. Open ONNX Runtime session using existing engine\onnxruntime.dll
            string dll = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "engine", "onnxruntime.dll");
            library = LoadLibraryEx(dll, IntPtr.Zero, 0x100 | 0x800);
            if (library == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error());
            IntPtr options = IntPtr.Zero;
            try
            {
                IntPtr table = Bind<GetApiBase>(GetProcAddress(library, "OrtGetApiBase"))();
                api = Bind<GetApi>(Marshal.ReadIntPtr(table))(ApiVersion);
                if (api == IntPtr.Zero) throw new NotSupportedException("ONNX Runtime 版本过低。");
                lock (environmentGate) Check(Api<CreateEnv>(3)(3, "VocalTraceSV", out env));
                Check(Api<CreateHandle>(10)(out options));
                int threads = Math.Max(1, Math.Min(4, Environment.ProcessorCount / 2));
                Check(Api<SetThreads>(24)(options, threads));
                Check(Api<CreateSession>(7)(env, Path.GetFullPath(modelPath), options, out session));
                Api<Release>(100)(options);
                options = IntPtr.Zero;

                ulong inCount, outCount;
                Check(Api<GetCount>(30)(session, out inCount));
                Check(Api<GetCount>(31)(session, out outCount));
                if (inCount != 4 || outCount < 1)
                    throw new InvalidDataException("SenseVoice ONNX 输入输出数量不匹配。");

                Check(Api<CreateMemory>(69)(1, 0, out memory));
                Check(Api<CreateHandle>(78)(out allocator));
                for (ulong i = 0; i < 4; i++)
                    Check(Api<GetName>(36)(session, i, allocator, out inputNames[i]));
                Check(Api<GetName>(37)(session, 0, allocator, out outputName));
            }
            catch
            {
                if (options != IntPtr.Zero) Api<Release>(100)(options);
                Dispose();
                throw;
            }
        }

        public int DetectLanguageId(string textSample)
        {
            if (string.IsNullOrEmpty(textSample)) return langAuto;
            int kana = 0, cjk = 0, hangul = 0, latin = 0;
            for (int i = 0; i < textSample.Length; i++)
            {
                char c = textSample[i];
                if (LyricTokenizer.IsKana(c)) kana++;
                else if (LyricTokenizer.IsCjk(c)) cjk++;
                else if (LyricTokenizer.IsHangul(c)) hangul++;
                else if (LyricTokenizer.IsLatinLetter(c)) latin++;
            }
            if (kana >= 3) return langJa;
            if (hangul >= 3) return langKo;
            if (cjk >= 3) return langZh;
            if (latin >= 6) return langEn;
            return langAuto;
        }

        public int LanguageIdFromCode(string code)
        {
            if (string.IsNullOrEmpty(code)) return langAuto;
            switch (code.ToLowerInvariant())
            {
                case "zh": return langZh;
                case "ja": return langJa;
                case "en": return langEn;
                case "yue": return langYue;
                case "ko": return langKo;
                default: return langAuto;
            }
        }

        /// <summary>
        /// Tokenizes a single LyricToken (Chinese char, Japanese kanji/kana, or English syllable/word)
        /// into one or more SenseVoice BPE token IDs for CTC Forced Alignment.
        /// </summary>
        public List<int> EncodeLyricToken(LyricToken tok, bool isJapanese)
        {
            var ids = new List<int>();
            if (tok == null) return ids;

            // 1. If it's a single CJK/Kana/Hangul character, look up directly first
            string text = (tok.Text ?? "").Trim();
            if (text.Length == 0) return ids;

            // For Japanese with explicit kana reading (e.g. ruby 突(とつ)), prefer Kanji if in vocab,
            // OR if multi-mora ruby reading was explicitly given, try Kanji first (SenseVoice outputs Kanji in ja mode).
            int exactId;
            if (text.Length == 1 && tokenToId.TryGetValue(text, out exactId))
            {
                ids.Add(exactId);
                return ids;
            }

            // 2. If Latin/English, use SentencePiece '▁' word-start prefix when SpaceBefore
            bool isLatin = LyricTokenizer.IsLatinLetter(text[0]);
            if (isLatin)
            {
                string prefixed = (tok.SpaceBefore ? "\u2581" : "") + text;
                if (tokenToId.TryGetValue(prefixed, out exactId) || lowerTokenToId.TryGetValue(prefixed, out exactId))
                {
                    ids.Add(exactId);
                    return ids;
                }
                string altPrefixed = "\u2581" + text;
                if (tokenToId.TryGetValue(altPrefixed, out exactId) || lowerTokenToId.TryGetValue(altPrefixed, out exactId))
                {
                    ids.Add(exactId);
                    return ids;
                }
                GreedyBpeEncode(tok.SpaceBefore ? ("\u2581" + text) : text, ids);
                return ids;
            }

            // 3. Multi-char Kana (e.g. きゃ / カー) or CJK fallback
            if (tokenToId.TryGetValue(text, out exactId))
            {
                ids.Add(exactId);
                return ids;
            }
            for (int i = 0; i < text.Length; i++)
            {
                string ch = text[i].ToString();
                if (tokenToId.TryGetValue(ch, out exactId)) ids.Add(exactId);
            }
            if (ids.Count == 0 && !string.IsNullOrEmpty(tok.Reading))
            {
                for (int i = 0; i < tok.Reading.Length; i++)
                {
                    string ch = tok.Reading[i].ToString();
                    if (tokenToId.TryGetValue(ch, out exactId)) ids.Add(exactId);
                }
            }
            return ids;
        }

        void GreedyBpeEncode(string piece, List<int> ids)
        {
            int pos = 0;
            while (pos < piece.Length)
            {
                int bestLen = 0, bestId = -1;
                int maxLen = Math.Min(16, piece.Length - pos);
                for (int len = maxLen; len >= 1; len--)
                {
                    string sub = piece.Substring(pos, len);
                    int id;
                    if (tokenToId.TryGetValue(sub, out id) || lowerTokenToId.TryGetValue(sub, out id))
                    {
                        bestLen = len; bestId = id; break;
                    }
                }
                if (bestId >= 0) { ids.Add(bestId); pos += bestLen; }
                else pos++;
            }
        }

        /// <summary>
        /// Runs SenseVoice encoder on a single 16 kHz audio segment (raw PCM in [-32768, 32767]).
        /// Returns raw acoustic logits [T_lfr * vocabSize] with the 4 prompt prefix frames already stripped.
        /// </summary>
        public float[] RunChunkLogits(float[] pcm16kInt16Scale, int languageId, out int outFrames)
        {
            outFrames = 0;
            int lfrFrames;
            float[] lfr = ExtractLfrCmvn(pcm16kInt16Scale, out lfrFrames);
            if (lfrFrames <= 0) return new float[0];

            lock (gate)
            {
                if (library == IntPtr.Zero) throw new ObjectDisposedException("SenseVoiceSession");
                int featDim = NumMelBins * lfrM;
                int[] xLen = { lfrFrames };
                int[] lang = { languageId };
                int[] tNorm = { withoutItn };

                IntPtr[] inVals = new IntPtr[4];
                IntPtr[] outVals = new IntPtr[1];
                IntPtr shape = IntPtr.Zero;
                var hX = GCHandle.Alloc(lfr, GCHandleType.Pinned);
                var hLen = GCHandle.Alloc(xLen, GCHandleType.Pinned);
                var hLang = GCHandle.Alloc(lang, GCHandleType.Pinned);
                var hNorm = GCHandle.Alloc(tNorm, GCHandleType.Pinned);
                try
                {
                    long[] xShape = { 1, lfrFrames, featDim };
                    long[] s1 = { 1 };
                    Check(Api<CreateTensor>(49)(memory, hX.AddrOfPinnedObject(), (ulong)lfr.Length * sizeof(float), xShape, 3, FloatType, out inVals[0]));
                    Check(Api<CreateTensor>(49)(memory, hLen.AddrOfPinnedObject(), sizeof(int), s1, 1, Int32Type, out inVals[1]));
                    Check(Api<CreateTensor>(49)(memory, hLang.AddrOfPinnedObject(), sizeof(int), s1, 1, Int32Type, out inVals[2]));
                    Check(Api<CreateTensor>(49)(memory, hNorm.AddrOfPinnedObject(), sizeof(int), s1, 1, Int32Type, out inVals[3]));

                    IntPtr[] outNames = { outputName };
                    Check(Api<ExecuteMulti>(9)(session, IntPtr.Zero, inputNames, inVals, 4, outNames, 1, outVals));

                    Check(Api<GetPointer>(65)(outVals[0], out shape));
                    int elemType; ulong rank;
                    Check(Api<GetElementType>(60)(shape, out elemType));
                    Check(Api<GetCount>(61)(shape, out rank));
                    if (elemType != FloatType || rank != 3)
                        throw new InvalidDataException("SenseVoice 输出张量类型不匹配。");
                    long[] oDims = new long[3];
                    Check(Api<GetDimensions>(62)(shape, oDims, 3));
                    int totalT = (int)oDims[1];
                    int vSize = (int)oDims[2];
                    if (totalT <= PrefixFrames || vSize != vocabSize)
                        return new float[0];

                    IntPtr data;
                    Check(Api<GetPointer>(51)(outVals[0], out data));
                    int usableT = totalT - PrefixFrames;
                    var result = new float[usableT * vSize];
                    IntPtr srcStart = IntPtr.Add(data, PrefixFrames * vSize * sizeof(float));
                    Marshal.Copy(srcStart, result, 0, result.Length);
                    outFrames = usableT;
                    return result;
                }
                finally
                {
                    if (shape != IntPtr.Zero) Api<Release>(99)(shape);
                    if (outVals[0] != IntPtr.Zero) Api<Release>(96)(outVals[0]);
                    for (int i = 0; i < 4; i++) if (inVals[i] != IntPtr.Zero) Api<Release>(96)(inVals[i]);
                    hX.Free(); hLen.Free(); hLang.Free(); hNorm.Free();
                }
            }
        }

        /// <summary>
        /// Runs greedy CTC decoding on a 16 kHz audio buffer (e.g., for testing or auto-transcription when no lyrics are provided).
        /// </summary>
        public List<LyricSyllable> TranscribeGreedy(float[] pcm16kInt16Scale, int languageId, double timeOffsetSec = 0.0)
        {
            var results = new List<LyricSyllable>();
            int frames;
            float[] logits = RunChunkLogits(pcm16kInt16Scale, languageId, out frames);
            if (frames == 0) return results;

            int prevId = BlankId;
            double frameSec = FrameDurationSec;
            for (int t = 0; t < frames; t++)
            {
                int row = t * vocabSize;
                int bestId = 0; float bestVal = logits[row];
                for (int v = 1; v < vocabSize; v++)
                {
                    float val = logits[row + v];
                    if (val > bestVal) { bestVal = val; bestId = v; }
                }
                if (bestId != BlankId && bestId != prevId)
                {
                    string tok = (bestId < idToToken.Length ? idToToken[bestId] : "") ?? "";
                    // Skip special metadata/emotion/event tags like <|zh|>, <|NEUTRAL|>, <|Speech|>
                    if (tok.Length > 0 && !(tok.StartsWith("<|") && tok.EndsWith("|>")) && tok != "<s>" && tok != "</s>" && tok != "<unk>")
                    {
                        bool spaceBefore = tok.StartsWith("\u2581");
                        string clean = tok.Replace("\u2581", "").Trim();
                        if (clean.Length > 0)
                        {
                            double st = timeOffsetSec + t * frameSec;
                            double en = st + frameSec;
                            // Merge continuation English subword with previous if no '▁' and adjacent
                            if (!spaceBefore && results.Count > 0 && LyricTokenizer.IsLatinLetter(clean[0]) &&
                                results[results.Count - 1].Text.Length > 0 &&
                                LyricTokenizer.IsLatinLetter(results[results.Count - 1].Text[0]) &&
                                st - results[results.Count - 1].End <= frameSec * 2.5)
                            {
                                var prev = results[results.Count - 1];
                                results[results.Count - 1] = new LyricSyllable(prev.Start, en, prev.Text + clean, "", float.NaN, false, 0.85f, -1);
                            }
                            else
                            {
                                results.Add(new LyricSyllable(st, en, clean, "", float.NaN, false, 0.85f, -1));
                            }
                        }
                    }
                }
                prevId = bestId;
            }
            return results;
        }

        /// <summary>
        /// Computes compact log-probabilities across the entire song (in 24s overlapping chunks)
        /// ONLY for the requested subset of target token IDs (plus blank ID 0).
        /// Memory footprint for a 5-minute song with 400 unique tokens is under 8 MB!
        /// </summary>
        public float[,] ExtractSongTokenLogProbs(float[] fullPcm16k, int languageId, int[] targetTokenIds,
            CancellationToken cancel, Action<double> progress, out int totalFrames)
        {
            double frameSec = FrameDurationSec;
            int totalSamples = fullPcm16k.Length;
            totalFrames = Math.Max(1, (int)Math.Ceiling((totalSamples / (double)SampleRate) / frameSec));

            // Map original vocab ID -> compact column index (col 0 is always BlankId = 0)
            var uniqueIds = new List<int>();
            uniqueIds.Add(BlankId);
            var idToCol = new Dictionary<int, int>();
            idToCol[BlankId] = 0;
            if (targetTokenIds != null)
            {
                for (int i = 0; i < targetTokenIds.Length; i++)
                {
                    int id = targetTokenIds[i];
                    if (id > 0 && id < vocabSize && !idToCol.ContainsKey(id))
                    {
                        idToCol[id] = uniqueIds.Count;
                        uniqueIds.Add(id);
                    }
                }
            }

            int cols = uniqueIds.Count;
            var logProbs = new float[totalFrames, cols];
            for (int t = 0; t < totalFrames; t++)
            {
                logProbs[t, 0] = -0.05f;
                for (int c = 1; c < cols; c++) logProbs[t, c] = -14.0f;
            }

            const double coreSec = 20.0;
            const double padSec = 2.0;
            int coreSamples = (int)(coreSec * SampleRate);
            int padSamples = (int)(padSec * SampleRate);
            int numChunks = Math.Max(1, (int)Math.Ceiling(totalSamples / (double)coreSamples));

            for (int ch = 0; ch < numChunks; ch++)
            {
                cancel.ThrowIfCancellationRequested();
                int coreStart = ch * coreSamples;
                int coreEnd = Math.Min(totalSamples, coreStart + coreSamples);
                int winStart = Math.Max(0, coreStart - padSamples);
                int winEnd = Math.Min(totalSamples, coreEnd + padSamples);
                int len = winEnd - winStart;
                if (len < FrameLen) continue;

                var chunkPcm = new float[len];
                Array.Copy(fullPcm16k, winStart, chunkPcm, 0, len);

                int cFrames;
                float[] logits = RunChunkLogits(chunkPcm, languageId, out cFrames);
                double winStartSec = winStart / (double)SampleRate;
                double coreStartSec = coreStart / (double)SampleRate;
                double coreEndSec = coreEnd / (double)SampleRate;

                for (int lf = 0; lf < cFrames; lf++)
                {
                    double tSec = winStartSec + lf * frameSec;
                    if (ch > 0 && tSec < coreStartSec - 0.001) continue;
                    if (ch + 1 < numChunks && tSec >= coreEndSec - 0.001) continue;
                    int gf = (int)Math.Round(tSec / frameSec);
                    if (gf < 0 || gf >= totalFrames) continue;

                    int row = lf * vocabSize;
                    float maxLogit = float.NegativeInfinity;
                    for (int v = 0; v < vocabSize; v++)
                        if (logits[row + v] > maxLogit) maxLogit = logits[row + v];

                    double sumExp = 0;
                    for (int v = 0; v < vocabSize; v++)
                        sumExp += Math.Exp(logits[row + v] - maxLogit);
                    float logZ = maxLogit + (float)Math.Log(sumExp);

                    for (int c = 0; c < cols; c++)
                        logProbs[gf, c] = logits[row + uniqueIds[c]] - logZ;
                }

                if (progress != null) progress((ch + 1.0) / numChunks);
            }
            return logProbs;
        }

        // ==================== AUDIO LOADING (16 kHz INT16-SCALE) ====================

        public static float[] LoadAudio16kInt16Scale(string wavPath)
        {
            using (var reader = new AudioFileReader(wavPath))
            {
                ISampleProvider src = reader;
                if (src.WaveFormat.Channels > 1)
                {
                    var mono = new StereoToMonoSampleProvider(src) { LeftVolume = 0.5f, RightVolume = 0.5f };
                    src = mono;
                }
                if (src.WaveFormat.SampleRate != SampleRate)
                    src = new WdlResamplingSampleProvider(src, SampleRate);

                var all = new List<float>((int)(reader.TotalTime.TotalSeconds * SampleRate) + SampleRate);
                float[] buf = new float[16384];
                int n;
                while ((n = src.Read(buf, 0, buf.Length)) > 0)
                {
                    for (int i = 0; i < n; i++) all.Add(buf[i] * 32768.0f);
                }
                return all.ToArray();
            }
        }

        // ==================== KALDI 80-DIM FBANK + LFR + CMVN ====================

        static void EnsureFrontendTables()
        {
            if (hammingWindow != null && melFilters != null) return;
            lock (frontendGate)
            {
                if (hammingWindow != null && melFilters != null) return;

                var win = new float[FrameLen];
                for (int n = 0; n < FrameLen; n++)
                    win[n] = (float)(0.54 - 0.46 * Math.Cos(2.0 * Math.PI * n / (FrameLen - 1)));

                // Kaldi Mel filterbank: 80 bins, 20 Hz .. 8000 Hz, 512-pt FFT (257 bins)
                double melLow = HzToMel(20.0);
                double melHigh = HzToMel(SampleRate * 0.5);
                double melDelta = (melHigh - melLow) / (NumMelBins + 1);
                double fftBinWidth = (double)SampleRate / FftSize;
                int halfFft = FftSize / 2;

                var filters = new float[NumMelBins][];
                for (int m = 0; m < NumMelBins; m++)
                {
                    double leftMel = melLow + m * melDelta;
                    double centerMel = melLow + (m + 1) * melDelta;
                    double rightMel = melLow + (m + 2) * melDelta;
                    var f = new float[halfFft + 1];
                    for (int k = 0; k <= halfFft; k++)
                    {
                        double mel = HzToMel(k * fftBinWidth);
                        if (mel > leftMel && mel < rightMel)
                        {
                            double w = mel <= centerMel
                                ? (mel - leftMel) / (centerMel - leftMel)
                                : (rightMel - mel) / (rightMel - centerMel);
                            f[k] = (float)w;
                        }
                    }
                    filters[m] = f;
                }
                hammingWindow = win;
                melFilters = filters;
            }
        }

        static double HzToMel(double hz) { return 1127.0 * Math.Log(1.0 + hz / 700.0); }

        float[] ExtractLfrCmvn(float[] pcm, out int lfrFrames)
        {
            lfrFrames = 0;
            if (pcm == null || pcm.Length < FrameLen) return new float[0];
            int rawFrames = 1 + (pcm.Length - FrameLen) / FrameShift;
            if (rawFrames <= 0) return new float[0];

            var fbank = new float[rawFrames * NumMelBins];
            var re = new double[FftSize];
            var im = new double[FftSize];
            var power = new float[FftSize / 2 + 1];

            for (int t = 0; t < rawFrames; t++)
            {
                int start = t * FrameShift;
                double mean = 0;
                for (int i = 0; i < FrameLen; i++) mean += pcm[start + i];
                mean /= FrameLen;

                // Remove DC + preemphasis 0.97 + Hamming window
                double prev = pcm[start] - mean;
                re[0] = (prev * 0.03) * hammingWindow[0];
                im[0] = 0;
                for (int i = 1; i < FrameLen; i++)
                {
                    double cur = pcm[start + i] - mean;
                    re[i] = (cur - 0.97 * prev) * hammingWindow[i];
                    im[i] = 0;
                    prev = cur;
                }
                for (int i = FrameLen; i < FftSize; i++) { re[i] = 0; im[i] = 0; }

                FftRadix2(re, im);

                int half = FftSize / 2;
                for (int k = 0; k <= half; k++)
                    power[k] = (float)(re[k] * re[k] + im[k] * im[k]);

                int dst = t * NumMelBins;
                for (int m = 0; m < NumMelBins; m++)
                {
                    float[] filt = melFilters[m];
                    double sum = 0;
                    for (int k = 0; k <= half; k++)
                        if (filt[k] > 0) sum += power[k] * filt[k];
                    if (sum < 1.1920929e-7) sum = 1.1920929e-7;
                    fbank[dst + m] = (float)Math.Log(sum);
                }
            }

            // Apply LFR (m=7, n=6, left-pad (m-1)/2 = 3 copies of frame 0) + CMVN
            int leftPad = (lfrM - 1) / 2;
            lfrFrames = (rawFrames + lfrN - 1) / lfrN;
            int featDim = NumMelBins * lfrM;
            var outBuf = new float[lfrFrames * featDim];

            for (int i = 0; i < lfrFrames; i++)
            {
                int dstBase = i * featDim;
                for (int j = 0; j < lfrM; j++)
                {
                    int srcFrame = i * lfrN + j - leftPad;
                    if (srcFrame < 0) srcFrame = 0;
                    else if (srcFrame >= rawFrames) srcFrame = rawFrames - 1;
                    int srcBase = srcFrame * NumMelBins;
                    int colBase = j * NumMelBins;
                    for (int m = 0; m < NumMelBins; m++)
                    {
                        int d = colBase + m;
                        outBuf[dstBase + d] = (fbank[srcBase + m] + negMean[d]) * invStddev[d];
                    }
                }
            }
            return outBuf;
        }

        static void FftRadix2(double[] re, double[] im)
        {
            int n = re.Length;
            for (int i = 1, j = 0; i < n; i++)
            {
                int bit = n >> 1;
                for (; (j & bit) != 0; bit >>= 1) j ^= bit;
                j ^= bit;
                if (i < j)
                {
                    double tr = re[i]; re[i] = re[j]; re[j] = tr;
                    double ti = im[i]; im[i] = im[j]; im[j] = ti;
                }
            }
            for (int len = 2; len <= n; len <<= 1)
            {
                double ang = -2.0 * Math.PI / len;
                double wLenR = Math.Cos(ang), wLenI = Math.Sin(ang);
                for (int i = 0; i < n; i += len)
                {
                    double wr = 1.0, wi = 0.0;
                    int half = len >> 1;
                    for (int j = 0; j < half; j++)
                    {
                        int u = i + j, v = u + half;
                        double vr = re[v] * wr - im[v] * wi;
                        double vi = re[v] * wi + im[v] * wr;
                        re[v] = re[u] - vr; im[v] = im[u] - vi;
                        re[u] += vr; im[u] += vi;
                        double nwr = wr * wLenR - wi * wLenI;
                        wi = wr * wLenI + wi * wLenR;
                        wr = nwr;
                    }
                }
            }
        }

        // ==================== ONNX PROTOBUF METADATA READER ====================

        static Dictionary<string, string> ReadOnnxMetadataProps(string onnxPath)
        {
            var dict = new Dictionary<string, string>(StringComparer.Ordinal);
            using (var fs = new FileStream(onnxPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                int tailLen = (int)Math.Min(fs.Length, 1024 * 1024);
                fs.Position = fs.Length - tailLen;
                byte[] buf = new byte[tailLen];
                int read = fs.Read(buf, 0, tailLen);
                int pos = 0;
                while (pos < read - 6)
                {
                    if (buf[pos] != 0x72) { pos++; continue; } // ONNX ModelProto field 14 (metadata_props), wire-type 2
                    int p = pos + 1;
                    int entryLen;
                    if (!ReadVarint(buf, read, ref p, out entryLen) || entryLen <= 2 || p + entryLen > read)
                    {
                        pos++; continue;
                    }
                    int end = p + entryLen;
                    if (buf[p] == 0x0A) // key (field 1)
                    {
                        p++;
                        int kLen;
                        if (ReadVarint(buf, end, ref p, out kLen) && kLen > 0 && kLen < 128 && p + kLen < end)
                        {
                            string key = Encoding.ASCII.GetString(buf, p, kLen);
                            p += kLen;
                            if (IsValidMetaKey(key) && p < end && buf[p] == 0x12) // value (field 2)
                            {
                                p++;
                                int vLen;
                                if (ReadVarint(buf, end, ref p, out vLen) && vLen >= 0 && p + vLen == end)
                                {
                                    dict[key] = Encoding.UTF8.GetString(buf, p, vLen);
                                    pos = end;
                                    continue;
                                }
                            }
                        }
                    }
                    pos++;
                }
            }
            return dict;
        }

        static bool ReadVarint(byte[] buf, int limit, ref int pos, out int value)
        {
            value = 0;
            int shift = 0;
            while (pos < limit && shift < 32)
            {
                byte b = buf[pos++];
                value |= (b & 0x7F) << shift;
                if ((b & 0x80) == 0) return true;
                shift += 7;
            }
            return false;
        }

        static bool IsValidMetaKey(string k)
        {
            for (int i = 0; i < k.Length; i++)
            {
                char c = k[i];
                if (!((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c == '_' || c == '-'))
                    return false;
            }
            return true;
        }

        static bool TryGetMetaInt(Dictionary<string, string> meta, string key, out int val)
        {
            val = 0;
            string s;
            return meta.TryGetValue(key, out s) && int.TryParse(s.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out val);
        }

        static float[] ParseFloatList(string csv)
        {
            string[] parts = csv.Split(',');
            var list = new List<float>(parts.Length);
            for (int i = 0; i < parts.Length; i++)
            {
                float v;
                if (float.TryParse(parts[i].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out v))
                    list.Add(v);
            }
            return list.ToArray();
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
                for (int i = 0; i < inputNames.Length; i++) { ReleaseName(inputNames[i]); inputNames[i] = IntPtr.Zero; }
                ReleaseName(outputName); outputName = IntPtr.Zero;
                if (memory != IntPtr.Zero) { Api<Release>(94)(memory); memory = IntPtr.Zero; }
                if (session != IntPtr.Zero) { Api<Release>(95)(session); session = IntPtr.Zero; }
                lock (environmentGate)
                {
                    if (env != IntPtr.Zero) { Api<Release>(92)(env); env = IntPtr.Zero; }
                }
                FreeLibrary(library);
                library = IntPtr.Zero;
            }
        }
    }
}
