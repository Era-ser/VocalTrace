using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using NAudio.Midi;

namespace VocalTrace
{
    internal static class LyricAlignmentTests
    {
        static void Check(bool ok, string msg) { if (!ok) throw new Exception("LyricAlignmentTests: " + msg); }

        public static void Run()
        {
            TestTokenizerAndFormats();
            TestMusicXmlLyrics();
            TestAcousticDpAndCacheAndMidiLyrics();
            TestSenseVoiceNeuralForcedAlignment();
            Console.WriteLine("PASS: Scheme A (Enhanced LRC/ASS/MusicXML/Acoustic DP/MIDI Lyrics/Cache) + Scheme B (SenseVoice zh/ja/en Neural CTC Forced Alignment).");
        }

        static void TestTokenizerAndFormats()
        {
            // Multilingual tokenizer: Japanese ruby + kana + English + Chinese
            var jaToks = LyricTokenizer.Tokenize("突然(とつぜん)のキスや");
            Check(jaToks.Count == 6 && jaToks[0].Text == "突" && jaToks[0].Reading == "とつ" && jaToks[0].MoraWeight == 2 &&
                  jaToks[1].Text == "然" && jaToks[1].Reading == "ぜん" && jaToks[2].Text == "の" && jaToks[3].Text == "キ" && jaToks[5].Text == "や",
                "Japanese ruby/mora tokenizer failed: count=" + jaToks.Count);

            var enToks = LyricTokenizer.Tokenize("plastic morning love");
            Check(enToks.Count == 5 && enToks[0].Text == "plas" && enToks[1].Text == "tic" && enToks[4].Text == "love",
                "English syllable tokenizer failed: count=" + enToks.Count);

            var zhToks = LyricTokenizer.Tokenize("晴天，故事的小黄花！");
            Check(zhToks.Count == 8 && zhToks[0].Text == "晴" && zhToks[7].Text == "花", "Chinese tokenizer failed");

            // Enhanced LRC
            string elrc = "[00:01.00]<00:01.00>突<00:01.30>然<00:01.60>の<00:01.90>キス\n[00:03.00]<00:03.00>熱<00:03.40>い\n";
            LyricTrack tr = LyricTrack.Parse(elrc);
            Check(tr.AlignmentKind == LyricAlignmentKind.ExactFormat && tr.Syllables.Count == 6 &&
                  Math.Abs(tr.Syllables[1].Start - 1.30) < 1e-4 && tr.Syllables[3].Text == "キス",
                "Enhanced LRC parse failed");

            // ASS Karaoke
            string ass = "Dialogue: 0,0:00:02.00,0:00:04.00,Default,,0,0,0,,{\\k50}Plas{\\k50}tic {\\k100}love\n";
            LyricTrack trAss = LyricTrack.Parse(ass);
            Check(trAss.AlignmentKind == LyricAlignmentKind.ExactFormat && trAss.Syllables.Count == 3 &&
                  Math.Abs(trAss.Syllables[0].Start - 2.0) < 1e-4 && Math.Abs(trAss.Syllables[2].Start - 3.0) < 1e-4,
                "ASS karaoke parse failed");

            // Untimed plain ChordPro lyrics
            string plain = "# header\n[Verse 1]\n[Am9]突然のキス[D7b9]や\n[Bm7]熱いまなざしで\n";
            LyricTrack trPlain = LyricTrack.Parse(plain);
            Check(trPlain.Lines.Count == 2 && !trPlain.HasTimedLines && trPlain.Lines[0].Text.Contains("突然"),
                "Plain untimed ChordPro lyric parse failed");
        }

        static void TestMusicXmlLyrics()
        {
            string xml =
                "<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n" +
                "<score-partwise version=\"3.1\">\n" +
                "  <part-list><score-part id=\"P1\"><part-name>Vocal</part-name></score-part></part-list>\n" +
                "  <part id=\"P1\">\n" +
                "    <measure number=\"1\">\n" +
                "      <attributes><divisions>2</divisions></attributes>\n" +
                "      <direction><sound tempo=\"120\"/></direction>\n" +
                "      <note><pitch><step>E</step><octave>4</octave></pitch><duration>2</duration><lyric number=\"1\"><text>と</text></lyric></note>\n" +
                "      <note><pitch><step>G</step><octave>4</octave></pitch><duration>2</duration><tie type=\"start\"/><lyric number=\"1\"><text>つ</text></lyric></note>\n" +
                "      <note><pitch><step>G</step><octave>4</octave></pitch><duration>2</duration><tie type=\"stop\"/></note>\n" +
                "      <note><pitch><step>A</step><octave>4</octave></pitch><duration>2</duration><lyric number=\"1\"><text>ぜん</text></lyric></note>\n" +
                "    </measure>\n" +
                "  </part>\n" +
                "</score-partwise>";

            string path = Path.Combine(Path.GetTempPath(), "mxml-ly-" + Guid.NewGuid().ToString("N") + ".musicxml");
            string cachePath = Path.ChangeExtension(path, ".vtrs.bin");
            try
            {
                File.WriteAllText(path, xml, Encoding.UTF8);
                ReferenceScore rs = ReferenceScore.LoadMusicXml(path, null, null, false);
                Check(rs.HasLyrics && rs.Lyrics.Count == 3 && rs.Lyrics[0].Text == "と" && rs.Lyrics[0].PitchMidi == 64f &&
                      rs.Lyrics[1].Text == "つ" && rs.Lyrics[1].Melisma && Math.Abs((rs.Lyrics[1].End - rs.Lyrics[1].Start) - 1.0) < 0.02,
                    "MusicXML <lyric> extraction failed");

                rs.Save(cachePath);
                ReferenceScore loaded = ReferenceScore.Load(cachePath);
                Check(loaded.HasLyrics && loaded.Lyrics.Count == 3 && loaded.Lyrics[2].Text == "ぜん", "ReferenceScore v2 lyrics binary cache failed");

                LyricTrack track = loaded.ToLyricTrack();
                Check(track != null && track.Syllables.Count == 3 && track.AlignmentKind == LyricAlignmentKind.ExactFormat, "ToLyricTrack failed");
            }
            finally
            {
                if (File.Exists(path)) File.Delete(path);
                if (File.Exists(cachePath)) File.Delete(cachePath);
            }
        }

        static void TestAcousticDpAndCacheAndMidiLyrics()
        {
            // Synthetic PitchMap with 4 distinct notes: E4(64) 0.5-1.0, G4(67) 1.0-1.5, A4(69) 1.5-2.2, B4(71) 2.2-3.0
            float[] pitches = new float[400];
            for (int i = 0; i < 400; i++) pitches[i] = float.NaN;
            for (int i = 50; i < 98; i++) pitches[i] = 64f;
            for (int i = 100; i < 148; i++) pitches[i] = 67f;
            for (int i = 150; i < 218; i++) pitches[i] = 69f;
            for (int i = 220; i < 298; i++) pitches[i] = 71f;
            var map = new PitchMap(pitches, 4.0);

            LyricTrack lrc = LyricTrack.Parse("[00:00.40]晴天故事\n");
            LyricTrack aligned = LyricAligner.AlignAcousticDP(lrc, null, map, CancellationToken.None);
            Check(aligned.AlignmentKind == LyricAlignmentKind.AcousticDP && aligned.Syllables.Count == 4, "Acoustic DP count");
            for (int i = 1; i < aligned.Syllables.Count; i++)
                Check(aligned.Syllables[i].Start > aligned.Syllables[i - 1].Start, "Acoustic DP monotonicity");
            Check(Math.Abs(aligned.Syllables[0].PitchMidi - 64f) < 1f && Math.Abs(aligned.Syllables[3].PitchMidi - 71f) < 1f,
                "Acoustic DP pitch binding failed");

            // Test binary cache round-trip + syllable edit + time offset + MIDI lyric export
            string cacheFile = Path.Combine(Path.GetTempPath(), "ly-cache-" + Guid.NewGuid().ToString("N") + ".bin");
            string midiFile = Path.Combine(Path.GetTempPath(), "ly-midi-" + Guid.NewGuid().ToString("N") + ".mid");
            try
            {
                LyricTrack edited = aligned.WithEditedSyllable(0, 0.52, 0.96, "晴", map);
                edited.SaveCache(cacheFile);
                LyricTrack loaded = LyricTrack.LoadCache(cacheFile);
                Check(loaded.Syllables.Count == 4 && Math.Abs(loaded.Syllables[0].Start - 0.52) < 1e-6 &&
                      Math.Abs(loaded.Syllables[0].PitchMidi - 64f) < 0.5f, "Lyrics binary cache round-trip failed");

                LyricTrack shifted = loaded.WithTimeOffset(0.10, map);
                Check(Math.Abs(shifted.Syllables[0].Start - 0.62) < 1e-6, "Lyrics time offset failed");

                Midi.SaveMelody(midiFile, map, 0, null, loaded);
                var mf = new MidiFile(midiFile, false);
                int lyricEvCount = 0;
                foreach (MidiEvent ev in mf.Events[0])
                {
                    var te = ev as TextEvent;
                    if (te != null && te.MetaEventType == MetaEventType.Lyric) lyricEvCount++;
                }
                Check(lyricEvCount == 4, "Expected 4 MIDI Lyric MetaEvents, got " + lyricEvCount);
            }
            finally
            {
                if (File.Exists(cacheFile)) File.Delete(cacheFile);
                if (File.Exists(midiFile)) File.Delete(midiFile);
            }
        }

        static void TestSenseVoiceNeuralForcedAlignment()
        {
            Check(SenseVoiceSession.Available, "Bundled SenseVoiceSmall int8 ONNX model missing in models\\sense-voice");
            string wavDir = Path.Combine(SenseVoiceSession.ModelDir, "test_wavs");
            string zhWav = Path.Combine(wavDir, "zh.wav");
            string jaWav = Path.Combine(wavDir, "ja.wav");
            string enWav = Path.Combine(wavDir, "en.wav");
            Check(File.Exists(zhWav) && File.Exists(jaWav) && File.Exists(enWav), "SenseVoice verification wavs missing");

            // 1. Chinese untimed forced alignment: "开放时间早上九点至下午五点"
            LyricTrack zhPlain = LyricTrack.Parse("开放时间早上九点至下午五点\n");
            LyricTrack zhAligned = LyricAligner.AlignNeuralCTC(zhPlain, zhWav, null, "zh", CancellationToken.None);
            Check(zhAligned.AlignmentKind == LyricAlignmentKind.NeuralCTC && zhAligned.Syllables.Count == 13, "Chinese CTC syllable count");
            Check(zhAligned.Syllables[0].Start > 0.35 && zhAligned.Syllables[0].Start < 1.10,
                "Chinese first syllable '开' timestamp out of range: " + zhAligned.Syllables[0].Start);
            Check(zhAligned.Syllables[12].Start > 4.20 && zhAligned.Syllables[12].Start < 5.30,
                "Chinese last syllable '点' timestamp out of range: " + zhAligned.Syllables[12].Start);

            // 2. Japanese untimed forced alignment (Kanji + Hiragana + Katakana mixed!)
            LyricTrack jaPlain = LyricTrack.Parse("うちの中学は弁当制で\n持っていかない場合は\n50円の学校販売のパンを買う\n");
            LyricTrack jaAligned = LyricAligner.AlignNeuralCTC(jaPlain, jaWav, null, "ja", CancellationToken.None);
            Check(jaAligned.AlignmentKind == LyricAlignmentKind.NeuralCTC && jaAligned.Syllables.Count >= 25, "Japanese CTC syllable count");
            Check(jaAligned.Lines[0].Time > 0.2 && jaAligned.Lines[0].Time < 1.0 &&
                  jaAligned.Lines[1].Time > 1.8 && jaAligned.Lines[1].Time < 3.0 &&
                  jaAligned.Lines[2].Time > 3.2 && jaAligned.Lines[2].Time < 4.5,
                String.Format("Japanese line timestamps out of range: {0:F2}, {1:F2}, {2:F2}",
                    jaAligned.Lines[0].Time, jaAligned.Lines[1].Time, jaAligned.Lines[2].Time));

            // 3. English untimed forced alignment + AutoTranscribe check
            LyricTrack enPlain = LyricTrack.Parse("the tribal chieftain called for the boy\nand presented him with fifty pieces of gold\n");
            LyricTrack enAligned = LyricAligner.AlignNeuralCTC(enPlain, enWav, null, "en", CancellationToken.None);
            Check(enAligned.AlignmentKind == LyricAlignmentKind.NeuralCTC && enAligned.Syllables.Count >= 14 &&
                  enAligned.Lines[0].Time > 0.4 && enAligned.Lines[0].Time < 1.4 &&
                  enAligned.Lines[1].Time > 3.1 && enAligned.Lines[1].Time < 4.5,
                String.Format("English forced alignment out of range: {0:F2}, {1:F2}",
                    enAligned.Lines[0].Time, enAligned.Lines[1].Time));

            LyricTrack autoJa = LyricAligner.AutoTranscribe(jaWav, null, "ja", CancellationToken.None);
            Check(autoJa.AlignmentKind == LyricAlignmentKind.NeuralTranscribed && autoJa.Syllables.Count >= 15,
                "SenseVoice AutoTranscribe Japanese produced too few tokens: " + autoJa.Syllables.Count);
        }
    }
}
