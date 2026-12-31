using System;
using System.Collections;
using System.Diagnostics;
using System.Drawing;
using System.Reflection;
using System.Threading.Tasks;
using System.Windows.Forms;
using NAudio.Midi;
using NAudio.Wave;
using System.IO;

// Runs the release EXE in a transparent test window. Playback is muted at the
// provider, leaving the user's Windows audio volume and microphone untouched.
internal static class StudioTests
{
    const BindingFlags Members=BindingFlags.Public|BindingFlags.NonPublic|BindingFlags.Instance;
    static object Field(object o,string name) { return o.GetType().GetField(name,Members).GetValue(o); }
    static object Call(object o,string name,params object[] args) { return o.GetType().GetMethod(name,Members).Invoke(o,args); }
    static double Position(object transport) {return (double)transport.GetType().GetProperty("Position").GetValue(transport,null);}
    static void Check(bool result,string message) {if(!result) throw new Exception(message);}
    static void Capture(Form ui, string path)
    {
        var deck=(Panel)Field(ui,"deck");
        using(var bmp=new Bitmap(deck.Width,deck.Height)) {
            using(var graphics=ui.CreateGraphics()) bmp.SetResolution(graphics.DpiX,graphics.DpiY);
            deck.DrawToBitmap(bmp,new Rectangle(Point.Empty,bmp.Size));
            bmp.Save(path,System.Drawing.Imaging.ImageFormat.Png);
        }
    }
    static async Task UntilLoaded(Form f)
    {
        var time=Stopwatch.StartNew();
        while(Field(f,"analysis")!=null && time.ElapsedMilliseconds<90000) await Task.Delay(55);
        Check(Field(f,"analysis")==null,"Import timed out");
    }
    [STAThread]
    static int Main(string[] args)
    {
        Application.EnableVisualStyles(); Application.SetCompatibleTextRenderingDefault(false);
        Assembly app=Assembly.LoadFrom(Path.Combine(AppDomain.CurrentDomain.BaseDirectory,"VocalTrace.exe"));
        var ui=(Form)Activator.CreateInstance(app.GetType("VocalTrace.Studio"),new object[]{null,0f});
        int code=0;
        ui.Opacity=0; ui.ShowInTaskbar=false;
        ui.Shown+=async delegate {
            try {
                // Allow the form to bind its normal UI synchronization context first.
                await Task.Yield();
                string demo=Path.Combine(AppDomain.CurrentDomain.BaseDirectory,"tests","strum-demo.wav");
                Call(ui,"OpenSong",demo,true);
                await UntilLoaded(ui);
                var guitar=Field(ui,"song");
                Check(guitar!=null,"Guitar import failed");
                var groove=Field(guitar,"Rhythm");
                Check(((IList)Field(groove,"Strums")).Count>=21 && ((IList)Field(groove,"Beats")).Count==16,
                    "Guitar demo lost strums or beats after separation");
                Check(((Control)Field(ui,"caption")).Text.Contains("BPM"),"No tempo display");
                Call(Field(ui,"transport"),"Seek",2.76);
                Call(ui,"RenderTime");
                if(args.Length>2) Capture(ui,args[2]);
                Console.WriteLine("PASS: guitar demo, separated accompaniment, detected beat grid and strum lane.");
                Call(ui,"OpenSong",Path.GetFullPath(args[0]),true);
                await UntilLoaded(ui);
                object song=Field(ui,"song"); Check(song!=null,"No loaded song");
                object map=Field(song,"Map");
                Check((bool)map.GetType().GetProperty("Neural").GetValue(map,null),"Neural tracking missing from release build");
                object rhythm=Field(song,"Rhythm");
                object chart=Field(ui,"chart");
                Check(rhythm!=null && ReferenceEquals(rhythm,Field(chart,"Rhythm")),"Timeline missing rhythm");
                Call(ui,"BuildGuitarMenu");
                var guitarMenu=(ContextMenuStrip)Field(ui,"guitarMenu");
                var toggle=(ToolStripMenuItem)guitarMenu.Items[1];
                toggle.PerformClick();
                Check(!(bool)Field(chart,"ShowRhythm"),"Hide beat grid");
                toggle.PerformClick();
                Check((bool)Field(chart,"ShowRhythm"),"Show beat grid");
                var fill=guitarMenu.Items["FillMissingStrums"];
                fill.PerformClick();
                Check(!(bool)Field(ui,"fillMissingStrums"),"Detected strokes only");
                fill.PerformClick();
                Check((bool)Field(ui,"fillMissingStrums"),"Restore MIDI fallback");
                object chords=Field(song,"Chords"); Check(chords!=null,"No recognized guitar chords");
                IList chordSegs=(IList)Field(chords,"Segments"); Check(chordSegs.Count>0,"Empty guitar chord segments");
                Check((int)Field(chords,"ChordCount")>0,"Expected a real chord, not just rests");
                var displayMenu=(ContextMenuStrip)Field(ui,"displayMenu");
                var delayItem=(ToolStripMenuItem)displayMenu.Items["MicDelay"];
                delayItem.DropDownItems[2].PerformClick();
                Check((int)Field(ui,"micDelayMs")==50,"Extra microphone delay");
                delayItem.DropDownItems[0].PerformClick();
                Call(ui,"SetCapo",2,false); Call(ui,"SetCapo",0,false);
                double duration=(double)Field(map,"Duration");
                object transport=Field(ui,"transport");
                Call(transport,"Seek",2.3); Call(ui,"RenderTime");
                Check(Math.Abs(Position(transport)-2.3)<.002,"Paused seek");
                Call(ui,"Switch",true); Check(Math.Abs(Position(transport)-2.3)<.002,"Paused switch");
                Call(ui,"SwitchTrack",2); Check(Math.Abs(Position(transport)-2.3)<.002,"Paused switch to accompaniment");
                Call(ui,"Switch",false);
                // Test AB loop and speed/transpose properties
                transport.GetType().GetProperty("LoopStart").SetValue(transport, 3.5, null);
                transport.GetType().GetProperty("LoopEnd").SetValue(transport, 7.5, null);
                Check((bool)transport.GetType().GetProperty("LoopActive").GetValue(transport, null), "AB LoopActive");
                transport.GetType().GetProperty("Speed").SetValue(transport, 0.85, null);
                transport.GetType().GetProperty("Transpose").SetValue(transport, -2, null);
                transport.GetType().GetProperty("Speed").SetValue(transport, 1.0, null);
                transport.GetType().GetProperty("Transpose").SetValue(transport, 0, null);
                Call(transport,"ClearLoop");
                if(WaveOut.DeviceCount>0)
                {
                    Call(ui,"Toggle"); await Task.Delay(340);
                    double p=Position(transport);
                    Check(p>2.38 && p<3.4,"Hardware playback clock did not advance");
                    Call(ui,"Toggle"); double parked=Position(transport); await Task.Delay(160);
                    Check(Math.Abs(parked-Position(transport))<.002,"Pause drift");
                    Call(ui,"Toggle"); Call(transport,"Seek",5.5); await Task.Delay(160);
                    p=Position(transport);
                    Check(p>=5.5 && p<6.3,"Playing seek");
                    Call(ui,"Switch",true);
                    double afterSwitch = Position(transport);
                    Check(Math.Abs(afterSwitch-p)<.3,"Switch skipped time: before="+p.ToString("F3")+" after="+afterSwitch.ToString("F3")+" status="+((Control)Field(ui,"status")).Text);
                    Call(transport,"Seek",duration-.18); await Task.Delay(650);
                    Check(Math.Abs(duration-Position(transport))<.02,"End-of-file cursor");
                    Call(ui,"Toggle"); await Task.Delay(160);
                    Check(Position(transport)<1,"Replay from start");
                    Call(ui,"ToggleOrderMode");
                    Call(ui,"ToggleOrderMode"); // Repeat the song on natural EOF.
                    Call(transport,"Seek",duration-.18); await Task.Delay(650);
                    Check((bool)transport.GetType().GetProperty("Playing").GetValue(transport,null) &&
                          Position(transport)<1,"Single-song loop at EOF");
                    Call(ui,"ToggleOrderMode");
                    transport.GetType().GetProperty("LoopStart").SetValue(transport,duration-1.4,null);
                    transport.GetType().GetProperty("LoopEnd").SetValue(transport,duration,null);
                    Call(transport,"Seek",duration-.18); await Task.Delay(650);
                    Check(Position(transport)<duration-.3 && Position(transport)>=duration-1.4 &&
                          (bool)transport.GetType().GetProperty("Playing").GetValue(transport,null),"AB loop ending at EOF");
                    Call(transport,"ClearLoop");
                    Call(ui,"Toggle");
                    Console.WriteLine("PASS: output clock, pause, seek, stem switching, EOF, replay, single and AB loops (muted).");
                }
                else Console.WriteLine("No output device: paused positioning and source switching tested.");
                string midi=Path.GetTempFileName();
                try {
                    app.GetType("VocalTrace.Midi").GetMethod("Save").Invoke(null,new[]{midi,map});
                    var parsed=new MidiFile(midi,true);
                    IList notes=(IList)Field(map,"Notes"); int count=0;
                    foreach(var ev in parsed.Events[0]) {
                        NoteOnEvent on=ev as NoteOnEvent;
                        if(on==null || on.Velocity==0) continue;
                        object expected=notes[count++];
                        Check(on.NoteNumber==(int)Field(expected,"Midi"),"MIDI pitch mismatch");
                        Check(Math.Abs(on.AbsoluteTime/960.0-(double)Field(expected,"Start"))<.001,"MIDI start");
                        Check(Math.Abs(on.OffEvent.AbsoluteTime/960.0-(double)Field(expected,"End"))<.001,"MIDI end");
                    }
                    Check(count==notes.Count && parsed.DeltaTicksPerQuarterNote==480,"Missing MIDI notes");
                    Console.WriteLine("PASS: exported MIDI round trip, all "+count+" note pitches and timestamps.");
                } finally { File.Delete(midi); }
                Call(ui,"Switch",false); Call(transport,"Seek",Math.Min(6.1,duration/1.5)); Call(ui,"RenderTime");
                // Add sample lyrics, AB loop markers and simulated user sung trace for the preview image
                object chartObj = Field(ui, "chart");
                object seekObj = Field(ui, "seek");
                object sessionObj = Field(ui, "session");
                var parseLrc = app.GetType("VocalTrace.LyricTrack").GetMethod("Parse");
                object demoLrc = parseLrc.Invoke(null, new object[] {
                    "[00:02.50]<00:02.95>Slow <00:03.40>mo<00:03.65>tion <00:03.90>dream <00:04.45>in <00:04.60>the <00:05.05>mid<00:05.35>night <00:05.60>light\n" +
                    "[00:05.90]<00:06.10>Hold <00:06.70>ev<00:07.05>ery <00:07.50>note <00:08.05>till <00:08.35>the <00:08.60>morn<00:08.90>ing\n" +
                    "[00:09.10]Tracing the melody line by line\n", null });
                demoLrc = demoLrc.GetType().GetMethod("WithAttachedPitches").Invoke(demoLrc, new[] { map });
                chartObj.GetType().GetField("Lyrics").SetValue(chartObj, demoLrc);
                Call(ui, "UpdateLyricButton");
                chartObj.GetType().GetField("LoopStart").SetValue(chartObj, 4.0);
                chartObj.GetType().GetField("LoopEnd").SetValue(chartObj, 8.0);
                seekObj.GetType().GetField("LoopStart").SetValue(seekObj, 4.0);
                seekObj.GetType().GetField("LoopEnd").SetValue(seekObj, 8.0);
                chartObj.GetType().GetField("MicActive").SetValue(chartObj, true);
                var atMethod = map.GetType().GetMethod("At");
                var recMethod = sessionObj.GetType().GetMethod("Record");
                for (double t = 3.2; t <= 6.1; t += 0.01) {
                    float rp = (float)atMethod.Invoke(map, new object[] { t });
                    if (!float.IsNaN(rp)) {
                        float up = rp + (float)(0.22 * Math.Sin(t * 4.5));
                        recMethod.Invoke(sessionObj, new object[] { t, up, rp });
                    }
                }
                float curRef = (float)atMethod.Invoke(map, new object[] { 6.1 });
                if (!float.IsNaN(curRef)) chartObj.GetType().GetField("LiveUserMidi").SetValue(chartObj, curRef + 0.14f);

                // Test ReferenceScore overlay + manual chord/octave edit (keeping disk cache clean afterwards)
                var rsType = app.GetType("VocalTrace.ReferenceScore");
                var parseChordText = rsType.GetMethod("ParseChordText");
                object demoRefChords = parseChordText.Invoke(null, new object[] {
                    "0.00 4.40 F\n4.40 6.50 F\n6.50 8.90 C\n8.90 9.60 Dm7\n9.60 12.00 G\n", duration, demoLrc, chords, "demo-ref.lab"
                });
                // Build a combined ReferenceScore with both melody notes (mirroring AI notes) and reference chords
                var refNotesList = Activator.CreateInstance(typeof(System.Collections.Generic.List<>).MakeGenericType(app.GetType("VocalTrace.MelodyNote")));
                IList aiNotesForRef = (IList)Field(map, "Notes");
                var addRefNote = refNotesList.GetType().GetMethod("Add");
                for (int i = 0; i < aiNotesForRef.Count; i++) addRefNote.Invoke(refNotesList, new[] { aiNotesForRef[i] });
                object demoRef = Activator.CreateInstance(rsType, new object[] { "标准对照谱.mid", refNotesList, Field(demoRefChords, "Chords"), 0.0, false });
                Call(ui, "ApplyReferenceScore", demoRef);
                Check(ReferenceEquals(Field(chartObj, "Reference"), demoRef), "Reference overlay missing from PitchChart");

                // Test playlist UI open + enqueue without interrupting active song
                object playlistObj = Field(ui, "playlist");
                IList plItems = (IList)Field(playlistObj, "Items");
                Check(plItems.Count >= 1, "Loaded song should appear in playlist");
                Call(ui, "TogglePlaylist");
                Call(ui, "ToggleOrderMode");
                // Add a couple of display-only sample entries to verify playlist sidebar rendering
                var itemType = app.GetType("VocalTrace.PlaylistItem");
                object item2 = Activator.CreateInstance(itemType, new object[] { Path.Combine(Path.GetDirectoryName(Path.GetFullPath(args[0])), "茜さす帰路照らされど.flac"), true });
                itemType.GetField("State").SetValue(item2, Enum.Parse(app.GetType("VocalTrace.PlaylistItemState"), "Ready"));
                itemType.GetField("MetaInfo").SetValue(item2, "G 调 · 04:08");
                plItems.Add(item2);
                object item3 = Activator.CreateInstance(itemType, new object[] { Path.Combine(Path.GetDirectoryName(Path.GetFullPath(args[0])), "丸の内サディスティック.ape"), true });
                itemType.GetField("State").SetValue(item3, Enum.Parse(app.GetType("VocalTrace.PlaylistItemState"), "Analyzing"));
                itemType.GetField("Progress").SetValue(item3, 62);
                plItems.Add(item3);
                Call(ui, "UpdatePlaylistButton");
                Call(ui, "Arrange");
                if(args.Length>1) Capture(ui,args[1]);

                // Clean up synthetic test reference from cache so audio_example.mp3 cache stays pristine
                song.GetType().GetField("Reference").SetValue(song, null);
                chartObj.GetType().GetField("Reference").SetValue(chartObj, null);
                app.GetType("VocalTrace.Analysis").GetMethod("SaveReferenceEdit", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public).Invoke(null, new[] { song });

                Call(ui,"OpenSong",Path.GetFullPath(args[0]),true); Call(ui,"CancelJob"); await UntilLoaded(ui);
                Check(ReferenceEquals(Field(ui,"song"),song),"Cancel replaced previous song");
                Console.WriteLine("PASS: release window, real MP3 import, cancellation retains active song.");
            }
            catch(Exception ex) { code=1; Console.WriteLine(ex.ToString()); }
            finally { ui.Close(); }
        };
        using(ui) Application.Run(ui);
        return code;
    }
}
