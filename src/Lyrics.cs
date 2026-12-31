using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace VocalTrace
{
    internal enum LyricAlignmentKind
    {
        None = 0,
        ExactFormat = 1,
        AcousticDP = 2,
        NeuralCTC = 3,
        NeuralTranscribed = 4
    }

    internal sealed class LyricSyllable
    {
        public readonly double Start, End;
        public readonly string Text;
        public readonly string Reading;
        public readonly float PitchMidi;
        public readonly bool Melisma;
        public readonly float Confidence;
        public readonly int LineIndex;

        public LyricSyllable(double start, double end, string text, string reading = null,
            float pitchMidi = float.NaN, bool melisma = false, float confidence = 1.0f, int lineIndex = -1)
        {
            Start = start;
            End = Math.Max(start, end);
            Text = text ?? "";
            Reading = reading ?? "";
            PitchMidi = pitchMidi;
            Melisma = melisma;
            Confidence = confidence;
            LineIndex = lineIndex;
        }
    }

    internal sealed class LyricLine
    {
        public readonly double Time;
        public readonly double EndTime;
        public readonly string Text;
        public readonly List<LyricSyllable> Syllables = new List<LyricSyllable>();

        public LyricLine(double time, string text, double endTime = 0, List<LyricSyllable> syllables = null)
        {
            Time = time;
            Text = text ?? "";
            EndTime = endTime;
            if (syllables != null) Syllables.AddRange(syllables);
        }

        public bool HasTimestamp { get { return Time >= 0; } }
    }

    internal sealed class LyricToken
    {
        public readonly string Text;
        public readonly string Reading;
        public readonly int MoraWeight;
        public readonly bool SpaceBefore;

        public LyricToken(string text, string reading, int moraWeight, bool spaceBefore)
        {
            Text = text;
            Reading = reading ?? "";
            MoraWeight = Math.Max(1, moraWeight);
            SpaceBefore = spaceBefore;
        }
    }

    internal static class LyricTokenizer
    {
        static readonly Regex RubyRx = new Regex(@"([^\s\(\)（）\[\]]+)\s*[\(（]([\u3040-\u30FFー・\s]+)[\)）]", RegexOptions.Compiled);
        static readonly Regex ChordBracketRx = new Regex(@"\[[A-G][#♯b♭]?(?:maj7|min7|m7|maj|min|m|dim|aug|sus4|sus2|sus|add9|7b9|7#9|7|6|9|11|13|5|M7|M)?(?:/[A-G][#♯b♭]?)?\]", RegexOptions.Compiled);

        public static string StripRubyAndChords(string text)
        {
            if (string.IsNullOrEmpty(text)) return "";
            string s = ChordBracketRx.Replace(text, "");
            s = RubyRx.Replace(s, "$1");
            return s.Trim();
        }

        public static List<LyricToken> Tokenize(string line)
        {
            var tokens = new List<LyricToken>();
            if (string.IsNullOrEmpty(line)) return tokens;
            string s = ChordBracketRx.Replace(line, " ").Trim();
            if (s.Length == 0) return tokens;

            // Walk string handling ruby annotations like 突然(とつぜん) first
            int pos = 0;
            bool needSpace = false;
            while (pos < s.Length)
            {
                if (char.IsWhiteSpace(s[pos])) { needSpace = true; pos++; continue; }

                // Check for Ruby pattern starting at pos (Kanji/Cjk + (Kana))
                if (IsCjk(s[pos]))
                {
                    int kEnd = pos;
                    while (kEnd < s.Length && IsCjk(s[kEnd])) kEnd++;
                    if (kEnd < s.Length && (s[kEnd] == '(' || s[kEnd] == '（'))
                    {
                        char close = s[kEnd] == '(' ? ')' : '）';
                        int rEnd = s.IndexOf(close, kEnd + 1);
                        if (rEnd > kEnd + 1)
                        {
                            string ruby = s.Substring(kEnd + 1, rEnd - kEnd - 1).Trim();
                            if (IsMostlyKana(ruby))
                            {
                                string baseKanji = s.Substring(pos, kEnd - pos);
                                EmitRubyTokens(baseKanji, ruby, needSpace, tokens);
                                needSpace = false;
                                pos = rEnd + 1;
                                continue;
                            }
                        }
                    }
                    // Plain CJK characters: 1 char = 1 syllable
                    for (int k = pos; k < kEnd; k++)
                    {
                        tokens.Add(new LyricToken(s[k].ToString(), "", 1, needSpace && k == pos));
                    }
                    needSpace = false;
                    pos = kEnd;
                    continue;
                }

                // Japanese Hiragana / Katakana -> split by Mora
                if (IsKana(s[pos]))
                {
                    int kEnd = pos;
                    while (kEnd < s.Length && (IsKana(s[kEnd]) || s[kEnd] == 'ー')) kEnd++;
                    List<string> morae = SplitKanaMorae(s.Substring(pos, kEnd - pos));
                    for (int m = 0; m < morae.Count; m++)
                        tokens.Add(new LyricToken(morae[m], morae[m], 1, needSpace && m == 0));
                    needSpace = false;
                    pos = kEnd;
                    continue;
                }

                // Korean Hangul: 1 syllable block = 1 syllable
                if (IsHangul(s[pos]))
                {
                    tokens.Add(new LyricToken(s[pos].ToString(), "", 1, needSpace));
                    needSpace = false;
                    pos++;
                    continue;
                }

                // Latin / English word -> split into vowel-nucleus syllables
                if (IsLatinLetter(s[pos]))
                {
                    int wEnd = pos;
                    while (wEnd < s.Length && (IsLatinLetter(s[wEnd]) || s[wEnd] == '\'' || s[wEnd] == '’')) wEnd++;
                    string word = s.Substring(pos, wEnd - pos);
                    List<string> sylls = SplitEnglishSyllables(word);
                    for (int j = 0; j < sylls.Count; j++)
                        tokens.Add(new LyricToken(sylls[j], sylls[j], 1, needSpace && j == 0));
                    needSpace = false;
                    pos = wEnd;
                    continue;
                }

                // Digits (keep contiguous numbers as 1 token)
                if (char.IsDigit(s[pos]))
                {
                    int dEnd = pos;
                    while (dEnd < s.Length && char.IsDigit(s[dEnd])) dEnd++;
                    tokens.Add(new LyricToken(s.Substring(pos, dEnd - pos), "", 1, needSpace));
                    needSpace = false;
                    pos = dEnd;
                    continue;
                }

                // Skip punctuation
                pos++;
            }
            return tokens;
        }

        static void EmitRubyTokens(string baseKanji, string ruby, bool spaceBefore, List<LyricToken> output)
        {
            List<string> morae = SplitKanaMorae(ruby);
            if (morae.Count == 0)
            {
                for (int i = 0; i < baseKanji.Length; i++)
                    output.Add(new LyricToken(baseKanji[i].ToString(), "", 1, spaceBefore && i == 0));
                return;
            }
            if (baseKanji.Length == 1)
            {
                output.Add(new LyricToken(baseKanji, ruby, morae.Count, spaceBefore));
                return;
            }
            // Distribute morae evenly across kanji characters so timeline displays crisp kanji with exact mora weights
            int n = baseKanji.Length;
            for (int i = 0; i < n; i++)
            {
                int m0 = i * morae.Count / n;
                int m1 = (i + 1) * morae.Count / n;
                if (m1 <= m0 && m0 < morae.Count) m1 = m0 + 1;
                var sb = new StringBuilder();
                for (int m = m0; m < m1 && m < morae.Count; m++) sb.Append(morae[m]);
                string partReading = sb.ToString();
                output.Add(new LyricToken(baseKanji[i].ToString(), partReading, Math.Max(1, m1 - m0), spaceBefore && i == 0));
            }
        }

        public static List<string> SplitKanaMorae(string kana)
        {
            var list = new List<string>();
            if (string.IsNullOrEmpty(kana)) return list;
            for (int i = 0; i < kana.Length; i++)
            {
                char c = kana[i];
                if (char.IsWhiteSpace(c) || c == '・') continue;
                if ((IsSmallKana(c) || c == 'ー') && list.Count > 0)
                {
                    list[list.Count - 1] = list[list.Count - 1] + c;
                }
                else
                {
                    list.Add(c.ToString());
                }
            }
            return list;
        }

        static bool IsSmallKana(char c)
        {
            return c == 'ゃ' || c == 'ゅ' || c == 'ょ' || c == 'ぁ' || c == 'ぃ' || c == 'ぅ' || c == 'ぇ' || c == 'ぉ' || c == 'ゎ' ||
                   c == 'ャ' || c == 'ュ' || c == 'ョ' || c == 'ァ' || c == 'ィ' || c == 'ゥ' || c == 'ェ' || c == 'ォ' || c == 'ヮ';
        }

        static bool IsMostlyKana(string s)
        {
            int k = 0, tot = 0;
            for (int i = 0; i < s.Length; i++)
            {
                if (char.IsWhiteSpace(s[i]) || s[i] == '・') continue;
                tot++;
                if (IsKana(s[i]) || s[i] == 'ー') k++;
            }
            return tot > 0 && k * 2 >= tot;
        }

        public static List<string> SplitEnglishSyllables(string word)
        {
            var res = new List<string>();
            if (string.IsNullOrEmpty(word)) return res;
            if (word.Length <= 4) { res.Add(word); return res; }

            // Find vowel groups (excluding silent trailing 'e' when preceded by a consonant)
            string low = word.ToLowerInvariant();
            var nuclei = new List<KeyValuePair<int, int>>(); // (start, endExclusive)
            int i = 0;
            while (i < low.Length)
            {
                if (IsVowel(low[i], i > 0))
                {
                    int st = i;
                    while (i < low.Length && IsVowel(low[i], i > 0)) i++;
                    nuclei.Add(new KeyValuePair<int, int>(st, i));
                }
                else i++;
            }

            // Drop silent final 'e' (unless "-le" like "lit-tle" or only 1 nucleus)
            if (nuclei.Count > 1)
            {
                var last = nuclei[nuclei.Count - 1];
                if (last.Key == low.Length - 1 && low[last.Key] == 'e')
                {
                    bool syllabicLe = low.Length >= 3 && low[low.Length - 2] == 'l' && !IsVowel(low[low.Length - 3], true);
                    if (!syllabicLe) nuclei.RemoveAt(nuclei.Count - 1);
                }
            }
            // Drop silent 'e' in "-es"/"-ed" (except after t/d for -ed, or s/z/x/ch/sh for -es)
            if (nuclei.Count > 1 && low.EndsWith("ed") && low.Length >= 4)
            {
                var last = nuclei[nuclei.Count - 1];
                char prev = low[low.Length - 3];
                if (last.Key == low.Length - 2 && last.Value == low.Length - 1 && prev != 't' && prev != 'd')
                    nuclei.RemoveAt(nuclei.Count - 1);
            }

            if (nuclei.Count <= 1) { res.Add(word); return res; }

            int cur = 0;
            for (int n = 0; n < nuclei.Count - 1; n++)
            {
                int cStart = nuclei[n].Value;
                int cEnd = nuclei[n + 1].Key;
                int cLen = cEnd - cStart;
                int split;
                if (cLen <= 1) split = cStart; // V-CV (e.g. a-no-ther)
                else split = cStart + (cLen / 2); // VC-CV (e.g. plas-tic, morn-ing)
                if (split > cur && split < word.Length)
                {
                    res.Add(word.Substring(cur, split - cur));
                    cur = split;
                }
            }
            if (cur < word.Length) res.Add(word.Substring(cur));
            return res;
        }

        static bool IsVowel(char c, bool allowY)
        {
            return c == 'a' || c == 'e' || c == 'i' || c == 'o' || c == 'u' || (allowY && c == 'y');
        }

        public static bool IsCjk(char c)
        {
            return (c >= 0x4E00 && c <= 0x9FFF) || (c >= 0x3400 && c <= 0x4DBF) || (c >= 0xF900 && c <= 0xFAFF);
        }
        public static bool IsKana(char c)
        {
            return (c >= 0x3040 && c <= 0x309F) || (c >= 0x30A0 && c <= 0x30FF);
        }
        public static bool IsHangul(char c)
        {
            return c >= 0xAC00 && c <= 0xD7AF;
        }
        public static bool IsLatinLetter(char c)
        {
            return (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z');
        }
    }

    internal sealed class LyricTrack
    {
        static readonly Regex TimeTag = new Regex(@"\[(\d{1,3}):(\d{2})(?:[\.:](\d{1,3}))?\]", RegexOptions.Compiled);
        static readonly Regex InlineWordTag = new Regex(@"<(\d{1,3}):(\d{2})(?:[\.:](\d{1,3}))?>", RegexOptions.Compiled);
        static readonly Regex OffsetTag = new Regex(@"\[offset:\s*([+-]?\d+)\s*\]", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        static readonly Regex AssDialogueRx = new Regex(@"^Dialogue:\s*\d+,(\d+):(\d{2}):(\d{2})\.(\d{2}),(\d+):(\d{2}):(\d{2})\.(\d{2}),[^,]*,[^,]*,\d+,\d+,\d+,[^,]*,(.*)$", RegexOptions.Compiled);
        static readonly Regex AssKTagRx = new Regex(@"\{\\[^}]*?[kK][fo]?(\d+)[^}]*\}", RegexOptions.Compiled);
        static readonly Regex AssAnyTagRx = new Regex(@"\{[^}]*\}", RegexOptions.Compiled);
        static readonly Regex SectionLineRx = new Regex(@"^\s*[\[\(【](?:intro|verse|chorus|bridge|outro|solo|ending|interlude|pre-chorus|前奏|主歌|副歌|间奏|尾奏)[^\]\)】]*[\]\)】]\s*$", RegexOptions.Compiled | RegexOptions.IgnoreCase);

        public readonly List<LyricLine> Lines = new List<LyricLine>();
        public readonly List<LyricSyllable> Syllables = new List<LyricSyllable>();
        public readonly string SourcePath;
        public readonly LyricAlignmentKind AlignmentKind;

        public bool HasSyllables { get { return Syllables.Count > 0; } }
        public bool HasTimedLines
        {
            get
            {
                for (int i = 0; i < Lines.Count; i++) if (Lines[i].HasTimestamp) return true;
                return false;
            }
        }

        public LyricTrack(string sourcePath, List<LyricLine> lines,
            List<LyricSyllable> syllables = null, LyricAlignmentKind kind = LyricAlignmentKind.None)
        {
            SourcePath = sourcePath;
            AlignmentKind = kind;
            if (lines != null) Lines.AddRange(lines);
            if (syllables != null)
            {
                Syllables.AddRange(syllables);
            }
            else
            {
                for (int i = 0; i < Lines.Count; i++)
                    if (Lines[i].Syllables.Count > 0) Syllables.AddRange(Lines[i].Syllables);
            }
            Syllables.Sort(delegate(LyricSyllable a, LyricSyllable b) { return a.Start.CompareTo(b.Start); });
        }

        public static LyricTrack Load(string path)
        {
            byte[] raw = File.ReadAllBytes(path);
            string text = DecodeText(raw);
            return Parse(text, path);
        }

        public static LyricTrack TryLoadSibling(string audioPath)
        {
            if (string.IsNullOrEmpty(audioPath)) return null;
            string[] exts = { ".lrc", ".ass", ".ssa" };
            foreach (string ext in exts)
            {
                try
                {
                    string candidate = Path.ChangeExtension(audioPath, ext);
                    if (File.Exists(candidate)) return Load(candidate);
                }
                catch { }
            }
            return null;
        }

        static string DecodeText(byte[] raw)
        {
            if (raw.Length >= 3 && raw[0] == 0xEF && raw[1] == 0xBB && raw[2] == 0xBF)
                return Encoding.UTF8.GetString(raw, 3, raw.Length - 3);
            if (raw.Length >= 2 && raw[0] == 0xFF && raw[1] == 0xFE)
                return Encoding.Unicode.GetString(raw, 2, raw.Length - 2);
            if (raw.Length >= 2 && raw[0] == 0xFE && raw[1] == 0xFF)
                return Encoding.BigEndianUnicode.GetString(raw, 2, raw.Length - 2);
            try
            {
                var strictUtf8 = new UTF8Encoding(false, true);
                return strictUtf8.GetString(raw);
            }
            catch (DecoderFallbackException)
            {
                try { return Encoding.GetEncoding(936).GetString(raw); }
                catch { return Encoding.Default.GetString(raw); }
            }
        }

        static double ParseTagTime(string minS, string secS, string fracS, double offsetSeconds)
        {
            int min = int.Parse(minS, CultureInfo.InvariantCulture);
            int sec = int.Parse(secS, CultureInfo.InvariantCulture);
            double frac = 0;
            if (!string.IsNullOrEmpty(fracS))
            {
                int val = int.Parse(fracS, CultureInfo.InvariantCulture);
                frac = fracS.Length == 1 ? val / 10.0 : fracS.Length == 2 ? val / 100.0 : val / 1000.0;
            }
            return Math.Max(0, min * 60.0 + sec + frac - offsetSeconds);
        }

        public static LyricTrack Parse(string content, string sourcePath = null)
        {
            string body = content ?? "";
            // 1. Check for ASS/SSA Karaoke format
            if (body.IndexOf("Dialogue:", StringComparison.Ordinal) >= 0)
            {
                LyricTrack ass = TryParseAss(body, sourcePath);
                if (ass != null && ass.Lines.Count > 0) return ass;
            }

            // 2. Check for LRC / Enhanced LRC format
            var result = new List<LyricLine>();
            var allSylls = new List<LyricSyllable>();
            double offsetSeconds = 0;
            bool hasEnhanced = false;

            using (var sr = new StringReader(body))
            {
                string line;
                while ((line = sr.ReadLine()) != null)
                {
                    Match om = OffsetTag.Match(line);
                    if (om.Success)
                    {
                        int ms;
                        if (int.TryParse(om.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out ms))
                            offsetSeconds = ms / 1000.0;
                    }
                    MatchCollection matches = TimeTag.Matches(line);
                    if (matches.Count == 0) continue;
                    string rawText = TimeTag.Replace(line, "").Trim();
                    MatchCollection inlineTags = InlineWordTag.Matches(rawText);

                    foreach (Match m in matches)
                    {
                        double t = ParseTagTime(m.Groups[1].Value, m.Groups[2].Value, m.Groups[3].Success ? m.Groups[3].Value : null, offsetSeconds);
                        if (inlineTags.Count > 0 && matches.Count == 1)
                        {
                            hasEnhanced = true;
                            var lineSylls = ParseEnhancedLine(rawText, t, offsetSeconds, result.Count);
                            string cleanText = InlineWordTag.Replace(rawText, "").Trim();
                            result.Add(new LyricLine(t, cleanText, lineSylls.Count > 0 ? lineSylls[lineSylls.Count - 1].End : 0, lineSylls));
                            allSylls.AddRange(lineSylls);
                        }
                        else
                        {
                            string cleanText = InlineWordTag.Replace(rawText, "").Trim();
                            result.Add(new LyricLine(t, cleanText));
                        }
                    }
                }
            }

            if (result.Count > 0)
            {
                result.Sort(delegate(LyricLine a, LyricLine b) { return a.Time.CompareTo(b.Time); });
                // Re-index syllables after line sort and cap trailing durations cleanly
                if (hasEnhanced)
                {
                    allSylls.Clear();
                    for (int i = 0; i < result.Count; i++)
                    {
                        double nextLineTime = (i + 1 < result.Count) ? result[i + 1].Time : double.MaxValue;
                        var ls = result[i].Syllables;
                        for (int k = 0; k < ls.Count; k++)
                        {
                            LyricSyllable sy = ls[k];
                            double end = sy.End;
                            if (end <= sy.Start + 0.02)
                            {
                                double nextS = (k + 1 < ls.Count) ? ls[k + 1].Start : Math.Min(nextLineTime, sy.Start + 0.45);
                                end = Math.Max(sy.Start + 0.08, Math.Min(nextS, sy.Start + 1.5));
                            }
                            var fixedSy = new LyricSyllable(sy.Start, end, sy.Text, sy.Reading, sy.PitchMidi, sy.Melisma, 1.0f, i);
                            ls[k] = fixedSy;
                            allSylls.Add(fixedSy);
                        }
                    }
                    return new LyricTrack(sourcePath, result, allSylls, LyricAlignmentKind.ExactFormat);
                }
                return new LyricTrack(sourcePath, result, null, LyricAlignmentKind.None);
            }

            // 3. Plain text / ChordPro untimed lyrics fallback (ready for AI Forced Alignment!)
            var plainLines = new List<LyricLine>();
            using (var sr = new StringReader(body))
            {
                string ln;
                while ((ln = sr.ReadLine()) != null)
                {
                    string trimmed = ln.Trim();
                    if (trimmed.Length == 0 || trimmed.StartsWith("#") || SectionLineRx.IsMatch(trimmed)) continue;
                    string cleaned = LyricTokenizer.StripRubyAndChords(trimmed);
                    // Preserve ruby text inside Line.Text so aligner can use ruby readings, while checking real lyrics exist
                    string noChords = Regex.Replace(trimmed, @"\[[A-G][#♯b♭]?(?:maj7|min7|m7|maj|min|m|dim|aug|sus4|sus2|sus|add9|7b9|7#9|7|6|9|11|13|5|M7|M)?(?:/[A-G][#♯b♭]?)?\]", " ").Trim();
                    noChords = Regex.Replace(noChords, @"\s+", " ");
                    if (cleaned.Length == 0 || LyricTokenizer.Tokenize(noChords).Count == 0) continue;
                    plainLines.Add(new LyricLine(-1.0, noChords));
                }
            }
            return new LyricTrack(sourcePath, plainLines, null, LyricAlignmentKind.None);
        }

        static List<LyricSyllable> ParseEnhancedLine(string rawText, double lineStart, double offsetSeconds, int lineIdx)
        {
            var sylls = new List<LyricSyllable>();
            var matches = InlineWordTag.Matches(rawText);
            // Text before first <mm:ss.xx> tag (if any) starts at lineStart
            if (matches.Count > 0 && matches[0].Index > 0)
            {
                string pre = rawText.Substring(0, matches[0].Index).Trim();
                double firstTagT = ParseTagTime(matches[0].Groups[1].Value, matches[0].Groups[2].Value,
                    matches[0].Groups[3].Success ? matches[0].Groups[3].Value : null, offsetSeconds);
                if (pre.Length > 0)
                    sylls.Add(new LyricSyllable(lineStart, Math.Max(lineStart + 0.06, firstTagT), pre, "", float.NaN, false, 1.0f, lineIdx));
            }
            for (int i = 0; i < matches.Count; i++)
            {
                Match cur = matches[i];
                double t0 = ParseTagTime(cur.Groups[1].Value, cur.Groups[2].Value,
                    cur.Groups[3].Success ? cur.Groups[3].Value : null, offsetSeconds);
                int textStart = cur.Index + cur.Length;
                int textEnd = (i + 1 < matches.Count) ? matches[i + 1].Index : rawText.Length;
                string seg = rawText.Substring(textStart, textEnd - textStart).Trim();
                if (seg.Length == 0) continue;
                double t1 = (i + 1 < matches.Count)
                    ? ParseTagTime(matches[i + 1].Groups[1].Value, matches[i + 1].Groups[2].Value,
                        matches[i + 1].Groups[3].Success ? matches[i + 1].Groups[3].Value : null, offsetSeconds)
                    : 0;
                sylls.Add(new LyricSyllable(t0, t1 > t0 ? t1 : t0, seg, "", float.NaN, false, 1.0f, lineIdx));
            }
            return sylls;
        }

        static LyricTrack TryParseAss(string content, string sourcePath)
        {
            var lines = new List<LyricLine>();
            var allSylls = new List<LyricSyllable>();
            bool hasK = false;
            using (var sr = new StringReader(content))
            {
                string ln;
                while ((ln = sr.ReadLine()) != null)
                {
                    Match m = AssDialogueRx.Match(ln);
                    if (!m.Success) continue;
                    double start = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) * 3600.0 +
                                   int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture) * 60.0 +
                                   int.Parse(m.Groups[3].Value, CultureInfo.InvariantCulture) +
                                   int.Parse(m.Groups[4].Value, CultureInfo.InvariantCulture) / 100.0;
                    double end = int.Parse(m.Groups[5].Value, CultureInfo.InvariantCulture) * 3600.0 +
                                 int.Parse(m.Groups[6].Value, CultureInfo.InvariantCulture) * 60.0 +
                                 int.Parse(m.Groups[7].Value, CultureInfo.InvariantCulture) +
                                 int.Parse(m.Groups[8].Value, CultureInfo.InvariantCulture) / 100.0;
                    string payload = m.Groups[9].Value.Replace(@"\N", " ").Replace(@"\n", " ");
                    string cleanLine = AssAnyTagRx.Replace(payload, "").Trim();
                    if (cleanLine.Length == 0) continue;

                    var kMatches = AssKTagRx.Matches(payload);
                    var lineSylls = new List<LyricSyllable>();
                    if (kMatches.Count > 0)
                    {
                        hasK = true;
                        double cursor = start;
                        for (int i = 0; i < kMatches.Count; i++)
                        {
                            int cs = int.Parse(kMatches[i].Groups[1].Value, CultureInfo.InvariantCulture);
                            double dur = cs / 100.0;
                            int segStart = kMatches[i].Index + kMatches[i].Length;
                            int segEnd = (i + 1 < kMatches.Count) ? kMatches[i + 1].Index : payload.Length;
                            string piece = AssAnyTagRx.Replace(payload.Substring(segStart, segEnd - segStart), "").Trim();
                            if (piece.Length > 0 && dur > 0.005)
                            {
                                lineSylls.Add(new LyricSyllable(cursor, cursor + dur, piece, "", float.NaN, false, 1.0f, lines.Count));
                            }
                            cursor += dur;
                        }
                    }
                    lines.Add(new LyricLine(start, cleanLine, end, lineSylls));
                    allSylls.AddRange(lineSylls);
                }
            }
            if (lines.Count == 0) return null;
            lines.Sort(delegate(LyricLine a, LyricLine b) { return a.Time.CompareTo(b.Time); });
            return new LyricTrack(sourcePath, lines, hasK ? allSylls : null, hasK ? LyricAlignmentKind.ExactFormat : LyricAlignmentKind.None);
        }

        public int FirstVisibleSyllable(double leftSeconds)
        {
            int lo = 0, hi = Syllables.Count;
            while (lo < hi)
            {
                int mid = lo + (hi - lo) / 2;
                if (Syllables[mid].End < leftSeconds) lo = mid + 1;
                else hi = mid;
            }
            return lo;
        }

        public int FindSyllableIndexAt(double seconds, double tolerance = 0.08)
        {
            if (Syllables.Count == 0) return -1;
            int idx = FirstVisibleSyllable(Math.Max(0, seconds - tolerance));
            int best = -1; double bestDist = double.MaxValue;
            for (int i = idx; i < Syllables.Count; i++)
            {
                LyricSyllable sy = Syllables[i];
                if (sy.Start > seconds + tolerance) break;
                if (seconds >= sy.Start && seconds <= sy.End) return i;
                double d = seconds < sy.Start ? (sy.Start - seconds) : (seconds - sy.End);
                if (d < bestDist) { bestDist = d; best = i; }
            }
            return bestDist <= tolerance ? best : -1;
        }

        public void GetAt(double seconds, out string current, out string next)
        {
            int curIdx;
            GetAt(seconds, out current, out next, out curIdx);
        }

        public void GetAt(double seconds, out string current, out string next, out int currentLineIndex)
        {
            current = "";
            next = "";
            currentLineIndex = -1;
            if (Lines.Count == 0 || !HasTimedLines) return;
            int lo = 0, hi = Lines.Count - 1, idx = -1;
            while (lo <= hi)
            {
                int mid = lo + (hi - lo) / 2;
                if (Lines[mid].Time <= seconds + 0.05) { idx = mid; lo = mid + 1; }
                else hi = mid - 1;
            }
            if (idx >= 0)
            {
                currentLineIndex = idx;
                current = LyricTokenizer.StripRubyAndChords(Lines[idx].Text);
                for (int i = idx + 1; i < Lines.Count; i++)
                {
                    string t = LyricTokenizer.StripRubyAndChords(Lines[i].Text);
                    if (!string.IsNullOrEmpty(t)) { next = t; break; }
                }
            }
            else
            {
                for (int i = 0; i < Lines.Count; i++)
                {
                    string t = LyricTokenizer.StripRubyAndChords(Lines[i].Text);
                    if (!string.IsNullOrEmpty(t)) { next = t; break; }
                }
            }
        }

        public LyricTrack WithAttachedPitches(PitchMap map)
        {
            if (map == null || Syllables.Count == 0) return this;
            var newLines = new List<LyricLine>(Lines.Count);
            for (int i = 0; i < Lines.Count; i++)
                newLines.Add(new LyricLine(Lines[i].Time, Lines[i].Text, Lines[i].EndTime));

            var newSylls = new List<LyricSyllable>(Syllables.Count);
            for (int i = 0; i < Syllables.Count; i++)
            {
                LyricSyllable s = Syllables[i];
                float median = ComputeMedianPitch(map, s.Start, s.End);
                bool melisma = s.Melisma || CountOverlappingNotes(map, s.Start, s.End) >= 2;
                var updated = new LyricSyllable(s.Start, s.End, s.Text, s.Reading, median, melisma, s.Confidence, s.LineIndex);
                newSylls.Add(updated);
                if (updated.LineIndex >= 0 && updated.LineIndex < newLines.Count)
                    newLines[updated.LineIndex].Syllables.Add(updated);
            }
            return new LyricTrack(SourcePath, newLines, newSylls, AlignmentKind);
        }

        public LyricTrack WithTimeOffset(double deltaSeconds, PitchMap map = null)
        {
            if (Math.Abs(deltaSeconds) < 1e-6) return this;
            var newLines = new List<LyricLine>(Lines.Count);
            for (int i = 0; i < Lines.Count; i++)
            {
                LyricLine ln = Lines[i];
                double t0 = ln.HasTimestamp ? Math.Max(0, ln.Time + deltaSeconds) : ln.Time;
                double t1 = ln.EndTime > 0 ? Math.Max(t0, ln.EndTime + deltaSeconds) : 0;
                newLines.Add(new LyricLine(t0, ln.Text, t1));
            }
            var newSylls = new List<LyricSyllable>(Syllables.Count);
            for (int i = 0; i < Syllables.Count; i++)
            {
                LyricSyllable s = Syllables[i];
                double ns = Math.Max(0, s.Start + deltaSeconds);
                double ne = Math.Max(ns + 0.04, s.End + deltaSeconds);
                float pitch = map != null ? ComputeMedianPitch(map, ns, ne) : s.PitchMidi;
                var us = new LyricSyllable(ns, ne, s.Text, s.Reading, pitch, s.Melisma, s.Confidence, s.LineIndex);
                newSylls.Add(us);
                if (us.LineIndex >= 0 && us.LineIndex < newLines.Count)
                    newLines[us.LineIndex].Syllables.Add(us);
            }
            return new LyricTrack(SourcePath, newLines, newSylls, AlignmentKind);
        }

        public LyricTrack WithEditedSyllable(int index, double newStart, double newEnd, string newText, PitchMap map = null)
        {
            if (index < 0 || index >= Syllables.Count) return this;
            var newLines = new List<LyricLine>(Lines.Count);
            for (int i = 0; i < Lines.Count; i++)
                newLines.Add(new LyricLine(Lines[i].Time, Lines[i].Text, Lines[i].EndTime));

            var newSylls = new List<LyricSyllable>(Syllables.Count);
            for (int i = 0; i < Syllables.Count; i++)
            {
                LyricSyllable s = Syllables[i];
                if (i == index)
                {
                    double ns = Math.Max(0, newStart);
                    double ne = Math.Max(ns + 0.05, newEnd);
                    float pitch = map != null ? ComputeMedianPitch(map, ns, ne) : s.PitchMidi;
                    s = new LyricSyllable(ns, ne, string.IsNullOrEmpty(newText) ? s.Text : newText, s.Reading, pitch, s.Melisma, 1.0f, s.LineIndex);
                }
                newSylls.Add(s);
                if (s.LineIndex >= 0 && s.LineIndex < newLines.Count)
                    newLines[s.LineIndex].Syllables.Add(s);
            }
            return new LyricTrack(SourcePath, newLines, newSylls, AlignmentKind);
        }

        internal static float ComputeMedianPitch(PitchMap map, double start, double end)
        {
            if (map == null || map.Pitches.Length == 0) return float.NaN;
            int i0 = Math.Max(0, (int)Math.Floor(start / PitchMap.Step));
            int i1 = Math.Min(map.Pitches.Length - 1, (int)Math.Ceiling(end / PitchMap.Step));
            var vals = new List<float>();
            for (int i = i0; i <= i1; i++)
                if (!float.IsNaN(map.Pitches[i])) vals.Add(map.Pitches[i]);
            if (vals.Count == 0)
            {
                // Fallback to nearest voiced frame within ±80ms
                double mid = (start + end) * 0.5;
                MelodyNote near = map.FindNoteAt(mid, 0.08);
                return near != null ? (float)near.Midi : float.NaN;
            }
            vals.Sort();
            return vals[vals.Count / 2];
        }

        static int CountOverlappingNotes(PitchMap map, double start, double end)
        {
            if (map == null || map.Notes.Count == 0) return 0;
            int count = 0;
            for (int i = map.FirstVisibleNote(start); i < map.Notes.Count; i++)
            {
                MelodyNote n = map.Notes[i];
                if (n.Start >= end - 0.03) break;
                if (Math.Min(end, n.End) - Math.Max(start, n.Start) >= 0.04) count++;
            }
            return count;
        }

        public void SaveCache(string path)
        {
            using (var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None))
            using (var bw = new BinaryWriter(fs, Encoding.UTF8))
            {
                bw.Write(0x594C5456); // "VTLY"
                bw.Write(1);
                bw.Write(SourcePath ?? "");
                bw.Write((int)AlignmentKind);
                bw.Write(Lines.Count);
                for (int i = 0; i < Lines.Count; i++)
                {
                    bw.Write(Lines[i].Time);
                    bw.Write(Lines[i].EndTime);
                    bw.Write(Lines[i].Text ?? "");
                }
                bw.Write(Syllables.Count);
                for (int i = 0; i < Syllables.Count; i++)
                {
                    LyricSyllable s = Syllables[i];
                    bw.Write(s.Start);
                    bw.Write(s.End);
                    bw.Write(s.Text ?? "");
                    bw.Write(s.Reading ?? "");
                    bw.Write(s.PitchMidi);
                    bw.Write(s.Melisma);
                    bw.Write(s.Confidence);
                    bw.Write(s.LineIndex);
                }
            }
        }

        public static LyricTrack LoadCache(string path)
        {
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            using (var br = new BinaryReader(fs, Encoding.UTF8))
            {
                if (br.ReadInt32() != 0x594C5456) throw new InvalidDataException("Invalid lyrics cache header.");
                if (br.ReadInt32() != 1) throw new InvalidDataException("Unsupported lyrics cache version.");
                string src = br.ReadString();
                var kind = (LyricAlignmentKind)br.ReadInt32();
                int lCount = br.ReadInt32();
                if (lCount < 0 || lCount > 50000) throw new InvalidDataException("Invalid lyric line count.");
                var lines = new List<LyricLine>(lCount);
                for (int i = 0; i < lCount; i++)
                {
                    double t = br.ReadDouble(), et = br.ReadDouble();
                    string txt = br.ReadString();
                    lines.Add(new LyricLine(t, txt, et));
                }
                int sCount = br.ReadInt32();
                if (sCount < 0 || sCount > 200000) throw new InvalidDataException("Invalid lyric syllable count.");
                var sylls = new List<LyricSyllable>(sCount);
                for (int i = 0; i < sCount; i++)
                {
                    double st = br.ReadDouble(), en = br.ReadDouble();
                    string txt = br.ReadString(), rd = br.ReadString();
                    float pm = br.ReadSingle();
                    bool mel = br.ReadBoolean();
                    float conf = br.ReadSingle();
                    int lIdx = br.ReadInt32();
                    var sy = new LyricSyllable(st, en, txt, rd, pm, mel, conf, lIdx);
                    sylls.Add(sy);
                    if (lIdx >= 0 && lIdx < lines.Count) lines[lIdx].Syllables.Add(sy);
                }
                return new LyricTrack(src, lines, sylls, kind);
            }
        }
    }
}
