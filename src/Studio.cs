using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace VocalTrace
{
    internal sealed class ActionButton : Button
    {
        public bool Accent, Selected;
        bool hover;
        public ActionButton()
        {
            FlatStyle=FlatStyle.Flat; FlatAppearance.BorderSize=0;
            SetStyle(ControlStyles.UserPaint|ControlStyles.AllPaintingInWmPaint|ControlStyles.OptimizedDoubleBuffer,true);
            Cursor=Cursors.Hand; Font=Style.Typeface(9.2f,true);
        }
        protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); hover=true; Invalidate(); }
        protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); hover=false; Invalidate(); }
        protected override void OnPaint(PaintEventArgs e)
        {
            if(Width<3 || Height<3) return;
            var g=e.Graphics; float s=g.DpiX/96; g.SmoothingMode=SmoothingMode.AntiAlias;
            g.Clear(Parent==null?Style.Page:Parent.BackColor);
            Color fill=Accent?Style.Gold:Selected?Color.FromArgb(43,79,79):Style.Surface;
            if(hover && Enabled) fill=ControlPaint.Light(fill,.13f);
            if(!Enabled) fill=Color.FromArgb(25,37,46);
            using(var path=Style.Round(new RectangleF(.6f,.6f,Width-1.2f,Height-1.2f),6*s))
            using(var b=new SolidBrush(fill))
            using(var p=new Pen(Selected && Enabled?Style.Mint:Accent && Enabled?fill:Style.Border))
            { g.FillPath(b,path); g.DrawPath(p,path); }
            Color fg=!Enabled?Color.FromArgb(115,131,141):Accent?Style.Page:Selected?Style.Mint:Style.Ink;
            TextRenderer.DrawText(g,Text,Font,ClientRectangle,fg,TextFormatFlags.HorizontalCenter|TextFormatFlags.VerticalCenter|TextFormatFlags.SingleLine|TextFormatFlags.NoPrefix);
            if(Focused && ShowFocusCues) ControlPaint.DrawFocusRectangle(g,Rectangle.Inflate(ClientRectangle,-4,-4),fg,fill);
        }
    }

    internal sealed class Studio : Form
    {
        [DllImport("dwmapi.dll")] static extern int DwmFlush();
        [DllImport("dwmapi.dll")] static extern int DwmIsCompositionEnabled(out bool enabled);
        [DllImport("winmm.dll")] static extern uint timeBeginPeriod(uint ms);
        [DllImport("winmm.dll")] static extern uint timeEndPeriod(uint ms);

        static readonly string[] KeyNames={"C","C♯","D","D♯","E","F","F♯","G","G♯","A","A♯","B"};
        readonly Panel viewport=new Panel(), deck=new Panel();
        readonly PitchChart chart=new PitchChart();
        readonly SeekBar seek=new SeekBar();
        readonly PlaylistPanel playlist=new PlaylistPanel();
        readonly ActionButton import, dry, lrcBtn, refBtn, liveBtn, micBtn, listBtn, play, mix, voice, acc, abBtn, guitarBtn, speedBtn, keyBtn, displayBtn, scaleBtn, zoom, export, cancel;
        readonly Label brand, english, caption, title, status, time, trackCaption;
        readonly ProgressBar meter=new ProgressBar();
        readonly System.Windows.Forms.Timer tick=new System.Windows.Forms.Timer();
        readonly ManualResetEventSlim vsyncWake=new ManualResetEventSlim(false);
        Thread vsyncThread;
        volatile bool vsyncStop, vsyncActive;
        int vsyncPending;
        bool timerPeriodActive;
        readonly Transport transport;
        MicrophoneMonitor mic=new MicrophoneMonitor();
        MicrophoneMonitor loopbackMon=new MicrophoneMonitor();
        LivePitchTrack liveTrack=new LivePitchTrack();
        LivePitchTrack loopbackTrack=new LivePitchTrack();
        double dualScoreSum;
        int dualScoredFrames;
        readonly ContextMenuStrip zoomMenu=new ContextMenuStrip();
        readonly ContextMenuStrip speedMenu=new ContextMenuStrip();
        readonly ContextMenuStrip transposeMenu=new ContextMenuStrip();
        readonly ContextMenuStrip displayMenu=new ContextMenuStrip();
        readonly ContextMenuStrip scaleMenu=new ContextMenuStrip();
        readonly ContextMenuStrip liveMenu=new ContextMenuStrip();
        readonly ContextMenuStrip guitarMenu=new ContextMenuStrip();
        readonly ContextMenuStrip refMenu=new ContextMenuStrip();
        readonly ContextMenuStrip lyricMenu=new ContextMenuStrip();
        readonly ContextMenuStrip editMenu=new ContextMenuStrip();
        readonly float dpi;
        readonly bool persistPlaylist;
        Song song;
        PitchSession session;
        CancellationTokenSource analysis;
        CancellationTokenSource bgAnalysis;
        PlaylistItem bgItem;
        int pendingPlayIndex=-1;
        bool showPlaylist;
        bool autoPlayAfterLoad;
        int trackMode; // 0=mix, 1=voice, 2=accompaniment
        int micDelayMs;
        bool fillMissingStrums=true;
        bool liveMode, livePaused, scaleUserTouched;
        LiveInputSource liveSource=LiveInputSource.Microphone;
        int selectedMicIndex;
        string selectedLoopbackDeviceId;
        bool loopbackVocalFocus = true;
        bool dualOctaveEquivalent;
        double liveElapsedBase, liveClockStart, liveViewSeconds;
        string lastLiveTimeText="";
        bool HasChords { get { return song!=null && song.Chords!=null && song.Chords.ChordCount>0; } }
        bool ready, resumeAfterDrag, closing;
        double lastPosition=-1;
        int lastSeekPixel=-1;
        bool lastPlaying;

        public Studio(string initialFile=null,float gain=1f)
        {
            Text="声迹 · VocalTrace 2.0"; Font=Style.Typeface(10,false);
            persistPlaylist = gain > 0f;
            StartPosition=FormStartPosition.CenterScreen; AutoScaleMode=AutoScaleMode.None;
            using(Graphics g=CreateGraphics()) dpi=g.DpiX/96;
            using(var icon=Icon.ExtractAssociatedIcon(Application.ExecutablePath))
                if(icon!=null) Icon=(Icon)icon.Clone();
            transport=new Transport(gain);
            BackColor=Style.Page; viewport.Dock=DockStyle.Fill; viewport.AutoScroll=true;
            Controls.Add(viewport); viewport.Controls.Add(deck); deck.BackColor=Style.Page;
            deck.Paint+=PaintChrome;

            brand=LabelOf("声迹",16,true,Style.Ink);
            english=LabelOf("VocalTrace",10,false,Style.Muted);
            listBtn=ButtonOf("播放列表",false,TogglePlaylist);
            liveBtn=ButtonOf("实时测音 ▾",false,delegate { BuildLiveMenu(); liveMenu.Show(liveBtn,new Point(0,liveBtn.Height)); });
            micBtn=ButtonOf("跟唱",false,ToggleMic);
            refBtn=ButtonOf("对照谱 ▾",false,delegate { BuildReferenceMenu(); refMenu.Show(refBtn,new Point(0,refBtn.Height)); });
            lrcBtn=ButtonOf("歌词 ▾",false,delegate { BuildLyricMenu(); lyricMenu.Show(lrcBtn,new Point(0,lrcBtn.Height)); });
            dry=ButtonOf("导入干声",false,delegate { Pick(false); });
            import=ButtonOf("导入歌曲",true,delegate { Pick(true); });

            caption=LabelOf("人声练习",9,true,Style.Mint);
            caption.AutoEllipsis=true;
            title=LabelOf("人声音高谱",22,true,Style.Ink); title.AutoEllipsis=true;
            trackCaption=LabelOf("试听音轨",9,false,Style.Muted);
            mix=ButtonOf("原曲",false,delegate { SwitchTrack(0); });
            voice=ButtonOf("人声",false,delegate { SwitchTrack(1); });
            acc=ButtonOf("伴奏",false,delegate { SwitchTrack(2); });

            deck.Controls.Add(chart); deck.Controls.Add(seek); deck.Controls.Add(playlist);
            playlist.Visible=false;
            playlist.ItemActivated+=ActivatePlaylistItem;
            playlist.ItemRemoved+=RemovePlaylistItem;
            playlist.AddRequested+=delegate { PickToPlaylist(true); };
            playlist.ClearRequested+=ClearPlaylist;
            playlist.PrevRequested+=delegate { StepPlaylist(-1,true); };
            playlist.NextRequested+=delegate { StepPlaylist(1,true); };
            playlist.OrderModeToggled+=ToggleOrderMode;
            playlist.OpenCacheRequested+=OpenCacheFolder;
            playlist.ClearCacheRequested+=ConfirmClearCache;

            play=ButtonOf("播放",true,Toggle);
            time=LabelOf("00:00.0  /  00:00.0",10.5f,false,Style.Ink);
            time.Font=new Font("Consolas",10.5f,FontStyle.Regular);
            abBtn=ButtonOf("AB: 设A点",false,CycleLoop);
            guitarBtn=ButtonOf("吉他 ▾",false,delegate { BuildGuitarMenu(); guitarMenu.Show(guitarBtn,new Point(0,guitarBtn.Height)); });
            speedBtn=ButtonOf("1.0x ▾",false,delegate { speedMenu.Show(speedBtn,new Point(0,speedBtn.Height)); });
            keyBtn=ButtonOf("原调 ▾",false,delegate { transposeMenu.Show(keyBtn,new Point(0,keyBtn.Height)); });
            displayBtn=ButtonOf("音名 ▾",false,delegate { displayMenu.Show(displayBtn,new Point(0,displayBtn.Height)); });
            scaleBtn=ButtonOf("音阶 ▾",false,delegate { BuildScaleMenu(); scaleMenu.Show(scaleBtn,new Point(0,scaleBtn.Height)); });
            zoom=ButtonOf("8 秒 ▾",false,ShowZoom);
            export=ButtonOf("导出 MIDI",false,Export);

            foreach(int seconds in new[]{4,8,16}) {
                int span=seconds;
                zoomMenu.Items.Add(seconds+" 秒",null,delegate {
                    chart.WindowSeconds=span; chart.Invalidate(); zoom.Text=span+" 秒 ▾";
                });
            }
            foreach(double sp in new[]{0.6,0.75,0.85,1.0,1.15,1.25}) {
                double rate=sp;
                speedMenu.Items.Add(rate.ToString("0.##")+"x 速度",null,delegate {
                    AudioAction(delegate { transport.Speed=rate; });
                    speedBtn.Text=rate.ToString("0.##")+"x ▾";
                });
            }
            for(int st=6;st>=-6;st--) {
                int semi=st;
                string label=semi==0?"原调 (0)":(semi>0?"升 "+semi+" 半音 (+"+semi+")":"降 "+(-semi)+" 半音 ("+semi+")");
                transposeMenu.Items.Add(label,null,delegate {
                    AudioAction(delegate { transport.Transpose=semi; });
                    chart.Transpose=semi; chart.Invalidate();
                    keyBtn.Text=(semi==0?"原调":(semi>0?"+"+semi:semi.ToString())+"半音")+" ▾";
                });
            }
            BuildDisplayMenu();
            BuildGuitarMenu();

            status=LabelOf("拖入音频或 .lrc / .mid / .musicxml / .lab 对照谱；右键谱面可微调和弦或校正八度。",9,false,Style.Muted);
            status.AutoEllipsis=true; status.AccessibleName="分析状态";
            deck.Controls.Add(meter); meter.Visible=false;
            cancel=ButtonOf("取消分析",false,CancelJob); cancel.Visible=false;

            chart.SeekRequested+=delegate(double t) { if(!liveMode) AudioAction(delegate { transport.Seek(t); }); };
            chart.LiveSeekRequested+=SeekLive;
            chart.ChordContextRequested+=OnChordContextRequested;
            chart.MelodyContextRequested+=OnMelodyContextRequested;
            seek.BeginSeek+=delegate {
                if(liveMode) { resumeAfterDrag=false; return; }
                resumeAfterDrag=transport.Playing; AudioAction(transport.Pause);
            };
            seek.SeekTo+=delegate(double t) {
                if(liveMode) SeekLive(t);
                else AudioAction(delegate {transport.Seek(t);});
            };
            seek.EndSeek+=delegate {
                if(!liveMode && resumeAfterDrag && song!=null && transport.Position<song.Map.Duration) AudioAction(transport.Play);
                resumeAfterDrag=false;
            };
            foreach(Control c in new Control[]{this,deck,chart,playlist})
            {
                c.AllowDrop=true; c.DragEnter+=DragIn; c.DragDrop+=Drop;
            }
            ready=true;
            Rectangle area=Screen.FromControl(this).WorkingArea;
            MinimumSize=new Size(Math.Min(area.Width,D(920)),Math.Min(area.Height,D(500)));
            ClientSize=new Size(Math.Min(D(1180),Math.Max(D(920),area.Width-D(40))),
                Math.Min(D(710),Math.Max(D(500),area.Height-D(64))));
            viewport.SizeChanged+=delegate { Arrange(); };
            Resize+=delegate { SetVSyncActive(ShouldRunVSync()); };
            if(persistPlaylist) LoadSavedPlaylist();
            RefreshCacheSizeAsync();
            Arrange(); UpdateActions();
            StartVSync();
            tick.Interval=30;
            tick.Tick+=OnTick;
            tick.Start();
            if(!String.IsNullOrEmpty(initialFile)) Shown+=delegate { OpenSong(initialFile,true); };
        }

        void BuildDisplayMenu()
        {
            displayMenu.Items.Clear();
            displayMenu.Items.Add("音名显示 (C4 / D4)",null,delegate {
                chart.ShowJianpu=false; displayBtn.Text="音名 ▾"; chart.Invalidate();
            });
            var jianpuSub=new ToolStripMenuItem("简谱显示 (选调)");
            for(int k=0;k<12;k++) {
                int root=k;
                jianpuSub.DropDownItems.Add("1 = "+KeyNames[root],null,delegate {
                    chart.ShowJianpu=true; chart.KeyRoot=root; displayBtn.Text="1="+KeyNames[root]+" ▾"; chart.Invalidate();
                });
            }
            displayMenu.Items.Add(jianpuSub);
            displayMenu.Items.Add(new ToolStripSeparator());
            var pianoItem=new ToolStripMenuItem("显示左侧钢琴键") { Checked=chart.ShowPianoKeys };
            pianoItem.Click+=delegate {
                chart.ShowPianoKeys=!chart.ShowPianoKeys; pianoItem.Checked=chart.ShowPianoKeys; chart.Invalidate();
            };
            displayMenu.Items.Add(pianoItem);
            var delayMenu=new ToolStripMenuItem("跟唱额外延迟补偿") { Name="MicDelay" };
            foreach(int ms in new[]{0,25,50,75,100,125,150,175,200,250,300}) {
                int delay=ms;
                var item=new ToolStripMenuItem(delay==0?"0 ms（默认）":delay+" ms") { Checked=delay==micDelayMs };
                item.Click+=delegate {
                    micDelayMs=delay;
                    foreach(ToolStripMenuItem option in delayMenu.DropDownItems) option.Checked=option==item;
                    if(session!=null) session.BreakPhrase();
                    if(liveMode && liveSource==LiveInputSource.Dual) liveTrack.BreakPhrase();
                    status.Text="跟唱与双路测音轨迹将额外提前 "+delay+" ms，适用于耳机或声卡延迟。";
                };
                delayMenu.DropDownItems.Add(item);
            }
            displayMenu.Items.Add(delayMenu);
            displayMenu.Items.Add("清除我的跟唱轨迹",null,delegate {
                if(session!=null) { session.Reset(); chart.Invalidate(); status.Text="已清除本次跟唱轨迹与评分。"; }
            });
        }

        void BuildGuitarMenu()
        {
            guitarMenu.Items.Clear();
            var ribbonItem=new ToolStripMenuItem("显示顶部吉他和弦轨") { Checked=chart.ShowChords };
            ribbonItem.Click+=delegate {
                chart.ShowChords=!chart.ShowChords; UpdateGuitarButton(); chart.Invalidate();
            };
            guitarMenu.Items.Add(ribbonItem);

            var rhythmItem=new ToolStripMenuItem("显示拍点和扫弦方向") { Checked=chart.ShowRhythm };
            rhythmItem.Click+=delegate { chart.ShowRhythm=!chart.ShowRhythm; chart.Invalidate(); };
            guitarMenu.Items.Add(rhythmItem);
            if (song!=null && song.Rhythm!=null)
            {
                var r=song.Rhythm;
                string beat=r.Beats.Length==0 ? "拍点不明确" : String.Format("{0:0.#} BPM · {1} 拍", r.Bpm, r.Beats.Length);
                string strokes=r.Strums.Length==0 ? "未检出可靠扫弦" : r.Strums.Length+" 次扫弦  ↓ 下扫  ↑ 上扫";
                guitarMenu.Items.Add(new ToolStripMenuItem(beat+" · "+strokes) { Enabled=false });
            }

            var fretItem=new ToolStripMenuItem("显示实时六线指法图") { Checked=chart.ShowFretboard };
            fretItem.Click+=delegate {
                chart.ShowFretboard=!chart.ShowFretboard; UpdateGuitarButton(); chart.Invalidate();
            };
            guitarMenu.Items.Add(fretItem);
            guitarMenu.Items.Add(new ToolStripSeparator());

            var capoSub=new ToolStripMenuItem("变调夹 (Capo 指法换算)");
            capoSub.Enabled=HasChords;
            if(HasChords)
            {
                int rec=song.Chords.RecommendCapo(transport.Transpose);
                string recText=rec==0
                    ? "智能推荐：免夹 (Capo 0)"
                    : String.Format("智能推荐：夹 Capo {0} 品",rec);
                capoSub.DropDownItems.Add(recText,null,delegate {
                    SetCapo(rec,true);
                });
                capoSub.DropDownItems.Add(new ToolStripSeparator());
            }
            for(int c=0;c<=7;c++)
            {
                int fret=c;
                var item=new ToolStripMenuItem(fret==0?"免夹 (Capo 0)":"Capo "+fret+" 品") { Checked=chart.GuitarCapo==fret };
                item.Click+=delegate { SetCapo(fret,false); };
                capoSub.DropDownItems.Add(item);
            }
            guitarMenu.Items.Add(capoSub);
            guitarMenu.Items.Add(new ToolStripSeparator());

            var fillItem=new ToolStripMenuItem("MIDI 为未检出扫弦的和弦段补一次下扫") {
                Name="FillMissingStrums", Checked=fillMissingStrums
            };
            fillItem.Click+=delegate {
                fillMissingStrums=!fillMissingStrums;
                status.Text=fillMissingStrums ? "导出时，未检出扫弦的和弦段将在段首补一次下扫。"
                    : "吉他 MIDI 仅使用检出的扫弦，未检出的和弦段将留空。";
            };
            guitarMenu.Items.Add(fillItem);

            var exportSheetItem=new ToolStripMenuItem("导出吉他和弦伴奏谱 (.txt)") {
                Enabled=HasChords
            };
            exportSheetItem.Click+=delegate { ExportChordSheet(); };
            guitarMenu.Items.Add(exportSheetItem);

            var exportDualMidi=new ToolStripMenuItem("导出人声+吉他伴奏双轨 MIDI (.mid)") {
                Enabled=HasChords
            };
            exportDualMidi.Click+=delegate { ExportGuitarMidi(); };
            guitarMenu.Items.Add(exportDualMidi);
        }

        void SetCapo(int fret,bool recommended)
        {
            chart.GuitarCapo=Math.Max(0,Math.Min(11,fret));
            UpdateGuitarButton();
            chart.Invalidate();
            if(HasChords)
            {
                int shaped=((((song.Chords.KeyRoot+transport.Transpose-chart.GuitarCapo)%12)+12)%12);
                string shapedName=ChordMap.RootName(shaped)+(song.Chords.KeyMinor?"m":"");
                status.Text=chart.GuitarCapo==0
                    ? "已切换为免变调夹，按当前播放调显示指法。"
                    : String.Format("{0}变调夹 Capo {1} 品，谱面与指法图已换算为 {2} 调指法。",
                        recommended?"已应用推荐":"已设置",chart.GuitarCapo,shapedName);
            }
        }

        void UpdateGuitarButton()
        {
            guitarBtn.Text=chart.GuitarCapo>0 ? ("Capo "+chart.GuitarCapo+" ▾") : "吉他 ▾";
            guitarBtn.Selected=chart.GuitarCapo>0;
            guitarBtn.Invalidate();
        }

        void ExportChordSheet()
        {
            if(!HasChords) return;
            using(var save=new SaveFileDialog {
                Title="导出吉他和弦伴奏谱",
                Filter="文本和弦谱 (*.txt)|*.txt",
                FileName=song.Name+"-吉他和弦谱.txt",
                DefaultExt="txt", AddExtension=true, OverwritePrompt=true
            })
            if(save.ShowDialog(this)==DialogResult.OK)
            {
                try {
                    string content=song.Chords.ExportSheet(song.Name,transport.Transpose,chart.GuitarCapo,chart.Lyrics,song.Rhythm,fillMissingStrums);
                    File.WriteAllText(save.FileName,content,System.Text.Encoding.UTF8);
                    status.Text="已导出吉他和弦伴奏谱："+Path.GetFileName(save.FileName);
                }
                catch(Exception ex) {
                    MessageBox.Show(this,ex.Message,"无法导出和弦谱",MessageBoxButtons.OK,MessageBoxIcon.Information);
                }
            }
        }

        void ExportGuitarMidi()
        {
            if(!HasChords) return;
            using(var save=new SaveFileDialog {
                Title="导出人声旋律 + 吉他和弦双轨 MIDI",
                Filter="标准 MIDI 文件 (*.mid)|*.mid",
                FileName=song.Name+"-人声与吉他和弦.mid",
                DefaultExt="mid", AddExtension=true, OverwritePrompt=true
            })
            if(save.ShowDialog(this)==DialogResult.OK)
            {
                try {
                    Midi.SaveWithChords(save.FileName,song.Map,song.Chords,transport.Transpose,chart.GuitarCapo,song.Rhythm,fillMissingStrums,chart.Lyrics);
                    status.Text=fillMissingStrums ? "已导出双轨 MIDI，未检出扫弦的和弦段按段首下扫处理。"
                        : "已导出双轨 MIDI，吉他轨使用检出的 "+song.Rhythm.Strums.Length+" 次扫弦。";
                }
                catch(Exception ex) {
                    MessageBox.Show(this,ex.Message,"无法导出双轨 MIDI",MessageBoxButtons.OK,MessageBoxIcon.Information);
                }
            }
        }

        void StartVSync()
        {
            if (vsyncThread != null) return;
            try { timerPeriodActive = (timeBeginPeriod(1) == 0); } catch { }
            vsyncStop = false;
            vsyncThread = new Thread(VSyncLoop) { IsBackground = true, Name = "VocalTrace-VSync", Priority = ThreadPriority.AboveNormal };
            vsyncThread.Start();
        }

        void SetVSyncActive(bool active)
        {
            bool next = active && !closing && !IsDisposed && WindowState != FormWindowState.Minimized;
            if (next == vsyncActive) return;
            vsyncActive = next;
            if (next) vsyncWake.Set();
            else vsyncWake.Reset();
        }

        void StopVSync()
        {
            vsyncStop = true;
            vsyncActive = false;
            vsyncWake.Set();
            var t = vsyncThread;
            if (t != null)
            {
                vsyncThread = null;
                try { t.Join(250); } catch { }
            }
            if (timerPeriodActive)
            {
                timerPeriodActive = false;
                try { timeEndPeriod(1); } catch { }
            }
        }

        void VSyncLoop()
        {
            bool dwmOk = false;
            try { DwmIsCompositionEnabled(out dwmOk); } catch { dwmOk = false; }
            while (!vsyncStop)
            {
                if (!vsyncActive)
                {
                    try { vsyncWake.Wait(); }
                    catch (ObjectDisposedException) { break; }
                    continue;
                }
                if (dwmOk)
                {
                    long t0 = Stopwatch.GetTimestamp();
                    int hr = -1;
                    try { hr = DwmFlush(); } catch { hr = -1; }
                    double ms = (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency;
                    if (hr != 0)
                    {
                        dwmOk = false;
                        Thread.Sleep(16);
                    }
                    else if (ms < 2.0)
                    {
                        Thread.Sleep(16); // Display off / RDP guard against busy-spinning
                    }
                }
                else
                {
                    Thread.Sleep(16);
                }
                if (vsyncStop || !vsyncActive) continue;
                if (!IsHandleCreated || IsDisposed) continue;
                if (Interlocked.CompareExchange(ref vsyncPending, 1, 0) != 0) continue;
                try { BeginInvoke((Action)OnVSyncFrame); }
                catch (ObjectDisposedException) { Interlocked.Exchange(ref vsyncPending, 0); break; }
                catch (InvalidOperationException) { Interlocked.Exchange(ref vsyncPending, 0); }
            }
        }

        void OnVSyncFrame()
        {
            try
            {
                if (closing || IsDisposed || !vsyncActive) return;
                AdvancePlaybackAndMic(true);
            }
            finally { Interlocked.Exchange(ref vsyncPending, 0); }
        }

        void OnTick(object sender,EventArgs e)
        {
            // When VSync is active and playing, OnVSyncFrame drives rendering & mic together.
            if (vsyncActive) return;
            AdvancePlaybackAndMic(false);
        }

        bool ShouldRunVSync()
        {
            return transport.Playing || (liveMode && !livePaused);
        }

        void BuildScaleMenu()
        {
            scaleMenu.Items.Clear();
            ScaleGuideKind[] kinds = {
                ScaleGuideKind.Off,
                ScaleGuideKind.Major,
                ScaleGuideKind.Minor,
                ScaleGuideKind.PentatonicMajor,
                ScaleGuideKind.PentatonicMinor,
                ScaleGuideKind.Chromatic
            };
            string[] labels = {
                "关闭音阶参考线",
                "自然大调 (1 2 3 4 5 6 7)",
                "自然小调 (1 2 ♭3 4 5 ♭6 ♭7)",
                "大调五声 (1 2 3 5 6)",
                "小调五声 (1 ♭3 4 5 ♭7)",
                "十二平均律 (全半音)"
            };
            for (int i = 0; i < kinds.Length; i++)
            {
                ScaleGuideKind k = kinds[i];
                var item = new ToolStripMenuItem(labels[i]) { Checked = chart.ScaleKind == k };
                item.Click += delegate { SetScaleGuide(k, chart.ScaleRoot, true); };
                scaleMenu.Items.Add(item);
            }
            scaleMenu.Items.Add(new ToolStripSeparator());
            var rootSub = new ToolStripMenuItem("主音 (Root)：" + ScaleGuide.RootNames[((chart.ScaleRoot % 12) + 12) % 12]);
            for (int r = 0; r < 12; r++)
            {
                int root = r;
                var ri = new ToolStripMenuItem(ScaleGuide.RootNames[root]) { Checked = chart.ScaleRoot == root };
                ri.Click += delegate {
                    ScaleGuideKind targetKind = chart.ScaleKind == ScaleGuideKind.Off ? ScaleGuideKind.Major : chart.ScaleKind;
                    SetScaleGuide(targetKind, root, true);
                };
                rootSub.DropDownItems.Add(ri);
            }
            scaleMenu.Items.Add(rootSub);

            var followSong = new ToolStripMenuItem("跟随当前歌曲调性") { Enabled = HasChords };
            followSong.Click += delegate {
                if (!HasChords) return;
                int effRoot = (((song.Chords.KeyRoot + transport.Transpose) % 12) + 12) % 12;
                ScaleGuideKind k = song.Chords.KeyMinor ? ScaleGuideKind.Minor : ScaleGuideKind.Major;
                SetScaleGuide(k, effRoot, true);
            };
            scaleMenu.Items.Add(followSong);

            var syncJianpu = new ToolStripMenuItem("同步简谱主音 (1 = 主音)");
            syncJianpu.Click += delegate {
                chart.ShowJianpu = true;
                chart.KeyRoot = chart.ScaleRoot;
                displayBtn.Text = "1=" + KeyNames[((chart.ScaleRoot % 12) + 12) % 12] + " ▾";
                chart.Invalidate();
            };
            scaleMenu.Items.Add(syncJianpu);
        }

        void SetScaleGuide(ScaleGuideKind kind, int root, bool userAction)
        {
            if (userAction) scaleUserTouched = true;
            chart.ScaleKind = kind;
            chart.ScaleRoot = ((root % 12) + 12) % 12;
            string tag = ScaleGuide.ShortTag(kind, chart.ScaleRoot);
            scaleBtn.Text = kind == ScaleGuideKind.Off ? "音阶 ▾" : tag + " ▾";
            scaleBtn.Selected = kind != ScaleGuideKind.Off;
            scaleBtn.Invalidate();
            if (liveMode) RefreshLiveCaption();
            chart.Invalidate();
        }

        void RefreshLiveCaption()
        {
            string s;
            string loopbackMode = loopbackVocalFocus ? "快速人声分离" : "原始混音";
            if (liveSource == LiveInputSource.Dual)
            {
                s = "内录（" + loopbackMode + "）+ 麦克风" + (dualOctaveEquivalent ? " · 八度等效" : "") + " · 建议戴耳机防串音";
            }
            else if (liveSource == LiveInputSource.SystemLoopback)
            {
                string dev = string.IsNullOrEmpty(mic.ActiveDeviceName) ? "" : (" · " + mic.ActiveDeviceName);
                s = "WASAPI 电脑内录 · " + loopbackMode + dev;
            }
            else
            {
                string dev = string.IsNullOrEmpty(mic.ActiveDeviceName) ? "" : (" · " + mic.ActiveDeviceName);
                s = "纯 YIN 极低延迟 · 麦克风" + dev;
            }
            if (chart.ScaleKind != ScaleGuideKind.Off) s += " · " + ScaleGuide.FullLabel(chart.ScaleKind, chart.ScaleRoot);
            caption.Text = s;
        }

        void BuildLiveMenu()
        {
            liveMenu.Items.Clear();
            if (liveMode)
            {
                liveMenu.Items.Add("停止实时测音", null, delegate { ExitLivePitchMode(true); });
                liveMenu.Items.Add(new ToolStripSeparator());
                var dualItem = new ToolStripMenuItem("输入源：内录 + 麦克风（双路跟唱 · 请戴耳机）") { Checked = liveSource == LiveInputSource.Dual };
                dualItem.Click += delegate { EnterLivePitchMode(LiveInputSource.Dual); };
                liveMenu.Items.Add(dualItem);
                var micItem = new ToolStripMenuItem("输入源：麦克风") { Checked = liveSource == LiveInputSource.Microphone };
                micItem.Click += delegate { EnterLivePitchMode(LiveInputSource.Microphone); };
                liveMenu.Items.Add(micItem);
                var loopItem = new ToolStripMenuItem("输入源：电脑内录（系统声音）") { Checked = liveSource == LiveInputSource.SystemLoopback };
                loopItem.Click += delegate { EnterLivePitchMode(LiveInputSource.SystemLoopback); };
                liveMenu.Items.Add(loopItem);
            }
            else
            {
                liveMenu.Items.Add("开始：内录 + 麦克风双路跟唱（请戴耳机）", null, delegate { EnterLivePitchMode(LiveInputSource.Dual); });
                liveMenu.Items.Add("开始：麦克风实时测音", null, delegate { EnterLivePitchMode(LiveInputSource.Microphone); });
                liveMenu.Items.Add("开始：电脑内录测音（系统声音）", null, delegate { EnterLivePitchMode(LiveInputSource.SystemLoopback); });
            }

            liveMenu.Items.Add(new ToolStripSeparator());
            var vocalFocusItem = new ToolStripMenuItem("内录快速人声分离") {
                Name = "LoopbackVocalFocus", Checked = loopbackVocalFocus,
                ToolTipText = "根据频谱和谐波特征减弱伴奏干扰，关闭后直接测原始混音。\n只影响内录测音，不改变播放声音、麦克风测音或离线分析。"
            };
            vocalFocusItem.Click += delegate {
                loopbackVocalFocus = !loopbackVocalFocus;
                if (liveMode && (liveSource == LiveInputSource.SystemLoopback || liveSource == LiveInputSource.Dual))
                {
                    var input = liveSource == LiveInputSource.Dual ? loopbackMon : mic;
                    input.SetVocalFocus(loopbackVocalFocus);
                    chart.LiveVocalFocus = loopbackVocalFocus;
                    chart.Invalidate();
                    RefreshLiveCaption();
                }
                status.Text = loopbackVocalFocus
                    ? "已开启内录快速人声分离。测音时会根据频谱和谐波特征减弱伴奏干扰。"
                    : "已关闭内录快速人声分离。内录将直接测量原始混音的音高。";
            };
            liveMenu.Items.Add(vocalFocusItem);

            var octaveEqItem = new ToolStripMenuItem("双路八度等效（忽略 ±12 半音）") {
                Name = "DualOctaveEquivalent", Checked = dualOctaveEquivalent,
                ToolTipText = "双路跟唱时按八度折算音准与评分，适合男声跟唱女声或女声跟唱男声。\n只影响双路跟唱的评分与着色，不改变音高绘制位置或离线分析。"
            };
            octaveEqItem.Click += delegate {
                dualOctaveEquivalent = !dualOctaveEquivalent;
                if (liveMode && liveSource == LiveInputSource.Dual)
                {
                    chart.LiveDualOctaveEquiv = dualOctaveEquivalent;
                    RecalculateDualScore();
                    RefreshLiveCaption();
                    chart.Invalidate();
                }
                status.Text = dualOctaveEquivalent
                    ? "已开启双路八度等效：相差整数八度时仍按音准计分与着色。"
                    : "已关闭双路八度等效：双路跟唱按绝对音高严格计分与着色。";
            };
            liveMenu.Items.Add(octaveEqItem);

            var outSub = new ToolStripMenuItem("选择内录播放设备");
            var defItem = new ToolStripMenuItem("默认系统播放设备（自动跟随）") { Checked = string.IsNullOrEmpty(selectedLoopbackDeviceId) };
            defItem.Click += delegate {
                selectedLoopbackDeviceId = null;
                if (liveMode && (liveSource == LiveInputSource.SystemLoopback || liveSource == LiveInputSource.Dual))
                    EnterLivePitchMode(liveSource);
                else
                    status.Text = "内录设备已设为默认系统播放设备。";
            };
            outSub.DropDownItems.Add(defItem);
            var playDevs = MicrophoneMonitor.ListPlaybackDevices();
            if (playDevs.Count > 0) outSub.DropDownItems.Add(new ToolStripSeparator());
            foreach (var d in playDevs)
            {
                var dev = d;
                string label = dev.Name + (dev.IsDefault ? "（默认）" : "");
                var di = new ToolStripMenuItem(label) { Checked = selectedLoopbackDeviceId == dev.DeviceId };
                di.Click += delegate {
                    selectedLoopbackDeviceId = dev.DeviceId;
                    if (liveMode && (liveSource == LiveInputSource.SystemLoopback || liveSource == LiveInputSource.Dual))
                        EnterLivePitchMode(liveSource);
                    else
                        status.Text = "已选择内录播放设备：" + dev.Name;
                };
                outSub.DropDownItems.Add(di);
            }
            liveMenu.Items.Add(outSub);

            var micSub = new ToolStripMenuItem("选择麦克风设备");
            var mics = MicrophoneMonitor.ListMicrophones();
            if (mics.Count == 0)
            {
                micSub.DropDownItems.Add(new ToolStripMenuItem("未检测到麦克风设备") { Enabled = false });
            }
            else
            {
                foreach (var m in mics)
                {
                    var dev = m;
                    string label = dev.Name + (dev.IsDefault ? "（默认）" : "");
                    var mi = new ToolStripMenuItem(label) { Checked = selectedMicIndex == dev.WaveInIndex };
                    mi.Click += delegate {
                        selectedMicIndex = dev.WaveInIndex;
                        if (liveMode && (liveSource == LiveInputSource.Microphone || liveSource == LiveInputSource.Dual))
                            EnterLivePitchMode(liveSource);
                        else
                            status.Text = "已选择麦克风：" + dev.Name;
                    };
                    micSub.DropDownItems.Add(mi);
                }
            }
            liveMenu.Items.Add(micSub);
        }

        internal static double AlignDualMicTime(double cur, double now, double frameTime, int delayMs)
        {
            return cur - Math.Max(0.0, now - (frameTime - delayMs / 1000.0));
        }

        void RecalculateDualScore()
        {
            dualScoreSum = 0;
            dualScoredFrames = 0;
            if (liveTrack.Count > 0 && loopbackTrack.Count > 0)
            {
                for (double t = liveTrack.OriginSeconds; t <= liveTrack.Duration + 1e-9; t += 0.025)
                {
                    float u = liveTrack.At(t);
                    if (float.IsNaN(u)) continue;
                    float rp = loopbackTrack.AtNearest(t, 0.030);
                    if (float.IsNaN(rp)) continue;
                    double acc = PitchSession.FrameAccuracy(u, rp, dualOctaveEquivalent);
                    if (!double.IsNaN(acc))
                    {
                        dualScoreSum += acc;
                        dualScoredFrames++;
                    }
                }
            }
            chart.LiveDualScore = dualScoredFrames >= 8
                ? (int)Math.Round(100.0 * dualScoreSum / dualScoredFrames)
                : -1;
        }

        void AdvancePlaybackAndMic(bool immediatePaint)
        {
            if (liveMode)
            {
                if (liveSource == LiveInputSource.Dual)
                {
                    bool mActive = mic.Active;
                    bool lActive = loopbackMon.Active;
                    if (!mActive && !lActive)
                    {
                        ExitLivePitchMode(true);
                        status.Text = "麦克风与电脑音频内录均已停止，请检查音频设备。";
                        return;
                    }
                    if (!lActive)
                    {
                        loopbackMon.Stop();
                        loopbackTrack.Reset();
                        dualScoreSum = 0;
                        dualScoredFrames = 0;
                        liveSource = LiveInputSource.Microphone;
                        chart.LiveDualMode = false;
                        chart.LiveDualOctaveEquiv = false;
                        chart.LiveRefTrack = null;
                        chart.LiveRefMidi = float.NaN;
                        chart.LiveDualScore = -1;
                        chart.LiveSourceLabel = "麦克风";
                        chart.LiveVocalFocus = false;
                        liveBtn.Text = "麦测音 ● ▾"; liveBtn.Invalidate();
                        title.Text = "实时清唱测音";
                        RefreshLiveCaption();
                        status.Text = "电脑内录已停止，已自动切换为仅麦克风实时测音。";
                    }
                    else if (!mActive)
                    {
                        mic.Stop();
                        var oldMic = mic;
                        mic = loopbackMon;
                        loopbackMon = oldMic;
                        var oldTrack = liveTrack;
                        liveTrack = loopbackTrack;
                        loopbackTrack = oldTrack;
                        loopbackTrack.Reset();
                        dualScoreSum = 0;
                        dualScoredFrames = 0;
                        liveSource = LiveInputSource.SystemLoopback;
                        chart.LiveDualMode = false;
                        chart.LiveDualOctaveEquiv = false;
                        chart.LiveTrack = liveTrack;
                        chart.LiveRefTrack = null;
                        chart.LiveUserMidi = liveTrack.LastMidi;
                        chart.LiveRefMidi = float.NaN;
                        chart.LiveDualScore = -1;
                        chart.LiveSourceLabel = "电脑内录";
                        chart.LiveVocalFocus = loopbackVocalFocus;
                        liveBtn.Text = "内录中 ● ▾"; liveBtn.Invalidate();
                        title.Text = "电脑内录实时测音";
                        RefreshLiveCaption();
                        status.Text = "麦克风已断开，已自动切换为仅电脑内录测音。";
                    }
                    else
                    {
                        double dNow = LivePitchFrame.Now;
                        bool dUpdated = false;
                        if (!livePaused)
                        {
                            double cur = Math.Max(0.0, liveElapsedBase + (dNow - liveClockStart));
                            liveViewSeconds = cur;
                            LivePitchFrame lf;
                            bool gotLoop = false;
                            while (loopbackMon.TryRead(out lf))
                            {
                                double tFrame = Math.Max(0.0, cur - Math.Max(0.0, dNow - lf.Time));
                                loopbackTrack.Record(tFrame, lf.Midi);
                                chart.LiveRefMidi = loopbackTrack.LastMidi;
                                dUpdated = true;
                                gotLoop = true;
                            }
                            if (!gotLoop)
                            {
                                double lastArrival = loopbackMon.LastDataTime;
                                if (lastArrival == 0.0 || (dNow - lastArrival) > 0.12)
                                {
                                    loopbackTrack.Record(cur, float.NaN);
                                    chart.LiveRefMidi = float.NaN;
                                }
                            }

                            LivePitchFrame mf;
                            while (mic.TryRead(out mf))
                            {
                                double tFrame = AlignDualMicTime(cur, dNow, mf.Time, micDelayMs);
                                if (tFrame < 0.0) continue;
                                liveTrack.Record(tFrame, mf.Midi);
                                chart.LiveUserMidi = liveTrack.LastMidi;
                                if (!float.IsNaN(mf.Midi))
                                {
                                    float rp = loopbackTrack.AtNearest(tFrame, 0.030);
                                    if (!float.IsNaN(rp))
                                    {
                                        double acc = PitchSession.FrameAccuracy(mf.Midi, rp, dualOctaveEquivalent);
                                        if (!double.IsNaN(acc))
                                        {
                                            dualScoreSum += acc;
                                            dualScoredFrames++;
                                            chart.LiveDualScore = dualScoredFrames >= 8
                                                ? (int)Math.Round(100.0 * dualScoreSum / dualScoredFrames)
                                                : -1;
                                        }
                                    }
                                }
                                dUpdated = true;
                            }

                            chart.Seconds = cur;
                            chart.Invalidate();
                            if (immediatePaint) chart.Update();
                            string tStr = Style.Time(cur, true);
                            if (tStr != lastLiveTimeText) { lastLiveTimeText = tStr; time.Text = tStr; }
                        }
                        else
                        {
                            LivePitchFrame dump;
                            while (mic.TryRead(out dump)) { }
                            while (loopbackMon.TryRead(out dump)) { }
                            if (dUpdated) chart.Invalidate();
                        }
                        return;
                    }
                }

                if (!mic.Active)
                {
                    ExitLivePitchMode(false);
                    status.Text = liveSource == LiveInputSource.SystemLoopback
                        ? "电脑音频内录已停止，请检查播放设备。"
                        : "麦克风输入已停止，请检查录音设备。";
                    return;
                }
                double now = LivePitchFrame.Now;
                bool updated = false;
                if (!livePaused)
                {
                    double cur = Math.Max(0.0, liveElapsedBase + (now - liveClockStart));
                    liveViewSeconds = cur;
                    LivePitchFrame frame;
                    bool gotFrame = false;
                    while (mic.TryRead(out frame))
                    {
                        double tFrame = Math.Max(0.0, cur - Math.Max(0.0, now - frame.Time));
                        liveTrack.Record(tFrame, frame.Midi);
                        chart.LiveUserMidi = liveTrack.LastMidi;
                        updated = true;
                        gotFrame = true;
                    }
                    if (!gotFrame && liveSource == LiveInputSource.SystemLoopback)
                    {
                        double lastArrival = mic.LastDataTime;
                        if (lastArrival == 0.0 || (now - lastArrival) > 0.12)
                        {
                            liveTrack.Record(cur, float.NaN);
                            chart.LiveUserMidi = float.NaN;
                        }
                    }
                    chart.Seconds = cur;
                    chart.Invalidate();
                    if (immediatePaint) chart.Update();
                    string tStr = Style.Time(cur, true);
                    if (tStr != lastLiveTimeText) { lastLiveTimeText = tStr; time.Text = tStr; }
                }
                else
                {
                    LivePitchFrame frame;
                    while (mic.TryRead(out frame)) { }
                    if (updated) chart.Invalidate();
                }
                return;
            }
            // Reading Position in UpdatePlaybackFrame can release the output at EOF.
            // Check for that transition before lastPlaying is lost.
            bool wasPlaying = transport.Playing || lastPlaying;
            bool micUpdated = false;
            if(wasPlaying)
            {
                try { transport.CheckLoop(); }
                catch(Exception ex) { HandleAudioError(ex); }
            }
            if(mic.Active)
            {
                double now=LivePitchFrame.Now;
                LivePitchFrame frame;
                while(mic.TryRead(out frame))
                {
                    if(transport.Playing && song!=null && session!=null)
                    {
                        var aligned=new LivePitchFrame(frame.Midi,frame.Time-micDelayMs/1000.0);
                        session.RecordFrame(aligned,now,transport.PlaybackStart,chart.Seconds,transport.Speed,song.Map,transport.Transpose);
                        chart.LiveUserMidi=session.LastUserMidi;
                        chart.LiveUserSeconds=session.LastSeconds;
                    }
                    else
                    {
                        chart.LiveUserMidi=frame.Midi;
                        chart.LiveUserSeconds=double.NaN;
                    }
                    micUpdated=true;
                }
            }
            else if(chart.MicActive)
            {
                ToggleMic();
                status.Text="麦克风输入已停止，请检查录音设备。";
            }
            if(wasPlaying || micUpdated)
            {
                try { UpdatePlaybackFrame(immediatePaint, micUpdated); }
                catch(Exception ex) { HandleAudioError(ex); }
                if(wasPlaying && !transport.Playing && song!=null && analysis==null && !resumeAfterDrag &&
                   !transport.LoopActive && Math.Abs(chart.Seconds - song.Map.Duration) < 0.08)
                    HandleTrackFinished();
            }
        }

        void HandleTrackFinished()
        {
            if(playlist.OrderMode==PlayOrderMode.LoopSingle)
            {
                AudioAction(delegate { transport.Seek(0); transport.Play(); });
                return;
            }
            if(playlist.Items.Count<=1) return;
            int nextIdx = playlist.ActiveIndex + 1;
            if(nextIdx >= playlist.Items.Count)
            {
                if(playlist.OrderMode==PlayOrderMode.LoopList) nextIdx = 0;
                else return;
            }
            if(nextIdx>=0 && nextIdx<playlist.Items.Count)
                PlayPlaylistIndex(nextIdx, true);
        }

        void TogglePlaylist()
        {
            showPlaylist = !showPlaylist;
            playlist.Visible = showPlaylist;
            UpdatePlaylistButton();
            Arrange();
            if(showPlaylist) RefreshCacheSizeAsync();
        }

        void UpdatePlaylistButton()
        {
            listBtn.Text = playlist.Items.Count>0 ? String.Format("播放列表 ({0})", playlist.Items.Count) : "播放列表";
            listBtn.Selected = showPlaylist;
            listBtn.Invalidate();
        }

        void LoadSavedPlaylist()
        {
            var saved = PlaylistStore.Load();
            if(saved.Count==0) return;
            foreach(var it in saved)
            {
                if(Analysis.IsCached(it.FilePath, it.Separate))
                    it.State = PlaylistItemState.Ready;
                playlist.Items.Add(it);
            }
            UpdatePlaylistButton();
            playlist.Invalidate();
        }

        void RefreshCacheSizeAsync()
        {
            Task.Run(delegate {
                long bytes = Analysis.GetCacheSizeBytes();
                string label = "缓存: " + Analysis.FormatBytes(bytes);
                if(!closing && IsHandleCreated)
                {
                    try { BeginInvoke((Action)delegate { if(!closing) { playlist.CacheLabel=label; playlist.Invalidate(); } }); }
                    catch { }
                }
            });
        }

        void OpenCacheFolder()
        {
            try {
                string dir = Analysis.CacheRoot;
                Directory.CreateDirectory(dir);
                System.Diagnostics.Process.Start("explorer.exe", dir);
            }
            catch(Exception ex) {
                status.Text = "无法打开缓存目录：" + ex.Message;
            }
        }

        void ConfirmClearCache()
        {
            long bytes = Analysis.GetCacheSizeBytes();
            string msg = String.Format(
                "缓存目录：{0}\n当前占用：{1}\n\n确定要清理本地缓存吗？（正在播放的当前歌曲缓存会保留；清理后再次播放其他歌曲时会重新分析。）",
                Analysis.CacheRoot, Analysis.FormatBytes(bytes));
            if(MessageBox.Show(this, msg, "清理本地缓存", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)
                return;
            CancelBackgroundJob();
            string keep = (song != null && song.Cached) ? song.Folder : null;
            int removed = Analysis.ClearCache(keep);
            foreach(var it in playlist.Items)
            {
                if(song != null && String.Equals(it.FilePath, song.SourcePath, StringComparison.OrdinalIgnoreCase)) continue;
                it.State = PlaylistItemState.Queued;
                it.MetaInfo = null;
            }
            playlist.Invalidate();
            RefreshCacheSizeAsync();
            status.Text = String.Format("已清理 {0} 首歌曲的本地缓存。", removed);
        }

        void ToggleOrderMode()
        {
            playlist.OrderMode = (PlayOrderMode)(((int)playlist.OrderMode + 1) % 3);
            playlist.Invalidate();
            string modeName = playlist.OrderMode==PlayOrderMode.LoopList ? "列表循环"
                : (playlist.OrderMode==PlayOrderMode.LoopSingle ? "单曲循环" : "顺序播放");
            status.Text = "播放模式已切换为：" + modeName + "。";
        }

        int FindOrAddPlaylistItem(string path, bool separate)
        {
            string full = Path.GetFullPath(path);
            for(int i=0; i<playlist.Items.Count; i++)
            {
                if(String.Equals(Path.GetFullPath(playlist.Items[i].FilePath), full, StringComparison.OrdinalIgnoreCase)
                    && playlist.Items[i].Separate == separate)
                    return i;
            }
            var item = new PlaylistItem(full, separate);
            if(Analysis.IsCached(full, separate)) item.State = PlaylistItemState.Ready;
            playlist.Items.Add(item);
            if(persistPlaylist) PlaylistStore.Save(playlist.Items);
            UpdatePlaylistButton();
            playlist.Invalidate();
            return playlist.Items.Count - 1;
        }

        internal void EnqueueFiles(string[] paths, bool separate, bool forcePlayFirst)
        {
            var valid = new List<string>();
            foreach(string p in paths)
                if(File.Exists(p) && SupportedAudio(p)) valid.Add(p);
            if(valid.Count == 0) return;

            int firstIdx = -1;
            int addedCount = 0;
            foreach(string p in valid)
            {
                int before = playlist.Items.Count;
                int idx = FindOrAddPlaylistItem(p, separate);
                if(firstIdx < 0) firstIdx = idx;
                if(playlist.Items.Count > before) addedCount++;
            }

            if(playlist.Items.Count > 1 && !showPlaylist)
            {
                showPlaylist = true;
                playlist.Visible = true;
                UpdatePlaylistButton();
                Arrange();
            }

            // If no song is currently loaded (or user explicitly chose a single song from top Import), open immediately;
            // otherwise keep the current song playing seamlessly and pre-analyze the new songs in the background!
            if((song == null && analysis == null) || (forcePlayFirst && valid.Count == 1 && !transport.Playing && analysis == null))
            {
                PlayPlaylistIndex(firstIdx, false);
            }
            else
            {
                status.Text = String.Format("已加入播放列表（新增 {0} 首），不影响当前播放，正在后台预分析…",
                    addedCount > 0 ? addedCount : valid.Count);
                PumpBackgroundQueue();
            }
        }

        void ActivatePlaylistItem(int index)
        {
            if(index < 0 || index >= playlist.Items.Count) return;
            if(index == playlist.ActiveIndex && song != null && analysis == null)
            {
                Toggle();
                return;
            }
            PlayPlaylistIndex(index, true);
        }

        void PlayPlaylistIndex(int index, bool autoPlay)
        {
            if(index < 0 || index >= playlist.Items.Count) return;
            var item = playlist.Items[index];
            if(!File.Exists(item.FilePath))
            {
                item.State = PlaylistItemState.Failed;
                item.ErrorMessage = "文件不存在";
                playlist.Invalidate();
                status.Text = "找不到文件：" + item.FilePath;
                return;
            }
            // If currently analyzing in foreground, queue switch for after or cancel? Let user switch immediately if already cached or idle.
            if(analysis != null)
            {
                pendingPlayIndex = index;
                autoPlayAfterLoad = autoPlay;
                status.Text = "将在当前分析完成后切换到：" + item.Name;
                return;
            }
            // Cancel background pre-analysis if it's working on a different song so the user's clicked song starts immediately!
            if(bgAnalysis != null && bgItem != item)
                CancelBackgroundJob();
            else if(bgAnalysis != null && bgItem == item)
            {
                // Already analyzing this exact song in background — just mark it to auto-switch when done!
                pendingPlayIndex = index;
                autoPlayAfterLoad = autoPlay;
                status.Text = String.Format("正在完成「{0}」的分析（{1}%），完成后将自动切换…", item.Name, item.Progress);
                return;
            }
            playlist.ActiveIndex = index;
            playlist.EnsureVisible(index);
            autoPlayAfterLoad = autoPlay;
            OpenSong(item.FilePath, item.Separate);
        }

        void StepPlaylist(int delta, bool autoPlay)
        {
            if(playlist.Items.Count == 0) return;
            int idx = playlist.ActiveIndex;
            if(idx < 0) idx = 0;
            else idx = (idx + delta + playlist.Items.Count) % playlist.Items.Count;
            PlayPlaylistIndex(idx, autoPlay);
        }

        void RemovePlaylistItem(int index)
        {
            if(index < 0 || index >= playlist.Items.Count) return;
            var item = playlist.Items[index];
            if(bgItem == item) CancelBackgroundJob();
            playlist.Items.RemoveAt(index);
            if(playlist.ActiveIndex == index) playlist.ActiveIndex = -1;
            else if(playlist.ActiveIndex > index) playlist.ActiveIndex--;
            if(pendingPlayIndex == index) pendingPlayIndex = -1;
            else if(pendingPlayIndex > index) pendingPlayIndex--;
            if(persistPlaylist) PlaylistStore.Save(playlist.Items);
            UpdatePlaylistButton();
            playlist.Invalidate();
            PumpBackgroundQueue();
        }

        void ClearPlaylist()
        {
            if(playlist.Items.Count == 0) return;
            CancelBackgroundJob();
            playlist.Items.Clear();
            playlist.ActiveIndex = -1;
            pendingPlayIndex = -1;
            if(persistPlaylist) PlaylistStore.Save(playlist.Items);
            UpdatePlaylistButton();
            playlist.Invalidate();
            status.Text = "已清空播放列表。";
        }

        void CancelBackgroundJob()
        {
            if(bgAnalysis == null) return;
            try { bgAnalysis.Cancel(); } catch { }
        }

        async void PumpBackgroundQueue()
        {
            if(closing || analysis != null || bgAnalysis != null) return;
            PlaylistItem next = null;
            if(pendingPlayIndex >= 0 && pendingPlayIndex < playlist.Items.Count && playlist.Items[pendingPlayIndex].State == PlaylistItemState.Queued)
                next = playlist.Items[pendingPlayIndex];
            if(next == null)
            {
                foreach(var it in playlist.Items)
                    if(it.State == PlaylistItemState.Queued) { next = it; break; }
            }
            if(next == null) return;

            var cts = new CancellationTokenSource();
            bgAnalysis = cts;
            bgItem = next;
            next.State = PlaylistItemState.Analyzing;
            next.Progress = 0;
            playlist.Invalidate();

            IProgress<KeyValuePair<int,string>> ui = new Progress<KeyValuePair<int,string>>(delegate(KeyValuePair<int,string> msg) {
                if(bgAnalysis != cts || cts.IsCancellationRequested || closing) return;
                next.Progress = Math.Max(0, Math.Min(100, msg.Key));
                next.StatusDetail = msg.Value;
                playlist.Invalidate();
            });

            Song preloaded = null;
            try {
                preloaded = await RunBelowNormalAsync(delegate {
                    return Analysis.Run(next.FilePath, next.Separate, cts.Token, delegate(int pct, string stage) {
                        ui.Report(new KeyValuePair<int,string>(pct, stage));
                    }, true);
                });
                cts.Token.ThrowIfCancellationRequested();
                next.State = PlaylistItemState.Ready;
                next.Progress = 100;
                next.MetaInfo = FormatItemMeta(preloaded);
                RefreshCacheSizeAsync();
            }
            catch(OperationCanceledException) {
                if(next.State == PlaylistItemState.Analyzing) next.State = PlaylistItemState.Queued;
            }
            catch(Exception ex) {
                next.State = PlaylistItemState.Failed;
                next.ErrorMessage = ex.Message;
            }
            finally {
                int switchTo = -1;
                bool shouldPlay = false;
                if(preloaded != null)
                {
                    if(pendingPlayIndex >= 0 && pendingPlayIndex < playlist.Items.Count && playlist.Items[pendingPlayIndex] == next && analysis == null && !closing)
                    {
                        switchTo = pendingPlayIndex;
                        shouldPlay = autoPlayAfterLoad;
                        pendingPlayIndex = -1;
                    }
                    else
                    {
                        preloaded.Dispose();
                        preloaded = null;
                    }
                }
                bgAnalysis = null;
                bgItem = null;
                cts.Dispose();
                playlist.Invalidate();
                if(preloaded != null && switchTo >= 0)
                {
                    playlist.ActiveIndex = switchTo;
                    UseSong(preloaded);
                    if(shouldPlay) AudioAction(transport.Play);
                }
                if(!closing) PumpBackgroundQueue();
            }
        }

        static Task<Song> RunBelowNormalAsync(Func<Song> work)
        {
            var tcs = new TaskCompletionSource<Song>();
            var thread = new Thread((ThreadStart)delegate {
                try { tcs.SetResult(work()); }
                catch (Exception ex) { tcs.SetException(ex); }
            }) { IsBackground = true, Priority = ThreadPriority.BelowNormal, Name = "VocalTrace-BgAnalysis" };
            thread.Start();
            return tcs.Task;
        }

        static string FormatItemMeta(Song s)
        {
            string key = s.Chords != null && s.Chords.ChordCount>0 ? (s.Chords.KeySummary() + " 调 · ") : "";
            return key + Style.Time(s.Map.Duration, false);
        }

        int D(float value) { return (int)Math.Round(value*dpi); }
        Label LabelOf(string text,float pt,bool bold,Color color)
        {
            var l=new Label {Text=text,Font=Style.Typeface(pt,bold),ForeColor=color,TextAlign=ContentAlignment.MiddleLeft};
            deck.Controls.Add(l); return l;
        }
        ActionButton ButtonOf(string text,bool accent,Action action)
        {
            var b=new ActionButton {Text=text,Accent=accent};
            b.Click+=delegate {action();}; deck.Controls.Add(b); return b;
        }
        void Put(Control c,int x,int y,int w,int h) { c.SetBounds(D(x),D(y),D(w),D(h)); }
        void Arrange()
        {
            if(!ready) return;
            int w=Math.Max(890,(int)(viewport.ClientSize.Width/dpi)), h=Math.Max(488,(int)(viewport.ClientSize.Height/dpi));
            int pad=w<950?18:28, right=w-pad;
            deck.Size=new Size(D(w),D(h));

            // Top header bar
            Put(brand,pad+42,10,58,39); Put(english,pad+100,14,92,35);
            Put(import,right-82,13,82,34);
            Put(dry,right-166,13,78,34);
            Put(lrcBtn,right-248,13,76,34);
            Put(refBtn,right-336,13,82,34);
            Put(micBtn,right-424,13,82,34);
            Put(liveBtn,right-524,13,94,34);
            Put(listBtn,right-620,13,90,34);

            // Song title & 3-way track switcher
            Put(caption,pad,70,w-2*pad-285,20);
            Put(title,pad,90,w-2*pad-285,44);
            Put(trackCaption,right-278,98,62,32);
            Put(mix,right-210,98,66,32);
            Put(voice,right-138,98,66,32);
            Put(acc,right-66,98,66,32);

            // Chart, SeekBar & optional right-side Playlist panel
            int listW = showPlaylist ? 252 : 0;
            int listGap = showPlaylist ? 14 : 0;
            int contentW = Math.Max(460, w - 2*pad - listW - listGap);
            Put(chart,pad,145,contentW,h-296);
            Put(seek,pad,h-145,contentW,30);
            if(showPlaylist) Put(playlist,pad+contentW+listGap,145,listW,h-260);

            // Bottom transport & practice controls
            Put(play,pad,h-105,74,38);
            Put(time,pad+80,h-105,168,38);
            Put(abBtn,pad+252,h-103,78,34);

            Put(export,right-80,h-103,80,34);
            Put(zoom,right-143,h-103,58,34);
            Put(scaleBtn,right-224,h-103,76,34);
            Put(displayBtn,right-295,h-103,66,34);
            Put(keyBtn,right-364,h-103,64,34);
            Put(speedBtn,right-429,h-103,60,34);
            Put(guitarBtn,right-500,h-103,66,34);

            // Status bar
            int busyRoom=analysis!=null?215:0;
            Put(status,pad,h-42,w-2*pad-busyRoom,30);
            Put(meter,right-210,h-31,112,10); Put(cancel,right-89,h-42,89,29);
            deck.Invalidate();
        }
        void PaintChrome(object sender,PaintEventArgs e)
        {
            var g=e.Graphics; g.ScaleTransform(dpi,dpi); g.SmoothingMode=SmoothingMode.AntiAlias;
            float w=deck.Width/dpi,h=deck.Height/dpi,pad=w<920?18:28;
            using(var border=new Pen(Style.Border))
            using(var bg=new SolidBrush(Style.Mint))
            using(var mark=Style.Round(new RectangleF(pad,14,32,32),7))
            using(var pen=new Pen(Style.Page,2.6f){StartCap=LineCap.Round,EndCap=LineCap.Round,LineJoin=LineJoin.Round}) {
                g.DrawLine(border,pad,60,w-pad,60); g.DrawLine(border,pad,h-51,w-pad,h-51);
                g.FillPath(bg,mark);
                g.DrawLines(pen,new[]{new PointF(pad+5,33),new PointF(pad+10,33),new PointF(pad+14,23),
                    new PointF(pad+18,36),new PointF(pad+22,27),new PointF(pad+27,27)});
            }
        }
        static bool SupportedAudio(string path)
        {
            string ext=(Path.GetExtension(path) ?? "").ToLowerInvariant();
            return ext==".mp3" || ext==".wav" || ext==".flac" || ext==".ape" || ext==".ogg" || ext==".m4a";
        }
        static bool SupportedLrc(string path)
        {
            string ext=(Path.GetExtension(path) ?? "").ToLowerInvariant();
            return ext==".lrc" || ext==".ass" || ext==".ssa";
        }
        static bool SupportedReference(string path)
        {
            string ext=(Path.GetExtension(path) ?? "").ToLowerInvariant();
            return ext==".mid" || ext==".midi" || ext==".xml" || ext==".musicxml" || ext==".mxl" || ext==".lab";
        }
        void DragIn(object sender,DragEventArgs e)
        {
            string[] files=e.Data.GetData(DataFormats.FileDrop) as string[];
            bool ok=false;
            if(files!=null && files.Length>0)
                foreach(string f in files) if(SupportedAudio(f) || SupportedLrc(f) || SupportedReference(f)) { ok=true; break; }
            e.Effect=ok ? DragDropEffects.Copy : DragDropEffects.None;
        }
        void Drop(object sender,DragEventArgs e)
        {
            string[] files=e.Data.GetData(DataFormats.FileDrop) as string[];
            if(files==null || files.Length==0) return;
            var audios = new List<string>();
            string refFile = null;
            foreach(string f in files)
            {
                if(SupportedLrc(f)) LoadLyrics(f);
                else if(SupportedReference(f)) refFile = f;
                else if(SupportedAudio(f)) audios.Add(f);
            }
            if(audios.Count>0) EnqueueFiles(audios.ToArray(), true, false);
            if(refFile!=null)
            {
                if(song!=null && analysis==null) ImportReferenceFile(refFile);
                else status.Text="请先等待歌曲分析完成，再拖入标准对照谱文件。";
            }
        }
        void Pick(bool separate)
        {
            using(var dialog=new OpenFileDialog {Title=separate?"选择要分离人声与伴奏的歌曲（可多选）":"选择清唱录音或已分离的人声（可多选）",
                Filter="音频文件 (*.mp3;*.flac;*.ape;*.ogg;*.wav;*.m4a)|*.mp3;*.flac;*.ape;*.ogg;*.wav;*.m4a|无损音频 (*.flac;*.ape;*.wav)|*.flac;*.ape;*.wav",Multiselect=true})
                if(dialog.ShowDialog(this)==DialogResult.OK && dialog.FileNames.Length>0)
                    EnqueueFiles(dialog.FileNames, separate, true);
        }
        void PickToPlaylist(bool separate)
        {
            using(var dialog=new OpenFileDialog {Title="添加歌曲到播放列表（可一次多选）",
                Filter="音频文件 (*.mp3;*.flac;*.ape;*.ogg;*.wav;*.m4a)|*.mp3;*.flac;*.ape;*.ogg;*.wav;*.m4a|无损音频 (*.flac;*.ape;*.wav)|*.flac;*.ape;*.wav",Multiselect=true})
                if(dialog.ShowDialog(this)==DialogResult.OK && dialog.FileNames.Length>0)
                    EnqueueFiles(dialog.FileNames, separate, false);
        }
        void PickLyrics()
        {
            using(var dialog=new OpenFileDialog {
                Title="导入歌词文件（支持逐字 LRC / 普通 LRC / ASS 卡拉OK / 纯文本歌词）",
                Filter="歌词文件 (*.lrc;*.ass;*.ssa;*.txt)|*.lrc;*.ass;*.ssa;*.txt|所有文件 (*.*)|*.*",
                Multiselect=false})
                if(dialog.ShowDialog(this)==DialogResult.OK) LoadLyrics(dialog.FileName);
        }
        void LoadLyrics(string path)
        {
            try {
                LyricTrack track=LyricTrack.Load(path);
                ApplyLoadedLyrics(track, Path.GetFileName(path), false);
            }
            catch(Exception ex) {
                status.Text="无法读取歌词文件："+ex.Message;
            }
        }
        void PasteLyrics()
        {
            using(var dlg=new PasteLyricsDialog(SenseVoiceSession.Available && song!=null))
            {
                if(dlg.ShowDialog(this)!=DialogResult.OK) return;
                try {
                    LyricTrack track=LyricTrack.Parse(dlg.PastedText, "粘贴歌词");
                    ApplyLoadedLyrics(track, "粘贴歌词", dlg.UseNeuralAlignment);
                }
                catch(Exception ex) {
                    status.Text="解析歌词失败："+ex.Message;
                }
            }
        }
        void ApplyLoadedLyrics(LyricTrack track, string label, bool runNeuralImmediately)
        {
            if(track==null || track.Lines.Count==0)
            {
                status.Text="歌词文件中未找到有效歌词内容。";
                return;
            }
            if(song!=null)
            {
                if(track.HasSyllables)
                {
                    track = track.WithAttachedPitches(song.Map);
                    SetSongLyrics(track);
                    status.Text=String.Format("已加载精确逐字歌词：{0}（{1} 句 · {2} 个音节，已绑定音高）。", label, track.Lines.Count, track.Syllables.Count);
                    return;
                }
                if(runNeuralImmediately && SenseVoiceSession.Available)
                {
                    SetSongLyrics(track);
                    RunNeuralLyricAlignmentAsync(track);
                    return;
                }
                if(track.HasTimedLines)
                {
                    // Instant zero-model Acoustic DP alignment so syllables show on pitch bars immediately
                    track = LyricAligner.AlignAcousticDP(track, song.Voice, song.Map, CancellationToken.None);
                    SetSongLyrics(track);
                    status.Text=SenseVoiceSession.Available
                        ? String.Format("已加载歌词 {0}（{1} 句）并完成快速声学逐字对齐；可在「歌词 ▾」运行 SenseVoice AI 精准对齐。", label, track.Lines.Count)
                        : String.Format("已加载歌词 {0}（{1} 句 · {2} 音节）并按音符边界对齐。", label, track.Lines.Count, track.Syllables.Count);
                    return;
                }
                // Untimed plain text lyrics -> auto-run SenseVoice neural forced alignment if available, else acoustic DP
                SetSongLyrics(track);
                if(SenseVoiceSession.Available) RunNeuralLyricAlignmentAsync(track);
                else {
                    track = LyricAligner.AlignAcousticDP(track, song.Voice, song.Map, CancellationToken.None);
                    SetSongLyrics(track);
                    status.Text=String.Format("已加载无时间戳歌词（{0} 句），已按声学音符估算对齐。", track.Lines.Count);
                }
            }
            else
            {
                chart.Lyrics=track;
                UpdateLyricButton();
                chart.Invalidate();
                status.Text=String.Format("已加载歌词：{0}（{1} 句）。", label, track.Lines.Count);
            }
        }
        void SetSongLyrics(LyricTrack track)
        {
            if(song!=null) song.Lyrics=track;
            chart.Lyrics=track;
            if(song!=null) Analysis.SaveLyricsEdit(song);
            UpdateLyricButton();
            RefreshSongCaption();
            chart.Invalidate();
        }
        void UpdateLyricButton()
        {
            bool hasLrc = chart.Lyrics!=null && chart.Lyrics.Lines.Count>0;
            lrcBtn.Text = (hasLrc && chart.Lyrics.HasSyllables) ? "歌词 ● ▾" : "歌词 ▾";
            lrcBtn.Selected = hasLrc && chart.Lyrics.HasSyllables && chart.ShowNoteLyrics;
            lrcBtn.Invalidate();
        }
        void BuildLyricMenu()
        {
            lyricMenu.Items.Clear();
            bool hasSong = song!=null && analysis==null;
            bool hasLyrics = chart.Lyrics!=null && chart.Lyrics.Lines.Count>0;
            bool hasSylls = hasLyrics && chart.Lyrics.HasSyllables;
            bool svReady = SenseVoiceSession.Available;

            lyricMenu.Items.Add("导入歌词 (.lrc / .ass / .txt / ChordPro)…", null, delegate { PickLyrics(); });
            lyricMenu.Items.Add("粘贴歌词文本（支持纯文本 / LRC / 假名注音）…", null, delegate { PasteLyrics(); });
            lyricMenu.Items.Add(new ToolStripSeparator());

            var aiAlign = new ToolStripMenuItem(svReady ? "AI 语音精准逐字对齐 (SenseVoice · 中/日/英)" : "AI 语音精准逐字对齐（未找到 SenseVoice 模型）")
            {
                Enabled = hasSong && hasLyrics && svReady
            };
            aiAlign.Click += delegate { RunNeuralLyricAlignmentAsync(chart.Lyrics); };
            lyricMenu.Items.Add(aiAlign);

            var dpAlign = new ToolStripMenuItem("快速声学逐字对齐 (音符 + 起音 DP)") { Enabled = hasSong && hasLyrics };
            dpAlign.Click += delegate {
                if(song==null || chart.Lyrics==null) return;
                LyricTrack aligned = LyricAligner.AlignAcousticDP(chart.Lyrics, song.Voice, song.Map, CancellationToken.None);
                SetSongLyrics(aligned);
                status.Text=String.Format("快速声学逐字对齐完成：{0} 句 · {1} 个音节已绑定到音高谱。", aligned.Lines.Count, aligned.Syllables.Count);
            };
            lyricMenu.Items.Add(dpAlign);

            var autoSub = new ToolStripMenuItem("AI 自动听写歌词并匹配音高 (无需 LRC)") { Enabled = hasSong && svReady };
            string[][] langs = {
                new[]{"自动识别语言 (Auto)", "auto"},
                new[]{"中文 (普通话)", "zh"},
                new[]{"日语 (日本語)", "ja"},
                new[]{"英语 (English)", "en"},
                new[]{"粤语 (Cantonese)", "yue"}
            };
            foreach(var lg in langs)
            {
                string code = lg[1], lbl = lg[0];
                autoSub.DropDownItems.Add(lbl, null, delegate { RunAutoTranscribeAsync(code); });
            }
            lyricMenu.Items.Add(autoSub);
            lyricMenu.Items.Add(new ToolStripSeparator());

            if(hasLyrics)
            {
                string kindTxt = chart.Lyrics.AlignmentKind==LyricAlignmentKind.NeuralCTC ? "SenseVoice AI 精准对齐"
                    : chart.Lyrics.AlignmentKind==LyricAlignmentKind.NeuralTranscribed ? "SenseVoice AI 自动听写"
                    : chart.Lyrics.AlignmentKind==LyricAlignmentKind.ExactFormat ? "精确逐字格式 (LRC/ASS/MusicXML)"
                    : chart.Lyrics.AlignmentKind==LyricAlignmentKind.AcousticDP ? "快速声学 DP 对齐" : "仅行级时间";
                lyricMenu.Items.Add(new ToolStripMenuItem(String.Format("当前状态：{0}（{1} 音节）", kindTxt, chart.Lyrics.Syllables.Count)) { Enabled = false });
            }

            var noteToggle = new ToolStripMenuItem("在旋律音符上显示逐字歌词") { Checked = chart.ShowNoteLyrics, Enabled = hasSylls };
            noteToggle.Click += delegate {
                chart.ShowNoteLyrics = !chart.ShowNoteLyrics;
                UpdateLyricButton();
                chart.Invalidate();
            };
            lyricMenu.Items.Add(noteToggle);

            var shiftSub = new ToolStripMenuItem("歌词整体时间微调") { Enabled = hasLyrics && hasSong };
            foreach(double d in new[]{ -0.5, -0.1, 0.1, 0.5 })
            {
                double delta = d;
                string txt = delta < 0 ? String.Format("整体提前 {0:0.0} 秒 ({1:+0.0;-0.0}s)", -delta, delta)
                                       : String.Format("整体延后 {0:0.0} 秒 ({1:+0.0;-0.0}s)", delta, delta);
                shiftSub.DropDownItems.Add(txt, null, delegate {
                    if(song==null || chart.Lyrics==null) return;
                    SetSongLyrics(chart.Lyrics.WithTimeOffset(delta, song.Map));
                    status.Text=String.Format("已将歌词整体偏移 {0:+0.00;-0.00} 秒并重新绑定音高。", delta);
                });
            }
            lyricMenu.Items.Add(shiftSub);

            var expLrc = new ToolStripMenuItem("导出逐字增强 LRC (.lrc)…") { Enabled = hasSylls && song!=null };
            expLrc.Click += delegate { ExportEnhancedLrc(); };
            lyricMenu.Items.Add(expLrc);

            var clearLrc = new ToolStripMenuItem("清除歌词") { Enabled = hasLyrics };
            clearLrc.Click += delegate {
                SetSongLyrics(null);
                status.Text="已清除当前歌曲歌词。";
            };
            lyricMenu.Items.Add(clearLrc);
        }
        async void RunNeuralLyricAlignmentAsync(LyricTrack sourceLyrics)
        {
            if(song==null || analysis!=null || sourceLyrics==null) return;
            Song target = song;
            var cts = new CancellationTokenSource();
            analysis = cts;
            meter.Value = 0; meter.Visible = cancel.Visible = true; cancel.Enabled = true;
            UpdateActions(); Arrange();
            IProgress<int> prog = new Progress<int>(delegate(int pct) {
                if(analysis!=cts || closing) return;
                meter.Value = Math.Max(0, Math.Min(100, pct));
                status.Text = "正在用 SenseVoice AI 语音模型精准对齐歌词音节与发音位置…    " + meter.Value + "%";
            });
            try {
                LyricTrack aligned = await Task.Run(delegate {
                    return LyricAligner.AlignNeuralCTC(sourceLyrics, target.Voice, target.Map, "auto", cts.Token, delegate(double f) {
                        prog.Report((int)Math.Round(f * 100));
                    });
                });
                cts.Token.ThrowIfCancellationRequested();
                if(song==target && !closing)
                {
                    SetSongLyrics(aligned);
                    status.Text=String.Format("SenseVoice AI 逐字对齐完成：{0} 句 · {1} 个音节已精准匹配发音位置与音高（右键可微调单字）。",
                        aligned.Lines.Count, aligned.Syllables.Count);
                }
            }
            catch(OperationCanceledException) { status.Text="AI 歌词对齐已取消。"; }
            catch(Exception ex) {
                status.Text="AI 歌词对齐失败："+ex.Message;
                if(!closing) MessageBox.Show(this, ex.Message, "AI 歌词对齐失败", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
            finally {
                analysis = null; cts.Dispose(); meter.Visible = cancel.Visible = false;
                UpdateActions(); Arrange();
            }
        }
        async void RunAutoTranscribeAsync(string langCode)
        {
            if(song==null || analysis!=null) return;
            Song target = song;
            var cts = new CancellationTokenSource();
            analysis = cts;
            meter.Value = 0; meter.Visible = cancel.Visible = true; cancel.Enabled = true;
            UpdateActions(); Arrange();
            IProgress<int> prog = new Progress<int>(delegate(int pct) {
                if(analysis!=cts || closing) return;
                meter.Value = Math.Max(0, Math.Min(100, pct));
                status.Text = "正在用 SenseVoice AI 从人声轨听写歌词并匹配音高…    " + meter.Value + "%";
            });
            try {
                LyricTrack transcribed = await Task.Run(delegate {
                    return LyricAligner.AutoTranscribe(target.Voice, target.Map, langCode, cts.Token, delegate(double f) {
                        prog.Report((int)Math.Round(f * 100));
                    });
                });
                cts.Token.ThrowIfCancellationRequested();
                if(song==target && !closing)
                {
                    SetSongLyrics(transcribed);
                    status.Text=transcribed.Syllables.Count>0
                        ? String.Format("AI 听写完成：共识别 {0} 句 · {1} 个音节并已贴附到音高谱（右键可修改错字或微调时间）。", transcribed.Lines.Count, transcribed.Syllables.Count)
                        : "未在人声轨中识别到清晰歌词语音。";
                }
            }
            catch(OperationCanceledException) { status.Text="AI 听写已取消。"; }
            catch(Exception ex) {
                status.Text="AI 听写失败："+ex.Message;
                if(!closing) MessageBox.Show(this, ex.Message, "AI 听写失败", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
            finally {
                analysis = null; cts.Dispose(); meter.Visible = cancel.Visible = false;
                UpdateActions(); Arrange();
            }
        }
        void ExportEnhancedLrc()
        {
            if(song==null || chart.Lyrics==null || !chart.Lyrics.HasSyllables) return;
            using(var save=new SaveFileDialog {
                Title="导出逐字增强 LRC 歌词",
                Filter="逐字增强 LRC (*.lrc)|*.lrc",
                FileName=song.Name+"-逐字对齐.lrc",
                DefaultExt="lrc", AddExtension=true, OverwritePrompt=true
            })
            if(save.ShowDialog(this)==DialogResult.OK)
            {
                try {
                    var sb = new System.Text.StringBuilder();
                    foreach(LyricLine ln in chart.Lyrics.Lines)
                    {
                        if(ln.Syllables.Count==0) continue;
                        double t0 = ln.Syllables[0].Start;
                        sb.Append('[').Append(FormatLrcTime(t0)).Append(']');
                        for(int k=0; k<ln.Syllables.Count; k++)
                        {
                            LyricSyllable sy = ln.Syllables[k];
                            sb.Append('<').Append(FormatLrcTime(sy.Start)).Append('>').Append(sy.Text);
                            if(k+1<ln.Syllables.Count && sy.Text.Length>0 && LyricTokenizer.IsLatinLetter(sy.Text[sy.Text.Length-1]) &&
                               ln.Syllables[k+1].Text.Length>0 && LyricTokenizer.IsLatinLetter(ln.Syllables[k+1].Text[0]))
                                sb.Append(' ');
                        }
                        sb.AppendLine();
                    }
                    File.WriteAllText(save.FileName, sb.ToString(), System.Text.Encoding.UTF8);
                    status.Text="已导出逐字增强 LRC："+Path.GetFileName(save.FileName);
                }
                catch(Exception ex) {
                    MessageBox.Show(this, ex.Message, "无法导出 LRC", MessageBoxButtons.OK, MessageBoxIcon.Information);
                }
            }
        }
        static string FormatLrcTime(double seconds)
        {
            long cs = (long)Math.Round(Math.Max(0, seconds) * 100.0);
            return String.Format("{0:00}:{1:00}.{2:00}", cs / 6000, (cs / 100) % 60, cs % 100);
        }
        void EnterLivePitchMode(LiveInputSource source)
        {
            if (analysis != null) return;
            if (transport.Playing) AudioAction(transport.Pause);
            try
            {
                if (source == LiveInputSource.Dual)
                {
                    mic.Start(selectedMicIndex);
                    loopbackMon.StartLoopback(selectedLoopbackDeviceId, loopbackVocalFocus);
                }
                else if (source == LiveInputSource.SystemLoopback)
                {
                    loopbackMon.Stop();
                    mic.StartLoopback(selectedLoopbackDeviceId, loopbackVocalFocus);
                }
                else
                {
                    loopbackMon.Stop();
                    mic.Start(selectedMicIndex);
                }
            }
            catch (Exception ex)
            {
                mic.Stop();
                loopbackMon.Stop();
                string titleErr = source == LiveInputSource.Dual
                    ? "无法开启双路实时测音"
                    : (source == LiveInputSource.SystemLoopback ? "无法开启电脑音频内录" : "无法打开麦克风");
                status.Text = titleErr + "：" + ex.Message;
                if (liveMode) ExitLivePitchMode(true);
                MessageBox.Show(this, ex.Message, titleErr, MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            liveSource = source;
            liveMode = true;
            livePaused = false;
            liveTrack.Reset();
            loopbackTrack.Reset();
            dualScoreSum = 0;
            dualScoredFrames = 0;
            liveElapsedBase = 0;
            liveClockStart = LivePitchFrame.Now;
            liveViewSeconds = 0;
            lastLiveTimeText = "00:00.0";

            if (chart.ScaleKind == ScaleGuideKind.Off && !scaleUserTouched)
                SetScaleGuide(ScaleGuideKind.Major, chart.KeyRoot, false);

            chart.LiveMode = true;
            chart.LiveDualMode = (source == LiveInputSource.Dual);
            chart.LiveDualOctaveEquiv = (source == LiveInputSource.Dual) && dualOctaveEquivalent;
            chart.LivePaused = false;
            chart.LiveTrack = liveTrack;
            chart.LiveRefTrack = (source == LiveInputSource.Dual ? loopbackTrack : null);
            chart.LiveSourceLabel = source == LiveInputSource.Dual ? "内录 + 麦克风"
                : (source == LiveInputSource.SystemLoopback ? "电脑内录" : "麦克风");
            chart.LiveVocalFocus = (source == LiveInputSource.SystemLoopback || source == LiveInputSource.Dual) && loopbackVocalFocus;
            chart.MicActive = true;
            chart.LiveUserMidi = float.NaN;
            chart.LiveRefMidi = float.NaN;
            chart.LiveDualScore = -1;
            chart.LiveUserSeconds = double.NaN;
            chart.Seconds = 0;
            chart.Cursor = Cursors.Default;
            seek.SetLiveDuration(0, 0);

            liveBtn.Text = source == LiveInputSource.Dual ? "双路中 ● ▾"
                : (source == LiveInputSource.SystemLoopback ? "内录中 ● ▾" : "麦测音 ● ▾");
            liveBtn.Selected = true; liveBtn.Invalidate();
            micBtn.Text = "跟唱"; micBtn.Selected = false; micBtn.Invalidate();
            play.Text = "冻结";
            abBtn.Text = "清屏"; abBtn.Selected = false; abBtn.Invalidate();
            time.Text = lastLiveTimeText;
            title.Text = source == LiveInputSource.Dual ? "内录 + 麦克风双路实时跟唱"
                : (source == LiveInputSource.SystemLoopback ? "电脑内录实时测音" : "实时清唱测音");
            RefreshLiveCaption();
            status.Text = source == LiveInputSource.Dual
                ? "双路实时跟唱已开启（请戴耳机防串音）：金色宽带/菱形 ◇ = 电脑内录，青绿/珊瑚红细线/圆点 ● = 你的麦克风。"
                : (source == LiveInputSource.SystemLoopback
                    ? "正在测量电脑播放的声音。可在「内录中 ▾」切换快速人声分离或选择播放设备。"
                    : "实时测音已开启：无需播放音频，对着麦克风发声即可看到纯 YIN 音高曲线；可在下方「音阶 ▾」切换参考线。");
            UpdateActions();
            SetVSyncActive(ShouldRunVSync());
            chart.Invalidate();
        }

        void ExitLivePitchMode(bool stopMic)
        {
            if (!liveMode) return;
            liveMode = false;
            livePaused = false;
            chart.LiveMode = false;
            chart.LiveDualMode = false;
            chart.LiveDualOctaveEquiv = false;
            chart.LiveRefTrack = null;
            chart.LiveVocalFocus = false;
            chart.LivePaused = false;
            chart.LiveUserMidi = float.NaN;
            chart.LiveRefMidi = float.NaN;
            chart.LiveDualScore = -1;
            chart.LiveUserSeconds = double.NaN;
            if (stopMic)
            {
                mic.Stop();
                loopbackMon.Stop();
                chart.MicActive = false;
            }
            liveBtn.Text = "实时测音 ▾"; liveBtn.Selected = false; liveBtn.Invalidate();
            if (song != null)
            {
                title.Text = song.Name;
                RefreshSongCaption();
                seek.LoadMap(song.Map);
                chart.Cursor = Cursors.Cross;
                chart.Seconds = seek.Seconds = transport.Position;
                play.Text = transport.Playing ? "暂停" : "播放";
                abBtn.Text = !transport.LoopStart.HasValue ? "AB: 设A点" : (!transport.LoopEnd.HasValue ? "AB: 设B点" : "AB: 清除");
                abBtn.Selected = transport.LoopActive;
            }
            else
            {
                title.Text = "人声音高谱";
                caption.Text = "人声练习";
                seek.LoadMap(null);
                chart.Cursor = Cursors.Default;
                chart.Seconds = 0;
                play.Text = "播放";
                abBtn.Text = "AB: 设A点";
                abBtn.Selected = false;
                time.Text = "00:00.0  /  00:00.0";
            }
            lastPosition = -1;
            abBtn.Invalidate();
            UpdateActions();
            SetVSyncActive(ShouldRunVSync());
            chart.Invalidate();
        }

        void ToggleLivePause()
        {
            if (!liveMode) return;
            livePaused = !livePaused;
            chart.LivePaused = livePaused;
            double maxDur = liveSource == LiveInputSource.Dual
                ? Math.Max(liveTrack.Duration, loopbackTrack.Duration)
                : liveTrack.Duration;
            if (livePaused)
            {
                liveElapsedBase = liveViewSeconds;
                liveTrack.BreakPhrase();
                loopbackTrack.BreakPhrase();
                chart.LiveUserMidi = float.NaN;
                chart.LiveRefMidi = float.NaN;
                chart.Cursor = Cursors.Hand;
                play.Text = "继续";
                seek.SetLiveDuration(maxDur, liveViewSeconds);
                status.Text = "已冻结实时曲线：点击谱面或下方进度条可回看刚才的音高。";
            }
            else
            {
                liveElapsedBase = maxDur;
                liveViewSeconds = maxDur;
                liveClockStart = LivePitchFrame.Now;
                chart.Cursor = Cursors.Default;
                play.Text = "冻结";
                seek.SetLiveDuration(0, 0);
                status.Text = "已恢复实时测音。";
            }
            UpdateActions();
            SetVSyncActive(ShouldRunVSync());
            chart.Invalidate();
        }

        void ClearLiveTrace()
        {
            if (!liveMode) return;
            liveTrack.Reset();
            loopbackTrack.Reset();
            dualScoreSum = 0;
            dualScoredFrames = 0;
            liveElapsedBase = 0;
            liveClockStart = LivePitchFrame.Now;
            liveViewSeconds = 0;
            lastLiveTimeText = "00:00.0";
            chart.Seconds = 0;
            chart.LiveUserMidi = float.NaN;
            chart.LiveRefMidi = float.NaN;
            chart.LiveDualScore = -1;
            time.Text = lastLiveTimeText;
            seek.SetLiveDuration(0, 0);
            chart.Invalidate();
            status.Text = "已清空实时测音曲线。";
        }

        void SeekLive(double t)
        {
            if (!liveMode || !livePaused) return;
            double minO = liveSource == LiveInputSource.Dual
                ? Math.Min(liveTrack.OriginSeconds, loopbackTrack.OriginSeconds)
                : liveTrack.OriginSeconds;
            double maxD = liveSource == LiveInputSource.Dual
                ? Math.Max(liveTrack.Duration, loopbackTrack.Duration)
                : liveTrack.Duration;
            double clamped = Math.Max(minO, Math.Min(maxD, t));
            liveViewSeconds = clamped;
            chart.Seconds = clamped;
            seek.Seconds = clamped;
            seek.Invalidate();
            time.Text = Style.Time(clamped, true);
            chart.Invalidate();
        }

        void ToggleMic()
        {
            if(liveMode) ExitLivePitchMode(true);
            if(chart.MicActive)
            {
                mic.Stop();
                chart.MicActive=false; chart.LiveUserMidi=float.NaN;
                chart.LiveUserSeconds=double.NaN;
                if(session!=null) session.BreakPhrase();
                micBtn.Text="跟唱"; micBtn.Selected=false; micBtn.Invalidate();
                chart.Invalidate();
                status.Text="已关闭麦克风跟唱。";
                return;
            }
            try {
                mic.Start(selectedMicIndex);
                chart.MicActive=true;
                micBtn.Text="跟唱中 ●"; micBtn.Selected=true; micBtn.Invalidate();
                chart.Invalidate();
                status.Text="麦克风已开启：播放歌曲并跟唱，谱面将实时绘制你的音高并打分。";
            }
            catch(Exception ex) {
                status.Text="无法打开麦克风："+ex.Message;
                MessageBox.Show(this,ex.Message,"无法打开麦克风",MessageBoxButtons.OK,MessageBoxIcon.Information);
            }
        }
        void CycleLoop()
        {
            if(liveMode) { ClearLiveTrace(); return; }
            if(song==null) return;
            double t=transport.Position;
            if(!transport.LoopStart.HasValue)
            {
                transport.LoopStart=t;
                transport.LoopEnd=null;
                abBtn.Text="AB: 设B点";
                status.Text="已设置循环起点 A ("+Style.Time(t,true)+")，请播放或定位到终点后再点一次设 B 点。";
            }
            else if(!transport.LoopEnd.HasValue)
            {
                if(t<=transport.LoopStart.Value+0.25)
                {
                    status.Text="B 点需要晚于 A 点至少 0.3 秒。";
                    return;
                }
                transport.LoopEnd=t;
                abBtn.Text="AB: 清除";
                abBtn.Selected=true;
                status.Text=String.Format("AB 循环已开启：{0} — {1}。",Style.Time(transport.LoopStart.Value,true),Style.Time(t,true));
            }
            else
            {
                transport.ClearLoop();
                abBtn.Text="AB: 设A点";
                abBtn.Selected=false;
                status.Text="已清除 AB 循环。";
            }
            SyncLoopVisuals();
        }
        void SyncLoopVisuals()
        {
            chart.LoopStart=seek.LoopStart=transport.LoopStart;
            chart.LoopEnd=seek.LoopEnd=transport.LoopEnd;
            abBtn.Invalidate(); chart.Invalidate(); seek.Invalidate();
        }
        async void OpenSong(string path,bool separate)
        {
            if(analysis!=null || closing) return;
            if(!File.Exists(path) || !SupportedAudio(path)) { status.Text="请选择本地 MP3、FLAC、APE、OGG、WAV 或 M4A 文件。"; return; }
            if(liveMode) ExitLivePitchMode(true);
            CancelBackgroundJob();
            int itemIdx = FindOrAddPlaylistItem(path, separate);
            PlaylistItem curItem = playlist.Items[itemIdx];
            AudioAction(transport.Pause);
            var current=new CancellationTokenSource(); analysis=current;
            curItem.State=PlaylistItemState.Analyzing; curItem.Progress=0; playlist.Invalidate();
            meter.Value=0; meter.Visible=cancel.Visible=true; cancel.Enabled=true;
            chart.EmptyTitle="正在分析歌曲"; chart.EmptyDetail=Path.GetFileName(path); chart.Invalidate();
            UpdateActions(); Arrange();
            IProgress<KeyValuePair<int,string>> ui=new Progress<KeyValuePair<int,string>>(delegate(KeyValuePair<int,string> msg) {
                if(analysis!=current || current.IsCancellationRequested || closing) return;
                int pct=Math.Max(0,Math.Min(100,msg.Key));
                meter.Value=pct;
                curItem.Progress=pct;
                playlist.Invalidate();
                status.Text=msg.Value+"    "+pct+"%";
            });
            Song result=null;
            bool shouldAutoPlay = autoPlayAfterLoad;
            autoPlayAfterLoad = false;
            try {
                result=await Task.Run(delegate {
                    return Analysis.Run(path,separate,current.Token,delegate(int percent,string stage) {
                        ui.Report(new KeyValuePair<int,string>(percent,stage));
                    });
                });
                current.Token.ThrowIfCancellationRequested();
                curItem.State=PlaylistItemState.Ready; curItem.Progress=100; curItem.MetaInfo=FormatItemMeta(result);
                playlist.ActiveIndex=itemIdx; playlist.EnsureVisible(itemIdx);
                UseSong(result); result=null;
                RefreshCacheSizeAsync();
                if(shouldAutoPlay) AudioAction(transport.Play);
                string cacheNote=song.Cached?"（已缓存，下次秒开）":"";
                string lrcNote=chart.Lyrics!=null && chart.Lyrics.Lines.Count>0?" · 已自动匹配同名歌词":"";
                status.Text=song.Rhythm.Strums.Length>0
                    ? "已识别 "+song.Rhythm.Strums.Length+" 次扫弦。金色 ↓ 表示下扫，蓝色 ↑ 表示上扫。可在「吉他」菜单导出伴奏谱。"
                    : song.Map.Notes.Count==0
                    ? "未提取到稳定人声音符。可以切换试听音轨，或导入更清晰的干声。"
                    : "分析完成"+cacheNote+lrcNote+"。可继续拖入其他歌曲加入播放列表后台预分析。";
            }
            catch(OperationCanceledException) {
                curItem.State=Analysis.IsCached(path,separate)?PlaylistItemState.Ready:PlaylistItemState.Queued;
                status.Text="分析已取消。";
            }
            catch(Exception ex) {
                curItem.State=PlaylistItemState.Failed; curItem.ErrorMessage=ex.Message;
                status.Text="分析失败。可重新导入歌曲。";
                if(!closing) MessageBox.Show(this,ex.Message,"无法分析这首歌曲",MessageBoxButtons.OK,MessageBoxIcon.Information);
            }
            finally {
                if(result!=null) result.Dispose();
                analysis=null; current.Dispose(); meter.Visible=cancel.Visible=false;
                chart.EmptyTitle="把 MP3 / FLAC / APE 拖到这里"; chart.EmptyDetail="也可以点击「导入歌曲」，生成可跟唱的人声音高谱。";
                chart.Invalidate(); playlist.Invalidate(); UpdateActions(); Arrange();
                if(closing) Close();
                else if(pendingPlayIndex>=0 && pendingPlayIndex<playlist.Items.Count) {
                    int idx=pendingPlayIndex; pendingPlayIndex=-1;
                    PlayPlaylistIndex(idx, true);
                }
                else PumpBackgroundQueue();
            }
        }
        internal void UseSong(Song loaded)
        {
            if(liveMode) ExitLivePitchMode(true);
            transport.Load(loaded.Mix,loaded.Map.Duration);
            if(song!=null) song.Dispose();
            song=loaded; trackMode=0;
            chart.LiveUserMidi=float.NaN;
            chart.LiveUserSeconds=double.NaN;
            session=new PitchSession(loaded.Map.Pitches.Length);
            chart.Map=loaded.Map; chart.Chords=loaded.Chords; chart.Rhythm=loaded.Rhythm;
            chart.Reference=loaded.Reference; chart.ShowReference=true;
            chart.Session=session; chart.Cursor=Cursors.Cross;
            chart.GuitarCapo=0; UpdateGuitarButton(); UpdateRefButton();
            LyricTrack lrc = loaded.Lyrics;
            if(lrc == null)
            {
                lrc = LyricTrack.TryLoadSibling(loaded.SourcePath);
                if(lrc != null)
                {
                    if(lrc.HasSyllables) lrc = lrc.WithAttachedPitches(loaded.Map);
                    else if(lrc.HasTimedLines) lrc = LyricAligner.AlignAcousticDP(lrc, loaded.Voice, loaded.Map, CancellationToken.None);
                    loaded.Lyrics = lrc;
                }
            }
            chart.Lyrics = lrc;
            UpdateLyricButton();
            seek.LoadMap(loaded.Map); title.Text=loaded.Name;
            abBtn.Text="AB: 设A点"; abBtn.Selected=false;
            SyncLoopVisuals();
            RefreshSongCaption();
            lastPosition=-1; RenderTime(); UpdateActions();
        }
        void RefreshSongCaption()
        {
            if(song==null) return;
            string meta = (song.Isolated ? "已分离人声" : "干声分析") + (song.Map.Neural ? (" · " + NeuralPitch.EngineName + " + YIN") : " · YIN");
            meta += " · " + song.Map.Notes.Count + " 个音符";
            if (HasChords) meta += " · " + song.Chords.KeySummary() + " 调 · " + song.Chords.ChordCount + " 段和弦";
            if (song.Rhythm!=null && song.Rhythm.Bpm>0) meta += String.Format(" · {0:0.#} BPM",song.Rhythm.Bpm);
            if (song.Rhythm!=null && song.Rhythm.Strums.Length>0) meta += " · " + song.Rhythm.Strums.Length + " 次扫弦";
            if (song.Reference!=null) meta += " · 已叠加对照谱";
            if (song.Lyrics!=null && song.Lyrics.HasSyllables) meta += " · 逐字歌词";
            caption.Text=meta+(song.Cached?" · 本地缓存":"");
        }
        void UpdateRefButton()
        {
            bool hasRef = song!=null && song.Reference!=null;
            refBtn.Text = hasRef ? "对照谱 ● ▾" : "对照谱 ▾";
            refBtn.Selected = hasRef && chart.ShowReference;
            refBtn.Invalidate();
        }
        void BuildReferenceMenu()
        {
            refMenu.Items.Clear();
            var searchSub = new ToolStripMenuItem("在线搜原谱 (自动识别歌名)");
            if (song != null)
            {
                SongMetadata meta = SongMetadata.Read(song.SourcePath);
                string tagInfo = string.IsNullOrEmpty(meta.DisplayLabel) ? song.Name : meta.DisplayLabel;
                searchSub.DropDownItems.Add(new ToolStripMenuItem("关键词：" + tagInfo + (meta.FromTags ? "（音频标签）" : "（文件名）")) { Enabled = false });
                searchSub.DropDownItems.Add(new ToolStripSeparator());
                foreach (SearchSite site in SongMetadata.BuildSearchSites(meta))
                {
                    SearchSite s = site;
                    var item = new ToolStripMenuItem(s.Name + "  —  " + s.Description);
                    item.Click += delegate { OpenSearchUrl(s); };
                    searchSub.DropDownItems.Add(item);
                }
            }
            else
            {
                searchSub.DropDownItems.Add(new ToolStripMenuItem("请先导入歌曲以自动提取歌名与艺人") { Enabled = false });
            }
            refMenu.Items.Add(searchSub);
            refMenu.Items.Add(new ToolStripSeparator());

            bool canEdit = song != null && analysis == null;
            var importRef = new ToolStripMenuItem("导入标准对照谱 (.mid / .musicxml / .mxl / .lab)…") { Enabled = canEdit };
            importRef.Click += delegate { PickReferenceFile(); };
            refMenu.Items.Add(importRef);

            var pasteRef = new ToolStripMenuItem("粘贴文本和弦谱 / ChordPro（自动匹配 LRC 时间）…") { Enabled = canEdit };
            pasteRef.Click += delegate { PasteReferenceChords(); };
            refMenu.Items.Add(pasteRef);

            bool hasRef = song != null && song.Reference != null;
            refMenu.Items.Add(new ToolStripSeparator());

            if (hasRef)
            {
                refMenu.Items.Add(new ToolStripMenuItem("当前对照：" + song.Reference.SourceName) { Enabled = false });
            }

            var toggleRef = new ToolStripMenuItem("显示对照谱叠加层") { Enabled = hasRef, Checked = hasRef && chart.ShowReference };
            toggleRef.Click += delegate {
                chart.ShowReference = !chart.ShowReference;
                UpdateRefButton();
                chart.Invalidate();
            };
            refMenu.Items.Add(toggleRef);

            var offsetSub = new ToolStripMenuItem("对照时间偏移微调") { Enabled = hasRef };
            if (hasRef)
            {
                offsetSub.DropDownItems.Add(new ToolStripMenuItem(String.Format("当前偏移：{0:+0.00;-0.00;0.00} 秒", song.Reference.TimeOffset)) { Enabled = false });
                offsetSub.DropDownItems.Add(new ToolStripSeparator());
                foreach (double d in new[] { -2.0, -0.5, -0.1, 0.1, 0.5, 2.0 })
                {
                    double delta = d;
                    string lbl = delta < 0 ? String.Format("提前 {0:0.0} 秒 ({1:+0.0;-0.0}s)", -delta, delta)
                                           : String.Format("延后 {0:0.0} 秒 ({1:+0.0;-0.0}s)", delta, delta);
                    offsetSub.DropDownItems.Add(lbl, null, delegate { AdjustReferenceOffset(song.Reference.TimeOffset + delta); });
                }
                offsetSub.DropDownItems.Add(new ToolStripSeparator());
                offsetSub.DropDownItems.Add("归零 (0.00 秒)", null, delegate { AdjustReferenceOffset(0.0); });
                offsetSub.DropDownItems.Add("自动对齐到原曲识别结果", null, delegate {
                    double best = song.Reference.EstimateBestOffset(song.Map, song.Chords);
                    AdjustReferenceOffset(best);
                });
            }
            refMenu.Items.Add(offsetSub);

            var statsItem = new ToolStripMenuItem("查看 AI 与对照谱匹配统计") { Enabled = hasRef };
            statsItem.Click += delegate { ShowReferenceMetrics(); };
            refMenu.Items.Add(statsItem);

            var clearRef = new ToolStripMenuItem("清除对照谱") { Enabled = hasRef };
            clearRef.Click += delegate {
                if (song == null) return;
                song.Reference = null;
                chart.Reference = null;
                Analysis.SaveReferenceEdit(song);
                UpdateRefButton();
                RefreshSongCaption();
                chart.Invalidate();
                status.Text = "已清除标准对照谱叠加层。";
            };
            refMenu.Items.Add(clearRef);
        }

        void OpenSearchUrl(SearchSite site)
        {
            try
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(site.Url) { UseShellExecute = true });
                status.Text = "已在浏览器中打开 " + site.Name + " 搜谱页面。";
            }
            catch (Exception ex)
            {
                status.Text = "无法打开浏览器：" + ex.Message;
            }
        }

        void PickReferenceFile()
        {
            if (song == null || analysis != null) return;
            using (var dlg = new OpenFileDialog {
                Title = "导入标准对照谱（MIDI / MusicXML / 和弦标注）",
                Filter = "支持的乐谱与和弦 (*.mid;*.midi;*.xml;*.musicxml;*.mxl;*.lab;*.txt)|*.mid;*.midi;*.xml;*.musicxml;*.mxl;*.lab;*.txt|标准 MIDI (*.mid;*.midi)|*.mid;*.midi|MusicXML (*.musicxml;*.xml;*.mxl)|*.musicxml;*.xml;*.mxl|和弦标注 / 文本 (*.lab;*.txt)|*.lab;*.txt",
                Multiselect = false
            })
            {
                if (dlg.ShowDialog(this) == DialogResult.OK) ImportReferenceFile(dlg.FileName);
            }
        }

        void ImportReferenceFile(string path)
        {
            if (song == null || analysis != null) return;
            try
            {
                string ext = (Path.GetExtension(path) ?? "").ToLowerInvariant();
                ReferenceScore rs;
                if (ext == ".mid" || ext == ".midi")
                {
                    int sugMel, sugCh;
                    List<MidiTrackInfo> tracks = ReferenceScore.InspectMidiTracks(path, out sugMel, out sugCh);
                    if (tracks.Count == 0)
                        throw new InvalidDataException("该 MIDI 文件中没有找到包含音符的轨道。");
                    using (var picker = new MidiTrackDialog(Path.GetFileName(path), tracks, sugMel, sugCh))
                    {
                        if (picker.ShowDialog(this) != DialogResult.OK) return;
                        rs = ReferenceScore.LoadMidi(path, picker.SelectedMelodyTrack, picker.SelectedChordTrack, song.Map, song.Chords, picker.AutoAlign);
                    }
                }
                else if (ext == ".xml" || ext == ".musicxml" || ext == ".mxl")
                {
                    rs = ReferenceScore.LoadMusicXml(path, song.Map, song.Chords, true);
                }
                else
                {
                    rs = ReferenceScore.LoadChordFile(path, song.Map.Duration, chart.Lyrics, song.Chords);
                }
                ApplyReferenceScore(rs);
            }
            catch (Exception ex)
            {
                status.Text = "导入对照谱失败：" + ex.Message;
                MessageBox.Show(this, ex.Message, "无法导入对照谱", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
        }

        void PasteReferenceChords()
        {
            if (song == null || analysis != null) return;
            bool hasLrc = chart.Lyrics != null && chart.Lyrics.Lines.Count > 0;
            int lrcCount = hasLrc ? chart.Lyrics.Lines.Count : 0;
            using (var dlg = new PasteChordsDialog(hasLrc, lrcCount))
            {
                if (dlg.ShowDialog(this) != DialogResult.OK) return;
                try
                {
                    ReferenceScore rs = ReferenceScore.ParseChordText(dlg.PastedText, song.Map.Duration, chart.Lyrics, song.Chords, "粘贴和弦谱");
                    ApplyReferenceScore(rs);
                }
                catch (Exception ex)
                {
                    status.Text = "解析粘贴和弦谱失败：" + ex.Message;
                    MessageBox.Show(this, ex.Message, "无法解析和弦谱", MessageBoxButtons.OK, MessageBoxIcon.Information);
                }
            }
        }

        internal void ApplyReferenceScore(ReferenceScore rs)
        {
            if (song == null || rs == null) return;
            song.Reference = rs;
            chart.Reference = rs;
            chart.ShowReference = true;
            Analysis.SaveReferenceEdit(song);
            if (rs.HasLyrics)
            {
                LyricTrack scoreLrc = rs.ToLyricTrack();
                if (scoreLrc != null)
                {
                    song.Lyrics = scoreLrc.WithAttachedPitches(song.Map);
                    chart.Lyrics = song.Lyrics;
                    Analysis.SaveLyricsEdit(song);
                    UpdateLyricButton();
                }
            }
            UpdateRefButton();
            RefreshSongCaption();
            chart.Invalidate();

            ReferenceMetrics m = rs.Evaluate(song.Map, song.Chords);
            string offNote = Math.Abs(rs.TimeOffset) >= 0.01 ? String.Format("（已自动对齐 {0:+0.00;-0.00}s）", rs.TimeOffset) : "";
            string lrcNote = rs.HasLyrics ? String.Format("（含 {0} 个乐谱逐字歌词）", rs.Lyrics.Count) : (rs.UsedLyricAlignment ? "（已按 LRC 歌词对齐）" : "");
            status.Text = "已叠加对照谱「" + rs.SourceName + "」" + offNote + lrcNote + " · " + m.FormatSummary();
        }

        void AdjustReferenceOffset(double newOffset)
        {
            if (song == null || song.Reference == null) return;
            song.Reference.TimeOffset = Math.Round(newOffset, 2);
            Analysis.SaveReferenceEdit(song);
            chart.Invalidate();
            ReferenceMetrics m = song.Reference.Evaluate(song.Map, song.Chords);
            status.Text = String.Format("对照谱时间偏移：{0:+0.00;-0.00;0.00} 秒 · {1}", song.Reference.TimeOffset, m.FormatSummary());
        }

        void ShowReferenceMetrics()
        {
            if (song == null || song.Reference == null) return;
            ReferenceMetrics m = song.Reference.Evaluate(song.Map, song.Chords);
            string detail = String.Format(
                "对照谱来源：{0}\n时间偏移：{1:+0.00;-0.00;0.00} 秒\n对照内容：{2} 个旋律音符 · {3} 段和弦\n\n{4}\n\n提示：在顶部和弦轨右键可一键采用对照谱和弦或手动编辑；在旋律区右键可对单个音符或 AB 区间执行升/降八度与清除误检。",
                song.Reference.SourceName, song.Reference.TimeOffset,
                song.Reference.Notes.Count, song.Reference.ChordCount, m.FormatSummary());
            status.Text = m.FormatSummary();
            MessageBox.Show(this, detail, "AI 识别 vs 标准对照谱统计", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }

        void OnChordContextRequested(Point pt, int segIdx, double clickedTime)
        {
            if (song == null || analysis != null || song.Chords == null) return;
            if (segIdx < 0) segIdx = song.Chords.IndexAt(clickedTime);
            editMenu.Items.Clear();

            if (segIdx < 0 || segIdx >= song.Chords.Segments.Count)
            {
                editMenu.Items.Add(new ToolStripMenuItem("此处无和弦段") { Enabled = false });
                editMenu.Show(chart, pt);
                return;
            }

            ChordSegment seg = song.Chords.Segments[segIdx];
            string curName = ChordMap.FormatChord(seg.Root, seg.Quality, transport.Transpose, chart.GuitarCapo);
            editMenu.Items.Add(new ToolStripMenuItem(String.Format("当前和弦：{0}  [{1} — {2}]",
                curName, Style.Time(seg.Start, true), Style.Time(seg.End, true))) { Enabled = false });
            editMenu.Items.Add(new ToolStripSeparator());

            ChordSegment refChord = song.Reference != null && song.Reference.HasChords
                ? (song.Reference.ChordAt(clickedTime) ?? song.Reference.ChordAt((seg.Start + seg.End) * 0.5))
                : null;
            if (refChord != null && !refChord.IsRest && (seg.IsRest || seg.Root != refChord.Root || seg.Quality != refChord.Quality))
            {
                string refName = ChordMap.FormatChord(refChord.Root, refChord.Quality, transport.Transpose, chart.GuitarCapo);
                editMenu.Items.Add("一键采用对照谱和弦 (" + refName + ")", null, delegate {
                    EditChordReplace(segIdx, refChord.Root, refChord.Quality);
                });
            }

            editMenu.Items.Add("修改当前段和弦…", null, delegate {
                using (var dlg = new ChordEditDialog(seg, transport.Transpose, chart.GuitarCapo, refChord))
                {
                    if (dlg.ShowDialog(this) == DialogResult.OK)
                        EditChordReplace(segIdx, dlg.SelectedRoot, dlg.SelectedQuality);
                }
            });

            var splitItem = new ToolStripMenuItem("在 " + Style.Time(clickedTime, true) + " 处切分和弦") {
                Enabled = clickedTime > seg.Start + 0.12 && clickedTime < seg.End - 0.12
            };
            splitItem.Click += delegate { EditChordSplit(segIdx, clickedTime); };
            editMenu.Items.Add(splitItem);

            var mergeItem = new ToolStripMenuItem("与下一段和弦合并") {
                Enabled = segIdx + 1 < song.Chords.Segments.Count
            };
            mergeItem.Click += delegate { EditChordMergeNext(segIdx); };
            editMenu.Items.Add(mergeItem);

            if (!seg.IsRest)
            {
                editMenu.Items.Add("标记此段为休止 (N.C.)", null, delegate { EditChordReplace(segIdx, -1, ChordQuality.Major); });
            }

            editMenu.Items.Add(new ToolStripSeparator());
            editMenu.Items.Add("重置为自动识别和弦", null, delegate { ResetAutoChordsAsync(); });
            editMenu.Show(chart, pt);
        }

        internal void EditChordReplace(int segIdx, int root, ChordQuality quality)
        {
            if (song == null || song.Chords == null) return;
            song.Chords = song.Chords.WithReplacedSegment(segIdx, root, quality);
            chart.Chords = song.Chords;
            Analysis.SaveChordEdit(song);
            RefreshSongCaption();
            chart.Invalidate();
            UpdateActions();
            string name = ChordMap.FormatChord(root, quality, transport.Transpose, chart.GuitarCapo);
            status.Text = "已将和弦段修改为 " + name + (song.Cached ? "，修订已保存到本地缓存。" : "。");
        }

        internal void EditChordSplit(int segIdx, double splitTime)
        {
            if (song == null || song.Chords == null) return;
            song.Chords = song.Chords.WithSplitAt(segIdx, splitTime);
            chart.Chords = song.Chords;
            Analysis.SaveChordEdit(song);
            RefreshSongCaption();
            chart.Invalidate();
            status.Text = "已在 " + Style.Time(splitTime, true) + " 切分和弦段，可右键任意半段继续修改。";
        }

        internal void EditChordMergeNext(int segIdx)
        {
            if (song == null || song.Chords == null) return;
            song.Chords = song.Chords.WithMergedNext(segIdx);
            chart.Chords = song.Chords;
            Analysis.SaveChordEdit(song);
            RefreshSongCaption();
            chart.Invalidate();
            status.Text = "已合并相邻和弦段" + (song.Cached ? "并保存到缓存。" : "。");
        }

        void OnMelodyContextRequested(Point pt, double clickedTime)
        {
            if (song == null || analysis != null) return;
            editMenu.Items.Clear();

            double tStart = 0, tEnd = 0;
            string targetLabel = null;
            bool inLoop = transport.LoopActive && clickedTime >= transport.LoopStart.Value && clickedTime <= transport.LoopEnd.Value;
            if (inLoop)
            {
                tStart = transport.LoopStart.Value;
                tEnd = transport.LoopEnd.Value;
                targetLabel = String.Format("AB 区间 [{0} — {1}]", Style.Time(tStart, true), Style.Time(tEnd, true));
            }
            else
            {
                MelodyNote note = song.Map.FindNoteAt(clickedTime, 0.14);
                if (note != null)
                {
                    tStart = note.Start;
                    tEnd = note.End;
                    targetLabel = String.Format("音符 {0} [{1} — {2}]",
                        PitchMap.Name(note.Midi + transport.Transpose), Style.Time(tStart, true), Style.Time(tEnd, true));
                }
                else if (transport.LoopActive)
                {
                    tStart = transport.LoopStart.Value;
                    tEnd = transport.LoopEnd.Value;
                    targetLabel = String.Format("AB 区间 [{0} — {1}]", Style.Time(tStart, true), Style.Time(tEnd, true));
                }
            }

            if (targetLabel != null)
            {
                double s0 = tStart, s1 = tEnd;
                editMenu.Items.Add(new ToolStripMenuItem("编辑范围：" + targetLabel) { Enabled = false });
                editMenu.Items.Add(new ToolStripSeparator());
                editMenu.Items.Add("升八度 (+12 半音)", null, delegate { EditMelodyShift(s0, s1, +12); });
                editMenu.Items.Add("降八度 (-12 半音)", null, delegate { EditMelodyShift(s0, s1, -12); });
                editMenu.Items.Add("清除此段误检音符", null, delegate { EditMelodyClear(s0, s1); });
            }
            else
            {
                editMenu.Items.Add(new ToolStripMenuItem("右键点击某个音符条，或先设 AB 区间再右键批量编辑") { Enabled = false });
            }

            if (chart.Lyrics != null && chart.Lyrics.HasSyllables)
            {
                int sylIdx = chart.Lyrics.FindSyllableIndexAt(clickedTime, 0.12);
                if (sylIdx >= 0)
                {
                    LyricSyllable sy = chart.Lyrics.Syllables[sylIdx];
                    string pLbl = float.IsNaN(sy.PitchMidi) ? "—" : PitchMap.Name((int)Math.Round(sy.PitchMidi) + transport.Transpose);
                    editMenu.Items.Add(new ToolStripSeparator());
                    editMenu.Items.Add(String.Format("编辑歌词音节「{0}」({1})…", sy.Text, pLbl), null, delegate {
                        using (var dlg = new SyllableEditDialog(sy, song.Map.Duration, transport.Transpose))
                        {
                            if (dlg.ShowDialog(this) == DialogResult.OK)
                            {
                                SetSongLyrics(chart.Lyrics.WithEditedSyllable(sylIdx, dlg.EditedStart, dlg.EditedEnd, dlg.EditedText, song.Map));
                                status.Text = "已更新歌词音节「" + dlg.EditedText + "」并保存到缓存。";
                            }
                        }
                    });
                    editMenu.Items.Add("音节「" + sy.Text + "」提前 50ms", null, delegate {
                        SetSongLyrics(chart.Lyrics.WithEditedSyllable(sylIdx, Math.Max(0, sy.Start - 0.05), Math.Max(0.05, sy.End - 0.05), sy.Text, song.Map));
                    });
                    editMenu.Items.Add("音节「" + sy.Text + "」延后 50ms", null, delegate {
                        SetSongLyrics(chart.Lyrics.WithEditedSyllable(sylIdx, sy.Start + 0.05, sy.End + 0.05, sy.Text, song.Map));
                    });
                }
            }

            editMenu.Items.Add(new ToolStripSeparator());
            editMenu.Items.Add("重置为自动识别人声音高", null, delegate { ResetAutoPitchAsync(); });
            editMenu.Show(chart, pt);
        }

        internal void EditMelodyShift(double start, double end, int semitones)
        {
            if (song == null || song.Map == null) return;
            song.Map = song.Map.WithShiftedRange(start, end, semitones);
            chart.Map = song.Map;
            double pos = transport.Position;
            seek.LoadMap(song.Map);
            seek.Seconds = pos;
            Analysis.SavePitchEdit(song);
            RefreshSongCaption();
            chart.Invalidate();
            UpdateActions();
            string dir = semitones > 0 ? ("升 " + semitones) : ("降 " + (-semitones));
            status.Text = String.Format("已将 {0} — {1} 人声音高{2}半音{3}",
                Style.Time(start, true), Style.Time(end, true), dir, song.Cached ? "，修订已保存到缓存。" : "。");
        }

        internal void EditMelodyClear(double start, double end)
        {
            if (song == null || song.Map == null) return;
            song.Map = song.Map.WithClearedRange(start, end);
            chart.Map = song.Map;
            double pos = transport.Position;
            seek.LoadMap(song.Map);
            seek.Seconds = pos;
            Analysis.SavePitchEdit(song);
            RefreshSongCaption();
            chart.Invalidate();
            UpdateActions();
            status.Text = String.Format("已清除 {0} — {1} 区间误检音符{2}",
                Style.Time(start, true), Style.Time(end, true), song.Cached ? "，修订已保存到缓存。" : "。");
        }

        async void ResetAutoPitchAsync()
        {
            if (song == null || analysis != null) return;
            Song target = song;
            status.Text = "正在从已分离音轨重新识别人声音高…";
            var cts = new CancellationTokenSource();
            analysis = cts;
            UpdateActions();
            try
            {
                PitchMap fresh = await Task.Run(delegate {
                    return Analysis.RecomputePitch(target, cts.Token, delegate { });
                });
                if (song == target && !closing)
                {
                    chart.Map = fresh;
                    double pos = transport.Position;
                    seek.LoadMap(fresh);
                    seek.Seconds = pos;
                    RefreshSongCaption();
                    chart.Invalidate();
                    status.Text = "已恢复自动识别的人声音高与音符。";
                }
            }
            catch (Exception ex) { status.Text = "重置人声音高失败：" + ex.Message; }
            finally { analysis = null; cts.Dispose(); UpdateActions(); }
        }

        async void ResetAutoChordsAsync()
        {
            if (song == null || analysis != null) return;
            Song target = song;
            status.Text = "正在从伴奏音轨重新识别吉他和弦…";
            var cts = new CancellationTokenSource();
            analysis = cts;
            UpdateActions();
            try
            {
                ChordMap fresh = await Task.Run(delegate {
                    return Analysis.RecomputeChords(target, cts.Token, delegate { });
                });
                if (song == target && !closing)
                {
                    chart.Chords = fresh;
                    RefreshSongCaption();
                    chart.Invalidate();
                    status.Text = "已恢复自动识别的吉他和弦。";
                }
            }
            catch (Exception ex) { status.Text = "重置吉他和弦失败：" + ex.Message; }
            finally { analysis = null; cts.Dispose(); UpdateActions(); }
        }
        void CancelJob()
        {
            if(analysis==null) return;
            cancel.Enabled=false; status.Text="正在取消分析…"; analysis.Cancel();
        }
        void Switch(bool toVoice) { SwitchTrack(toVoice ? 1 : 0); }
        void SwitchTrack(int mode)
        {
            if(song==null || trackMode==mode) return;
            if((mode==1 || mode==2) && !song.Isolated) return;
            if(mode==2 && (string.IsNullOrEmpty(song.Accompaniment) || !File.Exists(song.Accompaniment))) return;
            trackMode=mode;
            string path=mode==0?song.Mix:(mode==1?song.Voice:song.Accompaniment);
            AudioAction(delegate { transport.SwitchSource(path); });
            UpdateActions();
        }
        void ShowZoom() { zoomMenu.Show(zoom,new Point(0,zoom.Height)); }
        void Export()
        {
            if(song==null || song.Map.Notes.Count==0) return;
            using(var save=new SaveFileDialog {Title="导出旋律音符",Filter="标准 MIDI 文件 (*.mid)|*.mid",
                FileName=song.Name+"-人声旋律.mid",DefaultExt="mid",AddExtension=true,OverwritePrompt=true})
                if(save.ShowDialog(this)==DialogResult.OK) {
                    try { Midi.SaveMelody(save.FileName,song.Map,transport.Transpose,song.Rhythm,chart.Lyrics); status.Text="已按当前变调导出 MIDI，音符与已对齐歌词均保留原曲时间。"; }
                    catch(Exception ex) { MessageBox.Show(this,ex.Message,"无法导出 MIDI",MessageBoxButtons.OK,MessageBoxIcon.Information); }
                }
        }
        void UpdateActions()
        {
            bool available=song!=null && analysis==null;
            import.Enabled=dry.Enabled=lrcBtn.Enabled=refBtn.Enabled=analysis==null;
            liveBtn.Enabled=micBtn.Enabled=analysis==null;
            play.Enabled=liveMode || available;
            abBtn.Enabled=liveMode || available;
            seek.Enabled=liveMode ? livePaused : available;
            speedBtn.Enabled=keyBtn.Enabled=guitarBtn.Enabled=available && !liveMode;
            chart.Enabled=analysis==null; export.Enabled=available && !liveMode && song.Map.Notes.Count>0;
            zoom.Enabled=liveMode || available; displayBtn.Enabled=true; scaleBtn.Enabled=true;
            mix.Enabled=available && !liveMode;
            voice.Enabled=available && !liveMode && song.Isolated;
            acc.Enabled=available && !liveMode && song.Isolated && !string.IsNullOrEmpty(song.Accompaniment) && File.Exists(song.Accompaniment);
            mix.Selected=available && !liveMode && trackMode==0;
            voice.Selected=available && !liveMode && trackMode==1;
            acc.Selected=available && !liveMode && trackMode==2;
            mix.Invalidate(); voice.Invalidate(); acc.Invalidate();
        }
        void Toggle()
        {
            if(liveMode) { ToggleLivePause(); return; }
            if(song==null || analysis!=null) return;
            AudioAction(delegate { if(transport.Playing) transport.Pause(); else transport.Play(); });
        }
        void HandleAudioError(Exception ex)
        {
            if(song!=null) {
                string p=trackMode==0?song.Mix:(trackMode==1?song.Voice:song.Accompaniment);
                transport.Load(p,song.Map.Duration);
            }
            status.Text="请检查 Windows 默认输出设备。"+ex.Message;
            lastPosition=-1;
            UpdatePlaybackFrame(false, false);
        }
        void AudioAction(Action action)
        {
            try { action(); UpdatePlaybackFrame(false, false); }
            catch(Exception ex) { HandleAudioError(ex); }
        }
        void RenderTime()
        {
            UpdatePlaybackFrame(false, false);
        }
        void UpdatePlaybackFrame(bool immediatePaint, bool forceChart)
        {
            double t=transport.Position;
            bool running=transport.Playing;
            bool stateChanged = (running != lastPlaying);
            SetVSyncActive(ShouldRunVSync());
            if(stateChanged || Math.Abs(t-lastPosition)>.0001 || forceChart) {
                lastPlaying=running; lastPosition=t;
                if(stateChanged) play.Text=running?"暂停":"播放";
                chart.Seconds=seek.Seconds=t;
                chart.Invalidate();
                if(immediatePaint) chart.Update();
                double dur = song==null ? 0 : song.Map.Duration;
                int seekPx = dur>0 ? (int)Math.Round(t/dur*Math.Max(1,seek.Width-16)) : 0;
                if(stateChanged || seekPx!=lastSeekPixel) { lastSeekPixel=seekPx; seek.Invalidate(); }
                string value=Style.Time(t,true)+"  /  "+Style.Time(dur,true);
                if(time.Text!=value) time.Text=value;
            }
        }
        protected override bool ProcessCmdKey(ref Message m,Keys key)
        {
            if(liveMode && analysis==null) {
                if(key==Keys.Space) { ToggleLivePause(); return true; }
                if(livePaused && (key==Keys.Left || key==Keys.Right)) {
                    SeekLive(liveViewSeconds + (key==Keys.Left ? -1.0 : 1.0));
                    return true;
                }
            }
            if(analysis==null && song!=null && !liveMode) {
                if(key==Keys.Space) { Toggle(); return true; }
                if(key==Keys.Left || key==Keys.Right) {
                    AudioAction(delegate { transport.Seek(transport.Position+(key==Keys.Left?-1:1)); }); return true;
                }
                if(key==Keys.A) { transport.LoopStart=transport.Position; if(transport.LoopEnd.HasValue && transport.LoopEnd<=transport.LoopStart) transport.LoopEnd=null; abBtn.Text=transport.LoopEnd.HasValue?"AB: 清除":"AB: 设B点"; abBtn.Selected=transport.LoopActive; SyncLoopVisuals(); return true; }
                if(key==Keys.B && transport.LoopStart.HasValue && transport.Position>transport.LoopStart.Value+0.25) { transport.LoopEnd=transport.Position; abBtn.Text="AB: 清除"; abBtn.Selected=true; SyncLoopVisuals(); return true; }
                if(key==Keys.C && transport.LoopStart.HasValue) { transport.ClearLoop(); abBtn.Text="AB: 设A点"; abBtn.Selected=false; SyncLoopVisuals(); return true; }
            }
            if(key==(Keys.Control|Keys.L)) { TogglePlaylist(); return true; }
            if(key==(Keys.Control|Keys.Left) || key==Keys.PageUp) { StepPlaylist(-1,true); return true; }
            if(key==(Keys.Control|Keys.Right) || key==Keys.PageDown) { StepPlaylist(1,true); return true; }
            if(key==(Keys.Control|Keys.O) && analysis==null) { Pick(true); return true; }
            return base.ProcessCmdKey(ref m,key);
        }
        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            CancelBackgroundJob();
            if(analysis!=null) { e.Cancel=true; closing=true; CancelJob(); }
            else StopVSync();
            base.OnFormClosing(e);
        }
        protected override void Dispose(bool disposing)
        {
            if(disposing) {
                CancelBackgroundJob();
                StopVSync();
                tick.Stop(); tick.Dispose();
                vsyncWake.Dispose();
                zoomMenu.Dispose(); speedMenu.Dispose(); transposeMenu.Dispose(); displayMenu.Dispose(); scaleMenu.Dispose(); liveMenu.Dispose(); guitarMenu.Dispose(); refMenu.Dispose(); lyricMenu.Dispose(); editMenu.Dispose();
                mic.Dispose(); loopbackMon.Dispose(); transport.Dispose();
                if(song!=null) { song.Dispose(); song=null; }
            }
            base.Dispose(disposing);
        }
    }
}
