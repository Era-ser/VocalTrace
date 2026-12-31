using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;
using NAudio.Midi;

namespace VocalTrace
{
    internal static class ReferenceScoreTests
    {
        static void Check(bool ok, string msg) { if (!ok) throw new Exception("ReferenceScoreTests: " + msg); }

        public static void Run()
        {
            TestMetadataAndSearch();
            TestChordSymbolParser();
            TestMidiImportAndAutoAlign();
            TestMusicXmlAndMxlImport();
            TestTextChordAndLrcAlignment();
            TestMetricsAndBinaryPersistence();
            TestManualEdits();
            Console.WriteLine("PASS: ReferenceScore metadata/search, MIDI+auto-align, MusicXML/.mxl, ChordPro+LRC, metrics, binary cache, manual edits.");
        }

        static void TestMetadataAndSearch()
        {
            // 1. Filename parsing with Japanese reading, bracket tags, and chained extensions
            string a, t;
            SongMetadata.ParseFilename(@"C:\Music\椎名林檎 (しいな りんご) - 茜さす 帰路照らされど… [mqms2].mflac0.flac", out a, out t);
            Check(a.StartsWith("椎名林檎") && t.Contains("茜さす"), "Filename artist/title split failed: " + a + " / " + t);
            var metaFn = new SongMetadata(a, t, false);
            Check(!metaFn.Query.Contains("しいな") && !metaFn.Query.Contains("mqms2"), "Query should strip kana reading and bracket noise: " + metaFn.Query);

            var sites = SongMetadata.BuildSearchSites(metaFn);
            Check(sites.Length == 6, "Expected 6 search sites");
            Check(sites[0].Url.Contains("songsterr.com") && sites[2].Url.Contains("ufret.jp") && sites[3].Url.Contains("musescore.com"), "Search URLs malformed");

            // 2. Embedded ID3v2.3 UTF-8 tags
            string mp3 = Path.Combine(Path.GetTempPath(), "id3-test-" + Guid.NewGuid().ToString("N") + ".mp3");
            try
            {
                using (var ms = new MemoryStream())
                {
                    byte[] tit2Text = Encoding.UTF8.GetBytes("丸の内サディスティック");
                    byte[] tpe1Text = Encoding.UTF8.GetBytes("椎名林檎");
                    int f1Len = 1 + tit2Text.Length;
                    int f2Len = 1 + tpe1Text.Length;
                    int bodyLen = 10 + f1Len + 10 + f2Len;
                    // ID3v2.4 header (synchsafe size)
                    ms.Write(new byte[] { (byte)'I', (byte)'D', (byte)'3', 4, 0, 0,
                        (byte)((bodyLen >> 21) & 0x7F), (byte)((bodyLen >> 14) & 0x7F), (byte)((bodyLen >> 7) & 0x7F), (byte)(bodyLen & 0x7F) }, 0, 10);
                    WriteId3v4Frame(ms, "TIT2", tit2Text);
                    WriteId3v4Frame(ms, "TPE1", tpe1Text);
                    File.WriteAllBytes(mp3, ms.ToArray());
                }
                SongMetadata id3 = SongMetadata.Read(mp3);
                Check(id3.FromTags && id3.Title == "丸の内サディスティック" && id3.Artist == "椎名林檎",
                    "ID3v2.4 read failed: " + id3.Artist + " - " + id3.Title);
            }
            finally { if (File.Exists(mp3)) File.Delete(mp3); }

            // 3. Embedded FLAC VORBIS_COMMENT
            string flac = Path.Combine(Path.GetTempPath(), "flac-tag-" + Guid.NewGuid().ToString("N") + ".flac");
            try
            {
                using (var ms = new MemoryStream())
                {
                    ms.Write(Encoding.ASCII.GetBytes("fLaC"), 0, 4);
                    using (var vb = new MemoryStream())
                    using (var bw = new BinaryWriter(vb, Encoding.UTF8))
                    {
                        byte[] vendor = Encoding.UTF8.GetBytes("test");
                        bw.Write(vendor.Length); bw.Write(vendor);
                        bw.Write(2);
                        byte[] c1 = Encoding.UTF8.GetBytes("TITLE=晴天");
                        byte[] c2 = Encoding.UTF8.GetBytes("ARTIST=周杰伦");
                        bw.Write(c1.Length); bw.Write(c1);
                        bw.Write(c2.Length); bw.Write(c2);
                        byte[] vbytes = vb.ToArray();
                        int len = vbytes.Length;
                        ms.Write(new byte[] { 0x84, (byte)((len >> 16) & 0xFF), (byte)((len >> 8) & 0xFF), (byte)(len & 0xFF) }, 0, 4);
                        ms.Write(vbytes, 0, vbytes.Length);
                    }
                    File.WriteAllBytes(flac, ms.ToArray());
                }
                SongMetadata fm = SongMetadata.Read(flac);
                Check(fm.FromTags && fm.Title == "晴天" && fm.Artist == "周杰伦", "FLAC Vorbis read failed: " + fm.DisplayLabel);
            }
            finally { if (File.Exists(flac)) File.Delete(flac); }
        }

        static void WriteId3v4Frame(MemoryStream ms, string id, byte[] utf8Text)
        {
            int len = 1 + utf8Text.Length;
            ms.Write(Encoding.ASCII.GetBytes(id), 0, 4);
            ms.Write(new byte[] { (byte)((len >> 21) & 0x7F), (byte)((len >> 14) & 0x7F), (byte)((len >> 7) & 0x7F), (byte)(len & 0x7F), 0, 0 }, 0, 6);
            ms.WriteByte(3); // UTF-8
            ms.Write(utf8Text, 0, utf8Text.Length);
        }

        static void TestChordSymbolParser()
        {
            int r; ChordQuality q;
            Check(ReferenceScore.TryParseChordSymbol("Am", out r, out q) && r == 9 && q == ChordQuality.Minor, "Am");
            Check(ReferenceScore.TryParseChordSymbol("F#m7", out r, out q) && r == 6 && q == ChordQuality.Min7, "F#m7");
            Check(ReferenceScore.TryParseChordSymbol("B♭maj7/F", out r, out q) && r == 10 && q == ChordQuality.Maj7, "Bbmaj7/F");
            Check(ReferenceScore.TryParseChordSymbol("G:7", out r, out q) && r == 7 && q == ChordQuality.Dom7, "G:7");
            Check(ReferenceScore.TryParseChordSymbol("D:sus4", out r, out q) && r == 2 && q == ChordQuality.Sus4, "D:sus4");
            Check(ReferenceScore.TryParseChordSymbol("N.C.", out r, out q) && r == -1, "N.C.");
            Check(!ReferenceScore.TryParseChordSymbol("hello", out r, out q), "lowercase word rejected");
            Check(!ReferenceScore.TryParseChordSymbol("About", out r, out q), "English word rejected");
        }

        static void TestMidiImportAndAutoAlign()
        {
            // Build a 2-track MIDI (Track 0 = Vocal Melody, Track 1 = Guitar Chords C -> Am -> F -> G)
            // shifted earlier by 1.20s compared to synthetic AI pitch map, and verify auto-align recovers +1.20s!
            string midPath = Path.Combine(Path.GetTempPath(), "ref-mid-" + Guid.NewGuid().ToString("N") + ".mid");
            try
            {
                const int ppq = 480;
                var col = new MidiEventCollection(1, ppq);
                var vocalTrack = col.AddTrack();
                vocalTrack.Add(new TextEvent("Lead Vocal", MetaEventType.SequenceTrackName, 0));
                vocalTrack.Add(new TempoEvent(500000, 0)); // 120 BPM -> 960 ticks/sec
                int[] melPitches = { 60, 64, 67, 65, 64, 62, 60 };
                for (int i = 0; i < melPitches.Length; i++)
                {
                    long on = (long)((0.5 + i * 0.6) * 960);
                    long off = on + (long)(0.52 * 960);
                    vocalTrack.Add(new NoteOnEvent(on, 1, melPitches[i], 100, (int)(off - on)));
                    vocalTrack.Add(new NoteEvent(off, 1, MidiCommandCode.NoteOff, melPitches[i], 0));
                }
                vocalTrack.Add(new MetaEvent(MetaEventType.EndTrack, 0, 5000));

                var guitarTrack = col.AddTrack();
                guitarTrack.Add(new TextEvent("Acoustic Guitar", MetaEventType.SequenceTrackName, 0));
                int[][] chordMidis = {
                    new[] { 48, 52, 55, 60 }, // C
                    new[] { 45, 52, 57, 60 }, // Am
                    new[] { 41, 48, 53, 57 }, // F
                    new[] { 43, 47, 50, 55 }  // G
                };
                for (int c = 0; c < chordMidis.Length; c++)
                {
                    long on = (long)((0.5 + c * 1.1) * 960);
                    long off = on + (long)(1.05 * 960);
                    foreach (int m in chordMidis[c])
                    {
                        guitarTrack.Add(new NoteOnEvent(on, 2, m, 90, (int)(off - on)));
                        guitarTrack.Add(new NoteEvent(off, 2, MidiCommandCode.NoteOff, m, 0));
                    }
                }
                guitarTrack.Add(new MetaEvent(MetaEventType.EndTrack, 0, 6000));
                MidiFile.Export(midPath, col);

                int sugMel, sugCh;
                var infos = ReferenceScore.InspectMidiTracks(midPath, out sugMel, out sugCh);
                Check(infos.Count == 2 && sugMel == 0 && sugCh == 1,
                    "Track inspection wrong: count=" + infos.Count + " mel=" + sugMel + " ch=" + sugCh);

                // Build synthetic AI PitchMap shifted +1.20s later than MIDI
                const double trueShift = 1.20;
                float[] aiPitches = new float[800]; // 8.0s at 10ms
                for (int i = 0; i < aiPitches.Length; i++) aiPitches[i] = float.NaN;
                for (int k = 0; k < melPitches.Length; k++)
                {
                    int f0 = (int)Math.Round((0.5 + k * 0.6 + trueShift) / PitchMap.Step);
                    int f1 = (int)Math.Round((0.5 + k * 0.6 + 0.52 + trueShift) / PitchMap.Step);
                    for (int f = f0; f < f1 && f < aiPitches.Length; f++) aiPitches[f] = melPitches[k];
                }
                var aiMap = new PitchMap(aiPitches, 8.0);

                ReferenceScore rs = ReferenceScore.LoadMidi(midPath, sugMel, sugCh, aiMap, null, true);
                Check(rs.Notes.Count == melPitches.Length, "MIDI melody note count");
                Check(rs.ChordCount >= 4 && rs.Chords[0].Root == 0 && rs.Chords[1].Root == 9 && rs.Chords[1].Quality == ChordQuality.Minor,
                    "MIDI chord extraction failed");
                Check(Math.Abs(rs.TimeOffset - trueShift) <= 0.08,
                    "MIDI auto-align expected ~+1.20s, got " + rs.TimeOffset.ToString("F2"));
            }
            finally { if (File.Exists(midPath)) File.Delete(midPath); }
        }

        static void TestMusicXmlAndMxlImport()
        {
            string xml =
                "<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n" +
                "<!DOCTYPE score-partwise PUBLIC \"-//Recordare//DTD MusicXML 3.1 Partwise//EN\" \"http://www.musicxml.org/dtds/partwise.dtd\">\n" +
                "<score-partwise version=\"3.1\">\n" +
                "  <part-list><score-part id=\"P1\"><part-name>Vocal</part-name></score-part></part-list>\n" +
                "  <part id=\"P1\">\n" +
                "    <measure number=\"1\">\n" +
                "      <attributes><divisions>2</divisions></attributes>\n" +
                "      <direction><sound tempo=\"120\"/></direction>\n" +
                "      <harmony><root><root-step>A</root-step></root><kind>minor</kind></harmony>\n" +
                "      <note><pitch><step>A</step><octave>4</octave></pitch><duration>4</duration></note>\n" +
                "      <harmony><root><root-step>F</root-step></root><kind>major-seventh</kind></harmony>\n" +
                "      <note><pitch><step>C</step><octave>5</octave></pitch><duration>4</duration><tie type=\"start\"/></note>\n" +
                "    </measure>\n" +
                "    <measure number=\"2\">\n" +
                "      <note><pitch><step>C</step><octave>5</octave></pitch><duration>4</duration><tie type=\"stop\"/></note>\n" +
                "      <harmony><root><root-step>G</root-step></root><kind>dominant</kind></harmony>\n" +
                "      <note><pitch><step>B</step><octave>4</octave></pitch><duration>4</duration></note>\n" +
                "    </measure>\n" +
                "  </part>\n" +
                "</score-partwise>";

            string xmlPath = Path.Combine(Path.GetTempPath(), "ref-" + Guid.NewGuid().ToString("N") + ".musicxml");
            string mxlPath = Path.Combine(Path.GetTempPath(), "ref-" + Guid.NewGuid().ToString("N") + ".mxl");
            try
            {
                File.WriteAllText(xmlPath, xml, Encoding.UTF8);
                ReferenceScore rsXml = ReferenceScore.LoadMusicXml(xmlPath, null, null, false);
                Check(rsXml.Notes.Count == 3, "MusicXML tied note merge should yield 3 notes, got " + rsXml.Notes.Count);
                Check(rsXml.Notes[0].Midi == 69 && rsXml.Notes[1].Midi == 72 && Math.Abs((rsXml.Notes[1].End - rsXml.Notes[1].Start) - 2.0) < 0.02,
                    "MusicXML tied C5 duration should be 2.0s");
                Check(rsXml.Chords.Count == 3 && rsXml.Chords[0].Root == 9 && rsXml.Chords[0].Quality == ChordQuality.Minor &&
                      rsXml.Chords[1].Root == 5 && rsXml.Chords[1].Quality == ChordQuality.Maj7 &&
                      rsXml.Chords[2].Root == 7 && rsXml.Chords[2].Quality == ChordQuality.Dom7,
                    "MusicXML harmony chords failed");

                // Package same XML into a valid .mxl ZIP archive with META-INF/container.xml
                using (var fs = new FileStream(mxlPath, FileMode.Create, FileAccess.Write))
                using (var zip = new ZipArchive(fs, ZipArchiveMode.Create))
                {
                    var cont = zip.CreateEntry("META-INF/container.xml");
                    using (var sw = new StreamWriter(cont.Open(), Encoding.UTF8))
                        sw.Write("<container><rootfiles><rootfile full-path=\"score.musicxml\"/></rootfiles></container>");
                    var sc = zip.CreateEntry("score.musicxml");
                    using (var sw = new StreamWriter(sc.Open(), Encoding.UTF8))
                        sw.Write(xml);
                }
                ReferenceScore rsMxl = ReferenceScore.LoadMusicXml(mxlPath, null, null, false);
                Check(rsMxl.Notes.Count == 3 && rsMxl.Chords.Count == 3, "Compressed .mxl parse failed");
            }
            finally
            {
                if (File.Exists(xmlPath)) File.Delete(xmlPath);
                if (File.Exists(mxlPath)) File.Delete(mxlPath);
            }
        }

        static void TestTextChordAndLrcAlignment()
        {
            // 1. .lab format
            string lab = "0.00 2.00 C:maj\n2.00 4.00 A:min\n4.00 6.00 F:maj7\n6.00 8.00 G:7\n";
            ReferenceScore rsLab = ReferenceScore.ParseChordText(lab, 8.0);
            Check(rsLab.Chords.Count == 4 && rsLab.Chords[1].Root == 9 && rsLab.Chords[1].Quality == ChordQuality.Minor, ".lab parse");

            // 2. VocalTrace sheet export format
            string vt = "[00:00.0 - 00:02.5] Em\n[00:02.5 - 00:05.0] C (1)\n";
            ReferenceScore rsVt = ReferenceScore.ParseChordText(vt, 6.0);
            Check(rsVt.Chords.Count == 2 && rsVt.Chords[0].Root == 4 && rsVt.Chords[0].Quality == ChordQuality.Minor && rsVt.Chords[1].Root == 0,
                "VocalTrace sheet parse");

            // 3. ChordPro + LRC fuzzy timestamp alignment
            LyricTrack lrc = LyricTrack.Parse("[00:05.00]茜さす帰路照らされど\n[00:10.00]また夜が明けてゆく\n");
            string cp = "[Am]茜さす帰路[F]照らされど\n[C]また夜が[G]明けてゆく\n";
            ReferenceScore rsCp = ReferenceScore.ParseChordText(cp, 20.0, lrc);
            Check(rsCp.UsedLyricAlignment, "ChordPro should align to LRC");
            Check(rsCp.Chords.Count == 4 && Math.Abs(rsCp.Chords[0].Start - 5.0) < 0.25 && Math.Abs(rsCp.Chords[2].Start - 10.0) < 0.25,
                "ChordPro LRC timestamps misaligned: " + rsCp.Chords[0].Start + ", " + rsCp.Chords[2].Start);

            // 4. Two-line Chords-Above-Lyrics + LRC
            string twoLine = "Am          F\n茜さす帰路照らされど\nC        G\nまた夜が明けてゆく\n";
            ReferenceScore rs2 = ReferenceScore.ParseChordText(twoLine, 20.0, lrc);
            Check(rs2.UsedLyricAlignment && rs2.Chords.Count == 4 && rs2.Chords[0].Root == 9 && rs2.Chords[3].Root == 7,
                "2-line chords-above-lyrics + LRC failed");
        }

        static void TestMetricsAndBinaryPersistence()
        {
            float[] aiPitches = new float[400];
            for (int i = 0; i < 400; i++) aiPitches[i] = float.NaN;
            // 0..1s: exact C4 (60); 1..2s: octave error C5 (72 vs ref C4); 2..3s: missed (NaN)
            for (int i = 5; i < 95; i++) aiPitches[i] = 60.05f;
            for (int i = 105; i < 195; i++) aiPitches[i] = 72.0f;
            var aiPitch = new PitchMap(aiPitches, 4.0);
            var aiChords = new ChordMap(4.0, 0, false, new List<ChordSegment> {
                new ChordSegment(0, 2, 0, ChordQuality.Major),
                new ChordSegment(2, 4, 9, ChordQuality.Minor)
            });

            var rs = new ReferenceScore("demo.mid",
                new List<MelodyNote> { new MelodyNote(0.1, 0.9, 60), new MelodyNote(1.1, 1.9, 60), new MelodyNote(2.1, 2.9, 60) },
                new List<ChordSegment> { new ChordSegment(0, 2, 0, ChordQuality.Major), new ChordSegment(2, 4, 5, ChordQuality.Major) },
                0.0, false);

            ReferenceMetrics m = rs.Evaluate(aiPitch, aiChords);
            Check(m.MelodyHitRate50c > 0.30 && m.MelodyHitRate50c < 0.37, "RPA expected ~33%, got " + m.MelodyHitRate50c);
            Check(m.MelodyOctaveErrorRate > 0.30 && m.MelodyOctaveErrorRate < 0.37, "Octave error expected ~33%, got " + m.MelodyOctaveErrorRate);
            Check(m.MelodyMissRate > 0.30 && m.MelodyMissRate < 0.37, "Miss rate expected ~33%, got " + m.MelodyMissRate);
            Check(Math.Abs(m.ChordAgreementRate - 0.50) < 0.05, "Chord WCSR expected 50%, got " + m.ChordAgreementRate);

            string bin = Path.Combine(Path.GetTempPath(), "ref-cache-" + Guid.NewGuid().ToString("N") + ".bin");
            try
            {
                rs.TimeOffset = -0.35;
                rs.Save(bin);
                ReferenceScore loaded = ReferenceScore.Load(bin);
                Check(loaded.SourceName == "demo.mid" && Math.Abs(loaded.TimeOffset + 0.35) < 1e-6 &&
                      loaded.Notes.Count == 3 && loaded.Chords.Count == 2, "ReferenceScore binary round-trip failed");
            }
            finally { if (File.Exists(bin)) File.Delete(bin); }
        }

        static void TestManualEdits()
        {
            // PitchMap octave shift & clear
            float[] p = new float[200];
            for (int i = 0; i < 200; i++) p[i] = float.NaN;
            for (int i = 20; i < 80; i++) p[i] = 60.0f;
            for (int i = 100; i < 160; i++) p[i] = 64.0f;
            var map = new PitchMap(p, 2.0) { Neural = true };
            Check(map.Notes.Count == 2 && map.Notes[0].Midi == 60, "Initial pitch map");

            PitchMap shifted = map.WithShiftedRange(0.20, 0.80, 12);
            Check(shifted.Neural && shifted.Notes.Count == 2 && shifted.Notes[0].Midi == 72 && shifted.Notes[1].Midi == 64,
                "Octave shift failed");

            PitchMap cleared = shifted.WithClearedRange(0.20, 0.80);
            Check(cleared.Neural && cleared.Notes.Count == 1 && cleared.Notes[0].Midi == 64 && float.IsNaN(cleared.At(0.5)),
                "Clear range failed");

            // ChordMap split, replace, merge
            var cm = new ChordMap(4.0, 0, false, new List<ChordSegment> {
                new ChordSegment(0, 4, 0, ChordQuality.Major)
            });
            ChordMap split = cm.WithSplitAt(0, 2.0);
            Check(split.Segments.Count == 2 && Math.Abs(split.Segments[0].End - 2.0) < 1e-6, "Chord split failed");
            ChordMap replaced = split.WithReplacedSegment(1, 9, ChordQuality.Minor);
            Check(replaced.Segments.Count == 2 && replaced.Segments[1].Root == 9 && replaced.Segments[1].Quality == ChordQuality.Minor, "Chord replace failed");
            ChordMap merged = replaced.WithMergedNext(0);
            Check(merged.Segments.Count == 1 && merged.Segments[0].Root == 0 && Math.Abs(merged.Segments[0].End - 4.0) < 1e-6, "Chord merge failed");
        }
    }
}
