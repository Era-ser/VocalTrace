using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace VocalTrace
{
    internal enum ChordQuality
    {
        Major = 0,
        Minor = 1,
        Dom7 = 2,
        Min7 = 3,
        Maj7 = 4,
        Sus4 = 5
    }

    internal sealed class GuitarVoicing
    {
        // 6 strings from 6th (Low E2) to 1st (High E4). -1 = muted (x), 0 = open (o), >=1 = fret number.
        public readonly int[] Frets;
        public readonly int BaseFret;
        public readonly int BarreFret;
        public readonly int BarreFromString; // 0..5 (0 = 6th string)
        public readonly int BarreToString;   // 0..5 (5 = 1st string)

        public GuitarVoicing(int[] frets, int barreFret = 0, int barreFrom = 0, int barreTo = 5)
        {
            Frets = frets;
            BarreFret = barreFret;
            BarreFromString = barreFrom;
            BarreToString = barreTo;
            int minFret = int.MaxValue, maxFret = 0;
            for (int i = 0; i < 6; i++)
            {
                if (frets[i] > 0)
                {
                    if (frets[i] < minFret) minFret = frets[i];
                    if (frets[i] > maxFret) maxFret = frets[i];
                }
            }
            BaseFret = (maxFret <= 4 || minFret == int.MaxValue) ? 1 : minFret;
        }
    }

    internal sealed class ChordSegment
    {
        public readonly double Start, End;
        public readonly int Root; // 0=C .. 11=B, -1 for No-Chord
        public readonly ChordQuality Quality;

        public ChordSegment(double start, double end, int root, ChordQuality quality)
        {
            Start = start;
            End = end;
            Root = root;
            Quality = quality;
        }

        public bool IsRest { get { return Root < 0; } }
    }

    internal sealed class ChordMap
    {
        public const double Step = 0.10;
        public readonly double Duration;
        public readonly int KeyRoot; // 0..11
        public readonly bool KeyMinor;
        public readonly int ChordCount;
        public readonly List<ChordSegment> Segments = new List<ChordSegment>();

        static readonly string[] SharpNames = { "C", "C♯", "D", "D♯", "E", "F", "F♯", "G", "G♯", "A", "A♯", "B" };
        static readonly string[] FlatNames  = { "C", "D♭", "D", "E♭", "E", "F", "G♭", "G", "A♭", "A", "B♭", "B" };
        static readonly string[] ScaleDegrees = { "1", "♯1", "2", "♯2", "3", "4", "♯4", "5", "♯5", "6", "♯6", "7" };

        public ChordMap(double duration, int keyRoot, bool keyMinor, List<ChordSegment> segments)
        {
            Duration = duration;
            KeyRoot = ((keyRoot % 12) + 12) % 12;
            KeyMinor = keyMinor;
            if (segments != null) Segments.AddRange(segments);
            foreach (var segment in Segments) if (!segment.IsRest) ChordCount++;
        }

        public static string RootName(int root, bool preferFlats = false)
        {
            int r = ((root % 12) + 12) % 12;
            return preferFlats ? FlatNames[r] : SharpNames[r];
        }

        public static string QualitySuffix(ChordQuality q)
        {
            switch (q)
            {
                case ChordQuality.Minor: return "m";
                case ChordQuality.Dom7: return "7";
                case ChordQuality.Min7: return "m7";
                case ChordQuality.Maj7: return "maj7";
                case ChordQuality.Sus4: return "sus4";
                default: return "";
            }
        }

        public static int[] IntervalsOf(ChordQuality q)
        {
            switch (q)
            {
                case ChordQuality.Minor: return new[] { 0, 3, 7 };
                case ChordQuality.Dom7:  return new[] { 0, 4, 7, 10 };
                case ChordQuality.Min7:  return new[] { 0, 3, 7, 10 };
                case ChordQuality.Maj7:  return new[] { 0, 4, 7, 11 };
                case ChordQuality.Sus4:  return new[] { 0, 5, 7 };
                default:                 return new[] { 0, 4, 7 };
            }
        }

        public static string FormatChord(int root, ChordQuality q, int transpose = 0, int capo = 0, bool showDegree = false, int keyRoot = 0)
        {
            if (root < 0) return "N.C.";
            int sounding = (((root + transpose) % 12) + 12) % 12;
            int played = (((sounding - capo) % 12) + 12) % 12;
            bool flats = (played == 1 || played == 3 || played == 8 || played == 10);
            string symbol = RootName(played, flats) + QualitySuffix(q);
            if (showDegree)
            {
                int effKey = (((keyRoot - capo) % 12) + 12) % 12;
                int deg = (((played - effKey) % 12) + 12) % 12;
                return symbol + " (" + ScaleDegrees[deg] + QualitySuffix(q) + ")";
            }
            return symbol;
        }

        public string KeySummary(int transpose = 0)
        {
            int k = (((KeyRoot + transpose) % 12) + 12) % 12;
            bool flats = (k == 1 || k == 3 || k == 5 || k == 8 || k == 10);
            return RootName(k, flats) + (KeyMinor ? "m" : "");
        }

        /// <summary>
        /// Recommends the best guitar Capo fret (0..7) so the song's chords map to easy open shapes (C/G/D/A/E/Am/Em).
        /// </summary>
        public int RecommendCapo(int transpose = 0)
        {
            if (Segments.Count == 0) return 0;
            int bestCapo = 0;
            double bestScore = double.NegativeInfinity;
            for (int capo = 0; capo <= 7; capo++)
            {
                double easySeconds = 0, totalSeconds = 0;
                foreach (var seg in Segments)
                {
                    if (seg.IsRest) continue;
                    double dur = Math.Max(0.05, seg.End - seg.Start);
                    totalSeconds += dur;
                    int played = ((((seg.Root + transpose - capo) % 12) + 12) % 12);
                    if (IsEasyOpenShape(played, seg.Quality)) easySeconds += dur;
                    else if (played == 5 && seg.Quality == ChordQuality.Major) easySeconds += dur * 0.45; // F is common in C key
                    else if (played == 11 && seg.Quality == ChordQuality.Minor) easySeconds += dur * 0.45; // Bm is common in G/D key
                }
                // Slight preference for lower capo positions so guitar stays resonant
                double ratio = totalSeconds > 0 ? easySeconds / totalSeconds : 0;
                double score = ratio - capo * 0.018;
                if (score > bestScore) { bestScore = score; bestCapo = capo; }
            }
            return bestCapo;
        }

        static bool IsEasyOpenShape(int root, ChordQuality q)
        {
            // Include open voicings such as B7 and Fmaj7 from the same library as the chart.
            GuitarVoicing voicing = GuitarChordLibrary.GetVoicing(root, q);
            return voicing.BarreFret == 0 && Array.IndexOf(voicing.Frets, 0) >= 0;
        }

        public int IndexAt(double seconds)
        {
            if (Segments.Count == 0 || seconds < 0 || seconds > Duration) return -1;
            int lo = 0, hi = Segments.Count - 1;
            while (lo <= hi)
            {
                int mid = lo + (hi - lo) / 2;
                var s = Segments[mid];
                if (seconds < s.Start) hi = mid - 1;
                else if (seconds >= s.End) lo = mid + 1;
                else return mid;
            }
            return -1;
        }

        public ChordSegment At(double seconds)
        {
            int idx = IndexAt(seconds);
            return idx >= 0 ? Segments[idx] : null;
        }

        public ChordMap WithReplacedSegment(int index, int root, ChordQuality quality)
        {
            if (index < 0 || index >= Segments.Count) return this;
            var list = new List<ChordSegment>(Segments);
            ChordSegment old = list[index];
            int normRoot = root < 0 ? -1 : (((root % 12) + 12) % 12);
            list[index] = new ChordSegment(old.Start, old.End, normRoot, normRoot < 0 ? ChordQuality.Major : quality);
            return new ChordMap(Duration, KeyRoot, KeyMinor, MergeAdjacent(list));
        }

        public ChordMap WithSplitAt(int index, double splitTime)
        {
            if (index < 0 || index >= Segments.Count) return this;
            ChordSegment seg = Segments[index];
            if (splitTime <= seg.Start + 0.12 || splitTime >= seg.End - 0.12) return this;
            var list = new List<ChordSegment>(Segments.Count + 1);
            for (int i = 0; i < Segments.Count; i++)
            {
                if (i == index)
                {
                    list.Add(new ChordSegment(seg.Start, splitTime, seg.Root, seg.Quality));
                    list.Add(new ChordSegment(splitTime, seg.End, seg.Root, seg.Quality));
                }
                else list.Add(Segments[i]);
            }
            return new ChordMap(Duration, KeyRoot, KeyMinor, list);
        }

        public ChordMap WithMergedNext(int index)
        {
            if (index < 0 || index + 1 >= Segments.Count) return this;
            var list = new List<ChordSegment>(Segments.Count - 1);
            for (int i = 0; i < Segments.Count; i++)
            {
                if (i == index)
                {
                    ChordSegment a = Segments[i], b = Segments[i + 1];
                    list.Add(new ChordSegment(a.Start, b.End, a.Root, a.Quality));
                    i++;
                }
                else list.Add(Segments[i]);
            }
            return new ChordMap(Duration, KeyRoot, KeyMinor, MergeAdjacent(list));
        }

        static List<ChordSegment> MergeAdjacent(List<ChordSegment> raw)
        {
            var merged = new List<ChordSegment>(raw.Count);
            for (int i = 0; i < raw.Count; i++)
            {
                ChordSegment c = raw[i];
                if (merged.Count > 0)
                {
                    ChordSegment p = merged[merged.Count - 1];
                    if (p.Root == c.Root && (p.IsRest || p.Quality == c.Quality) && Math.Abs(c.Start - p.End) < 0.02)
                    {
                        merged[merged.Count - 1] = new ChordSegment(p.Start, c.End, p.Root, p.Quality);
                        continue;
                    }
                }
                merged.Add(c);
            }
            return merged;
        }

        public ChordSegment NextAfter(double seconds)
        {
            if (Segments.Count == 0) return null;
            for (int i = FirstVisible(seconds - 1e-4); i < Segments.Count; i++)
            {
                var s = Segments[i];
                if (s.IsRest) continue;
                if (s.Start >= seconds - 1e-4) return s;
            }
            return null;
        }

        public int FirstVisible(double seconds)
        {
            int lo = 0, hi = Segments.Count;
            while (lo < hi)
            {
                int m = lo + (hi - lo) / 2;
                if (Segments[m].End < seconds) lo = m + 1;
                else hi = m;
            }
            return lo;
        }

        public void Save(string path)
        {
            using (var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None))
            using (var bw = new BinaryWriter(fs))
            {
                bw.Write(0x4D435456); // "VTCM"
                bw.Write(1);
                bw.Write(Duration);
                bw.Write(KeyRoot);
                bw.Write(KeyMinor);
                bw.Write(Segments.Count);
                for (int i = 0; i < Segments.Count; i++)
                {
                    bw.Write(Segments[i].Start);
                    bw.Write(Segments[i].End);
                    bw.Write(Segments[i].Root);
                    bw.Write((int)Segments[i].Quality);
                }
            }
        }

        public static ChordMap Load(string path)
        {
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            using (var br = new BinaryReader(fs))
            {
                if (br.ReadInt32() != 0x4D435456) throw new InvalidDataException("Invalid chord cache header.");
                if (br.ReadInt32() != 1) throw new InvalidDataException("Unsupported chord cache version.");
                double dur = br.ReadDouble();
                int keyRoot = br.ReadInt32();
                bool keyMinor = br.ReadBoolean();
                int count = br.ReadInt32();
                if (count < 0 || count > 500000) throw new InvalidDataException("Invalid chord segment count.");
                var list = new List<ChordSegment>(count);
                for (int i = 0; i < count; i++)
                {
                    double s = br.ReadDouble(), e = br.ReadDouble();
                    int r = br.ReadInt32();
                    var q = (ChordQuality)br.ReadInt32();
                    list.Add(new ChordSegment(s, e, r, q));
                }
                return new ChordMap(dur, keyRoot, keyMinor, list);
            }
        }

        // Both exports use the same half-open interval [start, end) as ChordMap.At.
        internal static int FirstStrum(RhythmMap rhythm, double seconds)
        {
            int lo = 0, hi = rhythm == null ? 0 : rhythm.Strums.Length;
            while (lo < hi)
            {
                int mid = lo + (hi - lo) / 2;
                if (rhythm.Strums[mid].Time < seconds) lo = mid + 1;
                else hi = mid;
            }
            return lo;
        }

        static string RhythmTime(double seconds)
        {
            long ms = (long)Math.Round(seconds * 1000);
            return String.Format("{0:00}:{1:00}.{2:000}", ms / 60000, (ms / 1000) % 60, ms % 1000);
        }

        static void AppendRhythm(StringBuilder sb, RhythmMap rhythm, ChordSegment seg, ref int beat, bool fillMissing)
        {
            while (beat < rhythm.Beats.Length && rhythm.Beats[beat] < seg.Start) beat++;
            int firstBeat = beat;
            while (beat < rhythm.Beats.Length && rhythm.Beats[beat] < seg.End)
            {
                if ((beat - firstBeat) % 6 == 0) sb.Append("    拍点");
                sb.Append("  ").Append(RhythmTime(rhythm.Beats[beat++]));
                if ((beat - firstBeat) % 6 == 0) sb.AppendLine();
            }
            if ((beat - firstBeat) % 6 != 0) sb.AppendLine();
            if (seg.IsRest) return;

            int first = FirstStrum(rhythm, seg.Start), end = FirstStrum(rhythm, seg.End);
            if (first == end)
            {
                sb.AppendLine(fillMissing ? "    扫弦  未检出，MIDI 在段首补一次下扫" : "    扫弦  未检出，MIDI 吉他轨留空");
                return;
            }
            for (int i = first; i < end; i++)
            {
                var stroke = rhythm.Strums[i];
                if ((i - first) % 4 == 0) sb.Append("    扫弦");
                sb.Append(stroke.Up ? "  ↑" : "  ↓").Append(RhythmTime(stroke.Time))
                    .Append('(').Append(stroke.Velocity).Append(')');
                if ((i - first) % 4 == 3 || i + 1 == end) sb.AppendLine();
            }
        }

        public string ExportSheet(string songName, int transpose, int capo, LyricTrack lyrics, RhythmMap rhythm = null, bool fillMissing = true)
        {
            var sb = new StringBuilder();
            sb.AppendLine("====================================================");
            sb.AppendLine("  声迹 VocalTrace · 吉他和弦伴奏谱");
            sb.AppendLine("====================================================");
            sb.AppendLine("歌曲：" + songName);
            sb.AppendLine("识别调性：" + KeySummary(transpose) + (transpose != 0 ? String.Format("（已变调 {0:+#;-#;0} 半音）", transpose) : ""));
            if (capo > 0)
            {
                int shapedKey = ((((KeyRoot + transpose - capo) % 12) + 12) % 12);
                sb.AppendLine(String.Format("变调夹：Capo {0} 品（采用 {1}{2} 调指法弹奏）", capo, RootName(shapedKey), KeyMinor ? "m" : ""));
            }
            else
            {
                int rec = RecommendCapo(transpose);
                sb.AppendLine("变调夹：免夹 (Capo 0)" + (rec > 0 ? String.Format("（提示：夹 Capo {0} 品可转换为更轻松的开放和弦指法）", rec) : ""));
            }
            if (rhythm != null)
            {
                sb.AppendLine(rhythm.Bpm > 0
                    ? String.Format("估计速度  {0:0.##} BPM", rhythm.Bpm)
                    : "未检出稳定速度");
                sb.AppendLine("拍点与扫弦按原曲时间标注（分:秒.毫秒）。↓ 下扫，↑ 上扫，括号内为力度（1–127）。");
            }
            sb.AppendLine("----------------------------------------------------");
            sb.AppendLine();

            var used = new Dictionary<string, GuitarVoicing>();
            int beat = 0;
            foreach (var seg in Segments)
            {
                if (seg.IsRest && rhythm == null) continue;
                int played = ((((seg.Root + transpose - capo) % 12) + 12) % 12);
                string sym = FormatChord(seg.Root, seg.Quality, transpose, capo);
                if (!seg.IsRest && !used.ContainsKey(sym))
                    used[sym] = GuitarChordLibrary.GetVoicing(played, seg.Quality);

                string lineLyric = "";
                if (lyrics != null && lyrics.Lines.Count > 0)
                {
                    string cur, nxt;
                    lyrics.GetAt(seg.Start + 0.08, out cur, out nxt);
                    if (!string.IsNullOrEmpty(cur)) lineLyric = "   " + cur;
                }
                sb.AppendLine(String.Format("[{0} - {1}]  {2,-8}{3}",
                    Style.Time(seg.Start, true), Style.Time(seg.End, true), sym, lineLyric));
                if (rhythm != null) AppendRhythm(sb, rhythm, seg, ref beat, fillMissing);
            }

            if (used.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine("----------------------------------------------------");
                sb.AppendLine("常用和弦按法（从 6 弦低音 E 到 1 弦高音 e，x=闷音，0=空弦）：");
                foreach (var kv in used)
                {
                    int[] f = kv.Value.Frets;
                    var fs = new string[6];
                    for (int s = 0; s < 6; s++) fs[s] = f[s] < 0 ? "x" : f[s].ToString();
                    sb.AppendLine(String.Format("  {0,-8} : {1}", kv.Key, String.Join(" ", fs)));
                }
            }
            return sb.ToString();
        }
    }

    internal static class GuitarChordLibrary
    {
        // Standard guitar open tuning MIDI pitches: E2(40), A2(45), D3(50), G3(55), B3(59), E4(64)
        public static readonly int[] OpenStringMidi = { 40, 45, 50, 55, 59, 64 };

        public static GuitarVoicing GetVoicing(int root, ChordQuality quality)
        {
            root = ((root % 12) + 12) % 12;
            // 1. Authentic hand-crafted open guitar shapes where guitarists always prefer open chords
            switch (root)
            {
                case 0: // C
                    if (quality == ChordQuality.Major) return new GuitarVoicing(new[] { -1, 3, 2, 0, 1, 0 });
                    if (quality == ChordQuality.Dom7)  return new GuitarVoicing(new[] { -1, 3, 2, 3, 1, 0 });
                    if (quality == ChordQuality.Maj7)  return new GuitarVoicing(new[] { -1, 3, 2, 0, 0, 0 });
                    if (quality == ChordQuality.Sus4)  return new GuitarVoicing(new[] { -1, 3, 3, 0, 1, 1 });
                    break;
                case 2: // D
                    if (quality == ChordQuality.Major) return new GuitarVoicing(new[] { -1, -1, 0, 2, 3, 2 });
                    if (quality == ChordQuality.Minor) return new GuitarVoicing(new[] { -1, -1, 0, 2, 3, 1 });
                    if (quality == ChordQuality.Dom7)  return new GuitarVoicing(new[] { -1, -1, 0, 2, 1, 2 });
                    if (quality == ChordQuality.Min7)  return new GuitarVoicing(new[] { -1, -1, 0, 2, 1, 1 });
                    if (quality == ChordQuality.Maj7)  return new GuitarVoicing(new[] { -1, -1, 0, 2, 2, 2 });
                    if (quality == ChordQuality.Sus4)  return new GuitarVoicing(new[] { -1, -1, 0, 2, 3, 3 });
                    break;
                case 4: // E
                    if (quality == ChordQuality.Major) return new GuitarVoicing(new[] { 0, 2, 2, 1, 0, 0 });
                    if (quality == ChordQuality.Minor) return new GuitarVoicing(new[] { 0, 2, 2, 0, 0, 0 });
                    if (quality == ChordQuality.Dom7)  return new GuitarVoicing(new[] { 0, 2, 0, 1, 0, 0 });
                    if (quality == ChordQuality.Min7)  return new GuitarVoicing(new[] { 0, 2, 0, 0, 0, 0 });
                    if (quality == ChordQuality.Maj7)  return new GuitarVoicing(new[] { 0, 2, 1, 1, 0, 0 });
                    if (quality == ChordQuality.Sus4)  return new GuitarVoicing(new[] { 0, 2, 2, 2, 0, 0 });
                    break;
                case 5: // F (classic open Fmaj7)
                    if (quality == ChordQuality.Maj7)  return new GuitarVoicing(new[] { -1, -1, 3, 2, 1, 0 });
                    break;
                case 7: // G
                    if (quality == ChordQuality.Major) return new GuitarVoicing(new[] { 3, 2, 0, 0, 0, 3 });
                    if (quality == ChordQuality.Dom7)  return new GuitarVoicing(new[] { 3, 2, 0, 0, 0, 1 });
                    if (quality == ChordQuality.Maj7)  return new GuitarVoicing(new[] { 3, 2, 0, 0, 0, 2 });
                    if (quality == ChordQuality.Sus4)  return new GuitarVoicing(new[] { 3, 3, 0, 0, 1, 3 });
                    break;
                case 9: // A
                    if (quality == ChordQuality.Major) return new GuitarVoicing(new[] { -1, 0, 2, 2, 2, 0 });
                    if (quality == ChordQuality.Minor) return new GuitarVoicing(new[] { -1, 0, 2, 2, 1, 0 });
                    if (quality == ChordQuality.Dom7)  return new GuitarVoicing(new[] { -1, 0, 2, 0, 2, 0 });
                    if (quality == ChordQuality.Min7)  return new GuitarVoicing(new[] { -1, 0, 2, 0, 1, 0 });
                    if (quality == ChordQuality.Maj7)  return new GuitarVoicing(new[] { -1, 0, 2, 1, 2, 0 });
                    if (quality == ChordQuality.Sus4)  return new GuitarVoicing(new[] { -1, 0, 2, 2, 3, 0 });
                    break;
                case 11: // B7 open
                    if (quality == ChordQuality.Dom7)  return new GuitarVoicing(new[] { -1, 2, 1, 2, 0, 2 });
                    break;
            }

            // 2. Movable CAGED Barre Shapes (choose lower fret position between 6th-string E-shape and 5th-string A-shape)
            int eFret = ((root - 4) % 12 + 12) % 12;
            if (eFret == 0) eFret = 12;
            int aFret = ((root - 9) % 12 + 12) % 12;
            if (aFret == 0) aFret = 12;

            if (aFret < eFret && aFret <= 7)
                return BuildAShapeBarre(aFret, quality);
            return BuildEShapeBarre(eFret, quality);
        }

        static GuitarVoicing BuildEShapeBarre(int f, ChordQuality q)
        {
            switch (q)
            {
                case ChordQuality.Minor: return new GuitarVoicing(new[] { f, f + 2, f + 2, f, f, f }, f, 0, 5);
                case ChordQuality.Dom7:  return new GuitarVoicing(new[] { f, f + 2, f, f + 1, f, f }, f, 0, 5);
                case ChordQuality.Min7:  return new GuitarVoicing(new[] { f, f + 2, f, f, f, f }, f, 0, 5);
                case ChordQuality.Maj7:  return new GuitarVoicing(new[] { f, -1, f + 1, f + 1, f, -1 });
                case ChordQuality.Sus4:  return new GuitarVoicing(new[] { f, f + 2, f + 2, f + 2, f, f }, f, 0, 5);
                default:                 return new GuitarVoicing(new[] { f, f + 2, f + 2, f + 1, f, f }, f, 0, 5);
            }
        }

        static GuitarVoicing BuildAShapeBarre(int f, ChordQuality q)
        {
            switch (q)
            {
                case ChordQuality.Minor: return new GuitarVoicing(new[] { -1, f, f + 2, f + 2, f + 1, f }, f, 1, 5);
                case ChordQuality.Dom7:  return new GuitarVoicing(new[] { -1, f, f + 2, f, f + 2, f }, f, 1, 5);
                case ChordQuality.Min7:  return new GuitarVoicing(new[] { -1, f, f + 2, f, f + 1, f }, f, 1, 5);
                case ChordQuality.Maj7:  return new GuitarVoicing(new[] { -1, f, f + 2, f + 1, f + 2, f }, f, 1, 5);
                case ChordQuality.Sus4:  return new GuitarVoicing(new[] { -1, f, f + 2, f + 2, f + 3, f }, f, 1, 5);
                default:                 return new GuitarVoicing(new[] { -1, f, f + 2, f + 2, f + 2, f }, f, 1, 5);
            }
        }
    }

    internal static class ChordTracker
    {
        const int Rate = 11025;
        const int Nfft = 4096;
        const int Qualities = 6;
        const int ChordStates = 12 * Qualities; // 72
        const int NoChordState = ChordStates;   // 72
        const int TotalStates = ChordStates + 1; // 73

        static readonly float[] Hann = BuildHann();
        static readonly int[] BitRev = BuildBitRev();
        static readonly float[] CosTab = BuildCos();
        static readonly float[] SinTab = BuildSin();

        // Krumhansl-Schmuckler key profiles
        static readonly double[] MajorProfile = { 6.35, 2.23, 3.48, 2.33, 4.38, 4.09, 2.52, 5.19, 2.39, 3.66, 2.29, 2.88 };
        static readonly double[] MinorProfile = { 6.33, 2.68, 3.52, 5.38, 2.60, 3.53, 2.54, 4.75, 3.98, 2.69, 3.34, 3.17 };

        static readonly double[][] Templates = BuildTemplates();

        static float[] BuildHann()
        {
            var w = new float[Nfft];
            for (int i = 0; i < Nfft; i++)
                w[i] = (float)(0.5 * (1.0 - Math.Cos(2.0 * Math.PI * i / (Nfft - 1))));
            return w;
        }

        static int[] BuildBitRev()
        {
            var rev = new int[Nfft];
            int j = 0;
            for (int i = 0; i < Nfft; i++)
            {
                rev[i] = j;
                int bit = Nfft >> 1;
                while ((j & bit) != 0) { j ^= bit; bit >>= 1; }
                j ^= bit;
            }
            return rev;
        }

        static float[] BuildCos()
        {
            var c = new float[Nfft / 2];
            for (int i = 0; i < c.Length; i++) c[i] = (float)Math.Cos(-2.0 * Math.PI * i / Nfft);
            return c;
        }

        static float[] BuildSin()
        {
            var s = new float[Nfft / 2];
            for (int i = 0; i < s.Length; i++) s[i] = (float)Math.Sin(-2.0 * Math.PI * i / Nfft);
            return s;
        }

        static void Fft(float[] re, float[] im)
        {
            for (int i = 0; i < Nfft; i++)
            {
                int j = BitRev[i];
                if (i < j)
                {
                    float tr = re[i]; re[i] = re[j]; re[j] = tr;
                    float ti = im[i]; im[i] = im[j]; im[j] = ti;
                }
            }
            for (int len = 2; len <= Nfft; len <<= 1)
            {
                int half = len >> 1;
                int step = Nfft / len;
                for (int i = 0; i < Nfft; i += len)
                {
                    int k = 0;
                    for (int j = 0; j < half; j++)
                    {
                        float wr = CosTab[k], wi = SinTab[k];
                        int u = i + j, v = u + half;
                        float tr = wr * re[v] - wi * im[v];
                        float ti = wr * im[v] + wi * re[v];
                        re[v] = re[u] - tr;
                        im[v] = im[u] - ti;
                        re[u] += tr;
                        im[u] += ti;
                        k += step;
                    }
                }
            }
        }

        static double[][] BuildTemplates()
        {
            var list = new double[ChordStates][];
            for (int root = 0; root < 12; root++)
            {
                for (int q = 0; q < Qualities; q++)
                {
                    var t = new double[12];
                    var qual = (ChordQuality)q;
                    int[] ivs = ChordMap.IntervalsOf(qual);
                    for (int k = 0; k < ivs.Length; k++)
                    {
                        int pc = (root + ivs[k]) % 12;
                        // Weight root slightly higher, 5th slightly lower (often omitted or weak in guitar/piano voicings)
                        double w = (k == 0) ? 1.12 : (ivs[k] == 7 ? 0.82 : (k == 3 ? 0.78 : 1.00));
                        t[pc] = w;
                    }
                    double norm = 0;
                    for (int i = 0; i < 12; i++) norm += t[i] * t[i];
                    norm = Math.Sqrt(norm);
                    for (int i = 0; i < 12; i++) t[i] /= norm;
                    list[root * Qualities + q] = t;
                }
            }
            return list;
        }

        struct Peak
        {
            public double Midi, Strength;
        }

        // Keep sub-semitone peak positions until we can estimate the recording's tuning.
        static void FindPeaks(float[] re, float[] im, float[] mag, List<Peak> peaks)
        {
            const int first = 40 * Nfft / Rate;
            int last = mag.Length - 2;
            float strongest = 0;
            double sum = 0;
            for (int b = first - 1; b <= last + 1; b++)
            {
                float m = mag[b] = (float)Math.Sqrt(re[b] * re[b] + im[b] * im[b]);
                if (m > strongest) strongest = m;
                sum += m;
            }
            // A flat spectrum has no reliable pitch evidence (e.g. unpitched percussion).
            double mean = sum / (last - first + 3);
            if (strongest < 3.5 * mean || strongest == 0) return;
            double floor = Math.Max(.035 * strongest, mean);
            for (int b = first; b <= last; b++)
            {
                double m = mag[b];
                if (m < floor || m <= mag[b - 1] || m < mag[b + 1]) continue;
                // Parabolic interpolation of log magnitude for a Hann-windowed sinusoid.
                double left = Math.Log(Math.Max(1e-12, mag[b - 1] / m));
                double right = Math.Log(Math.Max(1e-12, mag[b + 1] / m));
                double delta = .5 * (left - right) / (left + right);
                double hz = (b + delta) * Rate / Nfft;
                if (hz < 39 || hz > 880) continue;
                peaks.Add(new Peak {
                    Midi = 69 + 12 * Math.Log(hz / 440.0, 2),
                    Strength = m / strongest
                });
            }
        }

        static double EstimateTuning(List<Peak> peaks)
        {
            // Circular mean: nearby peaks at +49 and -49 cents are only two cents apart.
            double x = 0, y = 0, weight = 0;
            foreach (Peak p in peaks)
            {
                if (p.Midi < 39 || p.Midi > 76) continue;
                double w = p.Strength * p.Strength;
                double angle = 2 * Math.PI * p.Midi;
                x += w * Math.Cos(angle);
                y += w * Math.Sin(angle);
                weight += w;
            }
            if (weight < 3 || x * x + y * y < .09 * weight * weight) return 0;
            return Math.Atan2(y, x) / (2 * Math.PI);
        }

        // Below low E2, the bass and guitar are often separate sources. A strong
        // bass harmonic alone should not cancel a simultaneously plucked string.
        static double ParentLevel(double[] levels, int note)
        {
            if (note < 0) return 0;
            return note < 40 ? .4 * levels[note] : levels[note];
        }

        // Distinguish a bass partial from an independently played note. The 5th
        // and 7th partials sit ~14 and ~31 cents below equal-tempered notes.
        static double PartialLevel(double[] levels, double[] pitches, int note, int steps, double interval)
        {
            int parent = note - steps;
            double level = ParentLevel(levels, parent);
            if (level == 0) return 0;
            double error = Math.Abs(pitches[note] - pitches[parent] - interval);
            return level * Math.Max(0, Math.Min(1, (.16 - error) / .10));
        }

        static void FrameChroma(List<Peak> peaks, int first, int end, double tuning,
                                double[] levels, double[] pitches, float[] chroma, float[] bass)
        {
            Array.Clear(levels, 0, levels.Length);
            for (int i = first; i < end; ++i)
            {
                double pitch = peaks[i].Midi - tuning;
                int note = (int)Math.Round(pitch);
                double error = pitch - note;
                double value = peaks[i].Strength * (1 - 3 * error * error);
                if (value > levels[note])
                {
                    levels[note] = value;
                    pitches[note] = pitch;
                }
            }
            for (int note = 27; note < levels.Length; ++note)
            {
                if (levels[note] <= 0) continue;
                // Partials 3, 5 and 7 can masquerade as a fifth, major third or minor
                // seventh. Keep the excess energy if a real string is also sounding.
                double partial = .60 * ParentLevel(levels, note - 19)
                               + .28 * PartialLevel(levels, pitches, note, 28, 27.86314)
                               + .20 * PartialLevel(levels, pitches, note, 34, 33.68826);
                double residual = levels[note] - partial;
                if (residual < .04) continue;
                int pc = note % 12;
                float value = (float)Math.Sqrt(residual);
                // Don't let doubled strings and their octave harmonics overrule a
                // single third / seventh. Give the lower register a separate vote.
                if (note >= 36)
                    chroma[pc] = Math.Max(chroma[pc], note > 69 ? .70f * value : value);
                if (note <= 56)
                    bass[pc] = Math.Max(bass[pc], note <= 44 ? value : value * (68 - note) / 24);
            }
        }

        public static ChordMap Read(string audioPath, CancellationToken cancel, Action<double> report)
        {
            using (var reader = new WaveFileReader(audioPath))
            {
                double duration = reader.Length / (double)reader.WaveFormat.AverageBytesPerSecond;
                int frameCount = Math.Max(1, (int)Math.Ceiling(duration / ChordMap.Step));

                ISampleProvider mono = reader.ToSampleProvider();
                if (mono.WaveFormat.Channels == 2)
                    mono = new StereoToMonoSampleProvider(mono) { LeftVolume = 0.5f, RightVolume = 0.5f };
                ISampleProvider resampled = mono.WaveFormat.SampleRate == Rate
                    ? mono
                    : new WdlResamplingSampleProvider(mono, Rate);

                // Read resampled 11.025 kHz mono samples
                int totalSamples = (int)Math.Ceiling(duration * Rate) + Nfft;
                float[] samples = new float[totalSamples];
                int readOffset = Nfft / 2;
                while (readOffset < samples.Length)
                {
                    cancel.ThrowIfCancellationRequested();
                    int got = resampled.Read(samples, readOffset, Math.Min(8192, samples.Length - readOffset));
                    if (got <= 0) break;
                    readOffset += got;
                }

                float[][] rawChroma = new float[frameCount][];
                float[][] bassChroma = new float[frameCount][];
                float[] energy = new float[frameCount];

                float[] re = new float[Nfft];
                float[] im = new float[Nfft];
                int maxBin = Math.Min(Nfft / 2 - 2, (int)Math.Ceiling(900.0 * Nfft / Rate));
                float[] mag = new float[maxBin + 2];
                var peaks = new List<Peak>();
                var peakEnds = new int[frameCount + 1];

                for (int f = 0; f < frameCount; f++)
                {
                    if ((f & 31) == 0)
                    {
                        cancel.ThrowIfCancellationRequested();
                        if (report != null) report((double)f / frameCount * 0.7);
                    }

                    // One step is 1102.5 samples. Rounding a fixed hop would drift
                    // by 109 ms in four minutes. Align the FFT to each step's centre.
                    int lo = (int)Math.Round(f * ChordMap.Step * Rate);
                    int hi = (int)Math.Round(Math.Min(duration, (f + 1) * ChordMap.Step) * Rate);
                    int start = lo + (hi - lo) / 2;
                    double sq = 0;
                    // Gate only the reported interval, not the longer FFT window.
                    for (int i = lo + Nfft / 2; i < hi + Nfft / 2; i++)
                        sq += samples[i] * samples[i];
                    energy[f] = (float)Math.Sqrt(sq / Math.Max(1, hi - lo));
                    if (energy[f] >= .0005f)
                    {
                        for (int i = 0; i < Nfft; i++)
                        {
                            re[i] = samples[start + i] * Hann[i];
                            im[i] = 0f;
                        }
                        Fft(re, im);
                        FindPeaks(re, im, mag, peaks);
                    }
                    peakEnds[f + 1] = peaks.Count;
                }

                double tuning = EstimateTuning(peaks);
                var levels = new double[84];
                var pitches = new double[levels.Length];
                for (int f = 0; f < frameCount; f++)
                {
                    if ((f & 127) == 0) cancel.ThrowIfCancellationRequested();
                    rawChroma[f] = new float[12];
                    bassChroma[f] = new float[12];
                    FrameChroma(peaks, peakEnds[f], peakEnds[f + 1], tuning, levels, pitches,
                                rawChroma[f], bassChroma[f]);
                }
                if (report != null) report(0.80);

                // Determine silence threshold relative to 90th-percentile energy
                float[] sortedE = (float[])energy.Clone();
                Array.Sort(sortedE);
                float eFloor = Math.Max(0.0006f, sortedE[(int)((frameCount - 1) * 0.90)] * 0.025f);

                // Temporal median + moving average smoothing (±2 frames = 0.5 s) & L2 normalization
                double[][] chroma = new double[frameCount][];
                double[][] bass = new double[frameCount][];
                double[] globalChroma = new double[12];
                float[] window5 = new float[5];

                for (int f = 0; f < frameCount; f++)
                {
                    chroma[f] = new double[12];
                    bass[f] = new double[12];
                    if (energy[f] < eFloor) continue;

                    double normC = 0, normB = 0;
                    for (int pc = 0; pc < 12; pc++)
                    {
                        int n = 0;
                        for (int d = -2; d <= 2; d++)
                        {
                            int idx = f + d;
                            if (idx >= 0 && idx < frameCount) window5[n++] = rawChroma[idx][pc];
                        }
                        Array.Sort(window5, 0, n);
                        double med = window5[n / 2];
                        chroma[f][pc] = med;
                        normC += med * med;

                        double bSum = 0; int bCnt = 0;
                        for (int d = -2; d <= 2; d++)
                        {
                            int idx = f + d;
                            if (idx >= 0 && idx < frameCount) { bSum += bassChroma[idx][pc]; bCnt++; }
                        }
                        bass[f][pc] = bCnt > 0 ? bSum / bCnt : 0;
                        normB += bass[f][pc] * bass[f][pc];
                    }
                    if (normC > 1e-9)
                    {
                        double inv = 1.0 / Math.Sqrt(normC);
                        for (int pc = 0; pc < 12; pc++)
                        {
                            chroma[f][pc] *= inv;
                            globalChroma[pc] += chroma[f][pc];
                        }
                    }
                    if (normB > 1e-9)
                    {
                        double invB = 1.0 / Math.Sqrt(normB);
                        for (int pc = 0; pc < 12; pc++) bass[f][pc] *= invB;
                    }
                }

                // Estimate overall Song Key (Krumhansl-Schmuckler correlation)
                int keyRoot = 0;
                bool keyMinor = false;
                EstimateKey(globalChroma, out keyRoot, out keyMinor);
                bool[] diatonicPitch = BuildDiatonicMask(keyRoot, keyMinor);

                if (report != null) report(0.90);

                // Viterbi HMM decoding over 73 chord states
                double[] prevScore = new double[TotalStates];
                double[] currScore = new double[TotalStates];
                int[,] backPtr = new int[frameCount, TotalStates];

                for (int f = 0; f < frameCount; f++)
                {
                    if ((f & 127) == 0) cancel.ThrowIfCancellationRequested();
                    double cSum = 0, dominant = 0;
                    for (int pc = 0; pc < 12; pc++)
                    {
                        cSum += chroma[f][pc];
                        dominant = Math.Max(dominant, chroma[f][pc]);
                    }
                    bool silent = energy[f] < eFloor || cSum < 1e-4;
                    // L2-normalized chroma: near one pitch class (solo) or nearly
                    // flat (noise). Let short ambiguous passages bridge a strum.
                    bool ambiguous = dominant > .94 || cSum > 3.12;

                    for (int st = 0; st < TotalStates; st++)
                    {
                        double emit;
                        if (st == NoChordState)
                        {
                            emit = silent ? 0.85 : (ambiguous ? .94 : .38);
                        }
                        else if (silent)
                        {
                            emit = -0.50;
                        }
                        else
                        {
                            int root = st / Qualities;
                            var qual = (ChordQuality)(st % Qualities);
                            double[] tmpl = Templates[st];
                            double dot = 0, outside = 0;
                            for (int pc = 0; pc < 12; pc++)
                            {
                                if (tmpl[pc] > 0) dot += chroma[f][pc] * tmpl[pc];
                                else outside += chroma[f][pc] * chroma[f][pc];
                            }
                            emit = dot - 0.22 * outside;

                            // Bass root confirmation bonus
                            emit += 0.14 * bass[f][root];

                            // Simplicity prior so 4-note 7th chords only win when the 7th is genuinely audible,
                            // and sus4 only wins when the 4th clearly dominates the 3rd.
                            if (qual == ChordQuality.Major || qual == ChordQuality.Minor)
                                emit += 0.045;
                            else if (qual == ChordQuality.Sus4)
                            {
                                double fourth = chroma[f][(root + 5) % 12];
                                double thirds = Math.Max(chroma[f][(root + 4) % 12], chroma[f][(root + 3) % 12]);
                                if (fourth < thirds * 1.10) emit -= 0.08;
                            }
                            else
                            {
                                int seventhPc = (qual == ChordQuality.Maj7) ? (root + 11) % 12 : (root + 10) % 12;
                                int thirdPc = (root + (qual == ChordQuality.Min7 ? 3 : 4)) % 12;
                                bool clear = outside < .06 && chroma[f][thirdPc] > .2 && chroma[f][root] > .2;
                                if (chroma[f][seventhPc] < (clear ? .18 : .24)) emit -= .07;
                                else if (clear) emit += .06; // A single quieter upper string can supply the seventh.
                            }

                            // Gentle diatonic key prior
                            if (diatonicPitch[root]) emit += 0.02;
                        }

                        if (f == 0)
                        {
                            currScore[st] = emit;
                            backPtr[0, st] = st;
                        }
                        else
                        {
                            double bestPrev = double.NegativeInfinity;
                            int argBest = 0;
                            for (int pst = 0; pst < TotalStates; pst++)
                            {
                                double trans = (pst == st) ? 0.0 : ((pst == NoChordState || st == NoChordState) ? -0.28 : -0.42);
                                // Switching between triad and 7th of same root is slightly more expensive unless strongly supported
                                if (pst != st && pst < ChordStates && st < ChordStates && (pst / Qualities) == (st / Qualities))
                                    trans = -0.36;
                                double cand = prevScore[pst] + trans;
                                if (cand > bestPrev) { bestPrev = cand; argBest = pst; }
                            }
                            currScore[st] = bestPrev + emit;
                            backPtr[f, st] = argBest;
                        }
                    }
                    var swap = prevScore; prevScore = currScore; currScore = swap;
                }

                // Backtrack Viterbi path
                int[] path = new int[frameCount];
                int bestFinal = 0;
                for (int st = 1; st < TotalStates; st++)
                    if (prevScore[st] > prevScore[bestFinal]) bestFinal = st;
                path[frameCount - 1] = bestFinal;
                for (int f = frameCount - 1; f > 0; f--)
                    path[f - 1] = backPtr[f, path[f]];

                // The centred FFT can see the next attack through the tail of a
                // fading chord. Snap a one-frame early change to a clear attack.
                for (int f = 1; f + 3 < frameCount; f++)
                {
                    if (path[f] == path[f - 1] || path[f - 1] == NoChordState || path[f] == NoChordState)
                        continue;
                    if (path[f] == path[f + 1] && path[f] == path[f + 2] && path[f] == path[f + 3]
                        && energy[f] <= 1.1 * energy[f - 1] && energy[f + 1] > 2 * energy[f])
                        path[f] = path[f - 1];
                }

                // Absorb micro-glitches (< 3 frames = 0.30 s) into surrounding chord
                for (int pass = 0; pass < 2; pass++)
                {
                    int s = 0;
                    while (s < frameCount)
                    {
                        int e = s + 1;
                        while (e < frameCount && path[e] == path[s]) e++;
                        if (e - s < 3)
                        {
                            int replacement = (s > 0) ? path[s - 1] : (e < frameCount ? path[e] : path[s]);
                            for (int k = s; k < e; k++) path[k] = replacement;
                        }
                        s = e;
                    }
                }

                // Convert path into ChordSegments
                var segments = new List<ChordSegment>();
                int segStart = 0;
                while (segStart < frameCount)
                {
                    int segEnd = segStart + 1;
                    while (segEnd < frameCount && path[segEnd] == path[segStart]) segEnd++;
                    int state = path[segStart];
                    double t0 = segStart * ChordMap.Step;
                    double t1 = Math.Min(duration, segEnd * ChordMap.Step);
                    if (t1 - t0 >= 0.15)
                    {
                        if (state == NoChordState)
                            segments.Add(new ChordSegment(t0, t1, -1, ChordQuality.Major));
                        else
                            segments.Add(new ChordSegment(t0, t1, state / Qualities, (ChordQuality)(state % Qualities)));
                    }
                    segStart = segEnd;
                }

                if (report != null) report(1.0);
                return new ChordMap(duration, keyRoot, keyMinor, segments);
            }
        }

        static void EstimateKey(double[] globalChroma, out int bestRoot, out bool isMinor)
        {
            bestRoot = 0;
            isMinor = false;
            double bestCorr = double.NegativeInfinity;
            for (int r = 0; r < 12; r++)
            {
                double cMaj = CorrelateProfile(globalChroma, MajorProfile, r);
                if (cMaj > bestCorr) { bestCorr = cMaj; bestRoot = r; isMinor = false; }
                double cMin = CorrelateProfile(globalChroma, MinorProfile, r);
                if (cMin > bestCorr) { bestCorr = cMin; bestRoot = r; isMinor = true; }
            }
        }

        static double CorrelateProfile(double[] chroma, double[] profile, int shift)
        {
            double meanX = 0, meanY = 0;
            for (int i = 0; i < 12; i++) { meanX += chroma[i]; meanY += profile[i]; }
            meanX /= 12.0; meanY /= 12.0;
            double num = 0, dx = 0, dy = 0;
            for (int i = 0; i < 12; i++)
            {
                double x = chroma[(i + shift) % 12] - meanX;
                double y = profile[i] - meanY;
                num += x * y; dx += x * x; dy += y * y;
            }
            return (dx > 1e-12 && dy > 1e-12) ? num / Math.Sqrt(dx * dy) : 0.0;
        }

        static bool[] BuildDiatonicMask(int keyRoot, bool isMinor)
        {
            int[] scale = isMinor ? new[] { 0, 2, 3, 5, 7, 8, 10 } : new[] { 0, 2, 4, 5, 7, 9, 11 };
            var mask = new bool[12];
            foreach (int iv in scale) mask[(keyRoot + iv) % 12] = true;
            return mask;
        }
    }
}
