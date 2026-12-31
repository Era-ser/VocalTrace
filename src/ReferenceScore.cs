using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using NAudio.Midi;

namespace VocalTrace
{
    internal sealed class SearchSite
    {
        public readonly string Name, Description, Url;
        public SearchSite(string name, string description, string url)
        {
            Name = name; Description = description; Url = url;
        }
    }

    internal sealed class SongMetadata
    {
        public readonly string Artist, Title, Query;
        public readonly bool FromTags;

        static readonly Regex BracketNoise = new Regex(@"\[[^\]]*\]|【[^】]*】|\((?:[^)]*(?:live|remaster|official|ver\.?|version|mix|edit|hq|flac|ape|mp3|feat\.?|伴奏|纯音乐|现场)[^)]*)\)|（[^）]*(?:现场|伴奏|纯音乐|无损)[^）]*）", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        static readonly Regex KanaReading = new Regex(@"\s*[\(（][\u3040-\u30FF\s・ー]+[\)）]", RegexOptions.Compiled);
        static readonly Regex LeadingTrack = new Regex(@"^\s*\d{1,2}\s*[\.\-_、]\s*", RegexOptions.Compiled);
        static readonly Regex MultiSpace = new Regex(@"\s+", RegexOptions.Compiled);

        public SongMetadata(string artist, string title, bool fromTags)
        {
            Artist = (artist ?? "").Trim();
            Title = (title ?? "").Trim();
            FromTags = fromTags;
            string cleanArtist = CleanForQuery(Artist);
            string cleanTitle = CleanForQuery(Title);
            if (!string.IsNullOrEmpty(cleanArtist) && !string.IsNullOrEmpty(cleanTitle))
                Query = cleanArtist + " " + cleanTitle;
            else if (!string.IsNullOrEmpty(cleanTitle))
                Query = cleanTitle;
            else
                Query = cleanArtist;
        }

        public string DisplayLabel
        {
            get
            {
                if (!string.IsNullOrEmpty(Artist) && !string.IsNullOrEmpty(Title))
                    return Artist + " - " + Title;
                if (!string.IsNullOrEmpty(Title)) return Title;
                return Artist;
            }
        }

        static string CleanForQuery(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            s = KanaReading.Replace(s, "");
            s = BracketNoise.Replace(s, " ");
            s = MultiSpace.Replace(s, " ").Trim();
            return s;
        }

        public static SongMetadata Read(string audioPath)
        {
            string tagArtist = null, tagTitle = null;
            if (!string.IsNullOrEmpty(audioPath) && File.Exists(audioPath))
            {
                try
                {
                    using (var fs = new FileStream(audioPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                    {
                        if (fs.Length >= 10)
                        {
                            byte[] head = new byte[4];
                            fs.Read(head, 0, 4);
                            if (head[0] == 'I' && head[1] == 'D' && head[2] == '3')
                                ReadId3v2(fs, out tagArtist, out tagTitle);
                            else if (head[0] == 'f' && head[1] == 'L' && head[2] == 'a' && head[3] == 'C')
                                ReadFlacVorbis(fs, out tagArtist, out tagTitle);
                            else if (head[0] == 'O' && head[1] == 'g' && head[2] == 'g' && head[3] == 'S')
                            {
                                try
                                {
                                    using (var vr = new NVorbis.VorbisReader(audioPath))
                                    {
                                        tagTitle = vr.Tags != null ? vr.Tags.Title : null;
                                        tagArtist = vr.Tags != null ? vr.Tags.Artist : null;
                                    }
                                }
                                catch { }
                            }

                            if (string.IsNullOrEmpty(tagTitle) && string.IsNullOrEmpty(tagArtist))
                                ReadApeV2Footer(fs, out tagArtist, out tagTitle);
                            if (string.IsNullOrEmpty(tagTitle) && string.IsNullOrEmpty(tagArtist))
                                ReadId3v1(fs, out tagArtist, out tagTitle);
                        }
                    }
                }
                catch { }
            }

            string fnArtist, fnTitle;
            ParseFilename(audioPath, out fnArtist, out fnTitle);

            bool hasTags = !string.IsNullOrEmpty(tagTitle) || !string.IsNullOrEmpty(tagArtist);
            string artist = !string.IsNullOrEmpty(tagArtist) ? tagArtist : fnArtist;
            string title = !string.IsNullOrEmpty(tagTitle) ? tagTitle : fnTitle;
            return new SongMetadata(artist, title, hasTags);
        }

        internal static void ParseFilename(string path, out string artist, out string title)
        {
            artist = ""; title = "";
            if (string.IsNullOrEmpty(path)) return;
            string name = Path.GetFileNameWithoutExtension(path) ?? "";
            // Strip chained pseudo-extensions like ".mflac0" or ".qmc0"
            string[] extraExts = { ".mflac0", ".mflac", ".mgg0", ".mgg", ".qmc0", ".qmcflac", ".ncm", ".flac", ".ape", ".ogg", ".mp3", ".wav", ".m4a" };
            bool stripped = true;
            while (stripped)
            {
                stripped = false;
                foreach (string ext in extraExts)
                {
                    if (name.EndsWith(ext, StringComparison.OrdinalIgnoreCase) && name.Length > ext.Length)
                    {
                        name = name.Substring(0, name.Length - ext.Length);
                        stripped = true;
                    }
                }
            }
            name = BracketNoise.Replace(name, " ");
            name = LeadingTrack.Replace(name, "");
            name = MultiSpace.Replace(name, " ").Trim();

            string[] seps = { " - ", " — ", " – ", "－" };
            foreach (string sep in seps)
            {
                int idx = name.IndexOf(sep, StringComparison.Ordinal);
                if (idx > 0 && idx + sep.Length < name.Length)
                {
                    artist = name.Substring(0, idx).Trim();
                    title = name.Substring(idx + sep.Length).Trim();
                    return;
                }
            }
            title = name;
        }

        static void ReadId3v2(FileStream fs, out string artist, out string title)
        {
            artist = null; title = null;
            fs.Position = 0;
            byte[] hdr = new byte[10];
            if (fs.Read(hdr, 0, 10) != 10) return;
            int major = hdr[3];
            if (major < 2 || major > 4) return;
            int flags = hdr[5];
            int tagSize = ((hdr[6] & 0x7F) << 21) | ((hdr[7] & 0x7F) << 14) | ((hdr[8] & 0x7F) << 7) | (hdr[9] & 0x7F);
            long tagEnd = Math.Min(fs.Length, 10L + tagSize);

            // Skip optional extended header
            if ((flags & 0x40) != 0 && fs.Position + 4 <= tagEnd)
            {
                byte[] ext = new byte[4];
                if (fs.Read(ext, 0, 4) == 4)
                {
                    int extSize = major == 4
                        ? (((ext[0] & 0x7F) << 21) | ((ext[1] & 0x7F) << 14) | ((ext[2] & 0x7F) << 7) | (ext[3] & 0x7F)) - 4
                        : ((ext[0] << 24) | (ext[1] << 16) | (ext[2] << 8) | ext[3]);
                    if (extSize > 0 && fs.Position + extSize < tagEnd) fs.Position += extSize;
                }
            }

            int headerLen = major == 2 ? 6 : 10;
            byte[] fh = new byte[10];
            while (fs.Position + headerLen <= tagEnd)
            {
                if (fs.Read(fh, 0, headerLen) != headerLen) break;
                if (fh[0] == 0) break; // Padding reached
                string id = Encoding.ASCII.GetString(fh, 0, major == 2 ? 3 : 4);
                int frameSize;
                if (major == 2)
                    frameSize = (fh[3] << 16) | (fh[4] << 8) | fh[5];
                else if (major == 4)
                    frameSize = ((fh[4] & 0x7F) << 21) | ((fh[5] & 0x7F) << 14) | ((fh[6] & 0x7F) << 7) | (fh[7] & 0x7F);
                else
                    frameSize = (fh[4] << 24) | (fh[5] << 16) | (fh[6] << 8) | fh[7];

                if (frameSize <= 0 || fs.Position + frameSize > tagEnd) break;
                bool wantTitle = id == "TIT2" || id == "TT2";
                bool wantArtist = id == "TPE1" || id == "TP1";
                if ((wantTitle || wantArtist) && frameSize <= 16384)
                {
                    byte[] data = new byte[frameSize];
                    if (fs.Read(data, 0, frameSize) != frameSize) break;
                    string val = DecodeId3Text(data);
                    if (wantTitle && string.IsNullOrEmpty(title)) title = val;
                    if (wantArtist && string.IsNullOrEmpty(artist)) artist = val;
                    if (!string.IsNullOrEmpty(title) && !string.IsNullOrEmpty(artist)) return;
                }
                else
                {
                    fs.Position += frameSize;
                }
            }
        }

        static string DecodeId3Text(byte[] data)
        {
            if (data == null || data.Length <= 1) return "";
            byte enc = data[0];
            int offset = 1, len = data.Length - 1;
            string s;
            if (enc == 3) s = Encoding.UTF8.GetString(data, offset, len);
            else if (enc == 2) s = Encoding.BigEndianUnicode.GetString(data, offset, len);
            else if (enc == 1)
            {
                if (len >= 2 && data[offset] == 0xFE && data[offset + 1] == 0xFF)
                    s = Encoding.BigEndianUnicode.GetString(data, offset + 2, len - 2);
                else if (len >= 2 && data[offset] == 0xFF && data[offset + 1] == 0xFE)
                    s = Encoding.Unicode.GetString(data, offset + 2, len - 2);
                else
                    s = Encoding.Unicode.GetString(data, offset, len);
            }
            else
            {
                s = DecodeLooseBytes(data, offset, len);
            }
            int nul = s.IndexOf('\0');
            if (nul >= 0) s = s.Substring(0, nul);
            return s.Trim();
        }

        internal static string DecodeLooseBytes(byte[] data, int offset, int len)
        {
            try { return new UTF8Encoding(false, true).GetString(data, offset, len); }
            catch (DecoderFallbackException)
            {
                try { return Encoding.GetEncoding(936).GetString(data, offset, len); }
                catch { return Encoding.GetEncoding("ISO-8859-1").GetString(data, offset, len); }
            }
        }

        static void ReadFlacVorbis(FileStream fs, out string artist, out string title)
        {
            artist = null; title = null;
            fs.Position = 4;
            byte[] bh = new byte[4];
            while (fs.Position + 4 <= fs.Length)
            {
                if (fs.Read(bh, 0, 4) != 4) break;
                bool isLast = (bh[0] & 0x80) != 0;
                int type = bh[0] & 0x7F;
                int len = (bh[1] << 16) | (bh[2] << 8) | bh[3];
                if (len < 0 || fs.Position + len > fs.Length) break;
                if (type == 4 && len <= 262144)
                {
                    byte[] buf = new byte[len];
                    if (fs.Read(buf, 0, len) != len) break;
                    int pos = 0;
                    if (pos + 4 > len) break;
                    int vendorLen = BitConverter.ToInt32(buf, pos); pos += 4;
                    if (vendorLen < 0 || pos + vendorLen + 4 > len) break;
                    pos += vendorLen;
                    int count = BitConverter.ToInt32(buf, pos); pos += 4;
                    for (int i = 0; i < count && pos + 4 <= len; i++)
                    {
                        int itemLen = BitConverter.ToInt32(buf, pos); pos += 4;
                        if (itemLen < 0 || pos + itemLen > len) break;
                        string entry = Encoding.UTF8.GetString(buf, pos, itemLen);
                        pos += itemLen;
                        int eq = entry.IndexOf('=');
                        if (eq <= 0) continue;
                        string k = entry.Substring(0, eq).Trim().ToUpperInvariant();
                        string v = entry.Substring(eq + 1).Trim();
                        if (k == "TITLE" && string.IsNullOrEmpty(title)) title = v;
                        else if ((k == "ARTIST" || k == "ALBUMARTIST") && string.IsNullOrEmpty(artist)) artist = v;
                    }
                    return;
                }
                fs.Position += len;
                if (isLast) break;
            }
        }

        static void ReadApeV2Footer(FileStream fs, out string artist, out string title)
        {
            artist = null; title = null;
            long[] footerOffsets = { fs.Length - 32, fs.Length - 160 };
            foreach (long footerPos in footerOffsets)
            {
                if (footerPos < 0) continue;
                fs.Position = footerPos;
                byte[] footer = new byte[32];
                if (fs.Read(footer, 0, 32) != 32) continue;
                if (Encoding.ASCII.GetString(footer, 0, 8) != "APETAGEX") continue;
                uint tagSize = BitConverter.ToUInt32(footer, 12);
                uint itemCount = BitConverter.ToUInt32(footer, 16);
                if (tagSize <= 32 || tagSize > 262144 || itemCount > 1024) continue;
                long start = footerPos + 32 - tagSize;
                if (start < 0) continue;
                fs.Position = start;
                byte[] buf = new byte[tagSize - 32];
                if (fs.Read(buf, 0, buf.Length) != buf.Length) continue;
                int pos = 0;
                for (uint i = 0; i < itemCount && pos + 8 < buf.Length; i++)
                {
                    uint valLen = BitConverter.ToUInt32(buf, pos);
                    uint flags = BitConverter.ToUInt32(buf, pos + 4);
                    pos += 8;
                    int keyStart = pos;
                    while (pos < buf.Length && buf[pos] != 0) pos++;
                    if (pos >= buf.Length) break;
                    string key = Encoding.ASCII.GetString(buf, keyStart, pos - keyStart).Trim().ToUpperInvariant();
                    pos++; // skip NUL
                    if (pos + valLen > buf.Length) break;
                    if ((flags & 6) == 0)
                    {
                        string val = Encoding.UTF8.GetString(buf, pos, (int)valLen).Replace('\0', ' ').Trim();
                        if (key == "TITLE" && string.IsNullOrEmpty(title)) title = val;
                        else if (key == "ARTIST" && string.IsNullOrEmpty(artist)) artist = val;
                    }
                    pos += (int)valLen;
                }
                if (!string.IsNullOrEmpty(title) || !string.IsNullOrEmpty(artist)) return;
            }
        }

        static void ReadId3v1(FileStream fs, out string artist, out string title)
        {
            artist = null; title = null;
            if (fs.Length < 128) return;
            fs.Position = fs.Length - 128;
            byte[] buf = new byte[128];
            if (fs.Read(buf, 0, 128) != 128) return;
            if (buf[0] != 'T' || buf[1] != 'A' || buf[2] != 'G') return;
            title = DecodeLooseBytes(buf, 3, 30).TrimEnd('\0', ' ');
            artist = DecodeLooseBytes(buf, 33, 30).TrimEnd('\0', ' ');
        }

        public static SearchSite[] BuildSearchSites(SongMetadata meta)
        {
            string q = meta != null && !string.IsNullOrEmpty(meta.Query) ? meta.Query : "";
            string enc = Uri.EscapeDataString(q);
            return new[]
            {
                new SearchSite("Songsterr", "多轨吉他六线谱 / 人声谱", "https://www.songsterr.com/?pattern=" + enc),
                new SearchSite("Ultimate Guitar", "欧美 / 流行吉他和弦谱与 Pro 谱", "https://www.ultimate-guitar.com/search.php?search_type=title&value=" + enc),
                new SearchSite("U-FRET", "日语歌曲吉他和弦谱（带歌词，可直接复制粘贴）", "https://www.ufret.jp/search.php?key=" + enc),
                new SearchSite("MuseScore", "标准五线谱（可下载 .mid / .mxl 对照导入）", "https://musescore.com/sheetmusic?text=" + enc),
                new SearchSite("有谱么 (Yopu)", "中文弹唱吉他谱与和弦谱", "https://www.bing.com/search?q=site%3Ayopu.co+" + enc),
                new SearchSite("J-Total Music", "日语吉他弹唱和弦谱", "https://www.bing.com/search?q=site%3Amusic.j-total.net+" + enc)
            };
        }
    }

    internal sealed class MidiTrackInfo
    {
        public readonly int TrackIndex;
        public readonly string Name;
        public readonly int Channel;
        public readonly int NoteCount;
        public readonly int MinMidi, MaxMidi;
        public readonly double PolyphonyRatio;
        public readonly bool IsDrum;
        public readonly string SuggestedRole;

        public MidiTrackInfo(int index, string name, int channel, int noteCount, int minMidi, int maxMidi, double polyRatio, bool isDrum, string role)
        {
            TrackIndex = index; Name = name; Channel = channel; NoteCount = noteCount;
            MinMidi = minMidi; MaxMidi = maxMidi; PolyphonyRatio = polyRatio;
            IsDrum = isDrum; SuggestedRole = role;
        }

        public string DisplayText
        {
            get
            {
                string range = NoteCount > 0 ? (PitchMap.Name(MinMidi) + "–" + PitchMap.Name(MaxMidi)) : "无音符";
                string tag = string.IsNullOrEmpty(SuggestedRole) ? "" : (" [" + SuggestedRole + "]");
                return String.Format("轨 {0}: {1} ({2} 音符, {3}, 复音 {4:0}%){5}",
                    TrackIndex, string.IsNullOrEmpty(Name) ? ("Ch " + Channel) : Name,
                    NoteCount, range, PolyphonyRatio * 100.0, tag);
            }
        }
    }

    internal sealed class ReferenceMetrics
    {
        public readonly int MelodyFrames;
        public readonly double MelodyHitRate50c;
        public readonly double MelodyOctaveErrorRate;
        public readonly double MelodyMissRate;
        public readonly double ChordComparedSeconds;
        public readonly double ChordAgreementRate;
        public readonly double ChordRootAgreementRate;

        public ReferenceMetrics(int melodyFrames, double hit50, double octErr, double miss,
            double chordSec, double chordAgree, double chordRootAgree)
        {
            MelodyFrames = melodyFrames;
            MelodyHitRate50c = hit50;
            MelodyOctaveErrorRate = octErr;
            MelodyMissRate = miss;
            ChordComparedSeconds = chordSec;
            ChordAgreementRate = chordAgree;
            ChordRootAgreementRate = chordRootAgree;
        }

        public string FormatSummary()
        {
            var parts = new List<string>();
            if (MelodyFrames > 0)
            {
                parts.Add(String.Format("人声 ±50¢ 命中 {0:0.0}%（八度差 {1:0.0}% · 漏检 {2:0.0}%）",
                    MelodyHitRate50c * 100.0, MelodyOctaveErrorRate * 100.0, MelodyMissRate * 100.0));
            }
            if (ChordComparedSeconds > 0.1)
            {
                parts.Add(String.Format("和弦一致 {0:0.0}%（根音一致 {1:0.0}%）",
                    ChordAgreementRate * 100.0, ChordRootAgreementRate * 100.0));
            }
            return parts.Count > 0 ? string.Join(" · ", parts.ToArray()) : "暂无可重叠比对的音符或和弦区间。";
        }
    }

    internal sealed class ReferenceScore
    {
        public readonly string SourceName;
        public double TimeOffset;
        public readonly List<MelodyNote> Notes = new List<MelodyNote>();
        public readonly List<ChordSegment> Chords = new List<ChordSegment>();
        public readonly List<LyricSyllable> Lyrics = new List<LyricSyllable>();
        public readonly int ChordCount;
        public readonly bool UsedLyricAlignment;

        public bool HasMelody { get { return Notes.Count > 0; } }
        public bool HasChords { get { return ChordCount > 0; } }
        public bool HasLyrics { get { return Lyrics.Count > 0; } }

        public ReferenceScore(string sourceName, List<MelodyNote> notes, List<ChordSegment> chords,
            double timeOffset = 0.0, bool usedLyricAlignment = false)
            : this(sourceName, notes, chords, timeOffset, usedLyricAlignment, null)
        {
        }

        public ReferenceScore(string sourceName, List<MelodyNote> notes, List<ChordSegment> chords,
            double timeOffset, bool usedLyricAlignment, List<LyricSyllable> lyrics)
        {
            SourceName = string.IsNullOrEmpty(sourceName) ? "标准对照谱" : sourceName;
            TimeOffset = timeOffset;
            UsedLyricAlignment = usedLyricAlignment;
            if (notes != null)
            {
                Notes.AddRange(notes);
                Notes.Sort(delegate(MelodyNote a, MelodyNote b) { return a.Start.CompareTo(b.Start); });
            }
            if (chords != null)
            {
                Chords.AddRange(chords);
                Chords.Sort(delegate(ChordSegment a, ChordSegment b) { return a.Start.CompareTo(b.Start); });
                for (int i = 0; i < Chords.Count; i++) if (!Chords[i].IsRest) ChordCount++;
            }
            if (lyrics != null)
            {
                Lyrics.AddRange(lyrics);
                Lyrics.Sort(delegate(LyricSyllable a, LyricSyllable b) { return a.Start.CompareTo(b.Start); });
            }
        }

        public LyricTrack ToLyricTrack()
        {
            if (Lyrics.Count == 0) return null;
            // Group syllables into display lines separated by >= 1.2s pauses or every ~14 syllables
            var lines = new List<LyricLine>();
            var allSylls = new List<LyricSyllable>(Lyrics.Count);
            int curStartIdx = 0;
            while (curStartIdx < Lyrics.Count)
            {
                int endIdx = curStartIdx + 1;
                while (endIdx < Lyrics.Count && endIdx - curStartIdx < 16 &&
                       Lyrics[endIdx].Start - Lyrics[endIdx - 1].End < 1.15)
                {
                    endIdx++;
                }
                int lineIdx = lines.Count;
                var lineSylls = new List<LyricSyllable>(endIdx - curStartIdx);
                var sb = new StringBuilder();
                for (int k = curStartIdx; k < endIdx; k++)
                {
                    LyricSyllable raw = Lyrics[k];
                    double s = Math.Max(0, raw.Start + TimeOffset);
                    double e = Math.Max(s + 0.05, raw.End + TimeOffset);
                    var sy = new LyricSyllable(s, e, raw.Text, raw.Reading, raw.PitchMidi, raw.Melisma, 1.0f, lineIdx);
                    lineSylls.Add(sy);
                    allSylls.Add(sy);
                    if (sb.Length > 0 && raw.Text.Length > 0 && LyricTokenizer.IsLatinLetter(raw.Text[0]) &&
                        LyricTokenizer.IsLatinLetter(sb[sb.Length - 1]))
                        sb.Append(' ');
                    sb.Append(raw.Text);
                }
                lines.Add(new LyricLine(lineSylls[0].Start, sb.ToString(), lineSylls[lineSylls.Count - 1].End, lineSylls));
                curStartIdx = endIdx;
            }
            return new LyricTrack(SourceName, lines, allSylls, LyricAlignmentKind.ExactFormat);
        }

        public int FirstVisibleNote(double displayLeft)
        {
            double rawLeft = displayLeft - TimeOffset;
            int lo = 0, hi = Notes.Count;
            while (lo < hi)
            {
                int m = lo + (hi - lo) / 2;
                if (Notes[m].End < rawLeft) lo = m + 1;
                else hi = m;
            }
            return lo;
        }

        public int FirstVisibleChord(double displayLeft)
        {
            double rawLeft = displayLeft - TimeOffset;
            int lo = 0, hi = Chords.Count;
            while (lo < hi)
            {
                int m = lo + (hi - lo) / 2;
                if (Chords[m].End < rawLeft) lo = m + 1;
                else hi = m;
            }
            return lo;
        }

        public ChordSegment ChordAt(double displaySeconds)
        {
            if (Chords.Count == 0) return null;
            double raw = displaySeconds - TimeOffset;
            int lo = 0, hi = Chords.Count - 1;
            while (lo <= hi)
            {
                int m = lo + (hi - lo) / 2;
                ChordSegment s = Chords[m];
                if (raw < s.Start) hi = m - 1;
                else if (raw >= s.End) lo = m + 1;
                else return s;
            }
            return null;
        }

        public ReferenceMetrics Evaluate(PitchMap aiPitch, ChordMap aiChords)
        {
            int mTotal = 0, mHit = 0, mOct = 0, mMiss = 0;
            if (HasMelody && aiPitch != null)
            {
                for (int i = 0; i < Notes.Count; i++)
                {
                    MelodyNote n = Notes[i];
                    double s = Math.Max(0, n.Start + TimeOffset);
                    double e = Math.Min(aiPitch.Duration, n.End + TimeOffset);
                    if (e - s < 0.02) continue;
                    for (double t = s + 0.01; t < e - 0.005; t += 0.02)
                    {
                        mTotal++;
                        float ai = aiPitch.At(t);
                        if (float.IsNaN(ai)) { mMiss++; continue; }
                        double diff = Math.Abs(ai - n.Midi);
                        if (diff <= 0.50) mHit++;
                        else if (Math.Abs(diff - 12.0) <= 0.50 || Math.Abs(diff - 24.0) <= 0.50) mOct++;
                    }
                }
            }

            double cTotalSec = 0, cExactSec = 0, cRootSec = 0;
            if (HasChords && aiChords != null && aiChords.ChordCount > 0)
            {
                const double step = 0.05;
                for (int i = 0; i < Chords.Count; i++)
                {
                    ChordSegment rc = Chords[i];
                    if (rc.IsRest) continue;
                    double s = Math.Max(0, rc.Start + TimeOffset);
                    double e = Math.Min(aiChords.Duration, rc.End + TimeOffset);
                    if (e - s < step) continue;
                    for (double t = s + step * 0.5; t < e; t += step)
                    {
                        ChordSegment ac = aiChords.At(t);
                        if (ac == null || ac.IsRest) continue;
                        cTotalSec += step;
                        if (ac.Root == rc.Root)
                        {
                            cRootSec += step;
                            if (ac.Quality == rc.Quality) cExactSec += step;
                        }
                    }
                }
            }

            return new ReferenceMetrics(
                mTotal,
                mTotal > 0 ? (double)mHit / mTotal : 0,
                mTotal > 0 ? (double)mOct / mTotal : 0,
                mTotal > 0 ? (double)mMiss / mTotal : 0,
                cTotalSec,
                cTotalSec > 0 ? cExactSec / cTotalSec : 0,
                cTotalSec > 0 ? cRootSec / cTotalSec : 0);
        }

        public double EstimateBestOffset(PitchMap aiPitch, ChordMap aiChords, double maxSearchSeconds = 8.0)
        {
            if ((!HasMelody || aiPitch == null) && (!HasChords || aiChords == null || aiChords.ChordCount == 0))
                return 0.0;

            double zeroScore = ScoreOffset(0.0, aiPitch, aiChords);
            var peaks = new List<KeyValuePair<double, double>>();

            // Coarse search at 0.20s steps
            for (double off = -maxSearchSeconds; off <= maxSearchSeconds + 1e-6; off += 0.20)
            {
                double sc = ScoreOffset(off, aiPitch, aiChords);
                peaks.Add(new KeyValuePair<double, double>(off, sc));
            }
            peaks.Sort(delegate(KeyValuePair<double, double> a, KeyValuePair<double, double> b) { return b.Value.CompareTo(a.Value); });

            double bestOff = 0.0, bestScore = zeroScore;
            int inspect = Math.Min(4, peaks.Count);
            for (int k = 0; k < inspect; k++)
            {
                double center = peaks[k].Key;
                double localBest = double.NegativeInfinity;
                double tieSum = 0; int tieCount = 0;
                for (double off = center - 0.24; off <= center + 0.24 + 1e-6; off += 0.02)
                {
                    double sc = ScoreOffset(off, aiPitch, aiChords);
                    if (sc > localBest + 1e-6)
                    {
                        localBest = sc;
                        tieSum = off; tieCount = 1;
                    }
                    else if (Math.Abs(sc - localBest) <= 1e-6)
                    {
                        tieSum += off; tieCount++;
                    }
                }
                if (tieCount > 0 && localBest > bestScore)
                {
                    bestScore = localBest;
                    bestOff = tieSum / tieCount;
                }
            }

            // Keep 0.0 when improvement is negligible so already-aligned scores stay exact
            if (Math.Abs(bestOff) < 0.04 || bestScore <= zeroScore + Math.Max(1.0, Math.Abs(zeroScore) * 0.03))
                return 0.0;
            return Math.Round(bestOff, 2);
        }

        double ScoreOffset(double offset, PitchMap aiPitch, ChordMap aiChords)
        {
            double score = 0;
            if (HasMelody && aiPitch != null)
            {
                int stride = Math.Max(1, Notes.Count / 160);
                for (int i = 0; i < Notes.Count; i += stride)
                {
                    MelodyNote n = Notes[i];
                    double dur = n.End - n.Start;
                    if (dur < 0.05) continue;
                    // Sample interior points near onset, middle, and release so exact note edges lock in
                    double[] fracs = { 0.12, 0.38, 0.62, 0.88 };
                    for (int f = 0; f < fracs.Length; f++)
                    {
                        double t = n.Start + dur * fracs[f] + offset;
                        if (t < 0 || t >= aiPitch.Duration) continue;
                        float ai = aiPitch.At(t);
                        if (float.IsNaN(ai)) { score -= 0.08; continue; }
                        double diff = Math.Abs(ai - n.Midi);
                        if (diff <= 0.60) score += 0.45;
                        else if (Math.Abs(diff - 12.0) <= 0.60) score += 0.15;
                        else score -= 0.12;
                    }
                    // Onset / release boundary alignment bonus when surrounded by rest or different pitch
                    double tBefore = n.Start - 0.03 + offset;
                    if (tBefore >= 0 && tBefore < aiPitch.Duration &&
                        (i == 0 || Notes[i - 1].Midi != n.Midi || n.Start - Notes[i - 1].End > 0.04))
                    {
                        float b = aiPitch.At(tBefore);
                        if (float.IsNaN(b) || Math.Abs(b - n.Midi) > 0.7) score += 0.20;
                    }
                    double tAfter = n.End + 0.03 + offset;
                    if (tAfter >= 0 && tAfter < aiPitch.Duration &&
                        (i + 1 >= Notes.Count || Notes[i + 1].Midi != n.Midi || Notes[i + 1].Start - n.End > 0.04))
                    {
                        float a = aiPitch.At(tAfter);
                        if (float.IsNaN(a) || Math.Abs(a - n.Midi) > 0.7) score += 0.20;
                    }
                }
            }
            if (HasChords && aiChords != null && aiChords.ChordCount > 0)
            {
                int stride = Math.Max(1, Chords.Count / 100);
                double[] fracs = { 0.2, 0.5, 0.8 };
                for (int i = 0; i < Chords.Count; i += stride)
                {
                    ChordSegment c = Chords[i];
                    if (c.IsRest) continue;
                    double dur = c.End - c.Start;
                    if (dur < 0.08) continue;
                    for (int f = 0; f < fracs.Length; f++)
                    {
                        double t = c.Start + dur * fracs[f] + offset;
                        if (t < 0 || t >= aiChords.Duration) continue;
                        ChordSegment ac = aiChords.At(t);
                        if (ac == null || ac.IsRest) continue;
                        if (ac.Root == c.Root && ac.Quality == c.Quality) score += 0.5;
                        else if (ac.Root == c.Root) score += 0.2;
                        else score -= 0.1;
                    }
                }
            }
            return score;
        }

        public void Save(string path)
        {
            using (var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None))
            using (var bw = new BinaryWriter(fs, Encoding.UTF8))
            {
                bw.Write(0x53525456); // "VTRS"
                bw.Write(2);
                bw.Write(SourceName ?? "");
                bw.Write(TimeOffset);
                bw.Write(UsedLyricAlignment);
                bw.Write(Notes.Count);
                for (int i = 0; i < Notes.Count; i++)
                {
                    bw.Write(Notes[i].Start);
                    bw.Write(Notes[i].End);
                    bw.Write(Notes[i].Midi);
                }
                bw.Write(Chords.Count);
                for (int i = 0; i < Chords.Count; i++)
                {
                    bw.Write(Chords[i].Start);
                    bw.Write(Chords[i].End);
                    bw.Write(Chords[i].Root);
                    bw.Write((int)Chords[i].Quality);
                }
                bw.Write(Lyrics.Count);
                for (int i = 0; i < Lyrics.Count; i++)
                {
                    bw.Write(Lyrics[i].Start);
                    bw.Write(Lyrics[i].End);
                    bw.Write(Lyrics[i].Text ?? "");
                    bw.Write(Lyrics[i].PitchMidi);
                    bw.Write(Lyrics[i].Melisma);
                }
            }
        }

        public static ReferenceScore Load(string path)
        {
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            using (var br = new BinaryReader(fs, Encoding.UTF8))
            {
                if (br.ReadInt32() != 0x53525456) throw new InvalidDataException("Invalid reference score header.");
                int ver = br.ReadInt32();
                if (ver != 1 && ver != 2) throw new InvalidDataException("Unsupported reference score version.");
                string name = br.ReadString();
                double offset = br.ReadDouble();
                bool lrcAligned = br.ReadBoolean();
                int nCount = br.ReadInt32();
                if (nCount < 0 || nCount > 500000) throw new InvalidDataException("Invalid reference note count.");
                var notes = new List<MelodyNote>(nCount);
                for (int i = 0; i < nCount; i++)
                    notes.Add(new MelodyNote(br.ReadDouble(), br.ReadDouble(), br.ReadInt32()));
                int cCount = br.ReadInt32();
                if (cCount < 0 || cCount > 200000) throw new InvalidDataException("Invalid reference chord count.");
                var chords = new List<ChordSegment>(cCount);
                for (int i = 0; i < cCount; i++)
                {
                    double s = br.ReadDouble(), e = br.ReadDouble();
                    int r = br.ReadInt32();
                    ChordQuality q = (ChordQuality)br.ReadInt32();
                    chords.Add(new ChordSegment(s, e, r, q));
                }
                var lyrics = new List<LyricSyllable>();
                if (ver >= 2)
                {
                    int lyCount = br.ReadInt32();
                    if (lyCount < 0 || lyCount > 200000) throw new InvalidDataException("Invalid reference lyric count.");
                    for (int i = 0; i < lyCount; i++)
                    {
                        double ls = br.ReadDouble(), le = br.ReadDouble();
                        string lt = br.ReadString();
                        float lp = br.ReadSingle();
                        bool lm = br.ReadBoolean();
                        lyrics.Add(new LyricSyllable(ls, le, lt, "", lp, lm, 1.0f, -1));
                    }
                }
                return new ReferenceScore(name, notes, chords, offset, lrcAligned, lyrics);
            }
        }

        // ==================== MIDI IMPORT ====================

        sealed class TempoSegment
        {
            public readonly long Tick;
            public readonly double Seconds;
            public readonly int MicrosecondsPerQuarter;
            public TempoSegment(long tick, double sec, int uspQ) { Tick = tick; Seconds = sec; MicrosecondsPerQuarter = uspQ; }
        }

        sealed class RawNote
        {
            public readonly double Start, End;
            public readonly int Midi;
            public RawNote(double s, double e, int m) { Start = s; End = e; Midi = m; }
        }

        static List<TempoSegment> BuildTempoMap(MidiFile mf)
        {
            var rawTempos = new List<KeyValuePair<long, int>>();
            for (int t = 0; t < mf.Tracks; t++)
            {
                foreach (MidiEvent ev in mf.Events[t])
                {
                    var te = ev as TempoEvent;
                    if (te != null) rawTempos.Add(new KeyValuePair<long, int>(te.AbsoluteTime, te.MicrosecondsPerQuarterNote));
                }
            }
            rawTempos.Sort(delegate(KeyValuePair<long, int> a, KeyValuePair<long, int> b) { return a.Key.CompareTo(b.Key); });
            var map = new List<TempoSegment>();
            long lastTick = 0;
            double lastSec = 0;
            int curUspq = 500000; // default 120 BPM
            map.Add(new TempoSegment(0, 0, curUspq));
            int ppq = Math.Max(1, mf.DeltaTicksPerQuarterNote);
            for (int i = 0; i < rawTempos.Count; i++)
            {
                long tick = rawTempos[i].Key;
                int uspq = Math.Max(10000, rawTempos[i].Value);
                if (tick == lastTick)
                {
                    map[map.Count - 1] = new TempoSegment(tick, lastSec, uspq);
                    curUspq = uspq;
                }
                else
                {
                    lastSec += (tick - lastTick) * (curUspq / 1000000.0) / ppq;
                    lastTick = tick;
                    curUspq = uspq;
                    map.Add(new TempoSegment(tick, lastSec, curUspq));
                }
            }
            return map;
        }

        static double TickToSeconds(long tick, int ppq, List<TempoSegment> tempoMap)
        {
            int lo = 0, hi = tempoMap.Count - 1, idx = 0;
            while (lo <= hi)
            {
                int mid = lo + (hi - lo) / 2;
                if (tempoMap[mid].Tick <= tick) { idx = mid; lo = mid + 1; }
                else hi = mid - 1;
            }
            TempoSegment seg = tempoMap[idx];
            return seg.Seconds + (tick - seg.Tick) * (seg.MicrosecondsPerQuarter / 1000000.0) / Math.Max(1, ppq);
        }

        static List<RawNote> ExtractTrackNotes(MidiFile mf, int trackIndex, List<TempoSegment> tempoMap, out string trackName, out int primaryChannel, out bool isDrum)
        {
            trackName = "";
            primaryChannel = 1;
            int drumCount = 0, nonDrumCount = 0;
            int[] chCounts = new int[17];
            var open = new Dictionary<int, long>();
            var notes = new List<RawNote>();
            int ppq = Math.Max(1, mf.DeltaTicksPerQuarterNote);

            foreach (MidiEvent ev in mf.Events[trackIndex])
            {
                var textEv = ev as TextEvent;
                if (textEv != null && textEv.MetaEventType == MetaEventType.SequenceTrackName && string.IsNullOrEmpty(trackName))
                    trackName = (textEv.Text ?? "").Trim();

                var noteOn = ev as NoteOnEvent;
                if (noteOn != null && noteOn.Velocity > 0)
                {
                    if (noteOn.Channel == 10) drumCount++;
                    else nonDrumCount++;
                    if (noteOn.Channel >= 1 && noteOn.Channel <= 16) chCounts[noteOn.Channel]++;
                    int key = noteOn.Channel * 128 + noteOn.NoteNumber;
                    long prevStart;
                    if (open.TryGetValue(key, out prevStart) && noteOn.AbsoluteTime > prevStart)
                    {
                        double s = TickToSeconds(prevStart, ppq, tempoMap);
                        double e = TickToSeconds(noteOn.AbsoluteTime, ppq, tempoMap);
                        if (e - s >= 0.02) notes.Add(new RawNote(s, e, noteOn.NoteNumber));
                    }
                    open[key] = noteOn.AbsoluteTime;
                }
                else
                {
                    NoteEvent noteOff = ev as NoteEvent;
                    bool isOff = (noteOn != null && noteOn.Velocity == 0) || (noteOff != null && noteOff.CommandCode == MidiCommandCode.NoteOff);
                    if (isOff && noteOff != null)
                    {
                        int key = noteOff.Channel * 128 + noteOff.NoteNumber;
                        long startTick;
                        if (open.TryGetValue(key, out startTick))
                        {
                            open.Remove(key);
                            if (noteOff.AbsoluteTime > startTick)
                            {
                                double s = TickToSeconds(startTick, ppq, tempoMap);
                                double e = TickToSeconds(noteOff.AbsoluteTime, ppq, tempoMap);
                                if (e - s >= 0.02) notes.Add(new RawNote(s, e, noteOff.NoteNumber));
                            }
                        }
                    }
                }
            }

            int bestCh = 1, bestChCount = -1;
            for (int c = 1; c <= 16; c++)
                if (chCounts[c] > bestChCount) { bestChCount = chCounts[c]; bestCh = c; }
            primaryChannel = bestCh;
            isDrum = drumCount > nonDrumCount;
            notes.Sort(delegate(RawNote a, RawNote b) { int c = a.Start.CompareTo(b.Start); return c != 0 ? c : b.Midi.CompareTo(a.Midi); });
            return notes;
        }

        public static List<MidiTrackInfo> InspectMidiTracks(string path, out int suggestedMelodyTrack, out int suggestedChordTrack)
        {
            suggestedMelodyTrack = -1;
            suggestedChordTrack = -1;
            var mf = new MidiFile(path, false);
            var tempoMap = BuildTempoMap(mf);
            var result = new List<MidiTrackInfo>();

            double bestMelScore = double.NegativeInfinity;
            double bestChordScore = double.NegativeInfinity;

            for (int t = 0; t < mf.Tracks; t++)
            {
                string name; int ch; bool isDrum;
                List<RawNote> notes = ExtractTrackNotes(mf, t, tempoMap, out name, out ch, out isDrum);
                if (notes.Count == 0) continue;

                int minM = 127, maxM = 0, overlapCount = 0;
                double activeEnd = -1;
                for (int i = 0; i < notes.Count; i++)
                {
                    if (notes[i].Midi < minM) minM = notes[i].Midi;
                    if (notes[i].Midi > maxM) maxM = notes[i].Midi;
                    if (i > 0 && notes[i].Start < activeEnd - 0.04) overlapCount++;
                    if (notes[i].End > activeEnd) activeEnd = notes[i].End;
                }
                double poly = (double)overlapCount / Math.Max(1, notes.Count);
                string lower = (name ?? "").ToLowerInvariant();
                bool vocalName = lower.Contains("vocal") || lower.Contains("voice") || lower.Contains("melody") ||
                    lower.Contains("lead") || lower.Contains("sing") || lower.Contains("人声") || lower.Contains("主唱") || lower.Contains("旋律");
                bool chordName = lower.Contains("guitar") || lower.Contains("chord") || lower.Contains("rhythm") ||
                    lower.Contains("accomp") || lower.Contains("piano") || lower.Contains("strum") || lower.Contains("吉他") || lower.Contains("和弦") || lower.Contains("伴奏");

                if (!isDrum)
                {
                    double melScore = (1.0 - poly) * 2.5 + Math.Min(1.5, notes.Count / 60.0);
                    if (vocalName) melScore += 4.0;
                    if (minM >= 40 && maxM <= 88) melScore += 1.0;
                    if (maxM < 50) melScore -= 2.5; // likely bass track
                    if (melScore > bestMelScore) { bestMelScore = melScore; suggestedMelodyTrack = t; }

                    double chScore = poly * 3.0 + Math.Min(1.5, notes.Count / 80.0);
                    if (chordName) chScore += 3.5;
                    if (poly >= 0.25 && chScore > bestChordScore) { bestChordScore = chScore; suggestedChordTrack = t; }
                }

                string role = isDrum ? "打击乐" : (vocalName ? "人声候选" : (chordName ? "吉他/伴奏候选" : (poly >= 0.35 ? "和弦/复音轨" : "单音旋律轨")));
                result.Add(new MidiTrackInfo(t, name, ch, notes.Count, minM, maxM, poly, isDrum, role));
            }

            if (suggestedChordTrack == suggestedMelodyTrack && result.Count > 1)
            {
                // Avoid selecting identical track for both unless user chooses it
                int altChord = -1; double altScore = double.NegativeInfinity;
                foreach (var info in result)
                {
                    if (info.IsDrum || info.TrackIndex == suggestedMelodyTrack) continue;
                    double sc = info.PolyphonyRatio * 3.0 + (info.SuggestedRole.Contains("吉他") ? 3.0 : 0.0);
                    if (info.PolyphonyRatio >= 0.20 && sc > altScore) { altScore = sc; altChord = info.TrackIndex; }
                }
                suggestedChordTrack = altChord;
            }
            return result;
        }

        public static ReferenceScore LoadMidi(string path, int melodyTrack, int chordTrack,
            PitchMap aiPitch = null, ChordMap aiChords = null, bool autoAlign = true)
        {
            var mf = new MidiFile(path, false);
            var tempoMap = BuildTempoMap(mf);
            var melNotes = new List<MelodyNote>();
            var chords = new List<ChordSegment>();

            if (melodyTrack >= 0 && melodyTrack < mf.Tracks)
            {
                string n; int c; bool d;
                List<RawNote> raw = ExtractTrackNotes(mf, melodyTrack, tempoMap, out n, out c, out d);
                melNotes = ConvertRawNotesToMonophonicMelody(raw);
            }
            if (chordTrack >= 0 && chordTrack < mf.Tracks)
            {
                string n; int c; bool d;
                List<RawNote> raw = ExtractTrackNotes(mf, chordTrack, tempoMap, out n, out c, out d);
                chords = ExtractChordsFromPolyphonicNotes(raw);
            }

            var rs = new ReferenceScore(Path.GetFileName(path), melNotes, chords, 0.0, false);
            if (autoAlign) rs.TimeOffset = rs.EstimateBestOffset(aiPitch, aiChords);
            return rs;
        }

        static List<MelodyNote> ConvertRawNotesToMonophonicMelody(List<RawNote> raw)
        {
            var result = new List<MelodyNote>();
            if (raw == null || raw.Count == 0) return result;

            // Keep top-line (highest pitch) when notes start simultaneously, and clip overlapping tails
            for (int i = 0; i < raw.Count; i++)
            {
                RawNote cur = raw[i];
                if (cur.End - cur.Start < 0.025) continue;
                if (result.Count > 0)
                {
                    MelodyNote prev = result[result.Count - 1];
                    if (Math.Abs(cur.Start - prev.Start) < 0.03)
                    {
                        if (cur.Midi > prev.Midi) result[result.Count - 1] = new MelodyNote(cur.Start, cur.End, cur.Midi);
                        continue;
                    }
                    if (cur.Start < prev.End)
                    {
                        if (cur.Start - prev.Start >= 0.025)
                            result[result.Count - 1] = new MelodyNote(prev.Start, cur.Start, prev.Midi);
                        else
                        {
                            if (cur.Midi > prev.Midi) result[result.Count - 1] = new MelodyNote(cur.Start, cur.End, cur.Midi);
                            continue;
                        }
                    }
                }
                result.Add(new MelodyNote(cur.Start, cur.End, cur.Midi));
            }
            return result;
        }

        static List<ChordSegment> ExtractChordsFromPolyphonicNotes(List<RawNote> raw)
        {
            var segs = new List<ChordSegment>();
            if (raw == null || raw.Count == 0) return segs;

            // Collect onset clusters (notes starting within 85ms belong to same strum/chord onset)
            var boundaries = new List<double>();
            double totalEnd = 0;
            for (int i = 0; i < raw.Count; i++)
            {
                if (raw[i].End > totalEnd) totalEnd = raw[i].End;
                if (boundaries.Count == 0 || raw[i].Start - boundaries[boundaries.Count - 1] >= 0.12)
                    boundaries.Add(raw[i].Start);
            }
            boundaries.Add(totalEnd);

            for (int b = 0; b < boundaries.Count - 1; b++)
            {
                double s = boundaries[b], e = boundaries[b + 1];
                if (e - s < 0.08) continue;
                double probe = s + Math.Min(0.12, (e - s) * 0.45);
                var pcs = new HashSet<int>();
                int lowestMidi = int.MaxValue;
                int noteHits = 0;
                for (int i = 0; i < raw.Count; i++)
                {
                    if (raw[i].Start > probe + 0.06) break;
                    if (raw[i].End <= s + 0.02) continue;
                    if (raw[i].Start <= probe + 0.06 && raw[i].End >= probe - 0.02)
                    {
                        pcs.Add(((raw[i].Midi % 12) + 12) % 12);
                        if (raw[i].Midi < lowestMidi) lowestMidi = raw[i].Midi;
                        noteHits++;
                    }
                }
                if (noteHits < 2 || pcs.Count < 2) continue;

                int bassPc = ((lowestMidi % 12) + 12) % 12;
                int bestRoot; ChordQuality bestQ;
                if (MatchPitchClassesToChord(pcs, bassPc, out bestRoot, out bestQ))
                {
                    if (segs.Count > 0 && !segs[segs.Count - 1].IsRest &&
                        segs[segs.Count - 1].Root == bestRoot && segs[segs.Count - 1].Quality == bestQ &&
                        s - segs[segs.Count - 1].End <= 0.18)
                    {
                        segs[segs.Count - 1] = new ChordSegment(segs[segs.Count - 1].Start, e, bestRoot, bestQ);
                    }
                    else
                    {
                        segs.Add(new ChordSegment(s, e, bestRoot, bestQ));
                    }
                }
            }
            return segs;
        }

        static bool MatchPitchClassesToChord(HashSet<int> pcs, int bassPc, out int bestRoot, out ChordQuality bestQuality)
        {
            bestRoot = -1;
            bestQuality = ChordQuality.Major;
            double bestScore = 0.5;
            ChordQuality[] quals = { ChordQuality.Major, ChordQuality.Minor, ChordQuality.Dom7, ChordQuality.Min7, ChordQuality.Maj7, ChordQuality.Sus4 };
            foreach (ChordQuality q in quals)
            {
                int[] ivs = ChordMap.IntervalsOf(q);
                for (int r = 0; r < 12; r++)
                {
                    int inChord = 0;
                    for (int k = 0; k < ivs.Length; k++)
                        if (pcs.Contains((r + ivs[k]) % 12)) inChord++;
                    int outChord = pcs.Count - inChord;
                    int missing = ivs.Length - inChord;
                    double score = inChord * 1.15 - outChord * 0.85 - missing * 0.45;
                    if (r == bassPc) score += 0.55;
                    if (ivs.Length == 3) score += 0.08; // prefer clean triad unless 7th is actually present
                    if (score > bestScore)
                    {
                        bestScore = score;
                        bestRoot = r;
                        bestQuality = q;
                    }
                }
            }
            return bestRoot >= 0;
        }

        // ==================== MUSICXML (.xml / .musicxml / .mxl) IMPORT ====================

        public static ReferenceScore LoadMusicXml(string path, PitchMap aiPitch = null, ChordMap aiChords = null, bool autoAlign = true)
        {
            string xmlContent = ReadMusicXmlText(path);
            var doc = new XmlDocument();
            doc.XmlResolver = null;
            var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore, XmlResolver = null };
            using (var sr = new StringReader(xmlContent))
            using (var xr = XmlReader.Create(sr, settings))
                doc.Load(xr);

            // Map part IDs to names
            var partNames = new Dictionary<string, string>();
            XmlNodeList scoreParts = doc.SelectNodes("//part-list/score-part");
            if (scoreParts != null)
            {
                foreach (XmlNode sp in scoreParts)
                {
                    string id = sp.Attributes != null && sp.Attributes["id"] != null ? sp.Attributes["id"].Value : "";
                    XmlNode nm = sp.SelectSingleNode("part-name");
                    if (!string.IsNullOrEmpty(id)) partNames[id] = nm != null ? (nm.InnerText ?? "").Trim() : "";
                }
            }

            XmlNodeList parts = doc.SelectNodes("//part");
            if (parts == null || parts.Count == 0)
                throw new InvalidDataException("MusicXML 文件中未找到 <part> 乐谱声部。");

            List<MelodyNote> bestMelody = null;
            List<LyricSyllable> bestLyrics = null;
            double bestMelScore = double.NegativeInfinity;
            List<ChordSegment> bestChords = null;

            foreach (XmlNode part in parts)
            {
                string pid = part.Attributes != null && part.Attributes["id"] != null ? part.Attributes["id"].Value : "";
                string pname = partNames.ContainsKey(pid) ? partNames[pid] : pid;
                List<RawNote> partNotes;
                List<ChordSegment> partChords;
                List<LyricSyllable> partLyrics;
                ParseMusicXmlPart(part, out partNotes, out partChords, out partLyrics);

                if (partChords.Count > 0 && (bestChords == null || partChords.Count > bestChords.Count))
                    bestChords = partChords;

                if (partNotes.Count > 0)
                {
                    List<MelodyNote> mono = ConvertRawNotesToMonophonicMelody(partNotes);
                    string lowName = (pname ?? "").ToLowerInvariant();
                    double sc = Math.Min(2.0, mono.Count / 50.0);
                    if (partLyrics.Count > 0) sc += 4.5;
                    if (lowName.Contains("vocal") || lowName.Contains("voice") || lowName.Contains("melody") ||
                        lowName.Contains("lead") || lowName.Contains("sing") || lowName.Contains("人声") || lowName.Contains("主唱") || lowName.Contains("旋律"))
                        sc += 5.0;
                    if (lowName.Contains("drum") || lowName.Contains("perc")) sc -= 10.0;
                    double polyRatio = 1.0 - (double)mono.Count / Math.Max(1, partNotes.Count);
                    sc += (1.0 - polyRatio) * 1.5;
                    if (sc > bestMelScore) { bestMelScore = sc; bestMelody = mono; bestLyrics = partLyrics; }
                }
            }

            var rs = new ReferenceScore(Path.GetFileName(path), bestMelody, bestChords, 0.0, false, bestLyrics);
            if (!rs.HasMelody && !rs.HasChords)
                throw new InvalidDataException("MusicXML 中未解析到音符或 <harmony> 和弦标记。");
            if (autoAlign) rs.TimeOffset = rs.EstimateBestOffset(aiPitch, aiChords);
            return rs;
        }

        static string ReadMusicXmlText(string path)
        {
            string ext = (Path.GetExtension(path) ?? "").ToLowerInvariant();
            if (ext != ".mxl") return File.ReadAllText(path, Encoding.UTF8);

            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            using (var zip = new ZipArchive(fs, ZipArchiveMode.Read))
            {
                string rootPath = null;
                ZipArchiveEntry container = zip.GetEntry("META-INF/container.xml");
                if (container != null)
                {
                    using (var cs = container.Open())
                    using (var sr = new StreamReader(cs, Encoding.UTF8))
                    {
                        var cdoc = new XmlDocument();
                        cdoc.XmlResolver = null;
                        var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore, XmlResolver = null };
                        using (var xr = XmlReader.Create(sr, settings)) cdoc.Load(xr);
                        XmlNode rf = cdoc.SelectSingleNode("//*[local-name()='rootfile']");
                        if (rf != null && rf.Attributes != null && rf.Attributes["full-path"] != null)
                            rootPath = rf.Attributes["full-path"].Value;
                    }
                }
                ZipArchiveEntry scoreEntry = !string.IsNullOrEmpty(rootPath) ? zip.GetEntry(rootPath) : null;
                if (scoreEntry == null)
                {
                    foreach (ZipArchiveEntry entry in zip.Entries)
                    {
                        string en = entry.FullName.ToLowerInvariant();
                        if (en.StartsWith("meta-inf/")) continue;
                        if (en.EndsWith(".xml") || en.EndsWith(".musicxml")) { scoreEntry = entry; break; }
                    }
                }
                if (scoreEntry == null) throw new InvalidDataException("MXL 压缩包内未找到 MusicXML 乐谱文件。");
                using (var es = scoreEntry.Open())
                using (var sr = new StreamReader(es, Encoding.UTF8))
                    return sr.ReadToEnd();
            }
        }

        static void ParseMusicXmlPart(XmlNode part, out List<RawNote> notes, out List<ChordSegment> chords, out List<LyricSyllable> lyrics)
        {
            notes = new List<RawNote>();
            chords = new List<ChordSegment>();
            lyrics = new List<LyricSyllable>();
            int divisions = 1;
            double bpm = 120.0;
            double curTime = 0.0;
            double lastNoteStart = 0.0;
            var tiedStarts = new Dictionary<int, double>();
            var tiedLyrics = new Dictionary<int, string>();
            var chordEvents = new List<ChordSegment>();

            XmlNodeList measures = part.SelectNodes("measure");
            if (measures == null) return;

            foreach (XmlNode measure in measures)
            {
                double measureStart = curTime;
                double measureMaxTime = curTime;

                foreach (XmlNode child in measure.ChildNodes)
                {
                    if (child.NodeType != XmlNodeType.Element) continue;
                    string tag = child.Name;

                    if (tag == "attributes")
                    {
                        XmlNode divNode = child.SelectSingleNode("divisions");
                        int d;
                        if (divNode != null && int.TryParse(divNode.InnerText.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out d) && d > 0)
                            divisions = d;
                    }
                    else if (tag == "sound")
                    {
                        double tVal = ParseSoundTempo(child);
                        if (tVal > 20 && tVal < 360) bpm = tVal;
                    }
                    else if (tag == "direction")
                    {
                        XmlNode snd = child.SelectSingleNode("sound");
                        if (snd != null)
                        {
                            double tVal = ParseSoundTempo(snd);
                            if (tVal > 20 && tVal < 360) bpm = tVal;
                        }
                        else
                        {
                            XmlNode pm = child.SelectSingleNode("direction-type/metronome/per-minute");
                            double tVal;
                            if (pm != null && double.TryParse(pm.InnerText.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out tVal) && tVal > 20 && tVal < 360)
                                bpm = tVal;
                        }
                    }
                    else if (tag == "backup")
                    {
                        double dur = ReadXmlDurationSec(child, divisions, bpm);
                        curTime = Math.Max(measureStart, curTime - dur);
                    }
                    else if (tag == "forward")
                    {
                        double dur = ReadXmlDurationSec(child, divisions, bpm);
                        curTime += dur;
                        if (curTime > measureMaxTime) measureMaxTime = curTime;
                    }
                    else if (tag == "harmony")
                    {
                        int root; ChordQuality quality;
                        if (ParseMusicXmlHarmony(child, out root, out quality))
                        {
                            double hOffset = 0;
                            XmlNode offNode = child.SelectSingleNode("offset");
                            int offDiv;
                            if (offNode != null && int.TryParse(offNode.InnerText.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out offDiv))
                                hOffset = (offDiv / (double)divisions) * (60.0 / bpm);
                            chordEvents.Add(new ChordSegment(Math.Max(0, curTime + hOffset), Math.Max(0, curTime + hOffset), root, quality));
                        }
                    }
                    else if (tag == "note")
                    {
                        if (child.SelectSingleNode("grace") != null) continue;
                        bool isChord = child.SelectSingleNode("chord") != null;
                        bool isRest = child.SelectSingleNode("rest") != null;
                        double durSec = ReadXmlDurationSec(child, divisions, bpm);
                        double noteStart = isChord ? lastNoteStart : curTime;
                        double noteEnd = noteStart + durSec;

                        if (!isRest)
                        {
                            XmlNode pitch = child.SelectSingleNode("pitch");
                            if (pitch != null)
                            {
                                int midi = ParseMusicXmlPitch(pitch);
                                if (midi >= 21 && midi <= 108)
                                {
                                    bool tieStart = false, tieStop = false;
                                    XmlNodeList ties = child.SelectNodes("tie");
                                    if (ties != null)
                                    {
                                        foreach (XmlNode tie in ties)
                                        {
                                            string tt = tie.Attributes != null && tie.Attributes["type"] != null ? tie.Attributes["type"].Value : "";
                                            if (tt == "start") tieStart = true;
                                            if (tt == "stop") tieStop = true;
                                        }
                                    }

                                    XmlNode lyricNode = child.SelectSingleNode("lyric[@number='1']") ?? child.SelectSingleNode("lyric");
                                    XmlNode lyricTextNode = lyricNode != null ? lyricNode.SelectSingleNode("text") : null;
                                    string lyricTxt = lyricTextNode != null ? (lyricTextNode.InnerText ?? "").Trim() : "";
                                    bool lyricExtend = lyricNode != null && lyricNode.SelectSingleNode("extend") != null;

                                    double effectiveStart = noteStart;
                                    string effectiveLyric = lyricTxt;
                                    bool melisma = lyricExtend;
                                    if (tieStop && tiedStarts.ContainsKey(midi))
                                    {
                                        effectiveStart = tiedStarts[midi];
                                        tiedStarts.Remove(midi);
                                        if (string.IsNullOrEmpty(effectiveLyric) && tiedLyrics.ContainsKey(midi))
                                            effectiveLyric = tiedLyrics[midi];
                                        tiedLyrics.Remove(midi);
                                        melisma = true;
                                    }
                                    if (tieStart)
                                    {
                                        tiedStarts[midi] = effectiveStart;
                                        if (!string.IsNullOrEmpty(effectiveLyric)) tiedLyrics[midi] = effectiveLyric;
                                    }
                                    else if (noteEnd - effectiveStart >= 0.02)
                                    {
                                        notes.Add(new RawNote(effectiveStart, noteEnd, midi));
                                        if (!string.IsNullOrEmpty(effectiveLyric))
                                        {
                                            lyrics.Add(new LyricSyllable(effectiveStart, noteEnd, effectiveLyric, "", midi, melisma, 1.0f, -1));
                                        }
                                        else if (lyrics.Count > 0 && (lyricExtend || lyrics[lyrics.Count - 1].Melisma) &&
                                                 effectiveStart - lyrics[lyrics.Count - 1].End <= 0.05)
                                        {
                                            LyricSyllable prev = lyrics[lyrics.Count - 1];
                                            lyrics[lyrics.Count - 1] = new LyricSyllable(prev.Start, noteEnd, prev.Text, prev.Reading, prev.PitchMidi, true, 1.0f, -1);
                                        }
                                    }
                                }
                            }
                        }

                        if (!isChord)
                        {
                            lastNoteStart = curTime;
                            curTime = noteEnd;
                            if (curTime > measureMaxTime) measureMaxTime = curTime;
                        }
                    }
                }
                curTime = measureMaxTime;
            }

            // Close harmony chord segments
            if (chordEvents.Count > 0)
            {
                chordEvents.Sort(delegate(ChordSegment a, ChordSegment b) { return a.Start.CompareTo(b.Start); });
                double pieceEnd = Math.Max(curTime, chordEvents[chordEvents.Count - 1].Start + 2.0);
                for (int i = 0; i < chordEvents.Count; i++)
                {
                    double s = chordEvents[i].Start;
                    double e = (i + 1 < chordEvents.Count) ? chordEvents[i + 1].Start : pieceEnd;
                    if (e - s < 0.04) continue;
                    if (chords.Count > 0 && chords[chords.Count - 1].Root == chordEvents[i].Root &&
                        chords[chords.Count - 1].Quality == chordEvents[i].Quality &&
                        Math.Abs(chords[chords.Count - 1].End - s) < 0.05)
                    {
                        chords[chords.Count - 1] = new ChordSegment(chords[chords.Count - 1].Start, e, chordEvents[i].Root, chordEvents[i].Quality);
                    }
                    else
                    {
                        chords.Add(new ChordSegment(s, e, chordEvents[i].Root, chordEvents[i].Quality));
                    }
                }
            }
            notes.Sort(delegate(RawNote a, RawNote b) { int c = a.Start.CompareTo(b.Start); return c != 0 ? c : b.Midi.CompareTo(a.Midi); });
        }

        static double ParseSoundTempo(XmlNode soundNode)
        {
            if (soundNode == null || soundNode.Attributes == null || soundNode.Attributes["tempo"] == null) return 0;
            double v;
            return double.TryParse(soundNode.Attributes["tempo"].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out v) ? v : 0;
        }

        static double ReadXmlDurationSec(XmlNode node, int divisions, double bpm)
        {
            XmlNode d = node.SelectSingleNode("duration");
            double val;
            if (d == null || !double.TryParse(d.InnerText.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out val) || val <= 0)
                return 0;
            return (val / Math.Max(1, divisions)) * (60.0 / Math.Max(20.0, bpm));
        }

        static int ParseMusicXmlPitch(XmlNode pitch)
        {
            XmlNode stepNode = pitch.SelectSingleNode("step");
            XmlNode octNode = pitch.SelectSingleNode("octave");
            if (stepNode == null || octNode == null) return -1;
            int pc = LetterToPitchClass(stepNode.InnerText.Trim());
            int oct;
            if (pc < 0 || !int.TryParse(octNode.InnerText.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out oct)) return -1;
            int alter = 0;
            XmlNode altNode = pitch.SelectSingleNode("alter");
            if (altNode != null)
            {
                double aVal;
                if (double.TryParse(altNode.InnerText.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out aVal))
                    alter = (int)Math.Round(aVal);
            }
            return (oct + 1) * 12 + pc + alter;
        }

        static bool ParseMusicXmlHarmony(XmlNode harmony, out int root, out ChordQuality quality)
        {
            root = -1; quality = ChordQuality.Major;
            XmlNode stepNode = harmony.SelectSingleNode("root/root-step");
            if (stepNode == null) return false;
            int pc = LetterToPitchClass(stepNode.InnerText.Trim());
            if (pc < 0) return false;
            int alter = 0;
            XmlNode altNode = harmony.SelectSingleNode("root/root-alter");
            if (altNode != null)
            {
                double aVal;
                if (double.TryParse(altNode.InnerText.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out aVal))
                    alter = (int)Math.Round(aVal);
            }
            root = ((pc + alter) % 12 + 12) % 12;

            XmlNode kindNode = harmony.SelectSingleNode("kind");
            string k = kindNode != null ? (kindNode.InnerText ?? "").Trim().ToLowerInvariant() : "major";
            if (k == "none") { root = -1; return true; }
            if (k.Contains("major-seventh") || k == "maj7") quality = ChordQuality.Maj7;
            else if (k.Contains("minor-seventh") || k == "min7" || k.Contains("half-diminished")) quality = ChordQuality.Min7;
            else if (k.Contains("suspended-fourth") || k == "sus4") quality = ChordQuality.Sus4;
            else if (k.Contains("dominant") || k == "7") quality = ChordQuality.Dom7;
            else if (k.Contains("minor") || k.Contains("diminished")) quality = ChordQuality.Minor;
            else quality = ChordQuality.Major;
            return true;
        }

        static int LetterToPitchClass(string letter)
        {
            if (string.IsNullOrEmpty(letter)) return -1;
            switch (char.ToUpperInvariant(letter[0]))
            {
                case 'C': return 0;
                case 'D': return 2;
                case 'E': return 4;
                case 'F': return 5;
                case 'G': return 7;
                case 'A': return 9;
                case 'B': return 11;
                default: return -1;
            }
        }

        // ==================== CHORD SYMBOL PARSER ====================

        public static bool TryParseChordSymbol(string raw, out int root, out ChordQuality quality)
        {
            root = -1; quality = ChordQuality.Major;
            if (string.IsNullOrEmpty(raw)) return false;
            string s = raw.Trim();
            // Strip surrounding bar/punctuation markers
            s = s.Trim('|', '(', ')', ',', ';', '・', '　');
            if (s.Length == 0) return false;

            string upper = s.ToUpperInvariant();
            if (upper == "N" || upper == "N.C." || upper == "NC" || upper == "NOCHORD" || upper == "X")
            {
                root = -1; quality = ChordQuality.Major; return true;
            }

            // Chord roots must start with uppercase A-G (prevents English lowercase words like "a", "am", "be" matching!)
            char c0 = s[0];
            if (c0 < 'A' || c0 > 'G') return false;
            int pc = LetterToPitchClass(c0.ToString());
            int pos = 1;
            if (pos < s.Length)
            {
                char acc = s[pos];
                if (acc == '#' || acc == '♯') { pc = (pc + 1) % 12; pos++; }
                else if (acc == 'b' || acc == '♭') { pc = (pc + 11) % 12; pos++; }
            }

            string rest = s.Substring(pos);
            // Strip optional slash bass "/G", "/F#", "/B♭", or ":maj/3"
            int slash = rest.IndexOf('/');
            if (slash >= 0)
            {
                string bass = rest.Substring(slash + 1).Trim();
                if (bass.Length == 0 || bass.Length > 3) return false;
                if (bass[0] >= 'A' && bass[0] <= 'G')
                {
                    if (bass.Length == 2 && bass[1] != '#' && bass[1] != '♯' && bass[1] != 'b' && bass[1] != '♭') return false;
                    if (bass.Length == 3) return false;
                }
                else if (!char.IsDigit(bass[0])) return false;
                rest = rest.Substring(0, slash);
            }

            if (rest.StartsWith(":")) rest = rest.Substring(1);
            // Strip optional parenthesized tensions like (add9), (9), (#11)
            int paren = rest.IndexOf('(');
            if (paren >= 0 && rest.EndsWith(")")) rest = rest.Substring(0, paren);

            string rl = rest.ToLowerInvariant();
            if (rl == "" || rl == "maj" || rl == "5" || rl == "6" || rl == "add9" || rl == "add2" || rl == "sus2" || rl == "aug" || rl == "+" || rl == "69" || rl == "6/9")
            {
                root = pc; quality = ChordQuality.Major; return true;
            }
            if (rest == "M7" || rest == "M9" || rl == "maj7" || rl == "maj9" || rl == "maj13" || rl == "Δ" || rl == "Δ7" || rl == "△7" || rl == "major7")
            {
                root = pc; quality = ChordQuality.Maj7; return true;
            }
            if (rl == "m7" || rl == "min7" || rl == "-7" || rl == "m9" || rl == "min9" || rl == "m11" || rl == "m7b5" || rl == "m7-5" || rl == "hdim7" || rl == "ø" || rl == "ø7")
            {
                root = pc; quality = ChordQuality.Min7; return true;
            }
            if (rl == "sus4" || rl == "sus" || rl == "7sus4" || rl == "7sus" || rl == "9sus4")
            {
                root = pc; quality = ChordQuality.Sus4; return true;
            }
            if (rl == "m" || rl == "min" || rl == "-" || rl == "m6" || rl == "madd9" || rl == "dim" || rl == "dim7" || rl == "°" || rl == "°7" || rl == "mmaj7")
            {
                root = pc; quality = ChordQuality.Minor; return true;
            }
            if (rl == "7" || rl == "dom7" || rl == "9" || rl == "11" || rl == "13" || rl == "7b9" || rl == "7#9" || rl == "7#5" || rl == "7b5")
            {
                root = pc; quality = ChordQuality.Dom7; return true;
            }
            if (rest == "M")
            {
                root = pc; quality = ChordQuality.Major; return true;
            }
            return false;
        }

        // ==================== .LAB / VOCALTRACE SHEET / CHORDPRO / 2-LINE PARSER ====================

        static readonly Regex VocalTraceLineRx = new Regex(
            @"^\s*\[(\d{1,3}):(\d{2}(?:\.\d{1,3})?)\s*[-–—]\s*(\d{1,3}):(\d{2}(?:\.\d{1,3})?)\]\s*([^\s(（]+)",
            RegexOptions.Compiled);
        static readonly Regex LabLineRx = new Regex(
            @"^\s*(\d+(?:\.\d+)?)\s+(\d+(?:\.\d+)?)\s+(\S+)",
            RegexOptions.Compiled);
        static readonly Regex InlineChordTagRx = new Regex(@"\[([^\[\]]+)\]", RegexOptions.Compiled);
        static readonly Regex SectionHeaderRx = new Regex(@"^\s*[\[\(【]?(?:intro|verse|chorus|bridge|outro|solo|pre-chorus|interlude|hook|coda|capo|bpm|key|前奏|主歌|副歌|间奏|桥段|尾奏|变调夹)[^\]\)】]*[\]\)】]?\s*$", RegexOptions.Compiled | RegexOptions.IgnoreCase);

        sealed class PositionedChord
        {
            public readonly double Fraction; // 0..1 along line
            public readonly int Root;
            public readonly ChordQuality Quality;
            public PositionedChord(double frac, int root, ChordQuality q) { Fraction = frac; Root = root; Quality = q; }
        }

        sealed class SheetLine
        {
            public readonly string LyricText;
            public readonly List<PositionedChord> Chords = new List<PositionedChord>();
            public SheetLine(string lyric) { LyricText = lyric ?? ""; }
        }

        public static ReferenceScore LoadChordFile(string path, double songDuration, LyricTrack lyrics = null, ChordMap aiChords = null)
        {
            byte[] raw = File.ReadAllBytes(path);
            string text = SongMetadata.DecodeLooseBytes(raw, 0, raw.Length);
            return ParseChordText(text, songDuration, lyrics, aiChords, Path.GetFileName(path));
        }

        public static ReferenceScore ParseChordText(string content, double songDuration, LyricTrack lyrics = null,
            ChordMap aiChords = null, string sourceName = "粘贴和弦谱")
        {
            if (string.IsNullOrWhiteSpace(content))
                throw new InvalidDataException("文本内容为空。");

            var lines = new List<string>();
            using (var sr = new StringReader(content))
            {
                string ln;
                while ((ln = sr.ReadLine()) != null) lines.Add(ln);
            }

            // 1. Check for timestamped formats first (.lab or VocalTrace exported [mm:ss.t - mm:ss.t] Chord)
            var timed = TryParseTimestampedLines(lines);
            if (timed.Count > 0)
            {
                return new ReferenceScore(sourceName, null, timed, 0.0, false);
            }

            // 2. Check for ChordPro inline [Am]歌词[F]歌词 or 2-line chords-above-lyrics
            var sheetLines = ParseChordSheetLines(lines);
            if (sheetLines.Count == 0)
                throw new InvalidDataException("未在文本中识别到有效和弦。支持格式：.lab 时间轴、[Am]歌词 (ChordPro)、或两行吉他和弦谱。");

            double dur = Math.Max(10.0, songDuration);
            bool usedLrc;
            List<ChordSegment> aligned = AlignSheetLinesToTimeline(sheetLines, dur, lyrics, out usedLrc);
            return new ReferenceScore(sourceName, null, aligned, 0.0, usedLrc);
        }

        static List<ChordSegment> TryParseTimestampedLines(List<string> lines)
        {
            var segs = new List<ChordSegment>();
            foreach (string line in lines)
            {
                Match vm = VocalTraceLineRx.Match(line);
                if (vm.Success)
                {
                    double s = int.Parse(vm.Groups[1].Value, CultureInfo.InvariantCulture) * 60.0 +
                               double.Parse(vm.Groups[2].Value, CultureInfo.InvariantCulture);
                    double e = int.Parse(vm.Groups[3].Value, CultureInfo.InvariantCulture) * 60.0 +
                               double.Parse(vm.Groups[4].Value, CultureInfo.InvariantCulture);
                    int r; ChordQuality q;
                    if (e > s && TryParseChordSymbol(vm.Groups[5].Value, out r, out q))
                        segs.Add(new ChordSegment(s, e, r, q));
                    continue;
                }
                Match lm = LabLineRx.Match(line);
                if (lm.Success)
                {
                    double s = double.Parse(lm.Groups[1].Value, CultureInfo.InvariantCulture);
                    double e = double.Parse(lm.Groups[2].Value, CultureInfo.InvariantCulture);
                    int r; ChordQuality q;
                    if (e > s && TryParseChordSymbol(lm.Groups[3].Value, out r, out q))
                        segs.Add(new ChordSegment(s, e, r, q));
                }
            }
            return segs;
        }

        static List<SheetLine> ParseChordSheetLines(List<string> lines)
        {
            var result = new List<SheetLine>();
            int inlineCount = 0;
            foreach (string ln in lines)
            {
                foreach (Match m in InlineChordTagRx.Matches(ln))
                {
                    int r; ChordQuality q;
                    if (TryParseChordSymbol(m.Groups[1].Value, out r, out q)) inlineCount++;
                }
            }

            if (inlineCount >= 2)
            {
                foreach (string ln in lines)
                {
                    if (string.IsNullOrWhiteSpace(ln)) continue;
                    var matches = InlineChordTagRx.Matches(ln);
                    if (matches.Count == 0) continue;
                    var lyricSb = new StringBuilder();
                    var rawPos = new List<KeyValuePair<int, ChordSegment>>();
                    int cursor = 0;
                    foreach (Match m in matches)
                    {
                        lyricSb.Append(ln, cursor, m.Index - cursor);
                        int r; ChordQuality q;
                        if (TryParseChordSymbol(m.Groups[1].Value, out r, out q))
                            rawPos.Add(new KeyValuePair<int, ChordSegment>(VisualWidth(lyricSb.ToString()), new ChordSegment(0, 0, r, q)));
                        cursor = m.Index + m.Length;
                    }
                    lyricSb.Append(ln, cursor, ln.Length - cursor);
                    if (rawPos.Count == 0) continue;
                    string lyric = lyricSb.ToString().Trim();
                    int totalW = Math.Max(1, VisualWidth(lyric));
                    var sl = new SheetLine(lyric);
                    for (int i = 0; i < rawPos.Count; i++)
                    {
                        double frac = lyric.Length > 0
                            ? Math.Max(0.0, Math.Min(0.95, rawPos[i].Key / (double)totalW))
                            : (double)i / rawPos.Count;
                        sl.Chords.Add(new PositionedChord(frac, rawPos[i].Value.Root, rawPos[i].Value.Quality));
                    }
                    result.Add(sl);
                }
                return result;
            }

            // 2-line chords-above-lyrics or pure chord-progression lines
            for (int i = 0; i < lines.Count; i++)
            {
                string ln = lines[i];
                if (string.IsNullOrWhiteSpace(ln) || SectionHeaderRx.IsMatch(ln)) continue;
                List<KeyValuePair<int, ChordSegment>> found;
                if (!TryParseChordOnlyLine(ln, out found)) continue;

                // Look ahead for paired lyric line
                string lyric = "";
                if (i + 1 < lines.Count)
                {
                    string next = lines[i + 1];
                    List<KeyValuePair<int, ChordSegment>> dummy;
                    if (!string.IsNullOrWhiteSpace(next) && !SectionHeaderRx.IsMatch(next) && !TryParseChordOnlyLine(next, out dummy))
                    {
                        lyric = next.TrimEnd();
                        i++;
                    }
                }

                var sl = new SheetLine(lyric.Trim());
                int refWidth = Math.Max(VisualWidth(lyric), VisualWidth(ln.TrimEnd()));
                if (refWidth < 1) refWidth = 1;
                for (int k = 0; k < found.Count; k++)
                {
                    double frac = !string.IsNullOrEmpty(sl.LyricText)
                        ? Math.Max(0.0, Math.Min(0.95, found[k].Key / (double)refWidth))
                        : (double)k / found.Count;
                    sl.Chords.Add(new PositionedChord(frac, found[k].Value.Root, found[k].Value.Quality));
                }
                result.Add(sl);
            }
            return result;
        }

        static bool TryParseChordOnlyLine(string line, out List<KeyValuePair<int, ChordSegment>> found)
        {
            found = new List<KeyValuePair<int, ChordSegment>>();
            if (string.IsNullOrWhiteSpace(line)) return false;
            int totalTokens = 0, chordTokens = 0, strongChords = 0;
            int i = 0, col = 0;
            while (i < line.Length)
            {
                while (i < line.Length && (char.IsWhiteSpace(line[i]) || line[i] == '|' || line[i] == '｜'))
                {
                    col += line[i] == '\t' ? 4 : (line[i] > 127 ? 2 : 1);
                    i++;
                }
                if (i >= line.Length) break;
                int startIdx = i, startCol = col;
                while (i < line.Length && !char.IsWhiteSpace(line[i]) && line[i] != '|' && line[i] != '｜')
                {
                    col += line[i] > 127 ? 2 : 1;
                    i++;
                }
                string tok = line.Substring(startIdx, i - startIdx);
                if (tok == "-" || tok == "/" || tok == "%" || tok == "·" || tok == "・") continue;
                totalTokens++;
                int r; ChordQuality q;
                if (TryParseChordSymbol(tok, out r, out q))
                {
                    chordTokens++;
                    if (tok != "A") strongChords++;
                    found.Add(new KeyValuePair<int, ChordSegment>(startCol, new ChordSegment(0, 0, r, q)));
                }
            }
            if (chordTokens == 0 || totalTokens == 0) return false;
            if (totalTokens == 1 && strongChords == 0) return false; // avoid bare English "A" line
            return (double)chordTokens / totalTokens >= 0.70;
        }

        static int VisualWidth(string s)
        {
            if (string.IsNullOrEmpty(s)) return 0;
            int w = 0;
            for (int i = 0; i < s.Length; i++)
                w += s[i] == '\t' ? 4 : (s[i] > 127 ? 2 : 1);
            return w;
        }

        static List<ChordSegment> AlignSheetLinesToTimeline(List<SheetLine> sheetLines, double songDuration, LyricTrack lyrics, out bool usedLrc)
        {
            usedLrc = false;
            int m = sheetLines.Count;
            double[] lineStarts = new double[m];
            double[] lineEnds = new double[m];
            bool[] matched = new bool[m];
            int matchCount = 0;

            if (lyrics != null && lyrics.Lines.Count > 0)
            {
                // Monotonic fuzzy alignment of sheet lyric lines -> LRC lines
                var normLrc = new string[lyrics.Lines.Count];
                for (int j = 0; j < lyrics.Lines.Count; j++) normLrc[j] = NormalizeLyric(lyrics.Lines[j].Text);

                int lrcCursor = 0;
                for (int i = 0; i < m; i++)
                {
                    string q = NormalizeLyric(sheetLines[i].LyricText);
                    if (q.Length < 2) continue;

                    int bestJ = -1;
                    double bestSim = 0.34;
                    int searchLimit = Math.Min(lyrics.Lines.Count, lrcCursor + 14);
                    for (int j = lrcCursor; j < searchLimit; j++)
                    {
                        if (normLrc[j].Length < 2) continue;
                        double sim = LyricSimilarity(q, normLrc[j]);
                        // Small bias toward closer sequential line
                        double adj = sim - (j - lrcCursor) * 0.012;
                        if (adj > bestSim) { bestSim = adj; bestJ = j; }
                    }
                    if (bestJ >= 0)
                    {
                        matched[i] = true;
                        matchCount++;
                        lineStarts[i] = lyrics.Lines[bestJ].Time;
                        double nextTime = songDuration;
                        for (int k = bestJ + 1; k < lyrics.Lines.Count; k++)
                        {
                            if (lyrics.Lines[k].Time > lineStarts[i] + 0.3) { nextTime = lyrics.Lines[k].Time; break; }
                        }
                        lineEnds[i] = Math.Min(songDuration, Math.Max(lineStarts[i] + 1.2, Math.Min(nextTime, lineStarts[i] + 12.0)));
                        lrcCursor = bestJ + 1;
                    }
                }
            }

            if (matchCount >= 1)
            {
                usedLrc = true;
                // Interpolate unmatched lines smoothly between matched anchors
                int prevMatch = -1;
                for (int i = 0; i <= m; i++)
                {
                    if (i < m && !matched[i]) continue;
                    int gapStart = prevMatch + 1;
                    int gapCount = i - gapStart;
                    if (gapCount > 0)
                    {
                        double t0 = prevMatch >= 0 ? lineEnds[prevMatch] : 0.0;
                        double t1 = i < m ? lineStarts[i] : songDuration;
                        if (t1 <= t0 + 0.2) t1 = Math.Min(songDuration, t0 + gapCount * 3.0);
                        double step = (t1 - t0) / gapCount;
                        for (int k = 0; k < gapCount; k++)
                        {
                            lineStarts[gapStart + k] = t0 + k * step;
                            lineEnds[gapStart + k] = t0 + (k + 1) * step;
                        }
                    }
                    prevMatch = i;
                }
            }
            else
            {
                // Even spacing across song duration (or weighted by chord count)
                int totalChords = 0;
                for (int i = 0; i < m; i++) totalChords += Math.Max(1, sheetLines[i].Chords.Count);
                double cursor = 0;
                for (int i = 0; i < m; i++)
                {
                    double share = songDuration * Math.Max(1, sheetLines[i].Chords.Count) / Math.Max(1, totalChords);
                    lineStarts[i] = cursor;
                    lineEnds[i] = Math.Min(songDuration, cursor + share);
                    cursor = lineEnds[i];
                }
            }

            // Convert positioned chords per line to sequential ChordSegments
            var timedEvents = new List<ChordSegment>();
            for (int i = 0; i < m; i++)
            {
                double s = lineStarts[i], e = Math.Max(s + 0.4, lineEnds[i]);
                var cs = sheetLines[i].Chords;
                for (int k = 0; k < cs.Count; k++)
                {
                    double t = s + cs[k].Fraction * (e - s);
                    if (timedEvents.Count > 0 && t <= timedEvents[timedEvents.Count - 1].Start + 0.05)
                        t = timedEvents[timedEvents.Count - 1].Start + 0.15;
                    timedEvents.Add(new ChordSegment(t, t, cs[k].Root, cs[k].Quality));
                }
            }

            var result = new List<ChordSegment>();
            for (int i = 0; i < timedEvents.Count; i++)
            {
                double s = timedEvents[i].Start;
                double e = (i + 1 < timedEvents.Count) ? timedEvents[i + 1].Start : Math.Max(s + 1.0, songDuration);
                if (e <= s) continue;
                result.Add(new ChordSegment(s, e, timedEvents[i].Root, timedEvents[i].Quality));
            }
            return result;
        }

        static string NormalizeLyric(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            var sb = new StringBuilder(s.Length);
            for (int i = 0; i < s.Length; i++)
            {
                char ch = s[i];
                if (char.IsLetterOrDigit(ch)) sb.Append(char.ToLowerInvariant(ch));
            }
            return sb.ToString();
        }

        static double LyricSimilarity(string a, string b)
        {
            if (a.Length == 0 || b.Length == 0) return 0;
            if (a == b) return 1.0;
            if (a.Contains(b) || b.Contains(a))
                return 0.85 * Math.Min(a.Length, b.Length) / Math.Max(a.Length, b.Length) + 0.15;

            if (a.Length < 2 || b.Length < 2)
            {
                int shared = 0;
                for (int i = 0; i < a.Length; i++) if (b.IndexOf(a[i]) >= 0) shared++;
                return (2.0 * shared) / (a.Length + b.Length);
            }

            var gramsA = new Dictionary<string, int>();
            for (int i = 0; i < a.Length - 1; i++)
            {
                string bg = a.Substring(i, 2);
                int c; gramsA.TryGetValue(bg, out c); gramsA[bg] = c + 1;
            }
            int inter = 0;
            for (int i = 0; i < b.Length - 1; i++)
            {
                string bg = b.Substring(i, 2);
                int c;
                if (gramsA.TryGetValue(bg, out c) && c > 0) { inter++; gramsA[bg] = c - 1; }
            }
            double dice = (2.0 * inter) / ((a.Length - 1) + (b.Length - 1));
            // Also blend unigram overlap for short CJK phrases
            var charsA = new HashSet<char>(a.ToCharArray());
            int uni = 0;
            for (int i = 0; i < b.Length; i++) if (charsA.Contains(b[i])) uni++;
            double uniScore = (2.0 * uni) / (a.Length + b.Length);
            return Math.Max(dice, uniScore * 0.82);
        }
    }
}
