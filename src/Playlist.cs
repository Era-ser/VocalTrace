using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Text;
using System.Windows.Forms;

namespace VocalTrace
{
    internal enum PlaylistItemState
    {
        Queued,
        Analyzing,
        Ready,
        Failed
    }

    internal enum PlayOrderMode
    {
        Sequential,
        LoopList,
        LoopSingle
    }

    internal sealed class PlaylistItem
    {
        public readonly string FilePath;
        public readonly string Name;
        public readonly bool Separate;
        public PlaylistItemState State;
        public int Progress;
        public string StatusDetail;
        public string MetaInfo; // e.g. "Fm 调 · 03:42"
        public string ErrorMessage;

        public PlaylistItem(string filePath, bool separate)
        {
            FilePath = filePath;
            Name = Path.GetFileNameWithoutExtension(filePath);
            Separate = separate;
            State = PlaylistItemState.Queued;
            StatusDetail = "等待分析";
        }
    }

    internal static class PlaylistStore
    {
        static string StorePath
        {
            get {
                string parent = Path.GetDirectoryName(Analysis.CacheRoot);
                if (string.IsNullOrEmpty(parent)) parent = Path.GetTempPath();
                return Path.Combine(parent, "playlist.txt");
            }
        }

        public static List<PlaylistItem> Load()
        {
            var list = new List<PlaylistItem>();
            try {
                string path = StorePath;
                if (!File.Exists(path)) return list;
                foreach (string line in File.ReadAllLines(path, Encoding.UTF8))
                {
                    if (string.IsNullOrWhiteSpace(line)) continue;
                    int sep = line.IndexOf('|');
                    if (sep <= 0 || sep >= line.Length - 1) continue;
                    bool separate = line.Substring(0, sep) == "1";
                    string file = line.Substring(sep + 1).Trim();
                    if (File.Exists(file))
                        list.Add(new PlaylistItem(file, separate));
                }
            }
            catch { }
            return list;
        }

        public static void Save(IList<PlaylistItem> items)
        {
            try {
                string path = StorePath;
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                var sb = new StringBuilder();
                foreach (var it in items)
                    sb.Append(it.Separate ? "1|" : "0|").AppendLine(it.FilePath);
                File.WriteAllText(path, sb.ToString(), Encoding.UTF8);
            }
            catch { }
        }
    }

    internal sealed class PlaylistPanel : Control
    {
        public readonly List<PlaylistItem> Items = new List<PlaylistItem>();
        public int ActiveIndex = -1;
        public PlayOrderMode OrderMode = PlayOrderMode.Sequential;
        public string CacheLabel = "缓存: 计算中…";

        public event Action<int> ItemActivated;
        public event Action<int> ItemRemoved;
        public event Action AddRequested;
        public event Action ClearRequested;
        public event Action PrevRequested;
        public event Action NextRequested;
        public event Action OrderModeToggled;
        public event Action OpenCacheRequested;
        public event Action ClearCacheRequested;

        int scrollY;
        int hoverIndex = -1;
        bool hoverRemove;
        int hoverButton = -1; // 0=add,1=clear,2=prev,3=next,4=mode,5=openCache,6=clearCache

        RectangleF[] btnRects = new RectangleF[7];
        RectangleF listArea;

        readonly Font fTitle = new Font("Microsoft YaHei UI", 13.5f, FontStyle.Bold, GraphicsUnit.Pixel);
        readonly Font fBtn = new Font("Microsoft YaHei UI", 11f, FontStyle.Bold, GraphicsUnit.Pixel);
        readonly Font fName = new Font("Microsoft YaHei UI", 12f, FontStyle.Bold, GraphicsUnit.Pixel);
        readonly Font fSub = new Font("Microsoft YaHei UI", 10.5f, FontStyle.Regular, GraphicsUnit.Pixel);
        readonly Font fIdx = new Font("Consolas", 10.5f, FontStyle.Bold, GraphicsUnit.Pixel);

        readonly SolidBrush bInk = new SolidBrush(Style.Ink);
        readonly SolidBrush bMuted = new SolidBrush(Style.Muted);
        readonly SolidBrush bGold = new SolidBrush(Style.Gold);
        readonly SolidBrush bMint = new SolidBrush(Style.Mint);
        readonly SolidBrush bCoral = new SolidBrush(Style.Coral);
        readonly SolidBrush bSurface = new SolidBrush(Style.Surface);
        readonly SolidBrush bHover = new SolidBrush(Color.FromArgb(35, 56, 74));
        readonly SolidBrush bActive = new SolidBrush(Color.FromArgb(40, 74, 78));
        readonly Pen pBorder = new Pen(Style.Border);
        readonly Pen pMint = new Pen(Style.Mint);
        readonly StringFormat sfEllipsis = new StringFormat { Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap };
        readonly StringFormat sfCenter = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap };

        const float RowHeight = 46f;

        public PlaylistPanel()
        {
            SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
            BackColor = Style.Page;
            Cursor = Cursors.Default;
        }

        float ScaleDpi()
        {
            using (var g = CreateGraphics()) return g.DpiX / 96f;
        }

        int MaxScroll(float logicalH)
        {
            float contentH = Items.Count * RowHeight;
            float visibleH = Math.Max(1f, logicalH - 134f);
            return Math.Max(0, (int)Math.Ceiling(contentH - visibleH));
        }

        public void EnsureVisible(int index)
        {
            if (index < 0 || index >= Items.Count || Height <= 0) return;
            float s = ScaleDpi();
            float h = Height / s;
            float visibleH = Math.Max(40f, h - 134f);
            float top = index * RowHeight;
            float bot = top + RowHeight;
            if (top < scrollY) scrollY = (int)top;
            else if (bot > scrollY + visibleH) scrollY = (int)(bot - visibleH);
            scrollY = Math.Max(0, Math.Min(MaxScroll(h), scrollY));
            Invalidate();
        }

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            base.OnMouseWheel(e);
            float h = Height / ScaleDpi();
            scrollY = Math.Max(0, Math.Min(MaxScroll(h), scrollY - e.Delta / 3));
            Invalidate();
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            hoverIndex = -1; hoverRemove = false; hoverButton = -1;
            Cursor = Cursors.Default;
            Invalidate();
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            float s = ScaleDpi();
            float x = e.X / s, y = e.Y / s;

            int hb = -1;
            for (int i = 0; i < btnRects.Length; i++)
                if (btnRects[i].Contains(x, y)) { hb = i; break; }

            int hi = -1; bool hr = false;
            if (hb < 0 && listArea.Contains(x, y))
            {
                int idx = (int)Math.Floor((y - listArea.Top + scrollY) / RowHeight);
                if (idx >= 0 && idx < Items.Count)
                {
                    hi = idx;
                    hr = x >= listArea.Right - 26f;
                }
            }

            if (hb != hoverButton || hi != hoverIndex || hr != hoverRemove)
            {
                hoverButton = hb; hoverIndex = hi; hoverRemove = hr;
                Cursor = (hb >= 0 || hi >= 0) ? Cursors.Hand : Cursors.Default;
                Invalidate();
            }
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button != MouseButtons.Left) return;
            Focus();
            float s = ScaleDpi();
            float x = e.X / s, y = e.Y / s;

            for (int i = 0; i < btnRects.Length; i++)
            {
                if (!btnRects[i].Contains(x, y)) continue;
                switch (i)
                {
                    case 0: if (AddRequested != null) AddRequested(); return;
                    case 1: if (ClearRequested != null) ClearRequested(); return;
                    case 2: if (PrevRequested != null) PrevRequested(); return;
                    case 3: if (NextRequested != null) NextRequested(); return;
                    case 4: if (OrderModeToggled != null) OrderModeToggled(); return;
                    case 5: if (OpenCacheRequested != null) OpenCacheRequested(); return;
                    case 6: if (ClearCacheRequested != null) ClearCacheRequested(); return;
                }
            }

            if (listArea.Contains(x, y))
            {
                int idx = (int)Math.Floor((y - listArea.Top + scrollY) / RowHeight);
                if (idx >= 0 && idx < Items.Count)
                {
                    if (x >= listArea.Right - 26f)
                    {
                        if (ItemRemoved != null) ItemRemoved(idx);
                    }
                    else
                    {
                        if (ItemActivated != null) ItemActivated(idx);
                    }
                }
            }
        }

        string OrderLabel()
        {
            switch (OrderMode)
            {
                case PlayOrderMode.LoopList: return "列表循环";
                case PlayOrderMode.LoopSingle: return "单曲循环";
                default: return "顺序播放";
            }
        }

        void DrawMiniButton(Graphics g, int id, RectangleF r, string text, bool highlight = false)
        {
            btnRects[id] = r;
            bool hov = hoverButton == id;
            Color fill = highlight ? Color.FromArgb(43, 79, 79) : Style.Surface;
            if (hov) fill = ControlPaint.Light(fill, 0.14f);
            using (var path = Style.Round(r, 5f))
            using (var br = new SolidBrush(fill))
            using (var pen = new Pen(highlight ? Style.Mint : Style.Border))
            {
                g.FillPath(br, path);
                g.DrawPath(pen, path);
            }
            g.DrawString(text, fBtn, highlight ? bMint : bInk, r, sfCenter);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            float scale = g.DpiX / 96f;
            float w = Width / scale, h = Height / scale;
            if (w < 120 || h < 160) return;

            g.ScaleTransform(scale, scale);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Style.Page);

            RectangleF box = new RectangleF(0.6f, 0.6f, w - 1.2f, h - 1.2f);
            using (var path = Style.Round(box, 11f))
            using (var bg = new LinearGradientBrush(box, Color.FromArgb(22, 41, 57), Color.FromArgb(18, 31, 44), 90))
            {
                g.FillPath(bg, path);
                g.DrawPath(pBorder, path);
            }

            // Header
            g.DrawString(String.Format("播放列表 ({0})", Items.Count), fTitle, bInk, 12f, 12f, StringFormat.GenericTypographic);
            DrawMiniButton(g, 0, new RectangleF(w - 102f, 9f, 44f, 24f), "+添加", true);
            DrawMiniButton(g, 1, new RectangleF(w - 53f, 9f, 42f, 24f), "清空");

            g.DrawLine(pBorder, 10f, 41f, w - 10f, 41f);

            // Scrollable song list
            float footerTop = h - 84f;
            listArea = new RectangleF(6f, 45f, w - 12f, Math.Max(40f, footerTop - 49f));
            scrollY = Math.Max(0, Math.Min(MaxScroll(h), scrollY));

            GraphicsState st = g.Save();
            g.SetClip(listArea);
            if (Items.Count == 0)
            {
                g.DrawString("可一次拖入多首歌曲\n支持边听边后台预分析", fSub, bMuted, listArea, sfCenter);
            }
            else
            {
                int first = Math.Max(0, (int)Math.Floor(scrollY / RowHeight));
                int last = Math.Min(Items.Count - 1, (int)Math.Ceiling((scrollY + listArea.Height) / RowHeight));
                for (int i = first; i <= last; i++)
                {
                    PlaylistItem it = Items[i];
                    float ry = listArea.Top + i * RowHeight - scrollY;
                    RectangleF row = new RectangleF(listArea.Left + 2f, ry + 2f, listArea.Width - 6f, RowHeight - 4f);
                    bool active = i == ActiveIndex;
                    bool hov = i == hoverIndex;

                    if (active || hov)
                    {
                        using (var rp = Style.Round(row, 6f))
                        {
                            g.FillPath(active ? bActive : bHover, rp);
                            if (active) g.DrawPath(pMint, rp);
                        }
                    }

                    // Index or playing marker
                    string idxStr = active ? "▶" : (i + 1).ToString("00");
                    g.DrawString(idxStr, fIdx, active ? bGold : bMuted, row.X + 6f, row.Y + 6f, StringFormat.GenericTypographic);

                    // Song title
                    RectangleF nameRect = new RectangleF(row.X + 28f, row.Y + 4f, row.Width - 52f, 18f);
                    g.DrawString(it.Name, fName, active ? bGold : bInk, nameRect, sfEllipsis);

                    // Status / metadata line
                    string sub;
                    Brush subBr;
                    switch (it.State)
                    {
                        case PlaylistItemState.Ready:
                            sub = string.IsNullOrEmpty(it.MetaInfo) ? "就绪 · 秒开" : it.MetaInfo;
                            subBr = bMint;
                            break;
                        case PlaylistItemState.Analyzing:
                            sub = String.Format("后台分析中 {0}%", it.Progress);
                            subBr = bGold;
                            break;
                        case PlaylistItemState.Failed:
                            sub = "分析失败（点击重试）";
                            subBr = bCoral;
                            break;
                        default:
                            sub = it.Separate ? "排队等待后台分析" : "干声 · 等待分析";
                            subBr = bMuted;
                            break;
                    }
                    RectangleF subRect = new RectangleF(row.X + 28f, row.Y + 23f, row.Width - 52f, 16f);
                    g.DrawString(sub, fSub, subBr, subRect, sfEllipsis);

                    // Mini progress underline when analyzing
                    if (it.State == PlaylistItemState.Analyzing && it.Progress > 0)
                    {
                        float pw = (row.Width - 36f) * Math.Min(100, it.Progress) / 100f;
                        using (var progPen = new Pen(Style.Gold, 1.8f))
                            g.DrawLine(progPen, row.X + 28f, row.Bottom - 2.5f, row.X + 28f + pw, row.Bottom - 2.5f);
                    }

                    // Hover remove button '×'
                    if (hov || active)
                    {
                        RectangleF remRect = new RectangleF(row.Right - 22f, row.Y + 10f, 18f, 18f);
                        g.DrawString("×", fTitle, (hov && hoverRemove) ? bCoral : bMuted, remRect, sfCenter);
                    }
                }

                // Slim scrollbar indicator
                int maxSc = MaxScroll(h);
                if (maxSc > 0)
                {
                    float barH = Math.Max(22f, listArea.Height * (listArea.Height / (Items.Count * RowHeight)));
                    float barY = listArea.Top + (scrollY / (float)maxSc) * (listArea.Height - barH);
                    using (var sbBrush = new SolidBrush(Color.FromArgb(110, Style.Muted)))
                        g.FillRectangle(sbBrush, listArea.Right - 3f, barY, 2.5f, barH);
                }
            }
            g.Restore(st);

            // Footer: playback controls + cache usage manager
            g.DrawLine(pBorder, 10f, footerTop, w - 10f, footerTop);
            float r1 = footerTop + 8f;
            DrawMiniButton(g, 2, new RectangleF(10f, r1, 52f, 26f), "上一首");
            DrawMiniButton(g, 3, new RectangleF(66f, r1, 52f, 26f), "下一首");
            DrawMiniButton(g, 4, new RectangleF(122f, r1, w - 132f, 26f), OrderLabel(), OrderMode != PlayOrderMode.Sequential);

            float r2 = footerTop + 42f;
            RectangleF cacheRect = new RectangleF(10f, r2 + 4f, w - 102f, 18f);
            g.DrawString(CacheLabel, fSub, bMuted, cacheRect, sfEllipsis);
            DrawMiniButton(g, 5, new RectangleF(w - 92f, r2, 38f, 24f), "打开");
            DrawMiniButton(g, 6, new RectangleF(w - 50f, r2, 40f, 24f), "清理");
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                fTitle.Dispose(); fBtn.Dispose(); fName.Dispose(); fSub.Dispose(); fIdx.Dispose();
                bInk.Dispose(); bMuted.Dispose(); bGold.Dispose(); bMint.Dispose(); bCoral.Dispose();
                bSurface.Dispose(); bHover.Dispose(); bActive.Dispose();
                pBorder.Dispose(); pMint.Dispose();
                sfEllipsis.Dispose(); sfCenter.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
