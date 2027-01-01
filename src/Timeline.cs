using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Windows.Forms;

namespace VocalTrace
{
    internal static class Style
    {
        public static readonly Color Page=Color.FromArgb(15,24,34), Surface=Color.FromArgb(22,36,49);
        public static readonly Color Border=Color.FromArgb(49,68,81), Ink=Color.FromArgb(240,241,231);
        public static readonly Color Muted=Color.FromArgb(167,185,193), Gold=Color.FromArgb(255,202,122);
        public static readonly Color Mint=Color.FromArgb(116,223,202), Coral=Color.FromArgb(255,112,122);
        public static readonly Color Sky=Color.FromArgb(116,192,255), Lavender=Color.FromArgb(168,152,255);
        public static Font Typeface(float pt,bool bold) { return new Font("Microsoft YaHei UI",pt,bold?FontStyle.Bold:FontStyle.Regular); }
        public static void Text(Graphics g,string text,float size,bool bold,Color ink,float x,float y)
        {
            using(var f=new Font("Microsoft YaHei UI",size,bold?FontStyle.Bold:FontStyle.Regular,GraphicsUnit.Pixel))
            using(var b=new SolidBrush(ink)) g.DrawString(text,f,b,x,y,StringFormat.GenericTypographic);
        }
        public static GraphicsPath Round(RectangleF r,float radius)
        {
            float d=Math.Min(radius*2,Math.Min(r.Width,r.Height));
            var p=new GraphicsPath();
            if(d<1) { p.AddRectangle(r); return p; }
            p.AddArc(r.X,r.Y,d,d,180,90); p.AddArc(r.Right-d,r.Y,d,d,270,90);
            p.AddArc(r.Right-d,r.Bottom-d,d,d,0,90); p.AddArc(r.X,r.Bottom-d,d,d,90,90);
            p.CloseFigure(); return p;
        }
        public static string Time(double seconds,bool fraction)
        {
            long tenths=(long)Math.Floor(Math.Max(0,seconds)*10+.000001);
            return String.Format("{0:00}:{1:00}",tenths/600,(tenths/10)%60)+(fraction?"."+(tenths%10):"");
        }
    }

    internal sealed class PitchChart : Control
    {
        public PitchMap Map;
        public ChordMap Chords;
        public RhythmMap Rhythm;
        public ReferenceScore Reference;
        public bool ShowReference=true;
        public bool ShowRhythm=true;
        public PitchSession Session;
        public LyricTrack Lyrics;
        public double Seconds, WindowSeconds=8;
        public int Transpose;
        public int GuitarCapo;
        public bool ShowChords=true;
        public bool ShowFretboard=true;
        public bool ShowNoteLyrics=true;
        public bool ShowJianpu;
        public int KeyRoot;
        public bool ShowPianoKeys=true;
        public bool MicActive;
        public bool LiveMode;
        public bool LiveDualMode;
        public bool LiveDualOctaveEquiv;
        public bool LiveVocalFocus;
        public bool LivePaused;
        public LivePitchTrack LiveTrack;
        public LivePitchTrack LiveRefTrack;
        public string LiveSourceLabel="麦克风";
        public ScaleGuideKind ScaleKind=ScaleGuideKind.Off;
        public int ScaleRoot;
        public float LiveUserMidi=float.NaN;
        public float LiveRefMidi=float.NaN;
        public int LiveDualScore=-1;
        public double LiveUserSeconds=double.NaN;
        public double? LoopStart, LoopEnd;
        public string EmptyTitle="把 MP3 / FLAC / APE 拖到这里";
        public string EmptyDetail="也可以点击「导入歌曲」，生成可跟唱的人声音高谱。";
        public event Action<double> SeekRequested;
        public event Action<double> LiveSeekRequested;
        public event Action<Point, int, double> ChordContextRequested;
        public event Action<Point, double> MelodyContextRequested;

        static readonly Color[] TraceColors={ Color.FromArgb(255,232,179),Style.Gold,Color.FromArgb(255,155,112) };

        // Pre-allocated GDI+ resources (zero allocations during 60fps scrolling!)
        readonly Font fHeader=new Font("Microsoft YaHei UI",15,FontStyle.Bold,GraphicsUnit.Pixel);
        readonly Font fNoteRead=new Font("Microsoft YaHei UI",19,FontStyle.Bold,GraphicsUnit.Pixel);
        readonly Font fSmall=new Font("Microsoft YaHei UI",12,FontStyle.Regular,GraphicsUnit.Pixel);
        readonly Font fSmallBold=new Font("Microsoft YaHei UI",12,FontStyle.Bold,GraphicsUnit.Pixel);
        readonly Font fLyricCur=new Font("Microsoft YaHei UI",13,FontStyle.Bold,GraphicsUnit.Pixel);
        readonly Font fLyricNext=new Font("Microsoft YaHei UI",11,FontStyle.Regular,GraphicsUnit.Pixel);
        readonly Font fAxis=new Font("Segoe UI",11,GraphicsUnit.Pixel);
        readonly Font fChordBold=new Font("Segoe UI",11.5f,FontStyle.Bold,GraphicsUnit.Pixel);
        readonly Font fChordReg=new Font("Segoe UI",11f,FontStyle.Bold,GraphicsUnit.Pixel);
        readonly Font fRefChord=new Font("Segoe UI",10f,FontStyle.Bold,GraphicsUnit.Pixel);
        readonly Font fNoteLyric=new Font("Microsoft YaHei UI",11.5f,FontStyle.Bold,GraphicsUnit.Pixel);
        readonly Font fLoopTag=new Font("Segoe UI",9.5f,FontStyle.Bold,GraphicsUnit.Pixel);
        readonly Font fScaleDeg=new Font("Segoe UI",9.5f,FontStyle.Bold,GraphicsUnit.Pixel);
        readonly Font fEmptyTitle=new Font("Microsoft YaHei UI",21,FontStyle.Bold,GraphicsUnit.Pixel);

        readonly SolidBrush bInk=new SolidBrush(Style.Ink);
        readonly SolidBrush bMuted=new SolidBrush(Style.Muted);
        readonly SolidBrush bGold=new SolidBrush(Style.Gold);
        readonly SolidBrush bMint=new SolidBrush(Style.Mint);
        readonly SolidBrush bCoral=new SolidBrush(Style.Coral);
        readonly SolidBrush bSky=new SolidBrush(Style.Sky);
        readonly SolidBrush bLavender=new SolidBrush(Style.Lavender);
        readonly SolidBrush bPage=new SolidBrush(Style.Page);
        readonly SolidBrush bNoteBar=new SolidBrush(Color.FromArgb(82,85,152,172));
        readonly SolidBrush bRefNoteFill=new SolidBrush(Color.FromArgb(36,168,152,255));
        readonly SolidBrush bRefChordFill=new SolidBrush(Color.FromArgb(42,168,152,255));
        readonly SolidBrush bRefChordDiff=new SolidBrush(Color.FromArgb(56,255,112,122));
        readonly SolidBrush bLyricPillBg=new SolidBrush(Color.FromArgb(186,13,22,32));
        readonly SolidBrush bLyricActiveBg=new SolidBrush(Color.FromArgb(220,24,62,58));
        readonly SolidBrush bLoopFill=new SolidBrush(Color.FromArgb(26,116,223,202));
        readonly SolidBrush bChordActive=new SolidBrush(Color.FromArgb(72,Style.Gold));
        readonly SolidBrush bChordIdle=new SolidBrush(Color.FromArgb(52,42,68,88));
        readonly SolidBrush bScoreMintBg=new SolidBrush(Color.FromArgb(40,Style.Mint));
        readonly SolidBrush bScoreGoldBg=new SolidBrush(Color.FromArgb(40,Style.Gold));
        readonly SolidBrush bScoreCoralBg=new SolidBrush(Color.FromArgb(40,Style.Coral));
        readonly SolidBrush bScaleTonicRow=new SolidBrush(Color.FromArgb(26,255,202,122));
        readonly SolidBrush bScaleDegreeRow=new SolidBrush(Color.FromArgb(12,116,223,202));
        readonly SolidBrush bOutOfScaleRow=new SolidBrush(Color.FromArgb(34,8,14,21));
        readonly SolidBrush bScaleDegText=new SolidBrush(Color.FromArgb(190,116,223,202));
        readonly SolidBrush bTunerBg=new SolidBrush(Color.FromArgb(145,14,24,34));
        readonly SolidBrush bTunerOkZone=new SolidBrush(Color.FromArgb(46,116,223,202));
        readonly SolidBrush bLoopbackFill=new SolidBrush(Color.FromArgb(95,255,202,122));
        readonly SolidBrush[] traceBrushes;

        readonly Pen pMinor=new Pen(Color.FromArgb(36,57,73));
        readonly Pen pScaleTonic=new Pen(Color.FromArgb(156,255,202,122),1.4f);
        readonly Pen pScaleDegree=new Pen(Color.FromArgb(92,116,223,202),1f);
        readonly Pen pScaleOut=new Pen(Color.FromArgb(24,57,73),1f);
        readonly Pen pLiveGuide=new Pen(Color.FromArgb(96,116,223,202),1f){DashPattern=new[]{4f,4f}};
        readonly Pen pLoopbackHalo=new Pen(Color.FromArgb(62,255,202,122),7.5f){StartCap=LineCap.Round,EndCap=LineCap.Round,LineJoin=LineJoin.Round};
        readonly Pen pLoopbackCore=new Pen(Color.FromArgb(238,255,202,122),2.5f){StartCap=LineCap.Round,EndCap=LineCap.Round,LineJoin=LineJoin.Round};
        readonly Pen pLoopbackGuide=new Pen(Color.FromArgb(110,255,202,122),1f){DashPattern=new[]{4f,4f}};
        readonly Pen pLoopbackDiamond=new Pen(Style.Gold,1.8f);
        readonly Pen pMicDotRing=new Pen(Color.FromArgb(225,240,246,248),1.4f);
        readonly Pen pLiveGuideCoral=new Pen(Color.FromArgb(100,255,112,122),1f){DashPattern=new[]{4f,4f}};
        readonly Pen pLiveGuideSky=new Pen(Color.FromArgb(100,106,212,255),1f){DashPattern=new[]{4f,4f}};
        readonly Pen pTunerTrack=new Pen(Color.FromArgb(62,90,108),1f);
        readonly Pen pTunerCenter=new Pen(Color.FromArgb(150,240,241,231),1.2f);
        readonly Pen pBeat=new Pen(Color.FromArgb(42,Style.Sky),1f);
        readonly Pen pUp=new Pen(Style.Sky,1.6f);
        readonly Pen pDown=new Pen(Style.Gold,1.6f);
        readonly Pen pKeyBorder=new Pen(Color.FromArgb(30,46,60));
        readonly Pen pCursor=new Pen(Style.Mint,1.4f);
        readonly Pen pLoopDash=new Pen(Style.Mint,1.3f){DashPattern=new[]{6f,4f}};
        readonly Pen pChordActive=new Pen(Style.Gold,1.3f);
        readonly Pen pChordIdle=new Pen(Color.FromArgb(62,90,110),1f);
        readonly Pen pRefNote=new Pen(Color.FromArgb(190,168,152,255),1.35f);
        readonly Pen pRefChord=new Pen(Color.FromArgb(140,168,152,255),1f);
        readonly Pen pRefChordDiff=new Pen(Color.FromArgb(190,255,112,122),1.1f);
        readonly Pen pLyricActive=new Pen(Style.Mint,1f);
        readonly Pen pMelisma=new Pen(Color.FromArgb(125,Style.Ink),1.2f);
        readonly Pen pScoreMint=new Pen(Style.Mint);
        readonly Pen pScoreGold=new Pen(Style.Gold);
        readonly Pen pScoreCoral=new Pen(Style.Coral);
        readonly Pen[] tracePens;
        readonly Pen pUserOk, pUserOff, pUserFree, pUserGold;

        readonly StringFormat sfCenter=new StringFormat{Alignment=StringAlignment.Center,LineAlignment=StringAlignment.Center};
        readonly StringFormat sfLyric=new StringFormat{Alignment=StringAlignment.Center,LineAlignment=StringAlignment.Center,Trimming=StringTrimming.EllipsisCharacter,FormatFlags=StringFormatFlags.NoWrap};

        // Zero-allocation polyline staging + exact-length pooled arrays + playhead triangle & diamond
        readonly PointF[] polyBuf=new PointF[2048];
        readonly PointF[][] polyPool=new PointF[2049][];
        readonly PointF[] playheadTri=new PointF[3];
        readonly PointF[] diamondPts=new PointF[4];

        // DPI-keyed text/label/tick measurement caches (zero MeasureString/String.Format per frame)
        float cacheScale=-1f;
        readonly Dictionary<string,SizeF> noteLyricSizeCache=new Dictionary<string,SizeF>(512);
        readonly Dictionary<string,float> karaokeWidthCache=new Dictionary<string,float>(512);
        float[] karaokeWidths=new float[64];
        bool[] karaokeSpaces=new bool[64];
        readonly Dictionary<int,string> chordLabelCache=new Dictionary<int,string>(128);
        readonly Dictionary<int,string> timeTickCache=new Dictionary<int,string>(256);

        // Cached header readout strings
        int lastReadoutMidi=int.MinValue, lastReadoutKeyRoot=-1;
        bool lastReadoutJianpu;
        string cachedReading="—";
        int lastHzTenths=-1;
        string cachedHz="";
        int lastScoreVal=-1;
        string cachedScoreText="";
        int lastLiveMidiRound=int.MinValue, lastLiveHzTenths=-1, lastLiveCentsInt=int.MinValue, lastLiveKeyRoot=-1;
        bool lastLiveInScale, lastLiveJianpu, lastLiveDualFlag;
        string cachedLiveNote="—", cachedLiveHz="", cachedLiveCents="—";
        int lastRefMidiRound=int.MinValue, lastDualScoreVal=-2;
        string cachedRefNote="内 —", cachedDualMicNote="麦 —", cachedDualScore="";

        // Cached reference-chord mismatch flags (0 Chords.At binary searches per frame)
        ReferenceScore cachedRefForMismatch;
        ChordMap cachedChordsForMismatch;
        double cachedRefOffsetForMismatch=double.NaN;
        bool[] refChordMismatch;

        // Cached static backdrop bitmap (value-equality key, zero string allocations!)
        Bitmap backdrop;
        int bdW, bdH, bdLow, bdHigh, bdKeyRoot, bdCapo, bdScaleRoot;
        ScaleGuideKind bdScaleKind;
        float bdScale, bdHeaderRight=236f;
        string bdLiveSourceLabel;
        bool bdPiano, bdJianpu, bdChord, bdLyrics, bdMicLegend, bdStrums, bdRefAny, bdRefChords, bdLiveMode, bdLiveDualMode, bdLiveDualOctaveEquiv, bdLiveVocalFocus;

        // Cached fretboard card bitmap (value-equality key, zero string allocations!)
        Bitmap fretCard;
        int fretTargetRoot=-1, fretTargetQual=-1, fretNextRoot=-1, fretNextQual=-1, fretCapo, fretTranspose;
        bool fretPreviewNext;
        float fretScale=-1f;

        // 2-slot rolling scrolling plot tile cache (eliminates per-frame rhythm/notes/contour rasterization!)
        readonly Bitmap[] plotTiles=new Bitmap[2];
        readonly int[] plotTileIdx={-1,-1};
        PitchMap tileMap;
        ReferenceScore tileRef;
        double tileRefOff=double.NaN, tileSpan=-1;
        RhythmMap tileRhythm;
        bool tileHasStrums, tileHasRefMel;
        int tileTranspose, tileLow, tileHigh, tilePxW, tilePxH, tileScaleRoot;
        ScaleGuideKind tileScaleKind;
        float tileScale=-1f;

        public PitchChart()
        {
            SetStyle(ControlStyles.Opaque|ControlStyles.OptimizedDoubleBuffer|ControlStyles.AllPaintingInWmPaint|ControlStyles.UserPaint|ControlStyles.ResizeRedraw,true);
            BackColor=Style.Page; AccessibleRole=AccessibleRole.Graphic; AccessibleName="人声音高随时间变化，同一高度表示同一音高";
            tracePens=new Pen[3]; traceBrushes=new SolidBrush[3];
            for(int i=0;i<3;i++) {
                tracePens[i]=new Pen(TraceColors[i],2.4f){StartCap=LineCap.Round,EndCap=LineCap.Round,LineJoin=LineJoin.Round};
                traceBrushes[i]=new SolidBrush(TraceColors[i]);
            }
            pUserOk=new Pen(Style.Mint,2.6f){StartCap=LineCap.Round,EndCap=LineCap.Round,LineJoin=LineJoin.Bevel};
            pUserOff=new Pen(Style.Coral,2.6f){StartCap=LineCap.Round,EndCap=LineCap.Round,LineJoin=LineJoin.Bevel};
            pUserFree=new Pen(Style.Sky,2.4f){StartCap=LineCap.Round,EndCap=LineCap.Round,LineJoin=LineJoin.Bevel};
            pUserGold=new Pen(Style.Gold,2.6f){StartCap=LineCap.Round,EndCap=LineCap.Round,LineJoin=LineJoin.Bevel};
        }

        protected override void OnPaintBackground(PaintEventArgs e) { }

        void EnsureTextCaches(float scale)
        {
            if (Math.Abs(cacheScale - scale) <= 0.001f) return;
            cacheScale = scale;
            noteLyricSizeCache.Clear();
            karaokeWidthCache.Clear();
        }

        string GetCachedChordLabel(int root, ChordQuality qual, int transpose, int capo, bool jianpu, int keyRoot)
        {
            int key = ((root & 15)) | (((int)qual & 15) << 4) | (((transpose + 16) & 63) << 8) |
                      ((capo & 31) << 14) | ((jianpu ? 1 : 0) << 19) | ((keyRoot & 15) << 20);
            string label;
            if (!chordLabelCache.TryGetValue(key, out label))
            {
                if (chordLabelCache.Count >= 2048) chordLabelCache.Clear();
                label = ChordMap.FormatChord(root, qual, transpose, capo, jianpu, keyRoot);
                chordLabelCache[key] = label;
            }
            return label;
        }

        string GetCachedTimeTick(double seconds, bool fraction)
        {
            long tenths = (long)Math.Floor(Math.Max(0, seconds) * 10 + 0.000001);
            if (!fraction) tenths = (tenths / 10) * 10;
            int key = (int)(((ulong)tenths << 1) | (fraction ? 1UL : 0UL));
            string s;
            if (!timeTickCache.TryGetValue(key, out s))
            {
                if (timeTickCache.Count >= 2048) timeTickCache.Clear();
                s = Style.Time(seconds, fraction);
                timeTickCache[key] = s;
            }
            return s;
        }

        void EnsureRefChordMismatch()
        {
            if (Reference == cachedRefForMismatch && Chords == cachedChordsForMismatch &&
                cachedRefOffsetForMismatch == Reference.TimeOffset && refChordMismatch != null)
                return;
            cachedRefForMismatch = Reference;
            cachedChordsForMismatch = Chords;
            cachedRefOffsetForMismatch = Reference.TimeOffset;
            int n = Reference.Chords.Count;
            refChordMismatch = new bool[n];
            if (!HasChordTrack) return;
            double off = Reference.TimeOffset;
            for (int i = 0; i < n; i++)
            {
                ChordSegment seg = Reference.Chords[i];
                if (seg.IsRest) continue;
                double ss = seg.Start + off, se = seg.End + off, dur = se - ss;
                int matches = 0;
                for (int k = 0; k < 3; k++)
                {
                    double probe = ss + dur * (0.25 + k * 0.25);
                    ChordSegment aiSeg = Chords.At(probe);
                    if (aiSeg != null && !aiSeg.IsRest && aiSeg.Root == seg.Root && aiSeg.Quality == seg.Quality)
                        matches++;
                }
                refChordMismatch[i] = matches < 2;
            }
        }

        double Span { get { return LiveMode?WindowSeconds:(Map==null?WindowSeconds:Math.Min(WindowSeconds,Math.Max(1,Map.Duration))); } }
        double LeftTime { get { return LiveMode?(Seconds-WindowSeconds*.82):(Map==null?0:Math.Max(0,Math.Min(Map.Duration-Span,Seconds-Span*.34))); } }
        bool HasChordTrack { get { return !LiveMode && ShowChords && Chords!=null && Chords.ChordCount>0; } }
        bool HasRefMelody { get { return !LiveMode && ShowReference && Reference!=null && Reference.HasMelody; } }
        bool HasRefChords { get { return !LiveMode && ShowReference && Reference!=null && Reference.HasChords; } }
        bool HasRefAny { get { return HasRefMelody || HasRefChords; } }
        bool HasStrums { get { return !LiveMode && ShowRhythm && Rhythm!=null && Rhythm.Strums.Length>0; } }
        bool HasLyrics { get { return !LiveMode && Lyrics!=null && Lyrics.Lines.Count>0; } }
        float RefChordTop { get { return HasChordTrack ? 75f : 49f; } }

        RectangleF Plot(float w,float h)
        {
            float left = ShowPianoKeys ? 78 : 57;
            float top = LiveMode ? 52 : (HasChordTrack ? 80 : 57);
            if (HasRefChords) top = RefChordTop + 26;
            if (HasStrums) top += 21;
            float bottom = HasLyrics ? h-62 : h-35;
            return RectangleF.FromLTRB(left,top,w-19,Math.Max(top+65,bottom));
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (LiveMode)
            {
                double minO = LiveTrack != null ? LiveTrack.OriginSeconds : 0.0;
                double maxD = LiveTrack != null ? LiveTrack.Duration : 0.0;
                if (LiveDualMode && LiveRefTrack != null)
                {
                    if (LiveTrack == null) { minO = LiveRefTrack.OriginSeconds; maxD = LiveRefTrack.Duration; }
                    else { minO = Math.Min(minO, LiveRefTrack.OriginSeconds); maxD = Math.Max(maxD, LiveRefTrack.Duration); }
                }
                if (LivePaused && maxD > 0.1 && e.Button == MouseButtons.Left && LiveSeekRequested != null)
                {
                    using (var g = CreateGraphics())
                    {
                        float s = g.DpiX / 96, x = e.X / s, y = e.Y / s;
                        RectangleF plot = Plot(Width / s, Height / s);
                        if (plot.Contains(x, y))
                        {
                            double t = LeftTime + (x - plot.Left) / plot.Width * Span;
                            LiveSeekRequested(Math.Max(minO, Math.Min(maxD, t)));
                        }
                    }
                }
                return;
            }
            if(Map==null) return;
            using(var g=CreateGraphics()) {
                float s=g.DpiX/96, x=e.X/s, y=e.Y/s;
                RectangleF plot=Plot(Width/s,Height/s);
                if(e.Button==MouseButtons.Left && SeekRequested!=null)
                {
                    RectangleF hit=HasChordTrack || HasRefChords || HasStrums ? RectangleF.FromLTRB(plot.Left,48,plot.Right,plot.Bottom) : plot;
                    if(hit.Contains(x,y)) SeekRequested(Math.Min(Map.Duration,LeftTime+(x-plot.Left)/plot.Width*Span));
                }
                else if(e.Button==MouseButtons.Right && x>=plot.Left && x<=plot.Right)
                {
                    double t=Math.Max(0,Math.Min(Map.Duration,LeftTime+(x-plot.Left)/plot.Width*Span));
                    float refBot = HasRefChords ? RefChordTop + 20f : 74f;
                    if((HasChordTrack && y>=48 && y<=75) || (HasRefChords && y>=RefChordTop && y<=refBot))
                    {
                        if(ChordContextRequested!=null)
                        {
                            int segIdx = Chords!=null ? Chords.IndexAt(t) : -1;
                            ChordContextRequested(e.Location, segIdx, t);
                        }
                    }
                    else if(y>=plot.Top && y<=plot.Bottom && MelodyContextRequested!=null)
                    {
                        MelodyContextRequested(e.Location, t);
                    }
                }
            }
        }

        static bool Natural(int midi)
        { int n=((midi%12)+12)%12; return n==0||n==2||n==4||n==5||n==7||n==9||n==11; }

        string FormatNote(int midi)
        {
            return ShowJianpu ? PitchMap.Jianpu(midi,KeyRoot) : PitchMap.Name(midi);
        }

        void EnsureBackdrop(int pxW, int pxH, float scale, float w, float h, RectangleF plot, int low, int high, bool showMicLegend)
        {
            bool ch = HasChordTrack, ly = HasLyrics, st = HasStrums, ra = HasRefAny, rc = HasRefChords;
            if (backdrop != null && bdW == pxW && bdH == pxH && Math.Abs(bdScale - scale) <= 0.001f &&
                bdLow == low && bdHigh == high && bdPiano == ShowPianoKeys && bdJianpu == ShowJianpu &&
                bdKeyRoot == KeyRoot && bdChord == ch && bdLyrics == ly && bdCapo == GuitarCapo &&
                bdMicLegend == showMicLegend && bdStrums == st && bdRefAny == ra && bdRefChords == rc &&
                bdScaleKind == ScaleKind && bdScaleRoot == ScaleRoot && bdLiveMode == LiveMode &&
                bdLiveDualMode == LiveDualMode && bdLiveDualOctaveEquiv == LiveDualOctaveEquiv &&
                bdLiveVocalFocus == LiveVocalFocus && bdLiveSourceLabel == LiveSourceLabel)
                return;

            if (backdrop != null) { backdrop.Dispose(); backdrop = null; }
            backdrop = new Bitmap(pxW, pxH, PixelFormat.Format32bppPArgb);
            bdW = pxW; bdH = pxH; bdScale = scale; bdLow = low; bdHigh = high;
            bdPiano = ShowPianoKeys; bdJianpu = ShowJianpu; bdKeyRoot = KeyRoot;
            bdChord = ch; bdLyrics = ly; bdCapo = GuitarCapo; bdMicLegend = showMicLegend;
            bdStrums = st; bdRefAny = ra; bdRefChords = rc;
            bdScaleKind = ScaleKind; bdScaleRoot = ScaleRoot; bdLiveMode = LiveMode;
            bdLiveDualMode = LiveDualMode; bdLiveDualOctaveEquiv = LiveDualOctaveEquiv;
            bdLiveVocalFocus = LiveVocalFocus; bdLiveSourceLabel = LiveSourceLabel;

            using (Graphics g = Graphics.FromImage(backdrop))
            {
                g.ScaleTransform(scale, scale);
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.Clear(Style.Page);

                RectangleF box = new RectangleF(.6f, .6f, w - 1.2f, h - 1.2f);
                using (var path = Style.Round(box, 11))
                using (var bg = new LinearGradientBrush(box, Color.FromArgb(24, 47, 65), Color.FromArgb(21, 36, 52), 90))
                using (var border = new Pen(Style.Border))
                {
                    g.FillPath(bg, path);
                    g.DrawPath(border, path);
                }

                // Header & static legend
                if (LiveMode)
                {
                    if (LiveDualMode)
                    {
                        string hdrTitle = "实时双路测音";
                        g.DrawString(hdrTitle, fHeader, bInk, 19, 14, StringFormat.GenericTypographic);
                        float lx = 19f + g.MeasureString(hdrTitle, fHeader, 240, StringFormat.GenericTypographic).Width + 12f;

                        // Loopback legend: thick gold ribbon + hollow diamond
                        g.SmoothingMode = SmoothingMode.AntiAlias;
                        g.DrawLine(pLoopbackHalo, lx, 23f, lx + 20f, 23f);
                        g.DrawLine(pLoopbackCore, lx, 23f, lx + 20f, 23f);
                        DrawDiamond(g, lx + 10f, 23f, 4.2f);
                        lx += 25f;
                        g.DrawString("内录", fSmallBold, bGold, lx, 16, StringFormat.GenericTypographic);
                        lx += g.MeasureString("内录", fSmallBold, 80, StringFormat.GenericTypographic).Width + 11f;

                        // Mic legend: thin mint line + filled circle with light ring
                        g.DrawLine(pUserOk, lx, 23f, lx + 18f, 23f);
                        g.FillEllipse(bMint, lx + 5.2f, 19.2f, 7.6f, 7.6f);
                        g.DrawEllipse(pMicDotRing, lx + 5.2f, 19.2f, 7.6f, 7.6f);
                        lx += 23f;
                        g.DrawString("麦克风", fSmallBold, bMint, lx, 16, StringFormat.GenericTypographic);
                        lx += g.MeasureString("麦克风", fSmallBold, 100, StringFormat.GenericTypographic).Width + 10f;

                        if (ScaleKind != ScaleGuideKind.Off)
                        {
                            string sTag = ScaleGuide.ShortTag(ScaleKind, ScaleRoot);
                            g.DrawString(sTag, fSmallBold, bMuted, lx, 16, StringFormat.GenericTypographic);
                            lx += g.MeasureString(sTag, fSmallBold, 120, StringFormat.GenericTypographic).Width + 8f;
                        }
                        if (LiveDualOctaveEquiv)
                        {
                            g.DrawString("八度等效", fSmallBold, bSky, lx, 16, StringFormat.GenericTypographic);
                            lx += g.MeasureString("八度等效", fSmallBold, 80, StringFormat.GenericTypographic).Width + 8f;
                        }
                        bdHeaderRight = lx + 4f;
                    }
                    else
                    {
                        string src = string.IsNullOrEmpty(LiveSourceLabel) ? "麦克风" : LiveSourceLabel;
                        string hdrTitle = "实时音高 · " + src;
                        g.DrawString(hdrTitle, fHeader, bInk, 19, 14, StringFormat.GenericTypographic);
                        float titleW = g.MeasureString(hdrTitle, fHeader, 300, StringFormat.GenericTypographic).Width;
                        string scaleTag = ScaleKind != ScaleGuideKind.Off ? ScaleGuide.FullLabel(ScaleKind, ScaleRoot) : (LiveVocalFocus ? "自由音高 · 快速分离" : "自由音高 · 纯 YIN");
                        float scaleX = 19f + titleW + 12f;
                        g.DrawString(scaleTag, fSmallBold, ScaleKind != ScaleGuideKind.Off ? bMint : bMuted, scaleX, 16, StringFormat.GenericTypographic);
                        float scaleW = g.MeasureString(scaleTag, fSmallBold, 240, StringFormat.GenericTypographic).Width;
                        bdHeaderRight = scaleX + scaleW + 10f;
                    }
                }
                else
                {
                    g.DrawString("旋律时间轴", fHeader, bInk, 19, 14, StringFormat.GenericTypographic);
                    using (var notePen = new Pen(Color.FromArgb(103, 153, 168), 6))
                    using (var contourPen = new Pen(Style.Gold, 2.4f))
                    using (var micPen = new Pen(Style.Mint, 2.4f))
                    {
                        g.DrawLine(notePen, 112, 24, 128, 24);
                        g.DrawLine(contourPen, 175, 25, 181, 21); g.DrawLine(contourPen, 181, 21, 192, 24);
                        float lx = 265f;
                        if (showMicLegend)
                        {
                            g.DrawLine(micPen, lx, 24, lx + 17, 24);
                            g.DrawString("我的音高", fSmall, bMint, lx + 23, 16, StringFormat.GenericTypographic);
                            lx += 82f;
                        }
                        if (HasRefAny && lx + 64 < (showMicLegend ? w - 255 : w - 148))
                        {
                            g.FillRectangle(bRefNoteFill, lx, 19, 16, 10);
                            g.DrawRectangle(pRefNote, lx, 19, 16, 10);
                            g.DrawString("对照谱", fSmall, bLavender, lx + 22, 16, StringFormat.GenericTypographic);
                        }
                    }
                    g.DrawString("音符", fSmall, bMuted, 134, 16, StringFormat.GenericTypographic);
                    g.DrawString("原唱曲线", fSmall, bMuted, 198, 16, StringFormat.GenericTypographic);
                }

                // Static horizontal grid, optional scale reference lines, black-key row tint, piano keys, and Y-axis note labels
                g.SmoothingMode = SmoothingMode.None;
                float spacing = plot.Height / (high - low);
                bool hasScale = ScaleKind != ScaleGuideKind.Off;
                using (var major = new Pen(Color.FromArgb(58, 86, 104)))
                using (var blackRow = new SolidBrush(Color.FromArgb(26, 10, 18, 26)))
                using (var whiteKey = new SolidBrush(Color.FromArgb(48, 70, 88)))
                using (var blackKey = new SolidBrush(Color.FromArgb(18, 30, 42)))
                {
                    float lastLabel = float.NegativeInfinity;
                    for (int m = high; m >= low; m--)
                    {
                        float y = plot.Bottom - (float)(m - low) * spacing;
                        bool nat = Natural(m);
                        float topY = Math.Max(plot.Top, y - spacing * .5f);
                        float botY = Math.Min(plot.Bottom, y + spacing * .5f);

                        if (hasScale)
                        {
                            bool isTonic = ScaleGuide.IsTonic(ScaleKind, ScaleRoot, m);
                            bool inScale = ScaleGuide.Contains(ScaleKind, ScaleRoot, m);
                            if (botY > topY)
                            {
                                if (isTonic) g.FillRectangle(bScaleTonicRow, plot.Left, topY, plot.Width, botY - topY);
                                else if (inScale && spacing > 6) g.FillRectangle(bScaleDegreeRow, plot.Left, topY, plot.Width, botY - topY);
                                else if (!inScale && spacing > 4) g.FillRectangle(bOutOfScaleRow, plot.Left, topY, plot.Width, botY - topY);
                            }
                            if (isTonic) g.DrawLine(pScaleTonic, plot.Left, y, plot.Right, y);
                            else if (inScale) g.DrawLine(pScaleDegree, plot.Left, y, plot.Right, y);
                            else if (spacing > 12) g.DrawLine(pScaleOut, plot.Left, y, plot.Right, y);

                            if (ShowPianoKeys && m < high && botY > topY)
                            {
                                float kh = botY - topY;
                                if (kh > 0.5f)
                                {
                                    float kx = 50, kw = nat ? 23 : 16;
                                    g.FillRectangle(nat ? whiteKey : blackKey, kx, topY, kw, kh);
                                    g.DrawRectangle(pKeyBorder, kx, topY, kw, kh);
                                    if (inScale) g.FillRectangle(isTonic ? bGold : bMint, kx, topY, 3f, kh);
                                }
                            }

                            if (ScaleKind != ScaleGuideKind.Chromatic && inScale && spacing >= 10)
                            {
                                string deg = ScaleGuide.DegreeLabel(ScaleKind, ScaleRoot, m);
                                if (deg.Length > 0)
                                    g.DrawString(deg, fScaleDeg, isTonic ? bGold : bScaleDegText, plot.Right - 22f, y - 6f, StringFormat.GenericTypographic);
                            }

                            bool showLabel = (ScaleKind == ScaleGuideKind.Chromatic)
                                ? (ShowJianpu ? Natural(m - KeyRoot) : nat)
                                : inScale;
                            if (!showLabel || y - lastLabel < 15) continue;
                            if (ScaleKind == ScaleGuideKind.Chromatic && spacing < 6 &&
                                ((m % 12) + 12) % 12 != 0 && ((m % 12) + 12) % 12 != 5 && ((m % 12) + 12) % 12 != 9)
                                continue;
                            g.DrawString(FormatNote(m), fAxis,
                                ScaleKind == ScaleGuideKind.Chromatic ? bMuted : (isTonic ? bGold : bInk),
                                12, y - 7);
                            lastLabel = y;
                        }
                        else
                        {
                            if (!nat && spacing > 4 && botY > topY)
                                g.FillRectangle(blackRow, plot.Left, topY, plot.Width, botY - topY);
                            if (nat || spacing > 12)
                                g.DrawLine(((m % 12) + 12) % 12 == 0 ? major : pMinor, plot.Left, y, plot.Right, y);

                            if (ShowPianoKeys && m < high && botY > topY)
                            {
                                float kh = botY - topY;
                                if (kh > 0.5f)
                                {
                                    float kx = 50, kw = nat ? 23 : 16;
                                    g.FillRectangle(nat ? whiteKey : blackKey, kx, topY, kw, kh);
                                    g.DrawRectangle(pKeyBorder, kx, topY, kw, kh);
                                }
                            }

                            bool showLabel = ShowJianpu ? Natural(m - KeyRoot) : nat;
                            if (!showLabel || y - lastLabel < 16) continue;
                            if (spacing < 6 && ((m % 12) + 12) % 12 != 0 && ((m % 12) + 12) % 12 != 5 && ((m % 12) + 12) % 12 != 9) continue;
                            g.DrawString(FormatNote(m), fAxis, bMuted, 12, y - 7);
                            lastLabel = y;
                        }
                    }
                }

                if (HasStrums) g.DrawString("扫弦", fSmall, bMuted, 12, plot.Top - 23);
                // Static chord ribbon container & side label
                if (HasChordTrack)
                {
                    float ry = 49f, rh = 24f;
                    string sideTag = GuitarCapo > 0 ? ("Capo " + GuitarCapo) : "吉他和弦";
                    g.DrawString(sideTag, GuitarCapo > 0 ? fSmallBold : fAxis, GuitarCapo > 0 ? bGold : bMuted, 12f, ry + 4f, StringFormat.GenericTypographic);
                    using (var trackBg = new SolidBrush(Color.FromArgb(90, 15, 25, 36)))
                    using (var trackBorder = new Pen(Color.FromArgb(42, 63, 78)))
                    {
                        g.FillRectangle(trackBg, plot.Left, ry, plot.Width, rh);
                        g.DrawRectangle(trackBorder, plot.Left, ry, plot.Width, rh);
                    }
                }
                if (HasRefChords)
                {
                    float rry = RefChordTop, rrh = 19f;
                    g.DrawString("对照和弦", fAxis, bLavender, 12f, rry + 2f, StringFormat.GenericTypographic);
                    using (var trackBg = new SolidBrush(Color.FromArgb(72, 22, 20, 44)))
                    using (var trackBorder = new Pen(Color.FromArgb(72, 168, 152, 255)))
                    {
                        g.FillRectangle(trackBg, plot.Left, rry, plot.Width, rrh);
                        g.DrawRectangle(trackBorder, plot.Left, rry, plot.Width, rrh);
                    }
                }
            }
        }

        void AppendDecimated(PointF at, ref int len)
        {
            if (len >= 2)
            {
                PointF a = polyBuf[len - 2];
                float dx = at.X - a.X;
                if (dx >= 0f && dx <= 18f)
                {
                    PointF b = polyBuf[len - 1];
                    float yInterp = dx > 1e-4f ? a.Y + (at.Y - a.Y) * ((b.X - a.X) / dx) : at.Y;
                    if (Math.Abs(b.Y - yInterp) <= 0.25f)
                    {
                        polyBuf[len - 1] = at;
                        return;
                    }
                }
            }
            polyBuf[len++] = at;
        }

        void FlushPoly(Graphics g, Pen pen, Brush dotBrush, int count)
        {
            if (count <= 0) return;
            if (count == 1)
                g.FillEllipse(dotBrush, polyBuf[0].X - 1.6f, polyBuf[0].Y - 1.6f, 3.2f, 3.2f);
            else if (count == 2)
                g.DrawLine(pen, polyBuf[0], polyBuf[1]);
            else
            {
                PointF[] pts = polyPool[count];
                if (pts == null) { pts = new PointF[count]; polyPool[count] = pts; }
                Array.Copy(polyBuf, 0, pts, 0, count);
                g.DrawLines(pen, pts);
            }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            float scale = g.DpiX / 96f;
            float w = Width / scale, h = Height / scale;
            if (w < 190 || h < 115 || Width < 4 || Height < 4) return;

            EnsureTextCaches(scale);
            RectangleF plot = Plot(w, h);
            int low, high;
            if (LiveMode && (LiveTrack != null || (LiveDualMode && LiveRefTrack != null)))
            {
                if (LiveTrack != null && LiveDualMode && LiveRefTrack != null)
                {
                    low = Math.Min(LiveTrack.Low, LiveRefTrack.Low);
                    high = Math.Max(LiveTrack.High, LiveRefTrack.High);
                }
                else if (LiveTrack != null)
                {
                    low = LiveTrack.Low;
                    high = LiveTrack.High;
                }
                else
                {
                    low = LiveRefTrack.Low;
                    high = LiveRefTrack.High;
                }
            }
            else
            {
                low = (Map == null ? 50 : Map.Low) + Transpose;
                high = (Map == null ? 72 : Map.High) + Transpose;
            }
            if (high <= low) { low = 48; high = 72; }
            bool showMicLegend = MicActive || (Session != null && Session.ScoredFrames > 0);

            // 1. Instant opaque SourceCopy blit of cached static backdrop!
            // When Map != null (song mode), BlitPlotTiles overwrites the full plot+strum strip,
            // so blit only the 4 surrounding strips to cut QHD memory bandwidth in half.
            EnsureBackdrop(Width, Height, scale, w, h, plot, low, high, showMicLegend);
            g.CompositingQuality = CompositingQuality.HighSpeed;
            g.InterpolationMode = InterpolationMode.NearestNeighbor;
            g.CompositingMode = CompositingMode.SourceCopy;
            if (LiveMode || Map == null)
            {
                g.DrawImageUnscaled(backdrop, 0, 0);
            }
            else
            {
                float stripTopBd = HasStrums ? (plot.Top - 23f) : plot.Top;
                int bL = Math.Max(0, (int)Math.Round(plot.Left * scale));
                int bR = Math.Min(Width, (int)Math.Round(plot.Right * scale));
                int bT = Math.Max(0, (int)Math.Round(stripTopBd * scale));
                int bB = Math.Min(Height, (int)Math.Round(plot.Bottom * scale));
                if (bT > 0) g.DrawImage(backdrop, new Rectangle(0, 0, Width, bT), 0, 0, Width, bT, GraphicsUnit.Pixel);
                if (bB < Height) g.DrawImage(backdrop, new Rectangle(0, bB, Width, Height - bB), 0, bB, Width, Height - bB, GraphicsUnit.Pixel);
                if (bL > 0 && bB > bT) g.DrawImage(backdrop, new Rectangle(0, bT, bL, bB - bT), 0, bT, bL, bB - bT, GraphicsUnit.Pixel);
                if (bR < Width && bB > bT) g.DrawImage(backdrop, new Rectangle(bR, bT, Width - bR, bB - bT), bR, bT, Width - bR, bB - bT, GraphicsUnit.Pixel);
            }
            g.CompositingMode = CompositingMode.SourceOver;

            if (Math.Abs(scale - 1f) > 0.001f) g.ScaleTransform(scale, scale);

            if (LiveMode)
            {
                PaintLiveMode(g, w, h, plot, low, high);
                return;
            }

            float rawRef = Map == null ? float.NaN : Map.At(Seconds);
            float refPitch = float.IsNaN(rawRef) ? float.NaN : rawRef + Transpose;
            double liveTime = double.IsNaN(LiveUserSeconds) ? Seconds : LiveUserSeconds;
            float liveRef = Map == null ? float.NaN : Map.At(liveTime) + Transpose;
            double liveCents = (LiveUserMidi - liveRef) * 100.0;
            int refMidiRound = float.IsNaN(refPitch) ? -1 : (int)Math.Round(refPitch);
            int userMidiRound = float.IsNaN(LiveUserMidi) ? -1 : (int)Math.Round(LiveUserMidi);

            // 2. Dynamic right-header pitch readout & live score badge (cached strings)
            if (refMidiRound != lastReadoutMidi || lastReadoutJianpu != ShowJianpu || lastReadoutKeyRoot != KeyRoot)
            {
                lastReadoutMidi = refMidiRound;
                lastReadoutJianpu = ShowJianpu;
                lastReadoutKeyRoot = KeyRoot;
                cachedReading = refMidiRound < 0 ? "—" : FormatNote(refMidiRound);
            }
            g.DrawString(cachedReading, fNoteRead, bGold, w - 136, 10, StringFormat.GenericTypographic);
            int hzTenths = float.IsNaN(refPitch) ? -1 : (int)Math.Round(PitchMap.Hz(refPitch) * 10.0);
            if (hzTenths != lastHzTenths)
            {
                lastHzTenths = hzTenths;
                cachedHz = hzTenths < 0 ? "" : (hzTenths / 10.0).ToString("0.0") + " Hz";
            }
            if (cachedHz.Length > 0) g.DrawString(cachedHz, fSmall, bMuted, w - 82, 18, StringFormat.GenericTypographic);

            if (MicActive || (Session != null && Session.HasScore))
            {
                float badgeRight = w - 150;
                if (Session != null && Session.HasScore)
                {
                    int scoreVal = Session.Score;
                    if (scoreVal != lastScoreVal)
                    {
                        lastScoreVal = scoreVal;
                        cachedScoreText = scoreVal + " 分";
                    }
                    Brush scBg = scoreVal >= 80 ? bScoreMintBg : scoreVal >= 60 ? bScoreGoldBg : bScoreCoralBg;
                    Pen scPen = scoreVal >= 80 ? pScoreMint : scoreVal >= 60 ? pScoreGold : pScoreCoral;
                    Brush scFg = scoreVal >= 80 ? bMint : scoreVal >= 60 ? bGold : bCoral;
                    RectangleF pill = new RectangleF(badgeRight - 64, 12, 60, 26);
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    using (var pp = Style.Round(pill, 6)) { g.FillPath(scBg, pp); g.DrawPath(scPen, pp); }
                    g.DrawString(cachedScoreText, fSmallBold, scFg, pill, sfCenter);
                    badgeRight -= 72;
                }
                if (MicActive)
                {
                    string userTxt;
                    Brush userBr = bMuted;
                    if (float.IsNaN(LiveUserMidi)) userTxt = "我: —";
                    else
                    {
                        string noteLabel = FormatNote(userMidiRound);
                        if (!float.IsNaN(liveRef))
                        {
                            int cents = (int)Math.Round(liveCents);
                            if (Math.Abs(liveCents) <= PitchSession.InTuneCents) { userTxt = "我: " + noteLabel + " 准确"; userBr = bMint; }
                            else if (cents > 0) { userTxt = "我: " + noteLabel + " +" + cents + "¢"; userBr = bCoral; }
                            else { userTxt = "我: " + noteLabel + " " + cents + "¢"; userBr = bCoral; }
                        }
                        else { userTxt = "我: " + noteLabel; userBr = bSky; }
                    }
                    g.DrawString(userTxt, fSmallBold, userBr, Math.Max(350, badgeRight - 138), 17, StringFormat.GenericTypographic);
                }
            }

            float spacing = plot.Height / (high - low);
            double left = LeftTime, span = Span;
            float invSpan = (float)(plot.Width / span);

            // 3. Highlight active piano key(s) only (1-2 keys instead of redrawing all 30!)
            g.SmoothingMode = SmoothingMode.None;
            if (ShowPianoKeys)
            {
                if (refMidiRound >= low && refMidiRound < high)
                    DrawActivePianoKey(g, plot, low, spacing, refMidiRound, bGold);
                if (MicActive && userMidiRound >= low && userMidiRound < high)
                    DrawActivePianoKey(g, plot, low, spacing, userMidiRound, bMint);
            }

            // 4. Vertical scrolling time labels (cached tick strings; gridlines are baked into opaque PlotTiles!)
            double tick = span <= 5 ? .5 : span <= 12 ? 1 : 2;
            bool tickFrac = tick < 1;
            for (double t = Math.Ceiling(left / tick) * tick; t <= left + span + .000001; t += tick)
            {
                float x = plot.Left + (float)(t - left) * invSpan;
                if (Map == null) g.DrawLine(pMinor, x, plot.Top, x, plot.Bottom);
                g.DrawString(GetCachedTimeTick(t, tickFrac), fAxis, bMuted,
                    Math.Min(w - 44, Math.Max(plot.Left - 12, x - 14)), plot.Bottom + 6);
            }

            if (Map == null)
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                using (var backdropCard = new SolidBrush(Color.FromArgb(239, 23, 42, 58)))
                using (var path = Style.Round(new RectangleF(w / 2 - 190, h / 2 - 40, 380, 81), 8))
                    g.FillPath(backdropCard, path);
                g.DrawString(EmptyTitle, fEmptyTitle, bInk, new PointF(w / 2, h / 2 - 10), sfCenter);
                g.DrawString(EmptyDetail, fSmall, bMuted, new PointF(w / 2, h / 2 + 20), sfCenter);
                return;
            }

            // 5. Scrolling Guitar Chord Track Ribbon & Optional Reference Chord Comparison Strip
            if (HasChordTrack)
            {
                DrawChordRibbon(g, plot, left, span, invSpan);
            }
            if (HasRefChords)
            {
                DrawReferenceChords(g, plot, left, span, invSpan);
            }

            // 6. Clipped plot content: opaque 2-tile cached plot, translucent AB loop fill/markers, user curve, note lyrics
            float barHeight = Math.Min(12, Math.Max(5, spacing * .72f));
            BlitPlotTiles(g, plot, left, span, tick, low, high, spacing, barHeight, scale);

            GraphicsState state = g.Save();
            g.SetClip(plot);

            if (LoopStart.HasValue)
            {
                float ax = plot.Left + (float)(LoopStart.Value - left) * invSpan;
                if (LoopEnd.HasValue && LoopEnd.Value > LoopStart.Value)
                {
                    float bx = plot.Left + (float)(LoopEnd.Value - left) * invSpan;
                    float rx = Math.Max(plot.Left, ax), rx2 = Math.Min(plot.Right, bx);
                    if (rx2 > rx) g.FillRectangle(bLoopFill, rx, plot.Top, rx2 - rx, plot.Height);
                    DrawLoopMarker(g, plot, bx, "B");
                }
                DrawLoopMarker(g, plot, ax, "A");
            }

            // Real-time user sung pitch curve (zero-allocation GraphicsPath rendering)
            if (Session != null && Session.UserPitches != null)
            {
                int first = Math.Max(0, (int)Math.Floor(left / PitchMap.Step) - 1);
                int end = Math.Min(Map.Pitches.Length, (int)Math.Ceiling((left + span) / PitchMap.Step) + 1);
                int uEnd = Math.Min(Session.UserPitches.Length, end);
                g.SmoothingMode = SmoothingMode.AntiAlias;
                int uLen = 0, uColor = -1; // 0=ok, 1=off, 2=free
                float uPrev = 0;
                for (int i = first; i < uEnd; i++)
                {
                    float u = Session.UserPitches[i];
                    if (float.IsNaN(u))
                    {
                        if (uLen > 0) { FlushUserPoly(g, uColor, uLen); uLen = 0; }
                        continue;
                    }
                    float rp = (i < Map.Pitches.Length && !float.IsNaN(Map.Pitches[i])) ? Map.Pitches[i] + Transpose : float.NaN;
                    int c = float.IsNaN(rp) ? 2 : (Math.Abs(u - rp)*100.0 <= PitchSession.InTuneCents ? 0 : 1);
                    var at = new PointF(plot.Left + (float)(i * PitchMap.Step - left) * invSpan, plot.Bottom - (u - low) * spacing);

                    if (uLen > 0 && (Math.Abs(u - uPrev) >= 2.0f || c != uColor))
                    {
                        if (Math.Abs(u - uPrev) < 2.0f && uLen < polyBuf.Length) polyBuf[uLen++] = at;
                        FlushUserPoly(g, uColor, uLen);
                        uLen = 0;
                    }
                    if (uLen >= polyBuf.Length)
                    {
                        FlushUserPoly(g, uColor, uLen);
                        polyBuf[0] = polyBuf[uLen - 1];
                        uLen = 1;
                    }
                    uColor = c;
                    AppendDecimated(at, ref uLen);
                    uPrev = u;
                }
                if (uLen > 0) FlushUserPoly(g, uColor, uLen);
            }

            // Syllable-level lyrics pinned directly to vocal pitch notes
            if (ShowNoteLyrics && Lyrics != null && Lyrics.HasSyllables)
            {
                DrawNoteLyrics(g, plot, left, span, invSpan, low, high, spacing, barHeight);
            }

            g.Restore(state);

            // 7. Playhead line & active dots
            float cursor = Math.Max(plot.Left, Math.Min(plot.Right, plot.Left + (float)(Seconds - left) * invSpan));
            float cursorTop = HasChordTrack || HasRefChords || HasStrums ? 48 : plot.Top - 2;
            g.SmoothingMode = SmoothingMode.None;
            g.DrawLine(pCursor, cursor, cursorTop, cursor, plot.Bottom);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            playheadTri[0].X = cursor - 4.5f; playheadTri[0].Y = cursorTop - 4f;
            playheadTri[1].X = cursor + 4.5f; playheadTri[1].Y = cursorTop - 4f;
            playheadTri[2].X = cursor;        playheadTri[2].Y = cursorTop + 3f;
            g.FillPolygon(bMint, playheadTri);
            if (!float.IsNaN(refPitch))
            {
                float ry = Math.Max(plot.Top, Math.Min(plot.Bottom, plot.Bottom - (refPitch - low) * spacing));
                g.FillEllipse(bMint, cursor - 3.6f, ry - 3.6f, 7.2f, 7.2f);
            }
            if (MicActive && !float.IsNaN(LiveUserMidi))
            {
                float uy = Math.Max(plot.Top, Math.Min(plot.Bottom, plot.Bottom - (LiveUserMidi - low) * spacing));
                float ux = Math.Max(plot.Left, Math.Min(plot.Right, plot.Left + (float)(liveTime - left) * invSpan));
                Brush dot = float.IsNaN(liveRef) ? bSky : Math.Abs(liveCents) <= PitchSession.InTuneCents ? bMint : bCoral;
                g.FillEllipse(dot, ux - 4.5f, uy - 4.5f, 9f, 9f);
            }

            // 8. Blit cached 6-String Guitar Fretboard Card (< 0.05ms per frame!)
            if (ShowFretboard && Chords != null && Chords.ChordCount > 0 && plot.Width >= 400 && plot.Height >= 155)
            {
                DrawFretboardCardCached(g, plot, scale);
            }

            // 9. LRC / Karaoke Lyrics bar at bottom of chart card
            if (HasLyrics)
            {
                string curLine, nextLine;
                int curLineIdx;
                Lyrics.GetAt(Seconds, out curLine, out nextLine, out curLineIdx);
                float ly = plot.Bottom + 24;
                RectangleF lyricRect = new RectangleF(18, ly, w - 36, h - ly - 6);
                if (curLineIdx >= 0 && curLineIdx < Lyrics.Lines.Count && Lyrics.Lines[curLineIdx].Syllables.Count > 0)
                {
                    DrawKaraokeLine(g, Lyrics.Lines[curLineIdx].Syllables, new RectangleF(lyricRect.X, lyricRect.Y, lyricRect.Width, 18));
                }
                else if (!string.IsNullOrEmpty(curLine))
                    g.DrawString(curLine, fLyricCur, bInk, new RectangleF(lyricRect.X, lyricRect.Y, lyricRect.Width, 18), sfLyric);
                else if (!string.IsNullOrEmpty(nextLine))
                    g.DrawString("♪ " + nextLine, fLyricNext, bMuted, new RectangleF(lyricRect.X, lyricRect.Y, lyricRect.Width, 18), sfLyric);
                if (!string.IsNullOrEmpty(curLine) && !string.IsNullOrEmpty(nextLine) && lyricRect.Height >= 30)
                    g.DrawString(nextLine, fLyricNext, bMuted, new RectangleF(lyricRect.X, lyricRect.Y + 17, lyricRect.Width, 15), sfLyric);
            }
        }

        void DrawNoteLyrics(Graphics g, RectangleF plot, double left, double span, float invSpan, int low, int high, float spacing, float barHeight)
        {
            g.SmoothingMode = SmoothingMode.None;
            float lastRightX = float.NegativeInfinity, lastTopY = float.NegativeInfinity;
            float midY = plot.Top + plot.Height * 0.45f;
            for (int i = Lyrics.FirstVisibleSyllable(left); i < Lyrics.Syllables.Count; i++)
            {
                LyricSyllable sy = Lyrics.Syllables[i];
                if (sy.Start > left + span) break;
                if (sy.End < left || string.IsNullOrEmpty(sy.Text)) continue;

                float x1 = plot.Left + (float)(sy.Start - left) * invSpan;
                float x2 = plot.Left + (float)(sy.End - left) * invSpan;
                float pitch = !float.IsNaN(sy.PitchMidi) ? sy.PitchMidi : Map.At((sy.Start + sy.End) * 0.5);
                float ny = float.IsNaN(pitch) ? midY : (plot.Bottom - (pitch + Transpose - low) * spacing);
                ny = Math.Max(plot.Top + 18f, Math.Min(plot.Bottom - 8f, ny));

                SizeF sz;
                if (!noteLyricSizeCache.TryGetValue(sy.Text, out sz))
                {
                    if (noteLyricSizeCache.Count >= 2048) noteLyricSizeCache.Clear();
                    sz = g.MeasureString(sy.Text, fNoteLyric, 240, StringFormat.GenericTypographic);
                    noteLyricSizeCache[sy.Text] = sz;
                }
                float tw = Math.Max(12f, sz.Width);
                float th = Math.Max(13f, sz.Height);
                float pillW = tw + 6f, pillH = th + 2f;

                float py = ny - barHeight * 0.5f - pillH - 3f;
                if (py < plot.Top + 2f) py = Math.Min(plot.Bottom - pillH - 2f, ny + barHeight * 0.5f + 3f);

                // Gently stagger vertically if colliding with the previous syllable label
                if (x1 < lastRightX + 2f && Math.Abs(py - lastTopY) < pillH + 1f)
                {
                    float altY = (py > ny) ? (ny - barHeight * 0.5f - pillH - 3f) : (ny + barHeight * 0.5f + 3f);
                    if (altY >= plot.Top + 2f && altY + pillH <= plot.Bottom - 2f) py = altY;
                }

                bool active = Seconds >= sy.Start && Seconds < sy.End;
                bool sung = Seconds >= sy.End;
                RectangleF pill = new RectangleF(x1, py, pillW, pillH);
                g.FillRectangle(active ? bLyricActiveBg : bLyricPillBg, pill);
                if (active) g.DrawRectangle(pLyricActive, pill.X, pill.Y, pill.Width, pill.Height);
                g.DrawString(sy.Text, fNoteLyric, active ? bMint : (sung ? bGold : bInk), pill.X + 3f, pill.Y + 1f, StringFormat.GenericTypographic);

                if (sy.Melisma && x2 > pill.Right + 8f)
                {
                    float my = pill.Y + pill.Height * 0.5f;
                    g.DrawLine(pMelisma, pill.Right + 2f, my, Math.Min(plot.Right, x2 - 2f), my);
                }

                lastRightX = pill.Right;
                lastTopY = pill.Y;
            }
        }

        void DrawKaraokeLine(Graphics g, System.Collections.Generic.List<LyricSyllable> sylls, RectangleF rect)
        {
            if (sylls == null || sylls.Count == 0) return;
            int cnt = sylls.Count;
            if (karaokeWidths.Length < cnt) { karaokeWidths = new float[cnt * 2]; karaokeSpaces = new bool[cnt * 2]; }
            float totalW = 0;
            for (int i = 0; i < cnt; i++)
            {
                string txt = sylls[i].Text;
                bool sp = i > 0 && txt.Length > 0 && LyricTokenizer.IsLatinLetter(txt[0]) &&
                          sylls[i - 1].Text.Length > 0 && LyricTokenizer.IsLatinLetter(sylls[i - 1].Text[sylls[i - 1].Text.Length - 1]);
                karaokeSpaces[i] = sp;
                if (sp) totalW += 5f;
                float sw;
                if (!karaokeWidthCache.TryGetValue(txt, out sw))
                {
                    if (karaokeWidthCache.Count >= 2048) karaokeWidthCache.Clear();
                    sw = g.MeasureString(txt, fLyricCur, 300, StringFormat.GenericTypographic).Width + 1.5f;
                    karaokeWidthCache[txt] = sw;
                }
                karaokeWidths[i] = sw;
                totalW += sw;
            }
            float x = Math.Max(rect.X, rect.X + (rect.Width - totalW) * 0.5f);
            float y = rect.Y + 1f;
            for (int i = 0; i < cnt; i++)
            {
                if (karaokeSpaces[i]) x += 5f;
                if (x > rect.Right - 10f) break;
                LyricSyllable sy = sylls[i];
                bool active = Seconds >= sy.Start && Seconds < sy.End;
                bool sung = Seconds >= sy.End;
                Brush br = active ? bGold : (sung ? bMint : bInk);
                g.DrawString(sy.Text, fLyricCur, br, x, y, StringFormat.GenericTypographic);
                if (active) g.FillRectangle(bGold, x, y + 15f, Math.Max(4f, karaokeWidths[i] - 1.5f), 2f);
                x += karaokeWidths[i];
            }
        }

        void InvalidatePlotTiles()
        {
            plotTileIdx[0] = -1;
            plotTileIdx[1] = -1;
        }

        void BlitPlotTiles(Graphics g, RectangleF plot, double left, double span, double tick, int low, int high, float spacing, float barHeight, float scale)
        {
            float stripTop = HasStrums ? (plot.Top - 23f) : plot.Top;
            int dstLeftPx = (int)Math.Round(plot.Left * scale);
            int dstRightPx = (int)Math.Round(plot.Right * scale);
            int dstStripTopPx = (int)Math.Round(stripTop * scale);
            int dstBottomPx = (int)Math.Round(plot.Bottom * scale);
            int pxW = Math.Max(1, dstRightPx - dstLeftPx);
            int pxH = Math.Max(1, dstBottomPx - dstStripTopPx);

            bool hasRefMel = HasRefMelody;
            ReferenceScore refObj = hasRefMel ? Reference : null;
            double refOff = hasRefMel ? Reference.TimeOffset : 0.0;
            RhythmMap rhyObj = ShowRhythm ? Rhythm : null;
            bool hasStrums = HasStrums;

            bool resized = (tilePxW != pxW || tilePxH != pxH);
            if (resized || tileMap != Map || tileRef != refObj || tileRefOff != refOff ||
                tileRhythm != rhyObj || tileHasStrums != hasStrums || tileHasRefMel != hasRefMel ||
                tileTranspose != Transpose || tileLow != low || tileHigh != high ||
                tileSpan != span || Math.Abs(tileScale - scale) > 0.001f ||
                tileScaleKind != ScaleKind || tileScaleRoot != ScaleRoot)
            {
                if (resized)
                {
                    if (plotTiles[0] != null) { plotTiles[0].Dispose(); plotTiles[0] = null; }
                    if (plotTiles[1] != null) { plotTiles[1].Dispose(); plotTiles[1] = null; }
                }
                tileMap = Map; tileRef = refObj; tileRefOff = refOff; tileRhythm = rhyObj;
                tileHasStrums = hasStrums; tileHasRefMel = hasRefMel; tileTranspose = Transpose;
                tileLow = low; tileHigh = high; tileSpan = span; tilePxW = pxW; tilePxH = pxH; tileScale = scale;
                tileScaleKind = ScaleKind; tileScaleRoot = ScaleRoot;
                InvalidatePlotTiles();
            }

            int idx0 = Math.Max(0, (int)Math.Floor(left / span));
            double pxPerSec = pxW / span;
            GraphicsState st = g.Save();
            g.ResetTransform();
            g.CompositingQuality = CompositingQuality.HighSpeed;
            g.InterpolationMode = InterpolationMode.NearestNeighbor;
            g.CompositingMode = CompositingMode.SourceCopy;
            for (int t = 0; t < 2; t++)
            {
                int idx = idx0 + t;
                double tileStart = idx * span;
                if (tileStart >= Map.Duration) break;
                int xPx = dstLeftPx + (int)Math.Round((tileStart - left) * pxPerSec);
                int visL = Math.Max(dstLeftPx, xPx);
                int visR = Math.Min(dstRightPx, xPx + pxW);
                if (visR <= visL) continue;
                int slot = idx & 1;
                if (plotTiles[slot] == null || plotTileIdx[slot] != idx)
                {
                    if (plotTiles[slot] == null)
                        plotTiles[slot] = new Bitmap(pxW, pxH, PixelFormat.Format32bppPArgb);
                    RenderPlotTile(plotTiles[slot], tileStart, span, tick, plot, stripTop, dstLeftPx, dstStripTopPx, pxW, pxH, low, high, spacing, barHeight, scale);
                    plotTileIdx[slot] = idx;
                }
                int visW = visR - visL;
                g.DrawImage(plotTiles[slot], new Rectangle(visL, dstStripTopPx, visW, pxH),
                    visL - xPx, 0, visW, pxH, GraphicsUnit.Pixel);
            }
            g.CompositingMode = CompositingMode.SourceOver;
            g.Restore(st);
        }

        void RenderPlotTile(Bitmap tile, double tileStart, double span, double tick, RectangleF plot, float stripTop,
                            int dstLeftPx, int dstStripTopPx, int pxW, int pxH, int low, int high, float spacing, float barHeight, float scale)
        {
            float invSpan = (float)(plot.Width / span);
            var localPlot = new RectangleF(0f, plot.Top, plot.Width, plot.Height);
            using (Graphics tg = Graphics.FromImage(tile))
            {
                // Copy exact opaque background gradient, pitch gridlines & black-key row tints from backdrop
                tg.CompositingQuality = CompositingQuality.HighSpeed;
                tg.InterpolationMode = InterpolationMode.NearestNeighbor;
                tg.CompositingMode = CompositingMode.SourceCopy;
                tg.DrawImage(backdrop, new Rectangle(0, 0, pxW, pxH), new Rectangle(dstLeftPx, dstStripTopPx, pxW, pxH), GraphicsUnit.Pixel);
                tg.CompositingMode = CompositingMode.SourceOver;
                if (Math.Abs(scale - 1f) > 0.001f) tg.ScaleTransform(scale, scale);
                tg.TranslateTransform(0f, -stripTop);
                tg.SmoothingMode = SmoothingMode.None;

                // Vertical time gridlines baked into tile
                for (double tv = Math.Ceiling(tileStart / tick) * tick; tv <= tileStart + span + .000001; tv += tick)
                {
                    float tx = (float)(tv - tileStart) * invSpan;
                    tg.DrawLine(pMinor, tx, localPlot.Top, tx, localPlot.Bottom);
                }

                if (ShowRhythm && Rhythm != null)
                    DrawRhythm(tg, localPlot, tileStart, span, invSpan);

                GraphicsState st = tg.Save();
                tg.SetClip(localPlot);

                // AI-detected melody note bars
                for (int i = Map.FirstVisibleNote(tileStart - 0.05); i < Map.Notes.Count; i++)
                {
                    MelodyNote n = Map.Notes[i];
                    if (n.Start > tileStart + span + 0.05) break;
                    float x1 = (float)(n.Start - tileStart) * invSpan;
                    float x2 = (float)(n.End - tileStart) * invSpan;
                    float ny = localPlot.Bottom - (float)(n.Midi + Transpose - low) * spacing;
                    tg.FillRectangle(bNoteBar, x1, ny - barHeight / 2f, Math.Max(1.5f, x2 - x1), barHeight);
                }

                // Standard reference score melody overlay
                if (HasRefMelody)
                {
                    float refBarH = Math.Min(14, Math.Max(6, spacing * .82f));
                    double off = Reference.TimeOffset;
                    for (int i = Reference.FirstVisibleNote(tileStart - 0.05); i < Reference.Notes.Count; i++)
                    {
                        MelodyNote n = Reference.Notes[i];
                        double ns = n.Start + off, ne = n.End + off;
                        if (ns > tileStart + span + 0.05) break;
                        if (ne < tileStart - 0.05) continue;
                        float x1 = (float)(ns - tileStart) * invSpan;
                        float x2 = (float)(ne - tileStart) * invSpan;
                        float wBar = Math.Max(2f, x2 - x1);
                        float ny = localPlot.Bottom - (float)(n.Midi + Transpose - low) * spacing;
                        tg.FillRectangle(bRefNoteFill, x1, ny - refBarH / 2f, wBar, refBarH);
                        tg.DrawRectangle(pRefNote, x1, ny - refBarH / 2f, wBar, refBarH);
                    }
                }

                // Vocal pitch contour (rendered once per tile with round joins!)
                tg.SmoothingMode = SmoothingMode.AntiAlias;
                int first = Math.Max(0, (int)Math.Floor((tileStart - 0.05) / PitchMap.Step));
                int end = Math.Min(Map.Pitches.Length, (int)Math.Ceiling((tileStart + span + 0.05) / PitchMap.Step) + 1);
                float invRange = 1f / (high - low);
                int polyLen = 0, curColor = -1;
                float prevPitch = 0;

                for (int i = first; i < end; i++)
                {
                    float raw = Map.Pitches[i];
                    if (float.IsNaN(raw))
                    {
                        if (polyLen > 0) { FlushPoly(tg, tracePens[curColor], traceBrushes[curColor], polyLen); polyLen = 0; }
                        continue;
                    }
                    float current = raw + Transpose;
                    float normalized = (current - low) * invRange;
                    int color = normalized > .72f ? 2 : normalized > .36f ? 1 : 0;
                    var at = new PointF((float)(i * PitchMap.Step - tileStart) * invSpan, localPlot.Bottom - (current - low) * spacing);

                    bool breakLine = polyLen > 0 && (Math.Abs(current - prevPitch) >= 1.5f || color != curColor);
                    if (breakLine)
                    {
                        if (Math.Abs(current - prevPitch) < 1.5f && polyLen < polyBuf.Length)
                            polyBuf[polyLen++] = at;
                        FlushPoly(tg, tracePens[curColor], traceBrushes[curColor], polyLen);
                        polyLen = 0;
                    }
                    if (polyLen >= polyBuf.Length)
                    {
                        FlushPoly(tg, tracePens[curColor], traceBrushes[curColor], polyLen);
                        polyBuf[0] = polyBuf[polyLen - 1];
                        polyLen = 1;
                    }
                    curColor = color;
                    polyBuf[polyLen++] = at;
                    prevPitch = current;
                }
                if (polyLen > 0) FlushPoly(tg, tracePens[curColor], traceBrushes[curColor], polyLen);
                tg.Restore(st);
            }
        }

        void PaintLiveMode(Graphics g, float w, float h, RectangleF plot, int low, int high)
        {
            if (LiveDualMode)
            {
                PaintLiveDualMode(g, w, h, plot, low, high);
                return;
            }
            if (lastLiveDualFlag)
            {
                lastLiveDualFlag = false;
                lastLiveMidiRound = int.MinValue;
                lastLiveHzTenths = -1;
                lastLiveCentsInt = int.MinValue;
            }
            float liveMidi = LiveUserMidi;
            bool voiced = !float.IsNaN(liveMidi);
            int nearest = -1;
            double cents = 0;
            bool inScale = true;
            int accCat = 0; // 0=Mint, 1=Gold, 2=Coral
            if (voiced)
            {
                ScaleGuide.EvaluatePitch(liveMidi, ScaleKind, ScaleRoot, out nearest, out cents, out inScale);
                double absC = Math.Abs(cents);
                if (!inScale || absC > 40.0) accCat = 2;
                else if (absC > 25.0) accCat = 1;
                else accCat = 0;
            }
            Brush accBrush = accCat == 0 ? bMint : (accCat == 1 ? bGold : bCoral);

            // Cache header tuner strings so steady frames perform 0 allocations
            int noteKey = voiced ? nearest : -1;
            if (noteKey != lastLiveMidiRound || lastLiveJianpu != ShowJianpu || lastLiveKeyRoot != KeyRoot)
            {
                lastLiveMidiRound = noteKey;
                lastLiveJianpu = ShowJianpu;
                lastLiveKeyRoot = KeyRoot;
                cachedLiveNote = noteKey < 0 ? "—" : FormatNote(noteKey);
            }
            int hzTenths = voiced ? (int)Math.Round(PitchMap.Hz(liveMidi) * 10.0) : -1;
            if (hzTenths != lastLiveHzTenths)
            {
                lastLiveHzTenths = hzTenths;
                cachedLiveHz = hzTenths < 0 ? "" : (hzTenths / 10.0).ToString("0.0") + " Hz";
            }
            int centsInt = voiced ? (int)Math.Round(cents) : int.MinValue;
            if (centsInt != lastLiveCentsInt || lastLiveInScale != inScale)
            {
                lastLiveCentsInt = centsInt;
                lastLiveInScale = inScale;
                if (!voiced) cachedLiveCents = "—";
                else if (!inScale) cachedLiveCents = "调外";
                else if (Math.Abs(centsInt) <= 10) cachedLiveCents = "准确";
                else if (centsInt > 0) cachedLiveCents = "+" + centsInt + "¢";
                else cachedLiveCents = centsInt + "¢";
            }

            // Right-side big Note + Hz
            g.DrawString(cachedLiveNote, fNoteRead, voiced ? accBrush : bMuted, w - 136, 10, StringFormat.GenericTypographic);
            if (cachedLiveHz.Length > 0) g.DrawString(cachedLiveHz, fSmall, bMuted, w - 82, 18, StringFormat.GenericTypographic);

            // Cent deviation label + compact -50c..0c..+50c tuner bar
            float tunerRight = w - 196f;
            float tunerW = Math.Min(160f, Math.Max(84f, w - 460f));
            float tunerLeft = tunerRight - tunerW;
            if (tunerLeft >= bdHeaderRight + 74f)
            {
                g.DrawString(LivePaused ? "❚❚ 已冻结" : "● 监测中", fSmallBold, LivePaused ? bGold : bMint,
                    Math.Min(tunerLeft - 76f, bdHeaderRight + 4f), 16, StringFormat.GenericTypographic);
            }
            if (tunerW >= 72f && tunerLeft > 190f)
            {
                float ty = 15f, th = 16f, tMid = tunerLeft + tunerW * 0.5f;
                g.SmoothingMode = SmoothingMode.None;
                g.FillRectangle(bTunerBg, tunerLeft, ty, tunerW, th);
                float okHalf = tunerW * 0.25f;
                g.FillRectangle(bTunerOkZone, tMid - okHalf, ty + 1f, okHalf * 2f, th - 2f);
                g.DrawRectangle(pTunerTrack, tunerLeft, ty, tunerW, th);
                g.DrawLine(pTunerCenter, tMid, ty, tMid, ty + th);
                if (voiced)
                {
                    float frac = (float)Math.Max(-50.0, Math.Min(50.0, cents)) / 50f;
                    float mx = tMid + frac * (tunerW * 0.5f - 4f);
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.FillEllipse(accBrush, mx - 4.5f, ty + th * 0.5f - 4.5f, 9f, 9f);
                }
                g.DrawString(cachedLiveCents, fSmallBold, voiced ? accBrush : bMuted, tunerRight + 6f, 16, StringFormat.GenericTypographic);
            }

            float spacing = plot.Height / (high - low);
            double left = LeftTime, span = Span;
            float invSpan = (float)(plot.Width / span);

            // Highlight active piano key
            g.SmoothingMode = SmoothingMode.None;
            if (ShowPianoKeys && voiced && nearest >= low && nearest < high)
                DrawActivePianoKey(g, plot, low, spacing, nearest, accBrush);

            // Scrolling vertical time gridlines & labels (t >= 0)
            double tick = span <= 5 ? .5 : span <= 12 ? 1 : 2;
            bool tickFrac = tick < 1;
            double tStart = Math.Ceiling(Math.Max(0.0, left) / tick) * tick;
            for (double t = tStart; t <= left + span + .000001; t += tick)
            {
                float x = plot.Left + (float)(t - left) * invSpan;
                g.DrawLine(pMinor, x, plot.Top, x, plot.Bottom);
                g.DrawString(GetCachedTimeTick(t, tickFrac), fAxis, bMuted,
                    Math.Min(w - 44, Math.Max(plot.Left - 12, x - 14)), plot.Bottom + 6);
            }

            // Clipped live pitch curve
            GraphicsState state = g.Save();
            g.SetClip(plot);
            if (LiveTrack != null && LiveTrack.Count > 0)
            {
                double winStart = Math.Max(LiveTrack.OriginSeconds, left);
                double winEnd = Math.Min(LiveTrack.Duration, left + span);
                int first = Math.Max(0, LiveTrack.IndexOf(winStart) - 1);
                int end = Math.Min(LiveTrack.Count, LiveTrack.IndexOf(winEnd) + 2);
                float[] data = LiveTrack.Pitches;
                double origin = LiveTrack.OriginSeconds;
                g.SmoothingMode = SmoothingMode.AntiAlias;
                int uLen = 0, uCol = -1;
                float uPrev = 0f;
                for (int i = first; i < end; i++)
                {
                    float p = data[i];
                    if (float.IsNaN(p))
                    {
                        if (uLen > 0) { FlushLivePoly(g, uCol, uLen); uLen = 0; }
                        continue;
                    }
                    int nm; double cVal; bool okScale;
                    ScaleGuide.EvaluatePitch(p, ScaleKind, ScaleRoot, out nm, out cVal, out okScale);
                    double ac = Math.Abs(cVal);
                    int col = (!okScale || ac > 40.0) ? 2 : (ac > 25.0 ? 1 : 0);
                    var at = new PointF(plot.Left + (float)(origin + i * LivePitchTrack.Step - left) * invSpan,
                                        plot.Bottom - (p - low) * spacing);
                    if (uLen > 0 && (Math.Abs(p - uPrev) >= 2.0f || col != uCol))
                    {
                        if (Math.Abs(p - uPrev) < 2.0f && uLen < polyBuf.Length) polyBuf[uLen++] = at;
                        FlushLivePoly(g, uCol, uLen);
                        uLen = 0;
                    }
                    if (uLen >= polyBuf.Length)
                    {
                        FlushLivePoly(g, uCol, uLen);
                        polyBuf[0] = polyBuf[uLen - 1];
                        uLen = 1;
                    }
                    uCol = col;
                    AppendDecimated(at, ref uLen);
                    uPrev = p;
                }
                if (uLen > 0) FlushLivePoly(g, uCol, uLen);
            }
            g.Restore(state);

            // Live playhead & glowing current-pitch dot + dashed horizontal guide
            float cursor = Math.Max(plot.Left, Math.Min(plot.Right, plot.Left + (float)(Seconds - left) * invSpan));
            float cursorTop = plot.Top - 2f;
            g.SmoothingMode = SmoothingMode.None;
            g.DrawLine(pCursor, cursor, cursorTop, cursor, plot.Bottom);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            playheadTri[0].X = cursor - 4.5f; playheadTri[0].Y = cursorTop - 4f;
            playheadTri[1].X = cursor + 4.5f; playheadTri[1].Y = cursorTop - 4f;
            playheadTri[2].X = cursor;        playheadTri[2].Y = cursorTop + 3f;
            g.FillPolygon(bMint, playheadTri);

            if (!LivePaused && voiced)
            {
                float uy = Math.Max(plot.Top, Math.Min(plot.Bottom, plot.Bottom - (liveMidi - low) * spacing));
                g.DrawLine(pLiveGuide, plot.Left, uy, cursor, uy);
                g.FillEllipse(accBrush, cursor - 4.8f, uy - 4.8f, 9.6f, 9.6f);
            }
        }

        void PaintLiveDualMode(Graphics g, float w, float h, RectangleF plot, int low, int high)
        {
            float micMidi = LiveUserMidi;
            float refMidi = LiveRefMidi;
            bool micVoiced = !float.IsNaN(micMidi);
            bool refVoiced = !float.IsNaN(refMidi);
            bool bothVoiced = micVoiced && refVoiced;

            int micNearest = -1, refNearest = -1;
            double micCents = 0, refCents = 0, diffCents = 0;
            bool micInScale = true, refInScale = true;
            // In Dual mode, mic NEVER uses Gold (reserved exclusively for loopback!)
            Brush micBrush = bMuted;
            Pen micGuidePen = pLiveGuide;
            if (refVoiced)
                ScaleGuide.EvaluatePitch(refMidi, ScaleKind, ScaleRoot, out refNearest, out refCents, out refInScale);
            if (micVoiced)
            {
                ScaleGuide.EvaluatePitch(micMidi, ScaleKind, ScaleRoot, out micNearest, out micCents, out micInScale);
                if (bothVoiced)
                {
                    diffCents = PitchSession.PitchDeltaCents(micMidi, refMidi, LiveDualOctaveEquiv);
                    if (Math.Abs(diffCents) <= PitchSession.InTuneCents)
                    { micBrush = bMint; micGuidePen = pLiveGuide; }
                    else
                    { micBrush = bCoral; micGuidePen = pLiveGuideCoral; }
                }
                else
                {
                    double ac = Math.Abs(micCents);
                    if (!micInScale || ac > 40.0)
                    { micBrush = bCoral; micGuidePen = pLiveGuideCoral; }
                    else if (ac <= 25.0)
                    { micBrush = bMint; micGuidePen = pLiveGuide; }
                    else
                    { micBrush = bSky; micGuidePen = pLiveGuideSky; }
                }
            }

            // Cache dual header strings (zero steady-state allocations)
            bool enteringDual = !lastLiveDualFlag;
            bool styleChanged = lastLiveJianpu != ShowJianpu || lastLiveKeyRoot != KeyRoot;
            if (enteringDual) lastLiveDualFlag = true;
            if (styleChanged) { lastLiveJianpu = ShowJianpu; lastLiveKeyRoot = KeyRoot; }

            if (refNearest != lastRefMidiRound || styleChanged || enteringDual)
            {
                lastRefMidiRound = refNearest;
                cachedRefNote = refNearest < 0 ? "内 —" : "内 " + FormatNote(refNearest);
            }
            if (micNearest != lastLiveMidiRound || styleChanged || enteringDual)
            {
                lastLiveMidiRound = micNearest;
                cachedDualMicNote = micNearest < 0 ? "麦 —" : "麦 " + FormatNote(micNearest);
            }
            int centsInt = bothVoiced ? (int)Math.Round(diffCents) : (micVoiced ? (int)Math.Round(micCents) : (refVoiced ? (int)Math.Round(refCents) : int.MinValue));
            bool activeInScale = bothVoiced ? true : (micVoiced ? micInScale : refInScale);
            if (centsInt != lastLiveCentsInt || lastLiveInScale != activeInScale || enteringDual)
            {
                lastLiveCentsInt = centsInt;
                lastLiveInScale = activeInScale;
                if (centsInt == int.MinValue) cachedLiveCents = "—";
                else if (bothVoiced)
                {
                    int absC = Math.Abs(centsInt);
                    if (absC <= 10) cachedLiveCents = "准确";
                    else if (absC >= 995) cachedLiveCents = (centsInt > 0 ? "+" : "") + (int)Math.Round(centsInt / 100.0) + "st";
                    else if (absC >= 100)
                    {
                        int stTenths = (int)Math.Round(centsInt / 10.0);
                        cachedLiveCents = (stTenths > 0 ? "+" : "") + (stTenths / 10.0).ToString("0.0") + "st";
                    }
                    else if (centsInt > 0) cachedLiveCents = "+" + centsInt + "¢";
                    else cachedLiveCents = centsInt + "¢";
                }
                else if (!activeInScale) cachedLiveCents = "调外";
                else if (Math.Abs(centsInt) <= 10) cachedLiveCents = "准确";
                else if (centsInt > 0) cachedLiveCents = "+" + centsInt + "¢";
                else cachedLiveCents = centsInt + "¢";
            }
            if (LiveDualScore != lastDualScoreVal)
            {
                lastDualScoreVal = LiveDualScore;
                cachedDualScore = LiveDualScore >= 0 ? LiveDualScore + "分" : "";
            }

            // Right-side dual readout: score pill (optional) + "内 X" (Gold) + "麦 Y" (Mint/Coral/Sky)
            float rightX = w - 18f;
            float micNoteW = 68f, refNoteW = 68f;
            g.DrawString(cachedDualMicNote, fSmallBold, micVoiced ? micBrush : bMuted, rightX - micNoteW, 16, StringFormat.GenericTypographic);
            g.DrawString(cachedRefNote, fSmallBold, refVoiced ? bGold : bMuted, rightX - micNoteW - refNoteW - 4f, 16, StringFormat.GenericTypographic);
            float readoutLeft = rightX - micNoteW - refNoteW - 10f;
            if (cachedDualScore.Length > 0 && readoutLeft - 52f >= bdHeaderRight + 80f)
            {
                Brush scFg = LiveDualScore >= 80 ? bMint : (LiveDualScore >= 60 ? bGold : bCoral);
                Brush scBg = LiveDualScore >= 80 ? bScoreMintBg : (LiveDualScore >= 60 ? bScoreGoldBg : bScoreCoralBg);
                Pen scBd = LiveDualScore >= 80 ? pScoreMint : (LiveDualScore >= 60 ? pScoreGold : pScoreCoral);
                RectangleF pill = new RectangleF(readoutLeft - 48f, 13f, 44f, 20f);
                g.SmoothingMode = SmoothingMode.None;
                g.FillRectangle(scBg, pill);
                g.DrawRectangle(scBd, pill.X, pill.Y, pill.Width, pill.Height);
                g.DrawString(cachedDualScore, fSmallBold, scFg, pill, sfCenter);
                readoutLeft -= 54f;
            }

            // Compact dual -50c..0c..+50c tuner bar
            float tunerRight = readoutLeft - 56f;
            float avail = tunerRight - bdHeaderRight - 14f;
            float tunerW = Math.Min(148f, Math.Max(0f, avail));
            float tunerLeft = tunerRight - tunerW;
            if (tunerW >= 68f)
            {
                float ty = 15f, th = 16f, tMid = tunerLeft + tunerW * 0.5f;
                g.SmoothingMode = SmoothingMode.None;
                g.FillRectangle(bTunerBg, tunerLeft, ty, tunerW, th);
                float okHalf = tunerW * (bothVoiced ? 0.35f : 0.25f);
                g.FillRectangle(bTunerOkZone, tMid - okHalf, ty + 1f, okHalf * 2f, th - 2f);
                g.DrawRectangle(pTunerTrack, tunerLeft, ty, tunerW, th);
                g.DrawLine(pTunerCenter, tMid, ty, tMid, ty + th);
                g.SmoothingMode = SmoothingMode.AntiAlias;
                if (bothVoiced)
                {
                    DrawDiamond(g, tMid, ty + th * 0.5f, 4.4f);
                    float frac = (float)Math.Max(-50.0, Math.Min(50.0, diffCents)) / 50f;
                    float mx = tMid + frac * (tunerW * 0.5f - 5f);
                    g.FillEllipse(micBrush, mx - 4.5f, ty + th * 0.5f - 4.5f, 9f, 9f);
                    g.DrawEllipse(pMicDotRing, mx - 4.5f, ty + th * 0.5f - 4.5f, 9f, 9f);
                }
                else
                {
                    if (refVoiced)
                    {
                        float rFrac = (float)Math.Max(-50.0, Math.Min(50.0, refCents)) / 50f;
                        DrawDiamond(g, tMid + rFrac * (tunerW * 0.5f - 5f), ty + th * 0.5f, 4.4f);
                    }
                    if (micVoiced)
                    {
                        float mFrac = (float)Math.Max(-50.0, Math.Min(50.0, micCents)) / 50f;
                        float mx = tMid + mFrac * (tunerW * 0.5f - 5f);
                        g.FillEllipse(micBrush, mx - 4.5f, ty + th * 0.5f - 4.5f, 9f, 9f);
                        g.DrawEllipse(pMicDotRing, mx - 4.5f, ty + th * 0.5f - 4.5f, 9f, 9f);
                    }
                }
                Brush cBr = bothVoiced ? micBrush : (micVoiced ? micBrush : (refVoiced ? bGold : bMuted));
                g.DrawString(cachedLiveCents, fSmallBold, cBr, tunerRight + 6f, 16, StringFormat.GenericTypographic);
            }
            if (LivePaused && (tunerW < 68f || tunerLeft - bdHeaderRight >= 68f))
            {
                float px = tunerW >= 68f ? Math.Max(bdHeaderRight + 2f, tunerLeft - 66f) : bdHeaderRight + 2f;
                g.DrawString("❚❚ 已冻结", fSmallBold, bGold, px, 16, StringFormat.GenericTypographic);
            }

            float spacing = plot.Height / (high - low);
            double left = LeftTime, span = Span;
            float invSpan = (float)(plot.Width / span);

            // Highlight active piano keys (Gold for loopback, Mint/Coral/Sky for mic)
            g.SmoothingMode = SmoothingMode.None;
            if (ShowPianoKeys)
            {
                if (refVoiced && refNearest >= low && refNearest < high)
                    DrawActivePianoKey(g, plot, low, spacing, refNearest, bGold);
                if (micVoiced && micNearest >= low && micNearest < high)
                {
                    DrawActivePianoKey(g, plot, low, spacing, micNearest, micBrush);
                    if (refVoiced && micNearest == refNearest)
                    {
                        float ky = Math.Max(plot.Top, plot.Bottom - (float)(micNearest - low) * spacing - spacing * .5f);
                        float kh = Math.Min(plot.Bottom, plot.Bottom - (float)(micNearest - low) * spacing + spacing * .5f) - ky;
                        if (kh > 0.5f) g.FillRectangle(bGold, 50, ky, 4f, kh);
                    }
                }
            }

            // Scrolling vertical time gridlines & labels (t >= 0)
            double tick = span <= 5 ? .5 : span <= 12 ? 1 : 2;
            bool tickFrac = tick < 1;
            double tStart = Math.Ceiling(Math.Max(0.0, left) / tick) * tick;
            for (double t = tStart; t <= left + span + .000001; t += tick)
            {
                float x = plot.Left + (float)(t - left) * invSpan;
                g.DrawLine(pMinor, x, plot.Top, x, plot.Bottom);
                g.DrawString(GetCachedTimeTick(t, tickFrac), fAxis, bMuted,
                    Math.Min(w - 44, Math.Max(plot.Left - 12, x - 14)), plot.Bottom + 6);
            }

            // Clipped dual curves: loopback bottom layer (wide amber ribbon), mic top layer (crisp thin line)
            GraphicsState state = g.Save();
            g.SetClip(plot);
            g.SmoothingMode = SmoothingMode.AntiAlias;

            if (LiveRefTrack != null && LiveRefTrack.Count > 0)
            {
                double winStart = Math.Max(LiveRefTrack.OriginSeconds, left);
                double winEnd = Math.Min(LiveRefTrack.Duration, left + span);
                int first = Math.Max(0, LiveRefTrack.IndexOf(winStart) - 1);
                int end = Math.Min(LiveRefTrack.Count, LiveRefTrack.IndexOf(winEnd) + 2);
                float[] data = LiveRefTrack.Pitches;
                double origin = LiveRefTrack.OriginSeconds;
                int rLen = 0;
                float rPrev = 0f;
                for (int i = first; i < end; i++)
                {
                    float p = data[i];
                    if (float.IsNaN(p))
                    {
                        if (rLen > 0) { FlushLoopbackPoly(g, rLen); rLen = 0; }
                        continue;
                    }
                    var at = new PointF(plot.Left + (float)(origin + i * LivePitchTrack.Step - left) * invSpan,
                                        plot.Bottom - (p - low) * spacing);
                    if (rLen > 0 && Math.Abs(p - rPrev) >= 2.0f)
                    {
                        FlushLoopbackPoly(g, rLen);
                        rLen = 0;
                    }
                    if (rLen >= polyBuf.Length)
                    {
                        FlushLoopbackPoly(g, rLen);
                        polyBuf[0] = polyBuf[rLen - 1];
                        rLen = 1;
                    }
                    AppendDecimated(at, ref rLen);
                    rPrev = p;
                }
                if (rLen > 0) FlushLoopbackPoly(g, rLen);
            }

            if (LiveTrack != null && LiveTrack.Count > 0)
            {
                double winStart = Math.Max(LiveTrack.OriginSeconds, left);
                double winEnd = Math.Min(LiveTrack.Duration, left + span);
                int first = Math.Max(0, LiveTrack.IndexOf(winStart) - 1);
                int end = Math.Min(LiveTrack.Count, LiveTrack.IndexOf(winEnd) + 2);
                float[] data = LiveTrack.Pitches;
                double origin = LiveTrack.OriginSeconds;
                int uLen = 0, uCol = -1;
                float uPrev = 0f;
                for (int i = first; i < end; i++)
                {
                    float p = data[i];
                    if (float.IsNaN(p))
                    {
                        if (uLen > 0) { FlushUserPoly(g, uCol, uLen); uLen = 0; }
                        continue;
                    }
                    double t = origin + i * LivePitchTrack.Step;
                    float rp = LiveRefTrack != null ? LiveRefTrack.AtNearest(t, 0.030) : float.NaN;
                    int col = float.IsNaN(rp) ? 2 : (Math.Abs(PitchSession.PitchDeltaCents(p, rp, LiveDualOctaveEquiv)) <= PitchSession.InTuneCents ? 0 : 1);
                    var at = new PointF(plot.Left + (float)(t - left) * invSpan,
                                        plot.Bottom - (p - low) * spacing);
                    if (uLen > 0 && (Math.Abs(p - uPrev) >= 2.0f || col != uCol))
                    {
                        if (Math.Abs(p - uPrev) < 2.0f && uLen < polyBuf.Length) polyBuf[uLen++] = at;
                        FlushUserPoly(g, uCol, uLen);
                        uLen = 0;
                    }
                    if (uLen >= polyBuf.Length)
                    {
                        FlushUserPoly(g, uCol, uLen);
                        polyBuf[0] = polyBuf[uLen - 1];
                        uLen = 1;
                    }
                    uCol = col;
                    AppendDecimated(at, ref uLen);
                    uPrev = p;
                }
                if (uLen > 0) FlushUserPoly(g, uCol, uLen);
            }
            g.Restore(state);

            // Playhead & distinct markers: hollow gold diamond (loopback) + filled ringed circle (mic)
            float cursor = Math.Max(plot.Left, Math.Min(plot.Right, plot.Left + (float)(Seconds - left) * invSpan));
            float cursorTop = plot.Top - 2f;
            g.SmoothingMode = SmoothingMode.None;
            g.DrawLine(pCursor, cursor, cursorTop, cursor, plot.Bottom);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            playheadTri[0].X = cursor - 4.5f; playheadTri[0].Y = cursorTop - 4f;
            playheadTri[1].X = cursor + 4.5f; playheadTri[1].Y = cursorTop - 4f;
            playheadTri[2].X = cursor;        playheadTri[2].Y = cursorTop + 3f;
            g.FillPolygon(bMint, playheadTri);

            if (!LivePaused)
            {
                if (refVoiced)
                {
                    float ry = Math.Max(plot.Top, Math.Min(plot.Bottom, plot.Bottom - (refMidi - low) * spacing));
                    g.DrawLine(pLoopbackGuide, plot.Left, ry, cursor, ry);
                    DrawDiamond(g, cursor, ry, 5.8f);
                }
                if (micVoiced)
                {
                    float uy = Math.Max(plot.Top, Math.Min(plot.Bottom, plot.Bottom - (micMidi - low) * spacing));
                    g.DrawLine(micGuidePen, plot.Left, uy, cursor, uy);
                    g.FillEllipse(micBrush, cursor - 5.0f, uy - 5.0f, 10.0f, 10.0f);
                    g.DrawEllipse(pMicDotRing, cursor - 5.0f, uy - 5.0f, 10.0f, 10.0f);
                }
            }
        }

        void DrawDiamond(Graphics g, float cx, float cy, float r)
        {
            diamondPts[0].X = cx;     diamondPts[0].Y = cy - r;
            diamondPts[1].X = cx + r; diamondPts[1].Y = cy;
            diamondPts[2].X = cx;     diamondPts[2].Y = cy + r;
            diamondPts[3].X = cx - r; diamondPts[3].Y = cy;
            g.FillPolygon(bLoopbackFill, diamondPts);
            g.DrawPolygon(pLoopbackDiamond, diamondPts);
        }

        void FlushLoopbackPoly(Graphics g, int count)
        {
            if (count <= 0) return;
            if (count == 1)
            {
                DrawDiamond(g, polyBuf[0].X, polyBuf[0].Y, 3.8f);
                return;
            }
            var pts = polyPool[count];
            if (pts == null) { pts = new PointF[count]; polyPool[count] = pts; }
            Array.Copy(polyBuf, 0, pts, 0, count);
            g.DrawLines(pLoopbackHalo, pts);
            g.DrawLines(pLoopbackCore, pts);
        }

        void FlushLivePoly(Graphics g, int colorIdx, int count)
        {
            Pen p = colorIdx == 0 ? pUserOk : (colorIdx == 1 ? pUserGold : pUserOff);
            Brush b = colorIdx == 0 ? bMint : (colorIdx == 1 ? bGold : bCoral);
            FlushPoly(g, p, b, count);
        }

        void FlushUserPoly(Graphics g, int colorIdx, int count)
        {
            Pen p = colorIdx == 0 ? pUserOk : (colorIdx == 1 ? pUserOff : pUserFree);
            Brush b = colorIdx == 0 ? bMint : (colorIdx == 1 ? bCoral : bSky);
            FlushPoly(g, p, b, count);
        }

        void DrawActivePianoKey(Graphics g, RectangleF plot, int low, float spacing, int midi, Brush fill)
        {
            float y = plot.Bottom - (float)(midi - low) * spacing;
            float ky = Math.Max(plot.Top, y - spacing * .5f);
            float kh = Math.Min(plot.Bottom, y + spacing * .5f) - ky;
            if (kh <= 0.5f) return;
            float kw = Natural(midi) ? 23 : 16;
            g.FillRectangle(fill, 50, ky, kw, kh);
            g.DrawRectangle(pKeyBorder, 50, ky, kw, kh);
        }

        void DrawRhythm(Graphics g, RectangleF plot, double left, double span, float invSpan)
        {
            var beats = Rhythm.Beats;
            int first = Array.BinarySearch(beats, left);
            if (first < 0) first = ~first;
            for (int i = first; i < beats.Length && beats[i] <= left + span; i++)
            {
                float x = plot.Left + (float)(beats[i] - left) * invSpan;
                g.DrawLine(pBeat, x, HasStrums ? plot.Top - 23 : plot.Top, x, plot.Bottom);
                g.FillRectangle(bSky, x - 1, plot.Top - 3, 2, 4);
            }
            if (!HasStrums) return;
            var strums = Rhythm.Strums;
            int lo = 0, hi = strums.Length;
            while (lo < hi)
            {
                int mid = (lo + hi) / 2;
                if (strums[mid].Time < left) lo = mid + 1;
                else hi = mid;
            }
            var mode = g.SmoothingMode;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            for (int i = lo; i < strums.Length && strums[i].Time <= left + span; i++)
            {
                var e = strums[i];
                float x = plot.Left + (float)(e.Time - left) * invSpan;
                float y = plot.Top - 14, direction = e.Up ? -1 : 1;
                float height = direction * (4 + 3.5f * e.Velocity / 127f);
                var pen = e.Up ? pUp : pDown;
                g.DrawLine(pen, x, y - height, x, y + height);
                g.DrawLine(pen, x, y + height, x - 3, y + height - 3.5f * direction);
                g.DrawLine(pen, x, y + height, x + 3, y + height - 3.5f * direction);
            }
            g.SmoothingMode = mode;
        }

        void DrawChordRibbon(Graphics g, RectangleF plot, double left, double span, float invSpan)
        {
            float ry = 49f, rh = 24f;
            RectangleF ribbon = new RectangleF(plot.Left, ry, plot.Width, rh);
            GraphicsState st = g.Save();
            g.SetClip(ribbon);
            g.SmoothingMode = SmoothingMode.None;
            for (int i = Chords.FirstVisible(left); i < Chords.Segments.Count; i++)
            {
                ChordSegment seg = Chords.Segments[i];
                if (seg.Start > left + span) break;
                if (seg.IsRest) continue;

                float x1 = plot.Left + (float)(seg.Start - left) * invSpan;
                float x2 = plot.Left + (float)(seg.End - left) * invSpan;
                float vx1 = Math.Max(ribbon.Left, x1);
                float vx2 = Math.Min(ribbon.Right, x2);
                if (vx2 - vx1 < 2f) continue;

                bool active = Seconds >= seg.Start && Seconds < seg.End;
                RectangleF cell = new RectangleF(vx1 + 0.5f, ry + 1.5f, Math.Max(1.5f, vx2 - vx1 - 1.5f), rh - 3f);
                g.FillRectangle(active ? bChordActive : bChordIdle, cell);
                g.DrawRectangle(active ? pChordActive : pChordIdle, cell.X, cell.Y, cell.Width, cell.Height);

                if (cell.Width >= 20f)
                {
                    string label = GetCachedChordLabel(seg.Root, seg.Quality, Transpose, GuitarCapo, ShowJianpu, KeyRoot);
                    g.DrawString(label, active ? fChordBold : fChordReg, active ? bGold : bInk, cell.X + 5f, cell.Y + 2.5f);
                }
            }
            g.Restore(st);
        }

        void DrawReferenceChords(Graphics g, RectangleF plot, double left, double span, float invSpan)
        {
            EnsureRefChordMismatch();
            float ry = RefChordTop, rh = 19f;
            RectangleF ribbon = new RectangleF(plot.Left, ry, plot.Width, rh);
            GraphicsState st = g.Save();
            g.SetClip(ribbon);
            g.SmoothingMode = SmoothingMode.None;
            double off = Reference.TimeOffset;
            for (int i = Reference.FirstVisibleChord(left); i < Reference.Chords.Count; i++)
            {
                ChordSegment seg = Reference.Chords[i];
                double ss = seg.Start + off, se = seg.End + off;
                if (ss > left + span) break;
                if (se < left || seg.IsRest) continue;

                float x1 = plot.Left + (float)(ss - left) * invSpan;
                float x2 = plot.Left + (float)(se - left) * invSpan;
                float vx1 = Math.Max(ribbon.Left, x1);
                float vx2 = Math.Min(ribbon.Right, x2);
                if (vx2 - vx1 < 2f) continue;

                bool mismatch = refChordMismatch[i];

                RectangleF cell = new RectangleF(vx1 + 0.5f, ry + 1f, Math.Max(1.5f, vx2 - vx1 - 1.5f), rh - 2f);
                g.FillRectangle(mismatch ? bRefChordDiff : bRefChordFill, cell);
                g.DrawRectangle(mismatch ? pRefChordDiff : pRefChord, cell.X, cell.Y, cell.Width, cell.Height);
                if (mismatch && cell.Width >= 5f)
                    g.FillRectangle(bCoral, cell.X, cell.Y, 2.5f, cell.Height);

                if (cell.Width >= 20f)
                {
                    string label = GetCachedChordLabel(seg.Root, seg.Quality, Transpose, GuitarCapo, false, KeyRoot);
                    g.DrawString(label, fRefChord, mismatch ? bInk : bLavender, cell.X + (mismatch ? 5.5f : 4.5f), cell.Y + 1.5f);
                }
            }
            g.Restore(st);
        }

        void DrawFretboardCardCached(Graphics g, RectangleF plot, float scale)
        {
            ChordSegment cur = Chords.At(Seconds);
            bool previewNext = (cur == null || cur.IsRest);
            ChordSegment target = previewNext ? Chords.NextAfter(Seconds) : cur;
            if (target == null || target.IsRest) return;

            ChordSegment nextSeg = previewNext ? null : Chords.NextAfter(target.End);
            int nextRoot = (nextSeg != null && !nextSeg.IsRest) ? nextSeg.Root : -1;
            int nextQual = (nextSeg != null && !nextSeg.IsRest) ? (int)nextSeg.Quality : -1;

            const float cw = 122f, ch = 136f;
            if (fretCard == null || fretTargetRoot != target.Root || fretTargetQual != (int)target.Quality ||
                fretNextRoot != nextRoot || fretNextQual != nextQual || fretPreviewNext != previewNext ||
                fretCapo != GuitarCapo || fretTranspose != Transpose || Math.Abs(fretScale - scale) > 0.001f)
            {
                if (fretCard != null) fretCard.Dispose();
                int bw = (int)Math.Ceiling((cw + 2) * scale), bh = (int)Math.Ceiling((ch + 2) * scale);
                fretCard = new Bitmap(bw, bh, PixelFormat.Format32bppPArgb);
                fretTargetRoot = target.Root; fretTargetQual = (int)target.Quality;
                fretNextRoot = nextRoot; fretNextQual = nextQual; fretPreviewNext = previewNext;
                fretCapo = GuitarCapo; fretTranspose = Transpose; fretScale = scale;
                using (Graphics cg = Graphics.FromImage(fretCard))
                {
                    cg.ScaleTransform(scale, scale);
                    cg.SmoothingMode = SmoothingMode.AntiAlias;
                    cg.Clear(Color.Transparent);
                    RenderFretboardInto(cg, new RectangleF(1f, 1f, cw, ch), target, nextSeg, previewNext);
                }
            }

            float drawX = plot.Right - cw - 11f;
            float drawY = plot.Bottom - ch - 9f;
            GraphicsState st = g.Save();
            g.ResetTransform();
            g.DrawImageUnscaled(fretCard, (int)Math.Round(drawX * scale), (int)Math.Round(drawY * scale));
            g.Restore(st);
        }

        void RenderFretboardInto(Graphics g, RectangleF card, ChordSegment target, ChordSegment nextSeg, bool previewNext)
        {
            int effKey = (((Chords.KeyRoot + Transpose) % 12) + 12) % 12;
            int playedRoot = ((((target.Root + Transpose - GuitarCapo) % 12) + 12) % 12);
            string chordTitle = ChordMap.FormatChord(target.Root, target.Quality, Transpose, GuitarCapo, false, effKey);
            GuitarVoicing voicing = GuitarChordLibrary.GetVoicing(playedRoot, target.Quality);

            using (var path = Style.Round(card, 9f))
            using (var bg = new SolidBrush(Color.FromArgb(226, 14, 24, 34)))
            using (var border = new Pen(previewNext ? Style.Border : Color.FromArgb(140, Style.Gold), 1.1f))
            {
                g.FillPath(bg, path);
                g.DrawPath(border, path);
            }

            Style.Text(g, previewNext ? ("准备 " + chordTitle) : chordTitle, previewNext ? 12.5f : 16f, true,
                previewNext ? Style.Muted : Style.Gold, card.X + 10f, card.Y + (previewNext ? 8f : 5f));

            string subInfo = "";
            if (nextSeg != null && !nextSeg.IsRest && (nextSeg.Root != target.Root || nextSeg.Quality != target.Quality))
                subInfo = "→ " + ChordMap.FormatChord(nextSeg.Root, nextSeg.Quality, Transpose, GuitarCapo);
            else if (GuitarCapo > 0)
                subInfo = "Capo " + GuitarCapo;
            if (!string.IsNullOrEmpty(subInfo))
            {
                using (var fSub = new Font("Segoe UI", 10f, FontStyle.Bold, GraphicsUnit.Pixel))
                using (var sfRight = new StringFormat { Alignment = StringAlignment.Far })
                    g.DrawString(subInfo, fSub, bMint, new RectangleF(card.X + 46f, card.Y + 9f, card.Width - 54f, 16f), sfRight);
            }

            float gx = card.X + 22f, gy = card.Y + 42f;
            float gw = 82f, gh = 78f;
            float strStep = gw / 5f, fretStep = gh / 4f;

            if (voicing.BaseFret > 1)
            {
                using (var fFret = new Font("Segoe UI", 9.5f, FontStyle.Bold, GraphicsUnit.Pixel))
                    g.DrawString(voicing.BaseFret + "fr", fFret, bMuted, card.X + 3f, gy + 2f);
            }

            using (var nutPen = new Pen(Style.Ink, voicing.BaseFret == 1 ? 2.6f : 1.1f))
            using (var fretPen = new Pen(Color.FromArgb(64, 90, 108), 1f))
            {
                g.DrawLine(nutPen, gx, gy, gx + gw, gy);
                for (int fr = 1; fr <= 4; fr++)
                {
                    float fy = gy + fr * fretStep;
                    g.DrawLine(fretPen, gx, fy, gx + gw, fy);
                }
                for (int s = 0; s < 6; s++)
                {
                    float sx = gx + s * strStep;
                    using (var sp = new Pen(Color.FromArgb(135, 167, 185, 193), 1.6f - s * 0.13f))
                        g.DrawLine(sp, sx, gy, sx, gy + gh);
                }
            }

            using (var oPen = new Pen(Style.Mint, 1.4f))
            using (var xPen = new Pen(Style.Coral, 1.4f))
            {
                float iy = gy - 9f;
                for (int s = 0; s < 6; s++)
                {
                    float sx = gx + s * strStep;
                    if (voicing.Frets[s] == 0) g.DrawEllipse(oPen, sx - 3f, iy - 3f, 6f, 6f);
                    else if (voicing.Frets[s] < 0)
                    {
                        g.DrawLine(xPen, sx - 2.8f, iy - 2.8f, sx + 2.8f, iy + 2.8f);
                        g.DrawLine(xPen, sx + 2.8f, iy - 2.8f, sx - 2.8f, iy + 2.8f);
                    }
                }
            }

            Brush dotBrush = previewNext ? bMuted : bGold;
            if (voicing.BarreFret > 0)
            {
                int relFret = voicing.BarreFret - voicing.BaseFret + 1;
                if (relFret >= 1 && relFret <= 4)
                {
                    float by = gy + (relFret - 0.5f) * fretStep;
                    float bx1 = gx + voicing.BarreFromString * strStep - 4f;
                    float bx2 = gx + voicing.BarreToString * strStep + 4f;
                    using (var barrePath = Style.Round(new RectangleF(bx1, by - 4f, bx2 - bx1, 8f), 4f))
                        g.FillPath(dotBrush, barrePath);
                }
            }

            using (var dotOutline = new Pen(Style.Page, 1f))
            {
                for (int s = 0; s < 6; s++)
                {
                    int f = voicing.Frets[s];
                    if (f <= 0) continue;
                    if (voicing.BarreFret > 0 && f == voicing.BarreFret && s >= voicing.BarreFromString && s <= voicing.BarreToString)
                        continue;
                    int rel = f - voicing.BaseFret + 1;
                    if (rel < 1 || rel > 4) continue;
                    float sx = gx + s * strStep;
                    float sy = gy + (rel - 0.5f) * fretStep;
                    g.FillEllipse(dotBrush, sx - 4.6f, sy - 4.6f, 9.2f, 9.2f);
                    g.DrawEllipse(dotOutline, sx - 4.6f, sy - 4.6f, 9.2f, 9.2f);
                }
            }
        }

        void DrawLoopMarker(Graphics g, RectangleF plot, float x, string label)
        {
            if (x < plot.Left - 2 || x > plot.Right + 2) return;
            g.DrawLine(pLoopDash, x, plot.Top, x, plot.Bottom);
            RectangleF tag = new RectangleF(x - 7, plot.Top + 2, 14, 14);
            g.FillRectangle(bMint, tag);
            g.DrawString(label, fLoopTag, bPage, tag.X + 3, tag.Y + 1);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                if (backdrop != null) { backdrop.Dispose(); backdrop = null; }
                if (fretCard != null) { fretCard.Dispose(); fretCard = null; }
                if (plotTiles[0] != null) { plotTiles[0].Dispose(); plotTiles[0] = null; }
                if (plotTiles[1] != null) { plotTiles[1].Dispose(); plotTiles[1] = null; }
                fHeader.Dispose(); fNoteRead.Dispose(); fSmall.Dispose(); fSmallBold.Dispose();
                fLyricCur.Dispose(); fLyricNext.Dispose(); fAxis.Dispose();
                fChordBold.Dispose(); fChordReg.Dispose(); fRefChord.Dispose(); fNoteLyric.Dispose(); fLoopTag.Dispose(); fScaleDeg.Dispose(); fEmptyTitle.Dispose();
                bInk.Dispose(); bMuted.Dispose(); bGold.Dispose(); bMint.Dispose(); bCoral.Dispose(); bSky.Dispose(); bLavender.Dispose(); bPage.Dispose();
                bNoteBar.Dispose(); bRefNoteFill.Dispose(); bRefChordFill.Dispose(); bRefChordDiff.Dispose(); bLyricPillBg.Dispose(); bLyricActiveBg.Dispose(); bLoopFill.Dispose(); bChordActive.Dispose(); bChordIdle.Dispose();
                bScoreMintBg.Dispose(); bScoreGoldBg.Dispose(); bScoreCoralBg.Dispose();
                bScaleTonicRow.Dispose(); bScaleDegreeRow.Dispose(); bOutOfScaleRow.Dispose(); bScaleDegText.Dispose(); bTunerBg.Dispose(); bTunerOkZone.Dispose(); bLoopbackFill.Dispose();
                pMinor.Dispose(); pScaleTonic.Dispose(); pScaleDegree.Dispose(); pScaleOut.Dispose(); pLiveGuide.Dispose(); pLoopbackHalo.Dispose(); pLoopbackCore.Dispose(); pLoopbackGuide.Dispose(); pLoopbackDiamond.Dispose(); pMicDotRing.Dispose(); pLiveGuideCoral.Dispose(); pLiveGuideSky.Dispose(); pTunerTrack.Dispose(); pTunerCenter.Dispose();
                pKeyBorder.Dispose(); pCursor.Dispose(); pLoopDash.Dispose();
                pBeat.Dispose(); pUp.Dispose(); pDown.Dispose();
                pChordActive.Dispose(); pChordIdle.Dispose(); pRefNote.Dispose(); pRefChord.Dispose(); pRefChordDiff.Dispose(); pLyricActive.Dispose(); pMelisma.Dispose(); pScoreMint.Dispose(); pScoreGold.Dispose(); pScoreCoral.Dispose();
                for (int i = 0; i < 3; i++) { tracePens[i].Dispose(); traceBrushes[i].Dispose(); }
                pUserOk.Dispose(); pUserOff.Dispose(); pUserFree.Dispose(); pUserGold.Dispose();
                sfCenter.Dispose(); sfLyric.Dispose();
            }
            base.Dispose(disposing);
        }
    }

    internal sealed class SeekBar : Control
    {
        readonly float[] activity=new float[480];
        double duration;
        public double Seconds;
        public double? LoopStart, LoopEnd;
        bool dragging;
        public event Action BeginSeek, EndSeek;
        public event Action<double> SeekTo;

        readonly SolidBrush bDot=new SolidBrush(Style.Mint);
        readonly SolidBrush bLoopFill=new SolidBrush(Color.FromArgb(46,116,223,202));
        Pen pPast, pFuture, pLoop;
        float penScale=-1f;
        Bitmap wavePast, waveFuture;
        int waveW, waveH;
        float waveScale=-1f;

        public SeekBar()
        {
            SetStyle(ControlStyles.Opaque|ControlStyles.AllPaintingInWmPaint|ControlStyles.OptimizedDoubleBuffer|ControlStyles.UserPaint|ControlStyles.ResizeRedraw,true);
            AccessibleRole=AccessibleRole.Slider; AccessibleName="全曲播放进度";
            BackColor=Style.Page; TabStop=true;
        }
        protected override void OnPaintBackground(PaintEventArgs e) { }
        void InvalidateWave()
        {
            if (wavePast != null) { wavePast.Dispose(); wavePast = null; }
            if (waveFuture != null) { waveFuture.Dispose(); waveFuture = null; }
        }
        void EnsurePens(float s)
        {
            if (Math.Abs(penScale - s) <= 0.001f && pPast != null) return;
            if (pPast != null) pPast.Dispose();
            if (pFuture != null) pFuture.Dispose();
            if (pLoop != null) pLoop.Dispose();
            penScale = s;
            pPast = new Pen(Style.Mint, 2f * s);
            pFuture = new Pen(Style.Border, 2f * s);
            pLoop = new Pen(Style.Gold, 1.8f * s);
        }
        void EnsureWaveCache(int pw, int ph, float s)
        {
            if (wavePast != null && waveW == pw && waveH == ph && Math.Abs(waveScale - s) <= 0.001f) return;
            InvalidateWave();
            waveW = pw; waveH = ph; waveScale = s;
            wavePast = new Bitmap(pw, ph, PixelFormat.Format32bppPArgb);
            waveFuture = new Bitmap(pw, ph, PixelFormat.Format32bppPArgb);
            float margin = 8f, width = pw - 2f * margin, y = ph * .56f;
            int stride = Math.Max(1, (int)Math.Ceiling(3f * s * activity.Length / Math.Max(1f, width)));
            using (var gp = Graphics.FromImage(wavePast))
            using (var gf = Graphics.FromImage(waveFuture))
            {
                gp.Clear(Style.Page);
                gf.Clear(Style.Page);
                gp.DrawLine(pPast, margin, y, margin + width, y);
                gf.DrawLine(pFuture, margin, y, margin + width, y);
                for (int i = 0; i < activity.Length; i += stride)
                {
                    float x = margin + i * width / activity.Length, bar = activity[i] * ph * .37f;
                    if (bar > 0)
                    {
                        gp.DrawLine(pPast, x, y - bar, x, y + bar * .55f);
                        gf.DrawLine(pFuture, x, y - bar, x, y + bar * .55f);
                    }
                }
            }
        }
        public void SetLiveDuration(double dur, double sec)
        {
            duration = Math.Max(0, dur);
            Seconds = Math.Max(0, Math.Min(duration, sec));
            Array.Clear(activity, 0, activity.Length);
            InvalidateWave();
            Cursor = duration > 0 ? Cursors.Hand : Cursors.Default;
            Invalidate();
        }
        public void LoadMap(PitchMap map)
        {
            Array.Clear(activity,0,activity.Length); Seconds=0; duration=map==null?0:map.Duration;
            if(map!=null) for(int i=0;i<map.Pitches.Length;i++)
            {
                float p=map.Pitches[i]; if(float.IsNaN(p)) continue;
                int bucket=(int)((long)i*activity.Length/map.Pitches.Length);
                activity[bucket]=Math.Max(activity[bucket],.20f+.8f*(p-map.Low)/(map.High-map.Low));
            }
            InvalidateWave();
            Cursor=map==null?Cursors.Default:Cursors.Hand; Invalidate();
        }
        void MoveTo(int x)
        {
            double t=duration*Math.Max(0,Math.Min(1,(x-8.0)/Math.Max(1,Width-16)));
            if(SeekTo!=null) SeekTo(t);
        }
        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if(e.Button!=MouseButtons.Left || duration<=0) return;
            Focus(); dragging=true; Capture=true;
            if(BeginSeek!=null) BeginSeek(); MoveTo(e.X);
        }
        protected override void OnMouseMove(MouseEventArgs e) { base.OnMouseMove(e); if(dragging) MoveTo(e.X); }
        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if(dragging && e.Button==MouseButtons.Left) { MoveTo(e.X); Capture=false; }
        }
        protected override void OnMouseCaptureChanged(EventArgs e)
        {
            base.OnMouseCaptureChanged(e);
            if(dragging && !Capture) { dragging=false; if(EndSeek!=null) EndSeek(); }
        }
        protected override void OnPaint(PaintEventArgs e)
        {
            var g=e.Graphics;
            float margin=8, width=Width-2*margin, y=Height*.56f, s=g.DpiX/96;
            if(width<2 || Width<4 || Height<4) return;
            EnsurePens(s);
            g.CompositingQuality=CompositingQuality.HighSpeed;
            g.InterpolationMode=InterpolationMode.NearestNeighbor;
            if(duration<=0)
            {
                g.Clear(Style.Page);
                g.DrawLine(pFuture,margin,y,margin+width,y);
                return;
            }
            EnsureWaveCache(Width, Height, s);
            float playhead=margin+(float)(Seconds/duration)*width;
            int splitX=Math.Max(0,Math.Min(Width,(int)Math.Round(playhead)));
            g.CompositingMode=CompositingMode.SourceCopy;
            if(splitX>0) g.DrawImage(wavePast,new Rectangle(0,0,splitX,Height),new Rectangle(0,0,splitX,Height),GraphicsUnit.Pixel);
            if(splitX<Width) g.DrawImage(waveFuture,new Rectangle(splitX,0,Width-splitX,Height),new Rectangle(splitX,0,Width-splitX,Height),GraphicsUnit.Pixel);
            g.CompositingMode=CompositingMode.SourceOver;
            if(LoopStart.HasValue)
            {
                float ax = margin + (float)(LoopStart.Value/duration)*width;
                if(LoopEnd.HasValue && LoopEnd.Value>LoopStart.Value)
                {
                    float bx = margin + (float)(LoopEnd.Value/duration)*width;
                    g.FillRectangle(bLoopFill, ax, 2*s, bx-ax, Height-4*s);
                    g.DrawLine(pLoop, bx, 2*s, bx, Height-2*s);
                }
                g.DrawLine(pLoop, ax, 2*s, ax, Height-2*s);
            }
            g.SmoothingMode=SmoothingMode.AntiAlias;
            g.FillEllipse(bDot,playhead-4.5f*s,y-4.5f*s,9*s,9*s);
            if(Focused && ShowFocusCues) ControlPaint.DrawFocusRectangle(g,ClientRectangle,Style.Ink,BackColor);
        }
        protected override void Dispose(bool disposing)
        {
            if(disposing)
            {
                InvalidateWave();
                if (pPast != null) pPast.Dispose();
                if (pFuture != null) pFuture.Dispose();
                if (pLoop != null) pLoop.Dispose();
                bDot.Dispose(); bLoopFill.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
