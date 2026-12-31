using System;
using System.Collections.Generic;
using System.IO;
using NAudio.Midi;

namespace VocalTrace
{
    internal static class RhythmExportTests
    {
        static void Check(bool ok, string message)
        {
            if (!ok) throw new Exception(message);
        }

        static List<NoteOnEvent> Notes(MidiFile file, int track)
        {
            var result = new List<NoteOnEvent>();
            foreach (var e in file.Events[track])
            {
                var n = e as NoteOnEvent;
                if (n == null || n.Velocity == 0) continue;
                Check(n.OffEvent != null && n.OffEvent.AbsoluteTime > n.AbsoluteTime, "Missing MIDI note off");
                result.Add(n);
            }
            return result;
        }

        static double CheckClock(MidiFile file, RhythmMap rhythm)
        {
            var tempo = file.Events[0][0] as TempoEvent;
            Check(tempo != null && Math.Abs(tempo.Tempo - rhythm.Bpm) < .001, "Wrong MIDI tempo");
            double tick = tempo.MicrosecondsPerQuarterNote / (1000000.0 * file.DeltaTicksPerQuarterNote);
            int beat = 0;
            foreach (var e in file.Events[0])
            {
                var text = e as TextEvent;
                if (text == null || text.MetaEventType != MetaEventType.Marker) continue;
                Check(Math.Abs(text.AbsoluteTime * tick - rhythm.Beats[beat]) <= tick * .51, "Beat marker shifted");
                beat++;
            }
            Check(beat == rhythm.Beats.Length, "Missing beat in a rest or held note");
            var melody = Notes(file, 0);
            Check(melody.Count == 1 && melody[0].NoteNumber == 63 &&
                  Math.Abs(melody[0].AbsoluteTime * tick - .169) < .001 &&
                  Math.Abs(melody[0].OffEvent.AbsoluteTime * tick - 1.986) < .001, "Vocal timing or transposition changed");
            return tick;
        }

        static void CheckStroke(List<NoteOnEvent> notes, int start, int[] pitches, int velocity,
                                double tick, double onset, double spread, double stop)
        {
            for (int i = 0; i < pitches.Length; i++)
            {
                NoteOnEvent note = notes[start + i];
                Check(note.NoteNumber == pitches[i] && note.Velocity == velocity, "Strum order, capo or dynamics");
                double expected = onset + i * spread / (pitches.Length - 1);
                Check(Math.Abs(note.AbsoluteTime * tick - expected) <= tick * 1.1, "Strum onset or sweep changed");
                Check(Math.Abs(note.OffEvent.AbsoluteTime * tick - stop) < tick, "Strumming overlapped another chord");
            }
        }

        public static void Run()
        {
            string path = Path.Combine(Path.GetTempPath(), "rhythm-export-" + Guid.NewGuid().ToString("N") + ".mid");
            try
            {
                var pitches = new float[460];
                for (int i = 0; i < pitches.Length; i++) pitches[i] = float.NaN;
                var map = new PitchMap(pitches, 4.6);
                map.Notes.Add(new MelodyNote(.169, 1.986, 60));
                var chords = new ChordMap(4.6, 0, false, new List<ChordSegment> {
                    new ChordSegment(0, .2, -1, ChordQuality.Major),
                    new ChordSegment(.2, 2, 0, ChordQuality.Major),
                    new ChordSegment(2, 3.2, 7, ChordQuality.Major),
                    new ChordSegment(3.2, 3.7, -1, ChordQuality.Major),
                    new ChordSegment(3.7, 4.6, 9, ChordQuality.Minor)
                });
                var rhythm = new RhythmMap(4.6, 95.75,
                    new[] { .104, .730, 1.357, 1.984, 2.610, 3.239, 3.865, 4.480 },
                    new[] {
                        new StrumEvent(.080, .012, true, 50),  // rest
                        new StrumEvent(.257, .036, false, 110),
                        new StrumEvent(.940, .020, true, 58),
                        new StrumEvent(1.524, .032, false, 74),
                        new StrumEvent(1.955, .075, true, 87), // clip at chord boundary
                        new StrumEvent(2, .025, true, 82),
                        new StrumEvent(2.751, .044, false, 94),
                        new StrumEvent(3.2, .021, false, 97)   // rest
                    });
                Midi.SaveWithChords(path, map, chords, 3, 3, rhythm);
                var file = new MidiFile(path, true);
                double tick = CheckClock(file, rhythm);
                var notes = Notes(file, 1);
                Check(notes.Count == 37, "Wrong number of strokes or a rest was played");
                int[] c = { 51, 55, 58, 63, 67 }, upC = { 67, 63, 58, 55, 51 };
                CheckStroke(notes, 0, c, 110, tick, .257, .036, .940);
                CheckStroke(notes, 5, upC, 58, tick, .940, .020, 1.524);
                CheckStroke(notes, 10, c, 74, tick, 1.524, .032, 1.955);
                CheckStroke(notes, 15, upC, 87, tick, 1.955, .045 - tick, 2);
                CheckStroke(notes, 20, new[] { 70, 62, 58, 53, 50, 46 }, 82, tick, 2, .025, 2.751);
                CheckStroke(notes, 26, new[] { 46, 50, 53, 58, 62, 70 }, 94, tick, 2.751, .044, 3.2);
                CheckStroke(notes, 32, new[] { 48, 55, 60, 63, 67 }, 68, tick, 3.7, .025, 4.6);

                string text = chords.ExportSheet("Rhythm", 3, 3, LyricTrack.Parse("[00:00.20]测试歌词"), rhythm);
                Check(text.Contains("BPM") && text.Contains("拍点  00:00.104") && text.Contains("↓00:00.257(110)") &&
                      text.Contains("↑00:00.940(58)") && text.Contains("段首补一次下扫") && !text.Contains("↓00:03.200") &&
                      text.Contains("测试歌词") && text.Contains("x 3 2 0 1 0"), "Text beat, strum or fingering export");
                Midi.SaveWithChords(path, map, chords, 3, 3, rhythm, false);
                Check(Notes(new MidiFile(path, true), 1).Count == 32 &&
                    chords.ExportSheet("Rhythm", 3, 3, null, rhythm, false).Contains("吉他轨留空"), "Detected-only export");
                Midi.SaveMelody(path, map, 3, rhythm);
                CheckClock(new MidiFile(path, true), rhythm);
                var unknown = new RhythmMap(4.6, 0, new double[0], new StrumEvent[0]);
                Midi.SaveWithChords(path, map, chords, 3, 3, unknown);
                var fallback = new MidiFile(path, true);
                Check(((TempoEvent)fallback.Events[0][0]).MicrosecondsPerQuarterNote == 500000 &&
                      Notes(fallback, 1).Count == 16, "No-rhythm fallback");
                Midi.SaveWithChords(path, map, chords, 3, 3, unknown, false);
                Check(Notes(new MidiFile(path, true), 1).Count == 0, "Inserted a stroke despite disabled fallback");
                Console.WriteLine("PASS: detected tempo, beat markers, unquantized up/down strums, velocity, spread, rests and sheet.");
            }
            finally { File.Delete(path); }
        }
    }
}
