using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;

namespace VocalTrace
{
    internal static class LyricAligner
    {
        // ==================== SCHEME A: ACOUSTIC + PITCH-NOTE DP ALIGNER ====================

        /// <summary>
        /// Zero-model fast syllable aligner (< 50 ms) using separated voice.wav acoustic onset flux
        /// and PitchMap voiced note boundaries + monotonic DP.
        /// </summary>
        public static LyricTrack AlignAcousticDP(LyricTrack input, string voiceWavPath, PitchMap pitchMap,
            CancellationToken cancel, Action<double> progress = null)
        {
            if (input == null || input.Lines.Count == 0) return input;
            double duration = pitchMap != null ? pitchMap.Duration : 0;
            float[] pcm = null;
            if (!string.IsNullOrEmpty(voiceWavPath) && System.IO.File.Exists(voiceWavPath))
            {
                try { pcm = SenseVoiceSession.LoadAudio16kInt16Scale(voiceWavPath); }
                catch { pcm = null; }
            }
            if (duration <= 0 && pcm != null) duration = pcm.Length / (double)SenseVoiceSession.SampleRate;
            if (duration <= 0) duration = 60.0;

            float[] onsetEnv = ComputeVocalOnsetEnvelope(pcm, duration);
            int lineCount = input.Lines.Count;
            bool hasTimed = input.HasTimedLines;

            // Compute line windows [winStart, winEnd]
            double[] winStarts = new double[lineCount];
            double[] winEnds = new double[lineCount];
            var lineTokens = new List<LyricToken>[lineCount];
            int totalMora = 0;
            for (int i = 0; i < lineCount; i++)
            {
                lineTokens[i] = LyricTokenizer.Tokenize(input.Lines[i].Text);
                for (int k = 0; k < lineTokens[i].Count; k++) totalMora += lineTokens[i][k].MoraWeight;
            }

            if (hasTimed)
            {
                for (int i = 0; i < lineCount; i++)
                {
                    double s = input.Lines[i].HasTimestamp ? input.Lines[i].Time : (i > 0 ? winEnds[i - 1] : 0);
                    double nextT = duration;
                    for (int j = i + 1; j < lineCount; j++)
                        if (input.Lines[j].HasTimestamp && input.Lines[j].Time > s + 0.1) { nextT = input.Lines[j].Time; break; }
                    double e = input.Lines[i].EndTime > s + 0.1 ? Math.Min(nextT, input.Lines[i].EndTime) : Math.Min(nextT, s + 14.0);
                    winStarts[i] = Math.Max(0, Math.Min(duration, s));
                    winEnds[i] = Math.Max(winStarts[i] + 0.2, Math.Min(duration, e));
                }
            }
            else
            {
                // Untimed lyrics: span from first voiced note to last voiced note proportionally by mora count
                double songStart = 0, songEnd = duration;
                if (pitchMap != null && pitchMap.Notes.Count > 0)
                {
                    songStart = pitchMap.Notes[0].Start;
                    songEnd = pitchMap.Notes[pitchMap.Notes.Count - 1].End;
                }
                double cursor = songStart;
                int denom = Math.Max(1, totalMora);
                for (int i = 0; i < lineCount; i++)
                {
                    int lm = 0;
                    for (int k = 0; k < lineTokens[i].Count; k++) lm += lineTokens[i][k].MoraWeight;
                    double share = (songEnd - songStart) * Math.Max(1, lm) / denom;
                    winStarts[i] = cursor;
                    winEnds[i] = Math.Min(duration, cursor + share);
                    cursor = winEnds[i];
                }
            }

            var outLines = new List<LyricLine>(lineCount);
            var allSylls = new List<LyricSyllable>();

            for (int i = 0; i < lineCount; i++)
            {
                cancel.ThrowIfCancellationRequested();
                var tokens = lineTokens[i];
                var sylls = AlignSingleLineAcoustic(tokens, winStarts[i], winEnds[i], pitchMap, onsetEnv, i);
                double lStart = sylls.Count > 0 ? sylls[0].Start : winStarts[i];
                double lEnd = sylls.Count > 0 ? sylls[sylls.Count - 1].End : winEnds[i];
                outLines.Add(new LyricLine(hasTimed && input.Lines[i].HasTimestamp ? input.Lines[i].Time : lStart,
                    input.Lines[i].Text, lEnd, sylls));
                allSylls.AddRange(sylls);
                if (progress != null) progress((i + 1.0) / lineCount);
            }

            return new LyricTrack(input.SourcePath, outLines, allSylls, LyricAlignmentKind.AcousticDP);
        }

        static List<LyricSyllable> AlignSingleLineAcoustic(List<LyricToken> tokens, double winStart, double winEnd,
            PitchMap pitchMap, float[] onsetEnv, int lineIndex)
        {
            var result = new List<LyricSyllable>();
            int m = tokens.Count;
            if (m == 0 || winEnd <= winStart) return result;

            // Trim window to active vocal region if PitchMap shows voiced notes inside it
            double activeStart = winStart, activeEnd = winEnd;
            if (pitchMap != null && pitchMap.Notes.Count > 0)
            {
                double firstVoiced = double.MaxValue, lastVoiced = -1;
                for (int i = pitchMap.FirstVisibleNote(winStart); i < pitchMap.Notes.Count; i++)
                {
                    MelodyNote n = pitchMap.Notes[i];
                    if (n.Start >= winEnd - 0.05) break;
                    if (n.End <= winStart + 0.05) continue;
                    double ns = Math.Max(winStart, n.Start);
                    double ne = Math.Min(winEnd, n.End);
                    if (ns < firstVoiced) firstVoiced = ns;
                    if (ne > lastVoiced) lastVoiced = ne;
                }
                if (lastVoiced > firstVoiced + 0.15)
                {
                    activeStart = firstVoiced;
                    activeEnd = lastVoiced;
                }
            }

            // Build candidate onset timestamps on a 20ms grid inside [activeStart, activeEnd]
            const double gridStep = 0.02;
            int G = Math.Max(m + 1, (int)Math.Ceiling((activeEnd - activeStart) / gridStep) + 1);
            if (G > 750) G = 750;
            double dt = (activeEnd - activeStart) / Math.Max(1, G - 1);

            // Compute onset score per grid slot (higher = stronger syllable start candidate)
            var slotBonus = new float[G];
            var isVoiced = new bool[G];
            for (int g = 0; g < G; g++)
            {
                double t = activeStart + g * dt;
                if (pitchMap != null)
                {
                    isVoiced[g] = !float.IsNaN(pitchMap.At(t));
                    // Check if near a MelodyNote start
                    MelodyNote near = pitchMap.FindNoteAt(t, 0.035);
                    if (near != null && Math.Abs(near.Start - t) <= 0.035)
                        slotBonus[g] += 1.4f;
                }
                else isVoiced[g] = true;

                if (onsetEnv != null)
                {
                    int idx = (int)Math.Round(t / PitchMap.Step);
                    if (idx >= 0 && idx < onsetEnv.Length)
                        slotBonus[g] += onsetEnv[idx] * 1.1f;
                }
            }

            // Cumulative mora weights
            int totalWeight = 0;
            var cumWeight = new int[m + 1];
            for (int k = 0; k < m; k++) { totalWeight += tokens[k].MoraWeight; cumWeight[k + 1] = totalWeight; }

            // Dynamic Programming: dp[k, g] = best score placing token k's start at grid index g
            var dp = new float[m, G];
            var back = new int[m, G];
            const float NegInf = -1e18f;
            for (int k = 0; k < m; k++)
                for (int g = 0; g < G; g++) { dp[k, g] = NegInf; back[k, g] = -1; }

            // First token starts near activeStart
            int maxFirst = Math.Min(G - m, Math.Max(1, (int)(0.40 / dt)));
            for (int g = 0; g <= maxFirst; g++)
            {
                dp[0, g] = slotBonus[g] - g * 0.04f + (isVoiced[g] ? 0.3f : -0.4f);
            }

            double totalSpan = activeEnd - activeStart;
            for (int k = 1; k < m; k++)
            {
                double expectedPrevDur = totalSpan * tokens[k - 1].MoraWeight / Math.Max(1, totalWeight);
                double idealPos = totalSpan * cumWeight[k] / Math.Max(1, totalWeight);
                int minGap = Math.Max(1, (int)Math.Floor(Math.Min(0.06, expectedPrevDur * 0.25) / dt));
                int maxGap = Math.Max(minGap + 2, (int)Math.Ceiling(Math.Max(expectedPrevDur * 3.0, 0.85) / dt));

                for (int g = k; g <= G - (m - k); g++)
                {
                    float best = NegInf;
                    int bestPrev = -1;
                    int pLo = Math.Max(k - 1, g - maxGap);
                    int pHi = Math.Min(g - minGap, g - 1);
                    for (int p = pLo; p <= pHi; p++)
                    {
                        if (dp[k - 1, p] <= NegInf * 0.5f) continue;
                        double dur = (g - p) * dt;
                        double ratio = Math.Log(Math.Max(0.04, dur) / Math.Max(0.04, expectedPrevDur));
                        float durPenalty = (float)(ratio * ratio * 1.1);
                        float sc = dp[k - 1, p] - durPenalty;
                        if (sc > best) { best = sc; bestPrev = p; }
                    }
                    if (bestPrev >= 0)
                    {
                        double posErr = Math.Abs((g * dt) - idealPos) / Math.Max(0.5, totalSpan);
                        dp[k, g] = best + slotBonus[g] + (isVoiced[g] ? 0.25f : -0.35f) - (float)(posErr * 1.4);
                        back[k, g] = bestPrev;
                    }
                }
            }

            // Pick best end slot for last token
            int bestLastG = G - 1;
            float bestFinal = NegInf;
            double expLastDur = totalSpan * tokens[m - 1].MoraWeight / Math.Max(1, totalWeight);
            for (int g = m - 1; g < G; g++)
            {
                if (dp[m - 1, g] <= NegInf * 0.5f) continue;
                double tailDur = (G - 1 - g) * dt;
                double ratio = Math.Log(Math.Max(0.05, tailDur) / Math.Max(0.05, expLastDur));
                float sc = dp[m - 1, g] - (float)(ratio * ratio * 0.9);
                if (sc > bestFinal) { bestFinal = sc; bestLastG = g; }
            }

            // Traceback starts
            var starts = new double[m];
            if (bestFinal > NegInf * 0.5f)
            {
                int cur = bestLastG;
                for (int k = m - 1; k >= 0; k--)
                {
                    starts[k] = activeStart + cur * dt;
                    cur = k > 0 ? back[k, cur] : 0;
                    if (cur < 0) cur = Math.Max(0, k - 1);
                }
            }
            else
            {
                for (int k = 0; k < m; k++)
                    starts[k] = activeStart + totalSpan * cumWeight[k] / Math.Max(1, totalWeight);
            }

            for (int k = 0; k < m; k++)
            {
                double s = starts[k];
                double e = (k + 1 < m) ? starts[k + 1] : activeEnd;
                if (e < s + 0.04) e = s + 0.04;
                float pitch = LyricTrack.ComputeMedianPitch(pitchMap, s, e);
                bool melisma = CountNotesInRange(pitchMap, s, e) >= 2;
                result.Add(new LyricSyllable(s, e, tokens[k].Text, tokens[k].Reading, pitch, melisma, 0.70f, lineIndex));
            }
            return result;
        }

        // ==================== SCHEME B: SENSEVOICE NEURAL CTC FORCED ALIGNMENT ====================

        sealed class BpeUnit
        {
            public readonly int TokenId;
            public readonly int LineIndex;
            public readonly int SyllableIndex;
            public BpeUnit(int tokenId, int lineIdx, int syllIdx) { TokenId = tokenId; LineIndex = lineIdx; SyllableIndex = syllIdx; }
        }

        /// <summary>
        /// High-accuracy multilingual neural CTC Forced Alignment using bundled SenseVoiceSmall (int8 ONNX)
        /// + 10ms PitchMap & acoustic onset boundary snapping.
        /// Works for BOTH line-level LRC and completely untimed plain text / ChordPro lyrics!
        /// </summary>
        public static LyricTrack AlignNeuralCTC(LyricTrack input, string voiceWavPath, PitchMap pitchMap,
            string languageCode, CancellationToken cancel, Action<double> progress = null)
        {
            if (input == null || input.Lines.Count == 0) return input;
            if (!SenseVoiceSession.Available || string.IsNullOrEmpty(voiceWavPath) || !System.IO.File.Exists(voiceWavPath))
                return AlignAcousticDP(input, voiceWavPath, pitchMap, cancel, progress);

            float[] pcm = SenseVoiceSession.LoadAudio16kInt16Scale(voiceWavPath);
            double duration = pitchMap != null ? pitchMap.Duration : (pcm.Length / (double)SenseVoiceSession.SampleRate);
            float[] onsetEnv = ComputeVocalOnsetEnvelope(pcm, duration);

            using (var sv = new SenseVoiceSession())
            {
                // Detect language from lyrics unless explicitly specified
                var sampleText = new StringBuilder();
                for (int i = 0; i < input.Lines.Count && sampleText.Length < 400; i++)
                    sampleText.Append(input.Lines[i].Text).Append(' ');
                int langId = string.IsNullOrEmpty(languageCode) || languageCode == "auto"
                    ? sv.DetectLanguageId(sampleText.ToString())
                    : sv.LanguageIdFromCode(languageCode);
                bool isJa = langId == sv.LanguageIdFromCode("ja");

                // Tokenize all lines and encode into SenseVoice BPE token IDs
                int lineCount = input.Lines.Count;
                var lineTokens = new List<LyricToken>[lineCount];
                var allUnits = new List<BpeUnit>();
                var neededIds = new List<int>();
                var idToCol = new Dictionary<int, int>();
                idToCol[SenseVoiceSession.BlankId] = 0;
                int nextCol = 1;

                for (int i = 0; i < lineCount; i++)
                {
                    lineTokens[i] = LyricTokenizer.Tokenize(input.Lines[i].Text);
                    for (int k = 0; k < lineTokens[i].Count; k++)
                    {
                        List<int> ids = sv.EncodeLyricToken(lineTokens[i][k], isJa);
                        if (ids.Count == 0)
                        {
                            // Represent OOV token as wildcard (-1) so DP keeps sequence intact
                            allUnits.Add(new BpeUnit(-1, i, k));
                        }
                        else
                        {
                            for (int u = 0; u < ids.Count; u++)
                            {
                                int tid = ids[u];
                                allUnits.Add(new BpeUnit(tid, i, k));
                                if (tid > 0 && !idToCol.ContainsKey(tid))
                                {
                                    idToCol[tid] = nextCol++;
                                    neededIds.Add(tid);
                                }
                            }
                        }
                    }
                }

                if (allUnits.Count == 0)
                    return AlignAcousticDP(input, voiceWavPath, pitchMap, cancel, progress);

                // Extract compact CTC log-probabilities across the whole song in 20s core chunks
                int totalFrames;
                float[,] logProbs = sv.ExtractSongTokenLogProbs(pcm, langId, neededIds.ToArray(), cancel,
                    delegate(double p) { if (progress != null) progress(p * 0.85); }, out totalFrames);
                double frameSec = sv.FrameDurationSec;

                // Soft pitch-activity prior per LFR frame (keeps CTC out of silent instrumental solos!)
                var frameVoiced = new bool[totalFrames];
                if (pitchMap != null)
                {
                    for (int t = 0; t < totalFrames; t++)
                    {
                        double ts = t * frameSec;
                        bool v = false;
                        for (double dt = -0.02; dt <= 0.04; dt += 0.02)
                            if (!float.IsNaN(pitchMap.At(ts + dt))) { v = true; break; }
                        frameVoiced[t] = v;
                    }
                }
                else
                {
                    for (int t = 0; t < totalFrames; t++) frameVoiced[t] = true;
                }

                var outLines = new List<LyricLine>(lineCount);
                var allSylls = new List<LyricSyllable>();

                if (input.HasTimedLines)
                {
                    // Windowed line-by-line CTC Viterbi (±2.2s slack around LRC timestamps)
                    double prevEnd = 0;
                    for (int i = 0; i < lineCount; i++)
                    {
                        cancel.ThrowIfCancellationRequested();
                        var tokens = lineTokens[i];
                        if (tokens.Count == 0)
                        {
                            outLines.Add(new LyricLine(input.Lines[i].Time, input.Lines[i].Text, input.Lines[i].EndTime));
                            continue;
                        }

                        var lineUnits = new List<BpeUnit>();
                        for (int u = 0; u < allUnits.Count; u++)
                            if (allUnits[u].LineIndex == i) lineUnits.Add(allUnits[u]);

                        double lrcS = input.Lines[i].HasTimestamp ? input.Lines[i].Time : prevEnd;
                        double nextLrc = duration;
                        for (int j = i + 1; j < lineCount; j++)
                            if (input.Lines[j].HasTimestamp && input.Lines[j].Time > lrcS + 0.1) { nextLrc = input.Lines[j].Time; break; }

                        double searchStart = Math.Max(Math.Max(0, prevEnd - 0.15), lrcS - 2.0);
                        double searchEnd = Math.Min(duration, Math.Min(nextLrc + 1.8, lrcS + 16.0));
                        int f0 = Math.Max(0, (int)Math.Floor(searchStart / frameSec));
                        int f1 = Math.Min(totalFrames, (int)Math.Ceiling(searchEnd / frameSec));

                        List<LyricSyllable> aligned = RunWindowCtcViterbi(logProbs, frameVoiced, idToCol, lineUnits,
                            tokens, f0, f1, frameSec, i, pitchMap, onsetEnv, duration);
                        if (aligned == null || aligned.Count == 0)
                        {
                            aligned = AlignSingleLineAcoustic(tokens, lrcS, Math.Min(nextLrc, lrcS + 12.0), pitchMap, onsetEnv, i);
                        }
                        if (aligned.Count > 0) prevEnd = aligned[aligned.Count - 1].End;

                        outLines.Add(new LyricLine(input.Lines[i].HasTimestamp ? input.Lines[i].Time : (aligned.Count > 0 ? aligned[0].Start : lrcS),
                            input.Lines[i].Text, aligned.Count > 0 ? aligned[aligned.Count - 1].End : 0, aligned));
                        allSylls.AddRange(aligned);
                        if (progress != null) progress(0.85 + 0.15 * (i + 1.0) / lineCount);
                    }
                }
                else
                {
                    // Global CTC Viterbi across the entire song for untimed plain text / ChordPro lyrics!
                    int[] unitStartFrame, unitEndFrame;
                    float[] unitConf;
                    bool ok = RunCtcViterbiCore(logProbs, frameVoiced, idToCol, allUnits, 0, totalFrames,
                        out unitStartFrame, out unitEndFrame, out unitConf);

                    if (!ok)
                        return AlignAcousticDP(input, voiceWavPath, pitchMap, cancel, progress);

                    // Group aligned BPE unit frames back to (LineIndex, SyllableIndex)
                    var lineSylls = new List<LyricSyllable>[lineCount];
                    for (int i = 0; i < lineCount; i++) lineSylls[i] = new List<LyricSyllable>();

                    int uIdx = 0;
                    while (uIdx < allUnits.Count)
                    {
                        int lIdx = allUnits[uIdx].LineIndex;
                        int sIdx = allUnits[uIdx].SyllableIndex;
                        int fMin = unitStartFrame[uIdx], fMax = unitEndFrame[uIdx];
                        float confSum = unitConf[uIdx]; int confCnt = 1;
                        uIdx++;
                        while (uIdx < allUnits.Count && allUnits[uIdx].LineIndex == lIdx && allUnits[uIdx].SyllableIndex == sIdx)
                        {
                            if (unitStartFrame[uIdx] < fMin) fMin = unitStartFrame[uIdx];
                            if (unitEndFrame[uIdx] > fMax) fMax = unitEndFrame[uIdx];
                            confSum += unitConf[uIdx]; confCnt++;
                            uIdx++;
                        }
                        LyricToken tok = lineTokens[lIdx][sIdx];
                        double sSec = Math.Max(0, fMin * frameSec);
                        double eSec = Math.Min(duration, Math.Max(sSec + frameSec, (fMax + 1) * frameSec));
                        lineSylls[lIdx].Add(new LyricSyllable(sSec, eSec, tok.Text, tok.Reading, float.NaN, false, confSum / confCnt, lIdx));
                    }

                    for (int i = 0; i < lineCount; i++)
                    {
                        List<LyricSyllable> refined = RefineSyllableBoundaries(lineSylls[i], pitchMap, onsetEnv, duration);
                        double lStart = refined.Count > 0 ? refined[0].Start : (outLines.Count > 0 ? outLines[outLines.Count - 1].EndTime : 0);
                        double lEnd = refined.Count > 0 ? refined[refined.Count - 1].End : lStart;
                        outLines.Add(new LyricLine(lStart, input.Lines[i].Text, lEnd, refined));
                        allSylls.AddRange(refined);
                    }
                    if (progress != null) progress(1.0);
                }

                return new LyricTrack(input.SourcePath, outLines, allSylls, LyricAlignmentKind.NeuralCTC);
            }
        }

        /// <summary>
        /// Bonus: Auto-transcribes lyrics with timestamps directly from separated voice.wav when no LRC/text exists!
        /// </summary>
        public static LyricTrack AutoTranscribe(string voiceWavPath, PitchMap pitchMap, string languageCode,
            CancellationToken cancel, Action<double> progress = null)
        {
            if (!SenseVoiceSession.Available || string.IsNullOrEmpty(voiceWavPath) || !System.IO.File.Exists(voiceWavPath))
                throw new InvalidOperationException("未找到本地 SenseVoice 语音模型（models\\sense-voice）。");

            float[] pcm = SenseVoiceSession.LoadAudio16kInt16Scale(voiceWavPath);
            double duration = pitchMap != null ? pitchMap.Duration : (pcm.Length / (double)SenseVoiceSession.SampleRate);
            float[] onsetEnv = ComputeVocalOnsetEnvelope(pcm, duration);

            var rawSylls = new List<LyricSyllable>();
            using (var sv = new SenseVoiceSession())
            {
                int langId = sv.LanguageIdFromCode(languageCode);
                const double coreSec = 20.0;
                const double padSec = 2.0;
                int coreSamples = (int)(coreSec * SenseVoiceSession.SampleRate);
                int padSamples = (int)(padSec * SenseVoiceSession.SampleRate);
                int numChunks = Math.Max(1, (int)Math.Ceiling(pcm.Length / (double)coreSamples));

                for (int ch = 0; ch < numChunks; ch++)
                {
                    cancel.ThrowIfCancellationRequested();
                    int coreStart = ch * coreSamples;
                    int coreEnd = Math.Min(pcm.Length, coreStart + coreSamples);
                    int winStart = Math.Max(0, coreStart - padSamples);
                    int winEnd = Math.Min(pcm.Length, coreEnd + padSamples);
                    var chunkPcm = new float[winEnd - winStart];
                    Array.Copy(pcm, winStart, chunkPcm, 0, chunkPcm.Length);

                    double winStartSec = winStart / (double)SenseVoiceSession.SampleRate;
                    double coreStartSec = coreStart / (double)SenseVoiceSession.SampleRate;
                    double coreEndSec = coreEnd / (double)SenseVoiceSession.SampleRate;

                    List<LyricSyllable> chunkSylls = sv.TranscribeGreedy(chunkPcm, langId, winStartSec);
                    for (int k = 0; k < chunkSylls.Count; k++)
                    {
                        double mid = (chunkSylls[k].Start + chunkSylls[k].End) * 0.5;
                        if (ch > 0 && mid < coreStartSec) continue;
                        if (ch + 1 < numChunks && mid >= coreEndSec) continue;
                        rawSylls.Add(chunkSylls[k]);
                    }
                    if (progress != null) progress((ch + 1.0) / numChunks);
                }
            }

            List<LyricSyllable> refined = RefineSyllableBoundaries(rawSylls, pitchMap, onsetEnv, duration);
            // Group into readable lines split by >= 1.1s pauses or ~14 syllables
            var lines = new List<LyricLine>();
            var allFinal = new List<LyricSyllable>(refined.Count);
            int idx = 0;
            while (idx < refined.Count)
            {
                int end = idx + 1;
                while (end < refined.Count && end - idx < 15 && refined[end].Start - refined[end - 1].End < 1.1)
                    end++;
                int lineIdx = lines.Count;
                var ls = new List<LyricSyllable>(end - idx);
                var sb = new StringBuilder();
                for (int k = idx; k < end; k++)
                {
                    LyricSyllable r = refined[k];
                    var s = new LyricSyllable(r.Start, r.End, r.Text, r.Reading, r.PitchMidi, r.Melisma, r.Confidence, lineIdx);
                    ls.Add(s);
                    allFinal.Add(s);
                    if (sb.Length > 0 && r.Text.Length > 0 && LyricTokenizer.IsLatinLetter(r.Text[0]) &&
                        LyricTokenizer.IsLatinLetter(sb[sb.Length - 1]))
                        sb.Append(' ');
                    sb.Append(r.Text);
                }
                lines.Add(new LyricLine(ls[0].Start, sb.ToString(), ls[ls.Count - 1].End, ls));
                idx = end;
            }
            return new LyricTrack("AI 识别歌词 (SenseVoice)", lines, allFinal, LyricAlignmentKind.NeuralTranscribed);
        }

        static List<LyricSyllable> RunWindowCtcViterbi(float[,] logProbs, bool[] frameVoiced, Dictionary<int, int> idToCol,
            List<BpeUnit> lineUnits, List<LyricToken> tokens, int f0, int f1, double frameSec, int lineIndex,
            PitchMap pitchMap, float[] onsetEnv, double duration)
        {
            int[] startF, endF;
            float[] conf;
            if (!RunCtcViterbiCore(logProbs, frameVoiced, idToCol, lineUnits, f0, f1, out startF, out endF, out conf))
                return null;

            var raw = new List<LyricSyllable>(tokens.Count);
            int u = 0;
            while (u < lineUnits.Count)
            {
                int sIdx = lineUnits[u].SyllableIndex;
                int fMin = startF[u], fMax = endF[u];
                float cSum = conf[u]; int cCnt = 1;
                u++;
                while (u < lineUnits.Count && lineUnits[u].SyllableIndex == sIdx)
                {
                    if (startF[u] < fMin) fMin = startF[u];
                    if (endF[u] > fMax) fMax = endF[u];
                    cSum += conf[u]; cCnt++;
                    u++;
                }
                LyricToken tok = tokens[sIdx];
                double s = Math.Max(0, fMin * frameSec);
                double e = Math.Min(duration, Math.Max(s + frameSec, (fMax + 1) * frameSec));
                raw.Add(new LyricSyllable(s, e, tok.Text, tok.Reading, float.NaN, false, cSum / cCnt, lineIndex));
            }
            return RefineSyllableBoundaries(raw, pitchMap, onsetEnv, duration);
        }

        /// <summary>
        /// Exact log-space CTC Viterbi Forced Alignment over frames [f0, f1) for a sequence of BPE units.
        /// Expanded CTC state sequence: [blank, u0, blank, u1, ..., u_{L-1}, blank], length S = 2L + 1.
        /// </summary>
        static bool RunCtcViterbiCore(float[,] logProbs, bool[] frameVoiced, Dictionary<int, int> idToCol,
            List<BpeUnit> units, int f0, int f1, out int[] unitStartFrame, out int[] unitEndFrame, out float[] unitConfidence)
        {
            int L = units.Count;
            unitStartFrame = new int[L];
            unitEndFrame = new int[L];
            unitConfidence = new float[L];
            int T = f1 - f0;
            if (L == 0 || T < L) return false;

            int S = 2 * L + 1;
            var stateCol = new int[S]; // 0 = blank, >0 = compact column in logProbs, -1 = wildcard OOV
            for (int i = 0; i < L; i++)
            {
                int tid = units[i].TokenId;
                int col;
                if (tid > 0 && idToCol.TryGetValue(tid, out col)) stateCol[2 * i + 1] = col;
                else stateCol[2 * i + 1] = -1;
            }

            const float NegInf = -1e20f;
            var prev = new float[S];
            var curr = new float[S];
            var back = new byte[T * S]; // 0 = stay(s), 1 = from(s-1), 2 = skipBlank(s-2)
            for (int s = 0; s < S; s++) prev[s] = NegInf;

            // Initialize frame 0 (can start in state 0=blank or state 1=first token)
            prev[0] = EmitScore(logProbs, frameVoiced, f0, stateCol[0], true);
            prev[1] = EmitScore(logProbs, frameVoiced, f0, stateCol[1], false);

            for (int ti = 1; ti < T; ti++)
            {
                int gf = f0 + ti;
                bool voiced = frameVoiced[gf];
                int rowOff = ti * S;

                for (int s = 0; s < S; s++)
                {
                    float best = prev[s];
                    byte move = 0;
                    if (s >= 1 && prev[s - 1] > best) { best = prev[s - 1]; move = 1; }
                    // CTC allows skipping intermediate blank (s-2 -> s) if s is non-blank and token differs from previous token
                    if ((s & 1) == 1 && s >= 3 && stateCol[s] != stateCol[s - 2] && prev[s - 2] > best)
                    {
                        best = prev[s - 2]; move = 2;
                    }
                    if (best <= NegInf * 0.5f) { curr[s] = NegInf; back[rowOff + s] = 0; }
                    else
                    {
                        bool isBlank = (s & 1) == 0;
                        float em = EmitScore(logProbs, voiced, gf, stateCol[s], isBlank);
                        curr[s] = best + em;
                        back[rowOff + s] = move;
                    }
                }
                var tmp = prev; prev = curr; curr = tmp;
            }

            // Finish in final blank (S-1) or final token (S-2)
            int curState = prev[S - 1] >= prev[S - 2] ? (S - 1) : (S - 2);
            if (prev[curState] <= NegInf * 0.5f) return false;

            for (int i = 0; i < L; i++) { unitStartFrame[i] = int.MaxValue; unitEndFrame[i] = -1; unitConfidence[i] = 0.5f; }

            var bestLogP = new float[L];
            for (int i = 0; i < L; i++) bestLogP[i] = -20f;

            for (int ti = T - 1; ti >= 0; ti--)
            {
                if ((curState & 1) == 1)
                {
                    int u = curState >> 1;
                    int gf = f0 + ti;
                    if (gf < unitStartFrame[u]) unitStartFrame[u] = gf;
                    if (gf > unitEndFrame[u]) unitEndFrame[u] = gf;
                    int col = stateCol[curState];
                    if (col > 0 && logProbs[gf, col] > bestLogP[u]) bestLogP[u] = logProbs[gf, col];
                }
                if (ti > 0) curState -= back[ti * S + curState];
            }

            for (int i = 0; i < L; i++)
            {
                if (unitStartFrame[i] == int.MaxValue)
                {
                    unitStartFrame[i] = i > 0 ? unitEndFrame[i - 1] : f0;
                    unitEndFrame[i] = unitStartFrame[i];
                    unitConfidence[i] = 0.35f;
                }
                else
                {
                    // Convert peak token log-prob to a smooth [0.3, 1.0] confidence score
                    float p = (float)Math.Exp(Math.Max(-8.0f, bestLogP[i]));
                    unitConfidence[i] = Math.Max(0.30f, Math.Min(1.0f, 0.35f + 0.65f * (float)Math.Pow(p, 0.35)));
                }
            }
            return true;
        }

        static float EmitScore(float[,] logProbs, bool[] frameVoiced, int gf, int col, bool isBlank)
        {
            return EmitScore(logProbs, frameVoiced[gf], gf, col, isBlank);
        }

        static float EmitScore(float[,] logProbs, bool voiced, int gf, int col, bool isBlank)
        {
            if (isBlank)
            {
                // Slight prior favoring blank on unvoiced silence frames so tokens lock to singing voice
                return logProbs[gf, 0] + (voiced ? -0.04f : 0.12f);
            }
            if (col < 0)
            {
                // Wildcard OOV token: gently prefer voiced frames
                return voiced ? -3.5f : -6.0f;
            }
            // Floor extremely tiny probabilities so single mispronounced/breathy sung notes don't derail global alignment
            float lp = logProbs[gf, col];
            if (lp < -12.0f) lp = -12.0f;
            return lp + (voiced ? 0.10f : -0.35f);
        }

        // ==================== 10ms PITCHMAP + ONSET BOUNDARY REFINEMENT ====================

        static List<LyricSyllable> RefineSyllableBoundaries(List<LyricSyllable> raw, PitchMap pitchMap, float[] onsetEnv, double duration)
        {
            if (raw == null || raw.Count == 0) return raw;
            int n = raw.Count;
            var starts = new double[n];
            var ends = new double[n];

            for (int i = 0; i < n; i++)
            {
                double s = raw[i].Start;
                // Snap start within [-0.11s, +0.05s] to nearest MelodyNote onset or strong vocal onset peak
                double bestS = s;
                double bestScore = 0;
                double minS = i > 0 ? Math.Max(0, raw[i - 1].Start + 0.04) : Math.Max(0, s - 0.11);
                double maxS = Math.Min(duration, s + 0.05);

                if (pitchMap != null)
                {
                    MelodyNote near = pitchMap.FindNoteAt(s, 0.11);
                    if (near != null && near.Start >= minS && near.Start <= maxS)
                    {
                        double dist = Math.Abs(near.Start - s);
                        double sc = 1.5 - dist * 6.0;
                        if (sc > bestScore) { bestScore = sc; bestS = near.Start; }
                    }
                }
                if (onsetEnv != null && bestScore < 0.8)
                {
                    int f0 = Math.Max(0, (int)Math.Floor(minS / PitchMap.Step));
                    int f1 = Math.Min(onsetEnv.Length - 1, (int)Math.Ceiling(maxS / PitchMap.Step));
                    for (int f = f0; f <= f1; f++)
                    {
                        if (onsetEnv[f] < 0.35f) continue;
                        double ft = f * PitchMap.Step;
                        double sc = onsetEnv[f] - Math.Abs(ft - s) * 4.5;
                        if (sc > bestScore) { bestScore = sc; bestS = ft; }
                    }
                }
                starts[i] = bestS;
            }

            // Enforce monotonic starts and compute natural sustained end times
            for (int i = 0; i < n; i++)
            {
                if (i > 0 && starts[i] < starts[i - 1] + 0.04) starts[i] = starts[i - 1] + 0.04;
            }

            for (int i = 0; i < n; i++)
            {
                double maxEnd = (i + 1 < n) ? starts[i + 1] : Math.Min(duration, starts[i] + 2.5);
                double e = Math.Min(maxEnd, Math.Max(raw[i].End, starts[i] + 0.08));

                // Extend syllable to end of active vocal phrase/note before next syllable or silence gap
                if (pitchMap != null)
                {
                    int fStart = Math.Max(0, (int)Math.Floor(starts[i] / PitchMap.Step));
                    int fLimit = Math.Min(pitchMap.Pitches.Length - 1, (int)Math.Floor(maxEnd / PitchMap.Step));
                    int unvoicedRun = 0, lastVoiced = -1;
                    for (int f = fStart; f <= fLimit; f++)
                    {
                        if (!float.IsNaN(pitchMap.Pitches[f]))
                        {
                            lastVoiced = f;
                            unvoicedRun = 0;
                        }
                        else
                        {
                            unvoicedRun++;
                            if (lastVoiced >= 0 && unvoicedRun >= 8) break; // >= 80ms breath/rest stops extension
                        }
                    }
                    if (lastVoiced > fStart)
                    {
                        double voicedEnd = Math.Min(maxEnd, (lastVoiced + 1) * PitchMap.Step);
                        if (voicedEnd > e) e = voicedEnd;
                    }
                }
                ends[i] = Math.Max(starts[i] + 0.05, Math.Min(maxEnd, e));
            }

            var refined = new List<LyricSyllable>(n);
            for (int i = 0; i < n; i++)
            {
                float pitch = LyricTrack.ComputeMedianPitch(pitchMap, starts[i], ends[i]);
                bool melisma = raw[i].Melisma || CountNotesInRange(pitchMap, starts[i], ends[i]) >= 2;
                refined.Add(new LyricSyllable(starts[i], ends[i], raw[i].Text, raw[i].Reading, pitch, melisma, raw[i].Confidence, raw[i].LineIndex));
            }
            return refined;
        }

        // ==================== VOCAL ONSET ENVELOPE (10ms STEP) ====================

        static float[] ComputeVocalOnsetEnvelope(float[] pcm16kInt16Scale, double duration)
        {
            if (pcm16kInt16Scale == null || pcm16kInt16Scale.Length < 320) return null;
            int hop = 160; // 10ms at 16kHz -> exact match to PitchMap.Step!
            int win = 320; // 20ms
            int frames = Math.Max(1, (int)Math.Ceiling(duration / PitchMap.Step));
            var energy = new float[frames];
            var hiEnergy = new float[frames];

            for (int f = 0; f < frames; f++)
            {
                int s0 = f * hop;
                if (s0 + win >= pcm16kInt16Scale.Length) break;
                double eSum = 0, hSum = 0;
                float prev = pcm16kInt16Scale[s0];
                for (int i = 1; i < win; i++)
                {
                    float cur = pcm16kInt16Scale[s0 + i];
                    eSum += cur * cur;
                    float diff = cur - prev; // 1st difference emphasizes consonant transients (2-8 kHz)
                    hSum += diff * diff;
                    prev = cur;
                }
                energy[f] = (float)Math.Log(1.0 + Math.Sqrt(eSum / win));
                hiEnergy[f] = (float)Math.Log(1.0 + Math.Sqrt(hSum / win));
            }

            var onset = new float[frames];
            float maxVal = 1e-4f;
            for (int f = 2; f < frames; f++)
            {
                float dE = Math.Max(0, energy[f] - 0.5f * (energy[f - 1] + energy[f - 2]));
                float dH = Math.Max(0, hiEnergy[f] - 0.5f * (hiEnergy[f - 1] + hiEnergy[f - 2]));
                float val = dE * 0.7f + dH * 0.55f;
                onset[f] = val;
                if (val > maxVal) maxVal = val;
            }
            for (int f = 0; f < frames; f++) onset[f] /= maxVal;
            return onset;
        }

        static int CountNotesInRange(PitchMap map, double start, double end)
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
    }
}
