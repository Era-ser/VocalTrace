using System;
using System.IO;
using System.Text;

namespace VocalTrace
{
    internal static class Midi
    {
        const int Ppq = 480;

        static void Big32(Stream output, int value)
        {
            for (int shift = 24; shift >= 0; shift -= 8) output.WriteByte((byte)(value >> shift));
        }

        static void Variable(Stream output, int value)
        {
            if (value < 0 || value > 0x0fffffff) throw new InvalidDataException("MIDI 事件间隔超出范围。");
            int shift = 0;
            while ((value >> (shift + 7)) > 0) shift += 7;
            while (shift > 0) { output.WriteByte((byte)(((value >> shift) & 127) | 128)); shift -= 7; }
            output.WriteByte((byte)(value & 127));
        }

        // Convert absolute seconds using the exact 24-bit tempo written to the file.
        // This avoids both accumulated rounding drift and snapping strokes to beats.
        sealed class Track : MemoryStream
        {
            readonly double ticksPerSecond;
            readonly double[] beats;
            int beat, last;

            public Track(int micros, double[] beats = null)
            {
                ticksPerSecond = Ppq * 1000000.0 / micros;
                this.beats = beats;
            }

            public int Tick(double seconds) { return (int)Math.Round(seconds * ticksPerSecond); }

            void Delta(int tick)
            {
                Variable(this, tick - last);
                last = tick;
            }

            public void Marker(int tick, string text)
            {
                Delta(tick);
                byte[] bytes = Encoding.UTF8.GetBytes(text);
                WriteByte(0xff); WriteByte(0x06);
                Variable(this, bytes.Length);
                Write(bytes, 0, bytes.Length);
            }

            public void Lyric(int tick, string text)
            {
                if (string.IsNullOrEmpty(text)) return;
                At(tick);
                byte[] bytes = Encoding.UTF8.GetBytes(text);
                WriteByte(0xff); WriteByte(0x05);
                Variable(this, bytes.Length);
                Write(bytes, 0, bytes.Length);
            }

            public void At(int tick)
            {
                // Beat markers preserve the actual phase and local variation, even
                // during a rest or a held vocal note. They don't sound a metronome.
                while (beats != null && beat < beats.Length && Tick(beats[beat]) <= tick)
                {
                    Marker(Tick(beats[beat]), "Beat " + (beat + 1));
                    beat++;
                }
                Delta(tick);
            }

            public void Finish(Stream output, double duration)
            {
                At(Math.Max(last, Tick(duration)));
                WriteByte(0xff); WriteByte(0x2f); WriteByte(0);
                byte[] header = { 77, 84, 114, 107 }; // MTrk
                output.Write(header, 0, header.Length);
                Big32(output, (int)Length);
                Position = 0;
                CopyTo(output);
            }
        }

        static void WriteMelody(Track track, PitchMap map, int transpose, int micros, LyricTrack lyrics = null)
        {
            byte[] tempo = { 0, 0xff, 0x51, 3, (byte)(micros >> 16), (byte)(micros >> 8), (byte)micros };
            track.Write(tempo, 0, tempo.Length);

            var lyricEvents = new System.Collections.Generic.List<System.Collections.Generic.KeyValuePair<int, string>>();
            if (lyrics != null)
            {
                if (lyrics.HasSyllables)
                {
                    for (int i = 0; i < lyrics.Syllables.Count; i++)
                        lyricEvents.Add(new System.Collections.Generic.KeyValuePair<int, string>(
                            Math.Max(0, track.Tick(lyrics.Syllables[i].Start)), lyrics.Syllables[i].Text));
                }
                else if (lyrics.HasTimedLines)
                {
                    for (int i = 0; i < lyrics.Lines.Count; i++)
                        if (lyrics.Lines[i].HasTimestamp && !string.IsNullOrEmpty(lyrics.Lines[i].Text))
                            lyricEvents.Add(new System.Collections.Generic.KeyValuePair<int, string>(
                                Math.Max(0, track.Tick(lyrics.Lines[i].Time)), LyricTokenizer.StripRubyAndChords(lyrics.Lines[i].Text)));
                }
                lyricEvents.Sort(delegate(System.Collections.Generic.KeyValuePair<int, string> a, System.Collections.Generic.KeyValuePair<int, string> b)
                { return a.Key.CompareTo(b.Key); });
            }

            int last = 0, lyIdx = 0;
            foreach (MelodyNote n in map.Notes)
            {
                byte note = (byte)Math.Max(0, Math.Min(127, n.Midi + transpose));
                int on = Math.Max(last, track.Tick(n.Start));
                int off = Math.Max(on + 1, track.Tick(n.End));
                while (lyIdx < lyricEvents.Count && lyricEvents[lyIdx].Key <= on)
                {
                    int lt = Math.Max(last, lyricEvents[lyIdx].Key);
                    track.Lyric(lt, lyricEvents[lyIdx].Value);
                    last = lt;
                    lyIdx++;
                }
                on = Math.Max(last, on);
                off = Math.Max(on + 1, off);
                track.At(on); track.WriteByte(0x90); track.WriteByte(note); track.WriteByte(88);
                while (lyIdx < lyricEvents.Count && lyricEvents[lyIdx].Key < off)
                {
                    int lt = Math.Max(on, lyricEvents[lyIdx].Key);
                    track.Lyric(lt, lyricEvents[lyIdx].Value);
                    lyIdx++;
                }
                track.At(off); track.WriteByte(0x80); track.WriteByte(note); track.WriteByte(0);
                last = off;
            }
            while (lyIdx < lyricEvents.Count)
            {
                int lt = Math.Max(last, lyricEvents[lyIdx].Key);
                track.Lyric(lt, lyricEvents[lyIdx].Value);
                last = lt;
                lyIdx++;
            }
        }

        static void WriteStrum(Track track, byte[] notes, int count, StrumEvent stroke, int off)
        {
            int on = track.Tick(stroke.Time);
            if (on >= off) return; // No room for a note if two attacks round to one tick.
            int spread = Math.Max(0, Math.Min(off - on - 1, track.Tick(stroke.Time + stroke.Spread) - on));
            byte velocity = (byte)Math.Max(1, Math.Min(127, stroke.Velocity));
            for (int i = 0; i < count; i++)
            {
                track.At(on + (int)Math.Round(i * (double)spread / Math.Max(1, count - 1)));
                track.WriteByte(0x91);
                track.WriteByte(notes[stroke.Up ? count - 1 - i : i]);
                track.WriteByte(velocity);
            }
            // Stop the previous stroke before re-triggering the same strings.
            for (int i = 0; i < count; i++)
            {
                track.At(off); track.WriteByte(0x81); track.WriteByte(notes[i]); track.WriteByte(0);
            }
        }

        static void WriteGuitar(Track track, ChordMap chords, int transpose, int capo, RhythmMap rhythm, bool fillMissing)
        {
            track.WriteByte(0); track.WriteByte(0xC1); track.WriteByte(25); // Acoustic steel guitar.
            byte[] notes = new byte[6];
            foreach (ChordSegment seg in chords.Segments)
            {
                if (seg.IsRest) continue;
                track.Marker(track.Tick(seg.Start), ChordMap.FormatChord(seg.Root, seg.Quality, transpose));
                var v = GuitarChordLibrary.GetVoicing(seg.Root + transpose - capo, seg.Quality);
                int count = 0;
                for (int s = 0; s < 6; s++)
                {
                    if (v.Frets[s] < 0) continue;
                    int pitch = GuitarChordLibrary.OpenStringMidi[s] + capo + v.Frets[s];
                    notes[count++] = (byte)Math.Max(0, Math.Min(127, pitch));
                }

                int first = ChordMap.FirstStrum(rhythm, seg.Start), end = ChordMap.FirstStrum(rhythm, seg.End);
                if (first == end && fillMissing)
                {
                    // Retain the original six-tick (6.25 ms) spacing when no stroke was detected.
                    var fallback = new StrumEvent(seg.Start, (count - 1) * .00625, false, 68);
                    WriteStrum(track, notes, count, fallback, track.Tick(seg.End));
                }
                for (int i = first; i < end; i++)
                {
                    double stop = i + 1 < end ? rhythm.Strums[i + 1].Time : seg.End;
                    WriteStrum(track, notes, count, rhythm.Strums[i], track.Tick(stop));
                }
            }
        }

        static void WriteScore(Stream output, PitchMap map, ChordMap chords, int transpose, int capo, RhythmMap rhythm, bool fillMissing = true, LyricTrack lyrics = null)
        {
            bool guitar = chords != null && chords.ChordCount != 0;
            double period = rhythm != null && rhythm.Bpm > 0 ? Math.Round(60000000.0 / rhythm.Bpm) : 0;
            int micros = period >= 1 && period <= 0xffffff ? (int)period : 500000; // 120 BPM if unknown.
            byte[] header = { 77, 84, 104, 100, 0, 0, 0, 6, 0, (byte)(guitar ? 1 : 0),
                              0, (byte)(guitar ? 2 : 1), (byte)(Ppq >> 8), (byte)(Ppq & 255) };
            output.Write(header, 0, header.Length);
            using (var melody = new Track(micros, rhythm == null ? null : rhythm.Beats))
            {
                WriteMelody(melody, map, transpose, micros, lyrics);
                melody.Finish(output, map.Duration);
            }
            if (guitar)
            {
                using (var accompaniment = new Track(micros))
                {
                    WriteGuitar(accompaniment, chords, transpose, capo, rhythm, fillMissing);
                    accompaniment.Finish(output, chords.Duration);
                }
            }
        }

        public static void Write(Stream output, PitchMap map, int transpose = 0)
        {
            WriteScore(output, map, null, transpose, 0, null);
        }

        public static void Save(string file, PitchMap map)
        {
            SaveMelody(file, map, 0);
        }

        public static void SaveMelody(string file, PitchMap map, int transpose, RhythmMap rhythm = null, LyricTrack lyrics = null)
        {
            SaveWithChords(file, map, null, transpose, 0, rhythm, true, lyrics);
        }

        public static void SaveWithChords(string file, PitchMap map, ChordMap chords,
                                          int transpose = 0, int capo = 0, RhythmMap rhythm = null, bool fillMissing = true, LyricTrack lyrics = null)
        {
            string temp = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(file)),
                                       ".vocaltrace-" + Guid.NewGuid().ToString("N") + ".tmp");
            try
            {
                using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write))
                    WriteScore(stream, map, chords, transpose, capo, rhythm, fillMissing, lyrics);
                if (File.Exists(file)) File.Replace(temp, file, null);
                else File.Move(temp, file);
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }
        }
    }
}
