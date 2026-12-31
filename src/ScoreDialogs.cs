using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace VocalTrace
{
    internal sealed class MidiTrackDialog : Form
    {
        readonly ComboBox melodyBox = new ComboBox();
        readonly ComboBox chordBox = new ComboBox();
        readonly CheckBox alignCheck = new CheckBox();
        readonly List<int> trackIndices = new List<int>();

        public int SelectedMelodyTrack { get { return SelectedIndexToTrack(melodyBox.SelectedIndex); } }
        public int SelectedChordTrack { get { return SelectedIndexToTrack(chordBox.SelectedIndex); } }
        public bool AutoAlign { get { return alignCheck.Checked; } }

        public MidiTrackDialog(string fileName, List<MidiTrackInfo> tracks, int suggestedMelody, int suggestedChord)
        {
            Text = "选择 MIDI 对照轨道";
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false; MinimizeBox = false;
            StartPosition = FormStartPosition.CenterParent;
            BackColor = Style.Page; ForeColor = Style.Ink;
            Font = Style.Typeface(9.5f, false);
            ClientSize = new Size(560, 355);

            var header = new Label {
                Text = "文件：" + fileName,
                Font = Style.Typeface(10.5f, true),
                ForeColor = Style.Gold,
                Bounds = new Rectangle(18, 14, 524, 24),
                AutoEllipsis = true
            };
            Controls.Add(header);

            var listLbl = new Label {
                Text = "检测到的音符轨道（已按音域与复音比例自动推荐）：",
                ForeColor = Style.Muted,
                Bounds = new Rectangle(18, 42, 524, 20)
            };
            Controls.Add(listLbl);

            var list = new ListBox {
                BackColor = Style.Surface, ForeColor = Style.Ink,
                BorderStyle = BorderStyle.FixedSingle,
                Bounds = new Rectangle(18, 66, 524, 126),
                Font = new Font("Microsoft YaHei UI", 9f)
            };
            Controls.Add(list);

            melodyBox.DropDownStyle = ComboBoxStyle.DropDownList;
            melodyBox.BackColor = Style.Surface; melodyBox.ForeColor = Style.Ink;
            melodyBox.Bounds = new Rectangle(138, 206, 404, 26);

            chordBox.DropDownStyle = ComboBoxStyle.DropDownList;
            chordBox.BackColor = Style.Surface; chordBox.ForeColor = Style.Ink;
            chordBox.Bounds = new Rectangle(138, 242, 404, 26);

            melodyBox.Items.Add("（不导入人声旋律轨）");
            chordBox.Items.Add("（不导入吉他和弦轨）");
            trackIndices.Add(-1);

            int melSel = 0, chSel = 0;
            for (int i = 0; i < tracks.Count; i++)
            {
                MidiTrackInfo info = tracks[i];
                list.Items.Add(info.DisplayText);
                melodyBox.Items.Add(info.DisplayText);
                chordBox.Items.Add(info.DisplayText);
                trackIndices.Add(info.TrackIndex);
                if (info.TrackIndex == suggestedMelody) melSel = i + 1;
                if (info.TrackIndex == suggestedChord) chSel = i + 1;
            }
            melodyBox.SelectedIndex = melSel;
            chordBox.SelectedIndex = chSel;

            Controls.Add(new Label { Text = "人声旋律对照轨：", ForeColor = Style.Ink, Bounds = new Rectangle(18, 209, 118, 22) });
            Controls.Add(melodyBox);
            Controls.Add(new Label { Text = "吉他和弦对照轨：", ForeColor = Style.Ink, Bounds = new Rectangle(18, 245, 118, 22) });
            Controls.Add(chordBox);

            alignCheck.Text = "导入后自动搜索并对齐全局时间偏移（推荐，应对前奏静音差异）";
            alignCheck.Checked = true;
            alignCheck.ForeColor = Style.Mint;
            alignCheck.Bounds = new Rectangle(18, 278, 524, 22);
            Controls.Add(alignCheck);

            var ok = new ActionButton { Text = "导入对照谱", Accent = true, Bounds = new Rectangle(332, 310, 112, 32) };
            ok.Click += delegate {
                if (SelectedMelodyTrack < 0 && SelectedChordTrack < 0)
                {
                    MessageBox.Show(this, "请至少选择一条旋律轨或和弦轨。", "未选择轨道", MessageBoxButtons.OK, MessageBoxIcon.Information);
                    return;
                }
                DialogResult = DialogResult.OK;
                Close();
            };
            var cancel = new ActionButton { Text = "取消", Bounds = new Rectangle(454, 310, 88, 32) };
            cancel.Click += delegate { DialogResult = DialogResult.Cancel; Close(); };
            Controls.Add(ok); Controls.Add(cancel);
            AcceptButton = ok; CancelButton = cancel;
        }

        int SelectedIndexToTrack(int idx)
        {
            if (idx < 0 || idx >= trackIndices.Count) return -1;
            return trackIndices[idx];
        }
    }

    internal sealed class PasteChordsDialog : Form
    {
        readonly TextBox editor = new TextBox();
        public string PastedText { get { return editor.Text; } }

        public PasteChordsDialog(bool hasLyrics, int lyricCount)
        {
            Text = "粘贴文本和弦谱 / ChordPro";
            FormBorderStyle = FormBorderStyle.Sizable;
            MinimumSize = new Size(520, 380);
            StartPosition = FormStartPosition.CenterParent;
            BackColor = Style.Page; ForeColor = Style.Ink;
            Font = Style.Typeface(9.5f, false);
            ClientSize = new Size(600, 440);

            string lrcHint = hasLyrics
                ? String.Format("已检测到当前歌曲加载了 {0} 句 LRC 歌词：带歌词的和弦谱将自动按歌词匹配时间戳！", lyricCount)
                : "提示：若先导入同名 .lrc 歌词，粘贴 U-FRET / Ultimate Guitar / 有谱么 的带歌词和弦谱时可自动对齐时间；未载入歌词时将按全曲均分时间。";

            var banner = new Label {
                Text = lrcHint,
                ForeColor = hasLyrics ? Style.Mint : Style.Gold,
                Bounds = new Rectangle(16, 12, 568, 36),
                Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right
            };
            Controls.Add(banner);

            var formats = new Label {
                Text = "支持粘贴：① [Am]歌词[F]歌词 (ChordPro)   ② 两行和弦谱 (和弦行+歌词行)   ③ .lab 时间轴 (开始秒 结束秒 和弦)",
                ForeColor = Style.Muted,
                Bounds = new Rectangle(16, 50, 568, 20),
                Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right
            };
            Controls.Add(formats);

            editor.Multiline = true;
            editor.AcceptsReturn = true;
            editor.AcceptsTab = true;
            editor.ScrollBars = ScrollBars.Both;
            editor.WordWrap = false;
            editor.BackColor = Style.Surface;
            editor.ForeColor = Style.Ink;
            editor.BorderStyle = BorderStyle.FixedSingle;
            editor.Font = new Font("Consolas", 10f);
            editor.Bounds = new Rectangle(16, 76, 568, 306);
            editor.Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right;
            Controls.Add(editor);

            var ok = new ActionButton {
                Text = "解析并叠加对照", Accent = true,
                Bounds = new Rectangle(356, 394, 132, 32),
                Anchor = AnchorStyles.Bottom | AnchorStyles.Right
            };
            ok.Click += delegate {
                if (string.IsNullOrWhiteSpace(editor.Text))
                {
                    MessageBox.Show(this, "请先粘贴和弦谱内容。", "内容为空", MessageBoxButtons.OK, MessageBoxIcon.Information);
                    return;
                }
                DialogResult = DialogResult.OK;
                Close();
            };
            var cancel = new ActionButton {
                Text = "取消",
                Bounds = new Rectangle(496, 394, 88, 32),
                Anchor = AnchorStyles.Bottom | AnchorStyles.Right
            };
            cancel.Click += delegate { DialogResult = DialogResult.Cancel; Close(); };
            Controls.Add(ok); Controls.Add(cancel);
            CancelButton = cancel;
        }
    }

    internal sealed class ChordEditDialog : Form
    {
        readonly ComboBox rootBox = new ComboBox();
        readonly ComboBox qualBox = new ComboBox();
        readonly Panel previewPanel = new Panel();
        readonly Label infoLabel = new Label();
        readonly int transpose, capo;

        static readonly string[] RootItems = {
            "N.C. (休止 / 无和弦)",
            "C", "C♯ / D♭", "D", "D♯ / E♭", "E", "F",
            "F♯ / G♭", "G", "G♯ / A♭", "A", "A♯ / B♭", "B"
        };
        static readonly string[] QualityItems = {
            "Major (大三和弦)",
            "m (小三和弦)",
            "7 (属七和弦)",
            "m7 (小七和弦)",
            "maj7 (大七和弦)",
            "sus4 (挂四和弦)"
        };

        public int SelectedRoot { get { return rootBox.SelectedIndex <= 0 ? -1 : rootBox.SelectedIndex - 1; } }
        public ChordQuality SelectedQuality { get { return (ChordQuality)Math.Max(0, qualBox.SelectedIndex); } }

        public ChordEditDialog(ChordSegment segment, int transpose, int capo, ChordSegment refSuggestion = null)
        {
            this.transpose = transpose;
            this.capo = capo;

            Text = "修改和弦段";
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false; MinimizeBox = false;
            StartPosition = FormStartPosition.CenterParent;
            BackColor = Style.Page; ForeColor = Style.Ink;
            Font = Style.Typeface(9.5f, false);
            ClientSize = new Size(416, 268);

            string rangeTxt = String.Format("时间段：{0} — {1}（{2:0.0} 秒）",
                Style.Time(segment.Start, true), Style.Time(segment.End, true), segment.End - segment.Start);
            Controls.Add(new Label { Text = rangeTxt, ForeColor = Style.Mint, Bounds = new Rectangle(16, 14, 384, 22) });

            Controls.Add(new Label { Text = "原曲根音：", ForeColor = Style.Muted, Bounds = new Rectangle(16, 48, 76, 22) });
            rootBox.DropDownStyle = ComboBoxStyle.DropDownList;
            rootBox.BackColor = Style.Surface; rootBox.ForeColor = Style.Ink;
            rootBox.Bounds = new Rectangle(94, 44, 152, 26);
            rootBox.Items.AddRange(RootItems);
            rootBox.SelectedIndex = segment.IsRest ? 0 : (segment.Root + 1);
            rootBox.SelectedIndexChanged += delegate { UpdatePreview(); };
            Controls.Add(rootBox);

            Controls.Add(new Label { Text = "和弦类型：", ForeColor = Style.Muted, Bounds = new Rectangle(16, 84, 76, 22) });
            qualBox.DropDownStyle = ComboBoxStyle.DropDownList;
            qualBox.BackColor = Style.Surface; qualBox.ForeColor = Style.Ink;
            qualBox.Bounds = new Rectangle(94, 80, 152, 26);
            qualBox.Items.AddRange(QualityItems);
            qualBox.SelectedIndex = (int)segment.Quality;
            qualBox.SelectedIndexChanged += delegate { UpdatePreview(); };
            Controls.Add(qualBox);

            if (refSuggestion != null && !refSuggestion.IsRest)
            {
                string refLbl = "采用对照谱：" + ChordMap.FormatChord(refSuggestion.Root, refSuggestion.Quality, transpose, capo);
                var adoptBtn = new ActionButton { Text = refLbl, Bounds = new Rectangle(16, 118, 230, 30) };
                adoptBtn.Click += delegate {
                    rootBox.SelectedIndex = refSuggestion.Root + 1;
                    qualBox.SelectedIndex = (int)refSuggestion.Quality;
                    UpdatePreview();
                };
                Controls.Add(adoptBtn);
            }

            infoLabel.ForeColor = Style.Gold;
            infoLabel.Bounds = new Rectangle(16, 156, 232, 48);
            Controls.Add(infoLabel);

            previewPanel.BackColor = Style.Surface;
            previewPanel.Bounds = new Rectangle(262, 44, 136, 160);
            previewPanel.Paint += PaintFretPreview;
            Controls.Add(previewPanel);

            var ok = new ActionButton { Text = "保存修改", Accent = true, Bounds = new Rectangle(208, 220, 96, 32) };
            ok.Click += delegate { DialogResult = DialogResult.OK; Close(); };
            var cancel = new ActionButton { Text = "取消", Bounds = new Rectangle(312, 220, 86, 32) };
            cancel.Click += delegate { DialogResult = DialogResult.Cancel; Close(); };
            Controls.Add(ok); Controls.Add(cancel);
            AcceptButton = ok; CancelButton = cancel;

            UpdatePreview();
        }

        void UpdatePreview()
        {
            int r = SelectedRoot;
            qualBox.Enabled = r >= 0;
            if (r < 0)
            {
                infoLabel.Text = "将此段标记为休止 (N.C.)。";
            }
            else
            {
                string orig = ChordMap.FormatChord(r, SelectedQuality, 0, 0);
                string disp = ChordMap.FormatChord(r, SelectedQuality, transpose, capo);
                if (transpose == 0 && capo == 0)
                    infoLabel.Text = "和弦：" + orig;
                else
                    infoLabel.Text = String.Format("原曲和弦：{0}\n当前变调/Capo 指法：{1}", orig, disp);
            }
            previewPanel.Invalidate();
        }

        void PaintFretPreview(object sender, PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Style.Surface);
            using (var border = new Pen(Style.Border))
                g.DrawRectangle(border, 0, 0, previewPanel.Width - 1, previewPanel.Height - 1);

            int r = SelectedRoot;
            if (r < 0)
            {
                Style.Text(g, "N.C.", 20f, true, Style.Muted, 44f, 64f);
                return;
            }

            int played = ((((r + transpose - capo) % 12) + 12) % 12);
            string title = ChordMap.FormatChord(r, SelectedQuality, transpose, capo);
            GuitarVoicing v = GuitarChordLibrary.GetVoicing(played, SelectedQuality);
            Style.Text(g, title, 16f, true, Style.Gold, 12f, 8f);
            if (capo > 0) Style.Text(g, "Capo " + capo, 10f, true, Style.Mint, 80f, 12f);

            float gx = 24f, gy = 48f, gw = 88f, gh = 92f;
            float strStep = gw / 5f, fretStep = gh / 4f;
            if (v.BaseFret > 1) Style.Text(g, v.BaseFret + "fr", 9.5f, true, Style.Muted, 3f, gy + 2f);

            using (var nut = new Pen(Style.Ink, v.BaseFret == 1 ? 2.5f : 1.1f))
            using (var fret = new Pen(Color.FromArgb(64, 90, 108), 1f))
            {
                g.DrawLine(nut, gx, gy, gx + gw, gy);
                for (int f = 1; f <= 4; f++) g.DrawLine(fret, gx, gy + f * fretStep, gx + gw, gy + f * fretStep);
                for (int s = 0; s < 6; s++)
                {
                    float sx = gx + s * strStep;
                    using (var sp = new Pen(Style.Muted, 1.5f - s * 0.12f)) g.DrawLine(sp, sx, gy, sx, gy + gh);
                }
            }
            using (var oPen = new Pen(Style.Mint, 1.4f))
            using (var xPen = new Pen(Style.Coral, 1.4f))
            {
                float iy = gy - 10f;
                for (int s = 0; s < 6; s++)
                {
                    float sx = gx + s * strStep;
                    if (v.Frets[s] == 0) g.DrawEllipse(oPen, sx - 3f, iy - 3f, 6f, 6f);
                    else if (v.Frets[s] < 0)
                    {
                        g.DrawLine(xPen, sx - 2.8f, iy - 2.8f, sx + 2.8f, iy + 2.8f);
                        g.DrawLine(xPen, sx + 2.8f, iy - 2.8f, sx - 2.8f, iy + 2.8f);
                    }
                }
            }
            using (var dotB = new SolidBrush(Style.Gold))
            using (var dotP = new Pen(Style.Page, 1f))
            {
                if (v.BarreFret > 0)
                {
                    int rel = v.BarreFret - v.BaseFret + 1;
                    if (rel >= 1 && rel <= 4)
                    {
                        float by = gy + (rel - 0.5f) * fretStep;
                        float bx1 = gx + v.BarreFromString * strStep - 4f;
                        float bx2 = gx + v.BarreToString * strStep + 4f;
                        using (var bp = Style.Round(new RectangleF(bx1, by - 4f, bx2 - bx1, 8f), 4f)) g.FillPath(dotB, bp);
                    }
                }
                for (int s = 0; s < 6; s++)
                {
                    int f = v.Frets[s];
                    if (f <= 0) continue;
                    if (v.BarreFret > 0 && f == v.BarreFret && s >= v.BarreFromString && s <= v.BarreToString) continue;
                    int rel = f - v.BaseFret + 1;
                    if (rel < 1 || rel > 4) continue;
                    float sx = gx + s * strStep, sy = gy + (rel - 0.5f) * fretStep;
                    g.FillEllipse(dotB, sx - 4.8f, sy - 4.8f, 9.6f, 9.6f);
                    g.DrawEllipse(dotP, sx - 4.8f, sy - 4.8f, 9.6f, 9.6f);
                }
            }
        }
    }

    internal sealed class PasteLyricsDialog : Form
    {
        readonly TextBox editor = new TextBox();
        readonly CheckBox neuralCheck = new CheckBox();
        public string PastedText { get { return editor.Text; } }
        public bool UseNeuralAlignment { get { return neuralCheck.Checked; } }

        public PasteLyricsDialog(bool neuralAvailable)
        {
            Text = "粘贴歌词并匹配发音位置与音高";
            FormBorderStyle = FormBorderStyle.Sizable;
            MinimumSize = new Size(520, 380);
            StartPosition = FormStartPosition.CenterParent;
            BackColor = Style.Page; ForeColor = Style.Ink;
            Font = Style.Typeface(9.5f, false);
            ClientSize = new Size(600, 445);

            var hint = new Label {
                Text = "支持粘贴：① 普通行级 LRC   ② 逐字增强 LRC (<mm:ss.xx>)   ③ 纯文本歌词或 ChordPro（无需时间戳，AI 自动对齐人声）\n日文汉字可写 突然(とつぜん) 形式标注假名拍数，对齐更精准。",
                ForeColor = Style.Mint,
                Bounds = new Rectangle(16, 12, 568, 42),
                Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right
            };
            Controls.Add(hint);

            editor.Multiline = true;
            editor.AcceptsReturn = true;
            editor.ScrollBars = ScrollBars.Both;
            editor.BackColor = Style.Surface;
            editor.ForeColor = Style.Ink;
            editor.BorderStyle = BorderStyle.FixedSingle;
            editor.Font = new Font("Microsoft YaHei UI", 10f);
            editor.Bounds = new Rectangle(16, 62, 568, 296);
            editor.Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right;
            Controls.Add(editor);

            neuralCheck.Text = neuralAvailable
                ? "立即运行 SenseVoice 本地 AI 语音精准逐字对齐（推荐，支持中/日/英/粤语）"
                : "未检测到 SenseVoice 模型，将使用快速声学音符对齐";
            neuralCheck.Checked = neuralAvailable;
            neuralCheck.Enabled = neuralAvailable;
            neuralCheck.ForeColor = neuralAvailable ? Style.Gold : Style.Muted;
            neuralCheck.Bounds = new Rectangle(16, 366, 568, 22);
            neuralCheck.Anchor = AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right;
            Controls.Add(neuralCheck);

            var ok = new ActionButton {
                Text = "加载并匹配音高", Accent = true,
                Bounds = new Rectangle(356, 398, 132, 32),
                Anchor = AnchorStyles.Bottom | AnchorStyles.Right
            };
            ok.Click += delegate {
                if (string.IsNullOrWhiteSpace(editor.Text))
                {
                    MessageBox.Show(this, "请先粘贴歌词文本。", "内容为空", MessageBoxButtons.OK, MessageBoxIcon.Information);
                    return;
                }
                DialogResult = DialogResult.OK;
                Close();
            };
            var cancel = new ActionButton {
                Text = "取消",
                Bounds = new Rectangle(496, 398, 88, 32),
                Anchor = AnchorStyles.Bottom | AnchorStyles.Right
            };
            cancel.Click += delegate { DialogResult = DialogResult.Cancel; Close(); };
            Controls.Add(ok); Controls.Add(cancel);
            CancelButton = cancel;
        }
    }

    internal sealed class SyllableEditDialog : Form
    {
        readonly TextBox textBox = new TextBox();
        readonly NumericUpDown startBox = new NumericUpDown();
        readonly NumericUpDown endBox = new NumericUpDown();

        public string EditedText { get { return textBox.Text.Trim(); } }
        public double EditedStart { get { return (double)startBox.Value; } }
        public double EditedEnd { get { return (double)endBox.Value; } }

        public SyllableEditDialog(LyricSyllable sy, double songDuration, int transpose)
        {
            Text = "微调歌词音节时间与文字";
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false; MinimizeBox = false;
            StartPosition = FormStartPosition.CenterParent;
            BackColor = Style.Page; ForeColor = Style.Ink;
            Font = Style.Typeface(9.5f, false);
            ClientSize = new Size(370, 215);

            string pitchStr = float.IsNaN(sy.PitchMidi)
                ? "未检测到稳定音高"
                : String.Format("{0} ({1:0.0} Hz)", PitchMap.Name((int)Math.Round(sy.PitchMidi) + transpose), PitchMap.Hz(sy.PitchMidi + transpose));
            Controls.Add(new Label { Text = "绑定音高：" + pitchStr, ForeColor = Style.Gold, Bounds = new Rectangle(16, 14, 338, 22) });

            Controls.Add(new Label { Text = "音节文字：", ForeColor = Style.Muted, Bounds = new Rectangle(16, 48, 80, 22) });
            textBox.BackColor = Style.Surface; textBox.ForeColor = Style.Ink;
            textBox.Bounds = new Rectangle(98, 45, 250, 25);
            textBox.Text = sy.Text;
            Controls.Add(textBox);

            Controls.Add(new Label { Text = "起始时间(秒)：", ForeColor = Style.Muted, Bounds = new Rectangle(16, 86, 86, 22) });
            startBox.DecimalPlaces = 2; startBox.Increment = 0.02M;
            startBox.Minimum = 0M; startBox.Maximum = (decimal)Math.Max(1.0, songDuration);
            startBox.Value = (decimal)Math.Max(0, Math.Min(songDuration, sy.Start));
            startBox.BackColor = Style.Surface; startBox.ForeColor = Style.Ink;
            startBox.Bounds = new Rectangle(106, 83, 100, 25);
            Controls.Add(startBox);

            Controls.Add(new Label { Text = "结束时间(秒)：", ForeColor = Style.Muted, Bounds = new Rectangle(16, 122, 86, 22) });
            endBox.DecimalPlaces = 2; endBox.Increment = 0.02M;
            endBox.Minimum = 0.05M; endBox.Maximum = (decimal)Math.Max(1.0, songDuration);
            endBox.Value = (decimal)Math.Max(0.05, Math.Min(songDuration, sy.End));
            endBox.BackColor = Style.Surface; endBox.ForeColor = Style.Ink;
            endBox.Bounds = new Rectangle(106, 119, 100, 25);
            Controls.Add(endBox);

            var ok = new ActionButton { Text = "保存", Accent = true, Bounds = new Rectangle(168, 166, 86, 32) };
            ok.Click += delegate {
                if (endBox.Value <= startBox.Value)
                    endBox.Value = Math.Min(endBox.Maximum, startBox.Value + 0.05M);
                DialogResult = DialogResult.OK;
                Close();
            };
            var cancel = new ActionButton { Text = "取消", Bounds = new Rectangle(262, 166, 86, 32) };
            cancel.Click += delegate { DialogResult = DialogResult.Cancel; Close(); };
            Controls.Add(ok); Controls.Add(cancel);
            AcceptButton = ok; CancelButton = cancel;
        }
    }
}
