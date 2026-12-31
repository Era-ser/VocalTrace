using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace VocalTrace
{
    internal sealed class Song : IDisposable
    {
        public readonly string Name, SourcePath, Folder, Mix, Voice, Accompaniment;
        public readonly bool Isolated, Cached;
        public PitchMap Map;
        public ChordMap Chords;
        public RhythmMap Rhythm;
        public ReferenceScore Reference;
        public LyricTrack Lyrics;

        public Song(string input, bool isolate, string folder=null, bool cached=false)
        {
            Name = Path.GetFileNameWithoutExtension(input);
            SourcePath = input;
            Folder = folder ?? Path.Combine(Path.GetTempPath(), "VocalTrace-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Folder);
            Mix = Path.Combine(Folder, "mix.wav");
            Voice = isolate ? Path.Combine(Folder, "voice.wav") : Mix;
            Accompaniment = isolate ? Path.Combine(Folder, "acc.wav") : null;
            Isolated = isolate;
            Cached = cached;
        }
        public void ClearParts()
        {
            foreach (string name in new[] { "v.onnx", "a.onnx", "in.wav", "v.wav", "a.wav", "raw.wav" })
            {
                string p = Path.Combine(Folder, name);
                if (File.Exists(p)) File.Delete(p);
            }
        }
        public void Dispose()
        {
            if (Cached) return;
            // Only our own, fixed filenames in the private session directory are removed.
            try {
                ClearParts();
                if (File.Exists(Mix)) File.Delete(Mix);
                if (Isolated && File.Exists(Voice)) File.Delete(Voice);
                if (Isolated && Accompaniment != null && File.Exists(Accompaniment)) File.Delete(Accompaniment);
                if (Directory.Exists(Folder)) Directory.Delete(Folder, false);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    internal static class Analysis
    {
        internal const int Rate = 44100;
        static readonly WaveFormat Output = new WaveFormat(Rate, 16, 2);
        const int BytesPerFrame = 4;
        // Cache keys describe the WAV stems. Derived maps can evolve independently.
        const string CacheVersion = "v3";
        internal const string PitchCache = "pitch_v7.bin";
        internal const string ChordCache = "chords_v3.bin";
        internal const string RhythmCacheFile = "rhythm_v2.bin";
        internal const string ReferenceCacheFile = "reference_v1.bin";
        internal const string LyricsCacheFile = "lyrics_v1.bin";

        static string resolvedCacheRoot;
        internal static string CacheRoot
        {
            get {
                if (resolvedCacheRoot != null) return resolvedCacheRoot;
                string primary = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "VocalTrace", "Cache");
                if (CanWriteDirectory(primary)) return resolvedCacheRoot = primary;
                string fallback = Path.Combine(Path.GetTempPath(), "VocalTrace-Cache");
                if (CanWriteDirectory(fallback)) return resolvedCacheRoot = fallback;
                return primary;
            }
        }
        static bool CanWriteDirectory(string dir)
        {
            try {
                Directory.CreateDirectory(dir);
                string probe = Path.Combine(dir, ".probe-" + Guid.NewGuid().ToString("N"));
                File.WriteAllText(probe, "ok");
                File.Delete(probe);
                return true;
            }
            catch { return false; }
        }

        internal static long GetCacheSizeBytes()
        {
            try {
                string root = CacheRoot;
                if (!Directory.Exists(root)) return 0;
                long total = 0;
                foreach (string f in Directory.GetFiles(root, "*", SearchOption.AllDirectories))
                {
                    try { total += new FileInfo(f).Length; } catch { }
                }
                return total;
            }
            catch { return 0; }
        }

        internal static string FormatBytes(long bytes)
        {
            if (bytes < 1024L * 1024L) return String.Format("{0:0.#} KB", bytes / 1024.0);
            if (bytes < 1024L * 1024L * 1024L) return String.Format("{0:0.#} MB", bytes / (1024.0 * 1024.0));
            return String.Format("{0:0.00} GB", bytes / (1024.0 * 1024.0 * 1024.0));
        }

        internal static int ClearCache(string keepFolder = null)
        {
            int removed = 0;
            try {
                string root = CacheRoot;
                if (!Directory.Exists(root)) return 0;
                string keepFull = string.IsNullOrEmpty(keepFolder) ? null : Path.GetFullPath(keepFolder).TrimEnd('\\');
                foreach (string dir in Directory.GetDirectories(root))
                {
                    string full = Path.GetFullPath(dir).TrimEnd('\\');
                    if (keepFull != null && String.Equals(full, keepFull, StringComparison.OrdinalIgnoreCase)) continue;
                    try { Directory.Delete(dir, true); removed++; } catch { }
                }
            }
            catch { }
            return removed;
        }

        internal static bool IsCached(string file, bool separate)
        {
            try {
                if (string.IsNullOrEmpty(file) || !File.Exists(file)) return false;
                string folder = Path.Combine(CacheRoot, CacheKey(file, separate));
                return File.Exists(Path.Combine(folder, "ready.flag")) &&
                       File.Exists(Path.Combine(folder, "mix.wav")) &&
                       File.Exists(Path.Combine(folder, PitchCache)) &&
                       File.Exists(Path.Combine(folder, ChordCache)) &&
                       File.Exists(Path.Combine(folder, RhythmCacheFile)) &&
                       (!separate || (File.Exists(Path.Combine(folder, "voice.wav")) && File.Exists(Path.Combine(folder, "acc.wav"))));
            }
            catch { return false; }
        }

        internal static string CacheKey(string file, bool separate)
        {
            using (var sha = SHA256.Create())
            using (var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                byte[] hash = sha.ComputeHash(fs);
                var sb = new StringBuilder(hash.Length * 2 + 12);
                sb.Append(CacheVersion).Append(separate ? "_sep_" : "_dry_");
                for (int i = 0; i < 16; i++) sb.Append(hash[i].ToString("x2"));
                return sb.ToString();
            }
        }

        static T ReadMap<T>(string path, Func<string,T> read) where T : class
        {
            if (!File.Exists(path)) return null;
            try { return read(path); }
            catch (InvalidDataException) { return null; }
            catch (IOException) { return null; }
        }

        // A cancelled or concurrent analysis must never expose an incomplete map.
        internal static void StoreMap(string path, Action<string> write)
        {
            string tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try {
                write(tmp);
                if (File.Exists(path)) File.Replace(tmp, path, null);
                else File.Move(tmp, path);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            finally {
                try { if (File.Exists(tmp)) File.Delete(tmp); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }

        internal static Song TryLoadCache(string file, bool separate, string cacheFolder, CancellationToken cancel, Action<int,string> progress)
        {
            string ready = Path.Combine(cacheFolder, "ready.flag");
            string mix = Path.Combine(cacheFolder, "mix.wav");
            string voice = Path.Combine(cacheFolder, "voice.wav");
            string acc = Path.Combine(cacheFolder, "acc.wav");
            if (!File.Exists(ready) || !File.Exists(mix)) return null;
            if (separate && (!File.Exists(voice) || !File.Exists(acc))) return null;
            try {
                cancel.ThrowIfCancellationRequested();
                var song = new Song(file, separate, cacheFolder, true);
                CompleteMaps(song, cancel, progress);
                return song;
            }
            catch (OperationCanceledException) { throw; }
            catch { return null; }
        }

        // Reuse aligned stems even when individual analysis formats change.
        static void CompleteMaps(Song song, CancellationToken cancel, Action<int,string> progress)
        {
            int start = song.Cached ? 0 : song.Isolated ? 80 : 9;
            int chordStart = start + (99 - start) * 72 / 100;
            int rhythmStart = start + (99 - start) * 86 / 100;
            string pitch = Path.Combine(song.Folder, PitchCache);
            string chords = Path.Combine(song.Folder, ChordCache);
            string rhythm = Path.Combine(song.Folder, RhythmCacheFile);
            string accompaniment = song.Accompaniment ?? song.Mix;
            if (song.Cached)
            {
                song.Map = ReadMap(pitch, PitchMap.Load);
                song.Chords = ReadMap(chords, ChordMap.Load);
                if (song.Chords != null) song.Rhythm = ReadMap(rhythm, RhythmCache.Read);
                song.Reference = ReadMap(Path.Combine(song.Folder, ReferenceCacheFile), ReferenceScore.Load);
                song.Lyrics = ReadMap(Path.Combine(song.Folder, LyricsCacheFile), LyricTrack.LoadCache);
            }
            bool needPitch = (song.Map == null || (!song.Map.Neural && File.Exists(NeuralPitch.Model)));
            bool needChords = (song.Chords == null);
            bool needRhythm = (song.Rhythm == null || needChords ||
                               (song.Map != null && Math.Abs(song.Rhythm.Duration - song.Map.Duration) > .01));
            if (needPitch && (needChords || needRhythm))
            {
                object progGate = new object();
                double pitchFrac = 0, accFrac = 0;
                int lastPct = start;
                Action<string> report = msg => {
                    lock (progGate)
                    {
                        double merged = 0.72 * pitchFrac + 0.28 * accFrac;
                        int pct = start + (int)((99 - start) * Math.Max(0.0, Math.Min(1.0, merged)));
                        if (pct < lastPct) pct = lastPct;
                        lastPct = pct;
                        progress(pct, msg);
                    }
                };
                using (var linked = CancellationTokenSource.CreateLinkedTokenSource(cancel))
                {
                    Task accTask = Task.Run(() => {
                        try
                        {
                            ChordMap freshChords = song.Chords;
                            if (needChords)
                            {
                                freshChords = ChordTracker.Read(accompaniment, linked.Token, f => {
                                    lock (progGate) { accFrac = 0.5 * f; }
                                    report("正在并行识别人声音高与吉他和弦");
                                });
                                linked.Token.ThrowIfCancellationRequested();
                                song.Chords = freshChords;
                                if (song.Cached) StoreMap(chords, freshChords.Save);
                            }
                            if (needRhythm)
                            {
                                RhythmMap freshRhythm = RhythmTracker.Read(accompaniment, freshChords, linked.Token, f => {
                                    lock (progGate) { accFrac = needChords ? (0.5 + 0.5 * f) : f; }
                                    report("正在并行分析音高与拍点扫弦");
                                });
                                linked.Token.ThrowIfCancellationRequested();
                                song.Rhythm = freshRhythm;
                                if (song.Cached) StoreMap(rhythm, path => RhythmCache.Write(path, freshRhythm));
                            }
                        }
                        catch
                        {
                            linked.Cancel();
                            throw;
                        }
                    });
                    Exception pitchErr = null;
                    try
                    {
                        PitchMap freshMap = PitchTracker.Read(song.Voice, song.Isolated ? song.Mix : null, song.Accompaniment, linked.Token, f => {
                            lock (progGate) { pitchFrac = f; }
                            report(f < .68 ? ("正在用 " + NeuralPitch.EngineName + " 分析人声音高") : "正在跟踪音高并划分音符");
                        });
                        linked.Token.ThrowIfCancellationRequested();
                        song.Map = freshMap;
                        if (song.Cached) StoreMap(pitch, freshMap.Save);
                    }
                    catch (Exception ex)
                    {
                        pitchErr = ex;
                        linked.Cancel();
                    }
                    try { accTask.GetAwaiter().GetResult(); }
                    catch
                    {
                        if (pitchErr == null) throw;
                    }
                    if (pitchErr != null)
                        System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(pitchErr).Throw();
                }
                if (song.Rhythm == null || Math.Abs(song.Rhythm.Duration - song.Map.Duration) > .01)
                {
                    song.Rhythm = RhythmTracker.Read(accompaniment, song.Chords, cancel,
                        f => progress(rhythmStart + (int)((99 - rhythmStart) * f), "正在检测拍点和吉他扫弦"));
                    cancel.ThrowIfCancellationRequested();
                    if (song.Cached) StoreMap(rhythm, path => RhythmCache.Write(path, song.Rhythm));
                }
                return;
            }
            if (needPitch)
            {
                song.Map = PitchTracker.Read(song.Voice, song.Isolated ? song.Mix : null, song.Accompaniment, cancel,
                    f => progress(start + (int)((chordStart - start) * f),
                        f < .68 ? ("正在用 " + NeuralPitch.EngineName + " 分析人声音高") : "正在跟踪音高并划分音符"));
                cancel.ThrowIfCancellationRequested();
                if (song.Cached) StoreMap(pitch, song.Map.Save);
            }
            if (needChords)
            {
                song.Chords = ChordTracker.Read(accompaniment, cancel,
                    f => progress(chordStart + (int)((rhythmStart - chordStart) * f), "正在识别吉他伴奏和弦与调性"));
                cancel.ThrowIfCancellationRequested();
                if (song.Cached) StoreMap(chords, song.Chords.Save);
            }
            if (song.Rhythm == null || Math.Abs(song.Rhythm.Duration - song.Map.Duration) > .01)
            {
                song.Rhythm = RhythmTracker.Read(accompaniment, song.Chords, cancel,
                    f => progress(rhythmStart + (int)((99 - rhythmStart) * f), "正在检测拍点和吉他扫弦"));
                cancel.ThrowIfCancellationRequested();
                if (song.Cached) StoreMap(rhythm, path => RhythmCache.Write(path, song.Rhythm));
            }
        }

        static void CacheStem(string source, string target)
        {
            // Keep the working song playable even if publishing another stem fails.
            if (File.Exists(target)) File.Delete(target);
            if (!CreateHardLink(target, source, IntPtr.Zero)) File.Copy(source, target);
        }

        static Song PromoteToCache(Song temp, string cacheFolder)
        {
            try {
                Directory.CreateDirectory(cacheFolder);
                string ready = Path.Combine(cacheFolder, "ready.flag");
                if (File.Exists(ready)) File.Delete(ready);
                CacheStem(temp.Mix, Path.Combine(cacheFolder, "mix.wav"));
                if (temp.Isolated)
                {
                    CacheStem(temp.Voice, Path.Combine(cacheFolder, "voice.wav"));
                    CacheStem(temp.Accompaniment, Path.Combine(cacheFolder, "acc.wav"));
                }
                StoreMap(Path.Combine(cacheFolder, PitchCache), temp.Map.Save);
                if (temp.Chords != null) StoreMap(Path.Combine(cacheFolder, ChordCache), temp.Chords.Save);
                StoreMap(Path.Combine(cacheFolder, RhythmCacheFile), path => RhythmCache.Write(path, temp.Rhythm));
                if (temp.Reference != null) StoreMap(Path.Combine(cacheFolder, ReferenceCacheFile), temp.Reference.Save);
                if (temp.Lyrics != null) StoreMap(Path.Combine(cacheFolder, LyricsCacheFile), temp.Lyrics.SaveCache);
                File.WriteAllText(ready, CacheVersion);
                var cached = new Song(temp.SourcePath, temp.Isolated, cacheFolder, true)
                    { Map = temp.Map, Chords = temp.Chords, Rhythm = temp.Rhythm, Reference = temp.Reference, Lyrics = temp.Lyrics };
                temp.Dispose();
                return cached;
            }
            catch {
                return temp;
            }
        }

        internal static void SavePitchEdit(Song song)
        {
            if (song == null || !song.Cached || song.Map == null) return;
            StoreMap(Path.Combine(song.Folder, PitchCache), song.Map.Save);
        }

        internal static void SaveChordEdit(Song song)
        {
            if (song == null || !song.Cached || song.Chords == null) return;
            StoreMap(Path.Combine(song.Folder, ChordCache), song.Chords.Save);
        }

        internal static void SaveReferenceEdit(Song song)
        {
            if (song == null || !song.Cached) return;
            string path = Path.Combine(song.Folder, ReferenceCacheFile);
            if (song.Reference != null)
                StoreMap(path, song.Reference.Save);
            else if (File.Exists(path))
            {
                try { File.Delete(path); } catch { }
            }
        }

        internal static void SaveLyricsEdit(Song song)
        {
            if (song == null || !song.Cached) return;
            string path = Path.Combine(song.Folder, LyricsCacheFile);
            if (song.Lyrics != null)
                StoreMap(path, song.Lyrics.SaveCache);
            else if (File.Exists(path))
            {
                try { File.Delete(path); } catch { }
            }
        }

        internal static PitchMap RecomputePitch(Song song, CancellationToken cancel, Action<double> progress)
        {
            PitchMap fresh = PitchTracker.Read(song.Voice, song.Isolated ? song.Mix : null, song.Accompaniment, cancel, progress);
            song.Map = fresh;
            SavePitchEdit(song);
            return fresh;
        }

        internal static ChordMap RecomputeChords(Song song, CancellationToken cancel, Action<double> progress)
        {
            string acc = song.Accompaniment ?? song.Mix;
            ChordMap fresh = ChordTracker.Read(acc, cancel, progress);
            song.Chords = fresh;
            SaveChordEdit(song);
            return fresh;
        }

        static void MoveOrCopy(string src, string dest)
        {
            if (File.Exists(dest)) File.Delete(dest);
            try { File.Move(src, dest); }
            catch {
                File.Copy(src, dest, true);
                try { File.Delete(src); } catch { }
            }
        }

        public static Song Run(string file, bool separate, CancellationToken cancel, Action<int,string> progress, bool useCache=true)
        {
            cancel.ThrowIfCancellationRequested();
            string cacheFolder = null;
            if (useCache)
            {
                try {
                    progress(0, "正在检查本地缓存");
                    cacheFolder = Path.Combine(CacheRoot, CacheKey(file, separate));
                    Song hit = TryLoadCache(file, separate, cacheFolder, cancel, progress);
                    if (hit != null) { progress(100, "已从本地缓存载入"); return hit; }
                }
                catch (OperationCanceledException) { throw; }
                catch { cacheFolder = null; }
            }
            Song song = new Song(file, separate);
            try {
                Decode(file, song.Mix, cancel, progress);
                if (separate) Separate(song, cancel, progress);
                CompleteMaps(song, cancel, progress);
                cancel.ThrowIfCancellationRequested();
                song.ClearParts();
                if (cacheFolder != null) return PromoteToCache(song, cacheFolder);
                return song;
            }
            catch { song.Dispose(); throw; }
        }
        enum ContainerKind { Standard, Flac, Ape, OggVorbis }

        static ContainerKind InspectFormat(string file)
        {
            var info = new FileInfo(file);
            if (!info.Exists || info.Length < 12)
                throw new InvalidDataException("音频文件为空或已损坏。");

            byte[] head = new byte[Math.Min(64, (int)info.Length)];
            byte[] tail = new byte[Math.Min(64, (int)info.Length)];
            long payloadOffset = 0;
            byte[] afterId3 = new byte[8];

            using (var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                fs.Read(head, 0, head.Length);
                if (info.Length >= 64)
                {
                    fs.Seek(info.Length - tail.Length, SeekOrigin.Begin);
                    fs.Read(tail, 0, tail.Length);
                }
                // Skip optional leading ID3v2 tag ("ID3" + version(2) + flags(1) + 4-byte synchsafe size)
                if (head.Length >= 10 && head[0] == (byte)'I' && head[1] == (byte)'D' && head[2] == (byte)'3')
                {
                    int tagSize = ((head[6] & 0x7F) << 21) | ((head[7] & 0x7F) << 14) | ((head[8] & 0x7F) << 7) | (head[9] & 0x7F);
                    payloadOffset = 10L + tagSize;
                    if (payloadOffset + 8 <= info.Length)
                    {
                        fs.Seek(payloadOffset, SeekOrigin.Begin);
                        fs.Read(afterId3, 0, afterId3.Length);
                    }
                }
                else
                {
                    Array.Copy(head, 0, afterId3, 0, Math.Min(head.Length, afterId3.Length));
                }
            }

            // Detect encrypted platform DRM formats (even when renamed to .flac / .ape / .mp3)
            if (head.Length >= 8 && Encoding.ASCII.GetString(head, 0, 8) == "CTENFDAM")
                throw new InvalidDataException("该文件是网易云音乐加密格式（.ncm），仅修改后缀无法解码，请先转换为未加密的标准音频。");
            if (tail.Length >= 4 && Encoding.ASCII.GetString(tail, tail.Length - 4, 4) == "STag")
                throw new InvalidDataException("该文件是 QQ 音乐加密格式（如 .mflac0 / .qmc），仅将后缀改为 .flac 无法还原音频，请导入未加密的标准 FLAC/APE/MP3。");
            if (tail.Length >= 8 && Encoding.ASCII.GetString(tail, tail.Length - 8, 7) == "musicex")
                throw new InvalidDataException("该文件是 QQ 音乐加密格式（mflac/mgg），请先转换为未加密的标准音频。");
            if (head.Length >= 4 && ((head[0] == 0x7C && head[1] == 0xD5 && head[2] == 0x32 && head[3] == 0xEB) ||
                                     (head[0] == 0x05 && head[1] == 0x28 && head[2] == 0xBC && head[3] == 0x96)))
                throw new InvalidDataException("该文件是酷狗音乐加密格式（.kgm / .vpr），请先转换为未加密的标准音频。");
            if (head.Length >= 12 && Encoding.ASCII.GetString(head, 0, 12) == "YEELION-KUWO")
                throw new InvalidDataException("该文件是酷我音乐加密格式（.kwm），请先转换为未加密的标准音频。");

            // Check magic bytes after optional ID3v2 header
            if (afterId3[0] == (byte)'f' && afterId3[1] == (byte)'L' && afterId3[2] == (byte)'a' && afterId3[3] == (byte)'C')
                return ContainerKind.Flac;
            if (afterId3[0] == (byte)'M' && afterId3[1] == (byte)'A' && afterId3[2] == (byte)'C' && afterId3[3] == (byte)' ')
                return ContainerKind.Ape;
            if (afterId3[0] == (byte)'O' && afterId3[1] == (byte)'g' && afterId3[2] == (byte)'g' && afterId3[3] == (byte)'S')
            {
                string headAscii = Encoding.ASCII.GetString(head, 0, head.Length);
                if (headAscii.IndexOf("FLAC", StringComparison.Ordinal) >= 0)
                    return ContainerKind.Flac;
                if (headAscii.IndexOf("OpusHead", StringComparison.Ordinal) >= 0)
                    throw new InvalidDataException("该 .ogg 文件采用 Opus 编码，当前支持 Ogg Vorbis 与 Ogg FLAC 格式。");
                return ContainerKind.OggVorbis;
            }

            string ext = (Path.GetExtension(file) ?? "").ToLowerInvariant();
            if (ext == ".flac")
                throw new InvalidDataException("该 .flac 文件不含标准 fLaC 音频头（可能是未解密的平台专有格式或文件已损坏）。");
            if (ext == ".ape")
                throw new InvalidDataException("该 .ape 文件不含标准 Monkey's Audio (MAC ) 音频头，文件可能已损坏或并非真实 APE 格式。");
            if (ext == ".ogg")
                throw new InvalidDataException("该 .ogg 文件不含标准 OggS 音频头（可能是未解密的平台专有格式或文件已损坏）。");
            return ContainerKind.Standard;
        }

        sealed class VorbisSampleProvider : ISampleProvider
        {
            readonly NVorbis.VorbisReader reader;
            public WaveFormat WaveFormat { get; private set; }
            public VorbisSampleProvider(NVorbis.VorbisReader reader)
            {
                this.reader = reader;
                WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(reader.SampleRate, reader.Channels);
            }
            public int Read(float[] buffer, int offset, int count)
            {
                return reader.ReadSamples(buffer, offset, count);
            }
        }

        static void DecodeOggVorbis(string file, string dest, CancellationToken cancel, Action<int,string> progress)
        {
            using (var vorbis = new NVorbis.VorbisReader(file))
            {
                if (vorbis.Channels < 1 || vorbis.SampleRate < 8000)
                    throw new InvalidDataException("该 OGG Vorbis 文件声道或采样率无效。");
                ISampleProvider src = new VorbisSampleProvider(vorbis);
                if (src.WaveFormat.Channels == 1)
                    src = new MonoToStereoSampleProvider(src);
                else if (src.WaveFormat.Channels > 2)
                {
                    var mux = new MultiplexingSampleProvider(new[] { src }, 2);
                    mux.ConnectInputToOutput(0, 0);
                    mux.ConnectInputToOutput(1, 1);
                    src = mux;
                }
                if (src.WaveFormat.SampleRate != Rate)
                    src = new WdlResamplingSampleProvider(src, Rate);

                long expectedFrames = Math.Max(1L, (long)(vorbis.TotalTime.TotalSeconds * Rate));
                long writtenFrames = 0;
                float[] fbuf = new float[16384];
                byte[] bbuf = new byte[fbuf.Length * 2];
                using (var writer = new WaveFileWriter(dest, Output))
                {
                    int n;
                    while ((n = src.Read(fbuf, 0, fbuf.Length)) > 0)
                    {
                        cancel.ThrowIfCancellationRequested();
                        for (int i = 0; i < n; i++)
                        {
                            float v = Math.Max(-1f, Math.Min(1f, fbuf[i]));
                            short s = (short)Math.Round(v * 32767f);
                            bbuf[i * 2] = (byte)(s & 0xFF);
                            bbuf[i * 2 + 1] = (byte)((s >> 8) & 0xFF);
                        }
                        writer.Write(bbuf, 0, n * 2);
                        writtenFrames += n / 2;
                        int pct = Math.Min(8, (int)(writtenFrames * 8 / expectedFrames));
                        progress(pct, "正在解码 OGG 音频");
                    }
                }
                if (writtenFrames == 0)
                    throw new InvalidDataException("OGG 文件解码后未包含有效音频数据。");
            }
            progress(9, "正在解码歌曲");
        }

        static void Decode(string file, string dest, CancellationToken cancel, Action<int,string> progress)
        {
            progress(0, "正在解码歌曲");
            ContainerKind kind = InspectFormat(file);
            if (kind == ContainerKind.OggVorbis)
            {
                DecodeOggVorbis(file, dest, cancel, progress);
                return;
            }
            if (kind == ContainerKind.Flac || kind == ContainerKind.Ape)
            {
                string rawWav = Path.Combine(Path.GetDirectoryName(dest), "raw.wav");
                try {
                    if (kind == ContainerKind.Flac)
                        DecodeFlacToWav(file, rawWav, cancel, progress);
                    else
                        DecodeApeToWav(file, rawWav, cancel, progress);
                    NormalizeWav(rawWav, dest, cancel, progress);
                }
                finally {
                    if (File.Exists(rawWav)) try { File.Delete(rawWav); } catch { }
                }
                return;
            }
            DecodeMediaFoundation(file, dest, cancel, progress);
        }

        static void DecodeMediaFoundation(string file, string dest, CancellationToken cancel, Action<int,string> progress)
        {
            using (var source = new MediaFoundationReader(file))
            using (var writer = new WaveFileWriter(dest, Output))
            using (var converter = new MediaFoundationResampler(source, Output))
            {
                converter.ResamplerQuality = 60;
                byte[] buf = new byte[65536];
                int read, last = -1;
                while ((read=converter.Read(buf,0,buf.Length))>0)
                {
                    cancel.ThrowIfCancellationRequested();
                    if (writer.Length + read > UInt32.MaxValue - 65536)
                        throw new InvalidDataException("这份音频超过标准 WAV 单文件容量，请分段导入。");
                    writer.Write(buf,0,read);
                    int value = (int)Math.Min(8,source.Position*8/Math.Max(1,source.Length));
                    if (value!=last) { progress(value, "正在解码歌曲"); last=value; }
                }
                if (writer.Length == 0) throw new InvalidDataException("歌曲不含可解码的音频。");
            }
        }

        static void DecodeFlacToWav(string flacFile, string rawWav, CancellationToken cancel, Action<int,string> progress)
        {
            string exe = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "engine", "flac.exe");
            if (!File.Exists(exe))
            {
                // Fallback to Windows 10/11 Media Foundation FLAC MFT if flac.exe is absent
                DecodeMediaFoundation(flacFile, rawWav, cancel, progress);
                return;
            }
            progress(2, "正在解码无损 FLAC 音频");
            bool isOgg = false;
            using (var fs = new FileStream(flacFile, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                byte[] b = new byte[4];
                if (fs.Read(b, 0, 4) == 4 && b[0] == (byte)'O' && b[1] == (byte)'g' && b[2] == (byte)'g' && b[3] == (byte)'S')
                    isOgg = true;
            }
            string args = (isOgg ? "--ogg " : "") + "-d -f -F --totally-silent -o " + QuoteArg(rawWav) + " " + QuoteArg(flacFile);
            RunCodecProcess(exe, args, "FLAC 解码失败", cancel);
            if (!File.Exists(rawWav) || new FileInfo(rawWav).Length <= 44)
                throw new InvalidDataException("FLAC 解码未生成有效音频数据，文件可能已损坏。");
        }

        static void DecodeApeToWav(string apeFile, string rawWav, CancellationToken cancel, Action<int,string> progress)
        {
            string exe = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "engine", "mac.exe");
            if (!File.Exists(exe))
                throw new FileNotFoundException("缺少 APE 解码引擎（engine\\mac.exe）。请确认完整包未缺失文件。", exe);
            progress(2, "正在解码无损 APE (Monkey's Audio) 音频");
            int threads = Math.Max(1, Math.Min(4, Environment.ProcessorCount / 2));
            string args = QuoteArg(apeFile) + " " + QuoteArg(rawWav) + " -d -threads=" + threads;
            RunCodecProcess(exe, args, "APE 解码失败", cancel);
            if (!File.Exists(rawWav) || new FileInfo(rawWav).Length <= 44)
                throw new InvalidDataException("APE 解码未生成有效音频数据，文件可能已损坏。");
        }

        static string QuoteArg(string path)
        {
            return "\"" + path.Replace("\"", "\\\"") + "\"";
        }

        static void RunCodecProcess(string exe, string arguments, string errorPrefix, CancellationToken cancel)
        {
            cancel.ThrowIfCancellationRequested();
            var start = new ProcessStartInfo(exe) {
                WorkingDirectory = Path.GetDirectoryName(exe),
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true,
                RedirectStandardOutput = true,
                Arguments = arguments
            };
            using (var p = new Process { StartInfo = start })
            {
                var log = new StringBuilder();
                DataReceivedEventHandler sink = delegate(object sender, DataReceivedEventArgs e) {
                    if (e.Data == null) return;
                    lock (log) { log.AppendLine(e.Data); if (log.Length > 4000) log.Remove(0, log.Length - 2000); }
                };
                p.ErrorDataReceived += sink;
                p.OutputDataReceived += sink;
                p.Start();
                p.BeginErrorReadLine();
                p.BeginOutputReadLine();
                using (cancel.Register(delegate {
                    try { if (!p.HasExited) p.Kill(); } catch (InvalidOperationException) { }
                }))
                {
                    p.WaitForExit();
                    cancel.ThrowIfCancellationRequested();
                    if (p.ExitCode != 0)
                    {
                        string detail = log.ToString().Replace("\0", "").Trim();
                        throw new InvalidDataException(errorPrefix + "（退出码 " + p.ExitCode + "）。" + (detail.Length > 0 ? "\n" + detail : ""));
                    }
                }
            }
        }

        /// <summary>
        /// Converts any decoded WAV (8/16/24/32-bit PCM, 32-bit IEEE Float, WaveFormatExtensible,
        /// mono/stereo/multi-channel, 8kHz..192kHz) into canonical 44.1 kHz 16-bit stereo PCM.
        /// </summary>
        sealed class UniversalWavSampleProvider : ISampleProvider
        {
            readonly WaveStream reader;
            readonly int srcChannels, bytesPerSample;
            readonly bool isFloat;
            readonly WaveFormat outFormat;
            byte[] rawBuf = new byte[65536];

            public WaveFormat WaveFormat { get { return outFormat; } }

            public UniversalWavSampleProvider(WaveStream reader)
            {
                this.reader = reader;
                WaveFormat wf = reader.WaveFormat;
                srcChannels = wf.Channels;
                if (srcChannels < 1) throw new InvalidDataException("不支持的声道数：" + srcChannels);
                bytesPerSample = wf.BitsPerSample / 8;
                var enc = wf.Encoding;
                if (enc == WaveFormatEncoding.Extensible)
                {
                    var ext = wf as WaveFormatExtensible;
                    isFloat = (wf.BitsPerSample == 32 && ext != null && ext.SubFormat == new Guid("00000003-0000-0010-8000-00aa00389b71"));
                }
                else
                {
                    isFloat = (enc == WaveFormatEncoding.IeeeFloat);
                }
                if (bytesPerSample < 1 || bytesPerSample > 4)
                    throw new InvalidDataException("不支持的采样位深：" + wf.BitsPerSample + " bit");
                outFormat = WaveFormat.CreateIeeeFloatWaveFormat(wf.SampleRate, 2);
            }

            float DecodeSample(byte[] b, int offset)
            {
                if (isFloat && bytesPerSample == 4)
                    return BitConverter.ToSingle(b, offset);
                if (bytesPerSample == 2)
                    return (short)(b[offset] | (b[offset + 1] << 8)) / 32768f;
                if (bytesPerSample == 3)
                {
                    int v = (b[offset] << 8) | (b[offset + 1] << 16) | (b[offset + 2] << 24);
                    return (v >> 8) / 8388608f;
                }
                if (bytesPerSample == 4)
                    return BitConverter.ToInt32(b, offset) / 2147483648f;
                return (b[offset] - 128) / 128f;
            }

            public int Read(float[] buffer, int offset, int count)
            {
                int framesWanted = count / 2;
                int frameBytes = srcChannels * bytesPerSample;
                int bytesNeeded = framesWanted * frameBytes;
                if (rawBuf.Length < bytesNeeded) rawBuf = new byte[bytesNeeded];
                int gotBytes = reader.Read(rawBuf, 0, bytesNeeded);
                int framesGot = gotBytes / frameBytes;
                for (int i = 0; i < framesGot; i++)
                {
                    int baseByte = i * frameBytes;
                    float l = DecodeSample(rawBuf, baseByte);
                    float r = srcChannels >= 2 ? DecodeSample(rawBuf, baseByte + bytesPerSample) : l;
                    if (l > 1f) l = 1f; else if (l < -1f) l = -1f;
                    if (r > 1f) r = 1f; else if (r < -1f) r = -1f;
                    buffer[offset + i * 2] = l;
                    buffer[offset + i * 2 + 1] = r;
                }
                return framesGot * 2;
            }
        }

        static void NormalizeWav(string rawWav, string dest, CancellationToken cancel, Action<int,string> progress)
        {
            using (var reader = new WaveFileReader(rawWav))
            {
                WaveFormat wf = reader.WaveFormat;
                if (wf.SampleRate == Rate && wf.Channels == 2 && wf.BitsPerSample == 16 && wf.Encoding == WaveFormatEncoding.Pcm)
                {
                    reader.Close();
                    MoveOrCopy(rawWav, dest);
                    progress(8, "正在解码歌曲");
                    return;
                }
                progress(5, "正在转换高解析度无损音频采样率");
                ISampleProvider sp = new UniversalWavSampleProvider(reader);
                if (sp.WaveFormat.SampleRate != Rate)
                    sp = new WdlResamplingSampleProvider(sp, Rate);
                var wave16 = new SampleToWaveProvider16(sp);
                using (var writer = new WaveFileWriter(dest, Output))
                {
                    byte[] buf = new byte[65536];
                    int read, last = -1;
                    while ((read = wave16.Read(buf, 0, buf.Length)) > 0)
                    {
                        cancel.ThrowIfCancellationRequested();
                        if (writer.Length + read > UInt32.MaxValue - 65536)
                            throw new InvalidDataException("这份音频超过标准 WAV 单文件容量，请分段导入。");
                        writer.Write(buf, 0, read);
                        int value = 5 + (int)Math.Min(3, reader.Position * 3 / Math.Max(1, reader.Length));
                        if (value != last) { progress(value, "正在转换无损音频采样率"); last = value; }
                    }
                    if (writer.Length == 0) throw new InvalidDataException("无损音频解码结果为空。");
                }
            }
        }
        [DllImport("kernel32.dll", CharSet=CharSet.Unicode, SetLastError=true)]
        static extern bool CreateHardLink(string link, string target, IntPtr reserved);

        static void StageModel(string folder, string alias, string file)
        {
            string src = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "models", file);
            string dest = Path.Combine(folder, alias);
            if (!File.Exists(src)) throw new FileNotFoundException("找不到人声模型。请解压完整包后再运行。",src);
            if ((File.GetAttributes(src)&FileAttributes.ReadOnly)!=0 || !CreateHardLink(dest,src,IntPtr.Zero))
            {
                File.Copy(src,dest); File.SetAttributes(dest,FileAttributes.Normal);
            }
        }
        static void Separate(Song song, CancellationToken cancel, Action<int,string> progress)
        {
            if (MdxSeparator.Available)
            {
                MdxSeparator.Separate(song.Mix, song.Voice, song.Accompaniment, cancel, progress, null, 1.0f);
                return;
            }
            string exe = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "engine", "sherpa-onnx-offline-source-separation.exe");
            if (!File.Exists(exe)) throw new FileNotFoundException("缺少人声分离引擎。请解压完整包后再运行。",exe);
            progress(9, "正在准备本地人声模型");
            StageModel(song.Folder,"v.onnx","vocals.fp16.onnx");
            StageModel(song.Folder,"a.onnx","accompaniment.fp16.onnx");
            const int span = 20*Rate, context = Rate, fade = Rate/10, pad = 4096;
            byte[] silence = new byte[pad*BytesPerFrame], buffer = new byte[65536];
            byte[] previousVoiceTail = null, previousAccTail = null;
            using (var source = new WaveFileReader(song.Mix))
            using (var voice = new WaveFileWriter(song.Voice,Output))
            using (var acc = new WaveFileWriter(song.Accompaniment,Output))
            {
                long frames = source.Length / BytesPerFrame;
                for (long start=0; start<frames; start+=span)
                {
                    cancel.ThrowIfCancellationRequested();
                    int core=(int)Math.Min(span,frames-start);
                    int overlap=(int)Math.Min(fade,frames-start-core);
                    long left=Math.Max(0,start-context), right=Math.Min(frames,start+core+overlap+context);
                    progress(9+(int)(70*start/frames),String.Format("正在分离人声与伴奏  ·  第 {0} / {1} 段",start/span+1,(frames+span-1)/span));
                    using (var chunk=new WaveFileWriter(Path.Combine(song.Folder,"in.wav"),Output))
                    {
                        source.Position=left*BytesPerFrame;
                        chunk.Write(silence,0,silence.Length);
                        CopyBytes(source,chunk,(right-left)*BytesPerFrame,buffer,cancel);
                        chunk.Write(silence,0,silence.Length);
                    }
                    RunSeparator(exe,song.Folder,cancel);
                    previousVoiceTail = AppendStem(Path.Combine(song.Folder,"v.wav"), voice, start-left+pad, core, overlap, previousVoiceTail);
                    previousAccTail = AppendStem(Path.Combine(song.Folder,"a.wav"), acc, start-left+pad, core, overlap, previousAccTail);
                }
            }
        }
        static byte[] AppendStem(string partPath, WaveFileWriter dest, long offsetFrames, int core, int overlap, byte[] previousTail)
        {
            using (var part=new WaveFileReader(partPath))
            {
                if (part.WaveFormat.SampleRate!=Rate || part.WaveFormat.Channels!=2 ||
                    part.WaveFormat.BitsPerSample!=16 || part.WaveFormat.Encoding!=WaveFormatEncoding.Pcm)
                    throw new InvalidDataException("分离引擎返回了意外的音频格式。");
                part.Position=offsetFrames*BytesPerFrame;
                byte[] samples=new byte[(core+overlap)*BytesPerFrame];
                ReadAll(part,samples);
                if (previousTail!=null) Blend(previousTail,samples);
                dest.Write(samples,0,core*BytesPerFrame);
                byte[] nextTail=new byte[overlap*BytesPerFrame];
                Buffer.BlockCopy(samples,core*BytesPerFrame,nextTail,0,nextTail.Length);
                return nextTail;
            }
        }
        static void CopyBytes(Stream src,Stream dest,long bytes,byte[] buffer,CancellationToken cancel)
        {
            while (bytes>0) {
                cancel.ThrowIfCancellationRequested();
                int n=src.Read(buffer,0,(int)Math.Min(bytes,buffer.Length));
                if (n==0) throw new EndOfStreamException("音频数据意外结束。");
                dest.Write(buffer,0,n); bytes-=n;
            }
        }
        static void ReadAll(Stream src,byte[] buffer)
        {
            int done=0;
            while(done<buffer.Length) {
                int n=src.Read(buffer,done,buffer.Length-done);
                if(n==0) throw new EndOfStreamException("人声片段短于原曲，请重新导入。");
                done+=n;
            }
        }
        static void Blend(byte[] tail,byte[] next)
        {
            int count=Math.Min(tail.Length,next.Length)/BytesPerFrame;
            for (int i=0;i<count;i++) {
                double weight=(i+.5)/count;
                for (int ch=0;ch<2;ch++) {
                    int k=i*4+2*ch;
                    short a=(short)(tail[k]|tail[k+1]<<8), b=(short)(next[k]|next[k+1]<<8);
                    short value=(short)Math.Round(a+(b-a)*weight);
                    next[k]=(byte)value; next[k+1]=(byte)(value>>8);
                }
            }
        }
        static void RunSeparator(string exe,string folder,CancellationToken cancel)
        {
            cancel.ThrowIfCancellationRequested();
            var start=new ProcessStartInfo(exe) {
                WorkingDirectory=folder, UseShellExecute=false, CreateNoWindow=true,
                RedirectStandardError=true, RedirectStandardOutput=true,
                Arguments="--num-threads="+Math.Max(1,Math.Min(4,Environment.ProcessorCount/2))+
                    " --spleeter-vocals=v.onnx --spleeter-accompaniment=a.onnx --input-wav=in.wav --output-vocals-wav=v.wav --output-accompaniment-wav=a.wav"
            };
            // Relative ASCII filenames also work with native builds using narrow file APIs.
            using(var p=new Process {StartInfo=start})
            {
                var log=new StringBuilder();
                p.ErrorDataReceived+=delegate(object sender,DataReceivedEventArgs e) {
                    if(e.Data==null) return;
                    lock(log){ log.AppendLine(e.Data); if(log.Length>4000) log.Remove(0,log.Length-2000); }
                };
                p.Start(); p.BeginErrorReadLine(); p.BeginOutputReadLine();
                using(cancel.Register(delegate {
                    try { if(!p.HasExited) p.Kill(); } catch(InvalidOperationException) { }
                }))
                {
                    p.WaitForExit(); cancel.ThrowIfCancellationRequested();
                    if(p.ExitCode==unchecked((int)0xc0000135))
                        throw new InvalidOperationException("分离引擎缺少运行库。请确认 engine 文件夹完整，并安装 Microsoft Visual C++ x64 运行库。");
                    if(p.ExitCode!=0) throw new InvalidOperationException("本地人声分离失败。引擎退出码 "+p.ExitCode+"。\n"+log.ToString().Trim());
                }
            }
        }
    }
}
