using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace ChromaForever
{
    static class Program
    {
        [DllImport("kernel32.dll")]
        private static extern bool AttachConsole(int dwProcessId);

        [STAThread]
        static void Main(string[] args)
        {
            if (args != null && args.Length >= 2 && args[0] == "--bench")
            {
                AttachConsole(-1);
                RunBenchmark(args[1], args.Length >= 3 ? args[2] : null);
                return;
            }

            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            var form = new MainForm();
            if (args != null && args.Length >= 1 && File.Exists(args[0]))
            {
                form.Shown += (s, e) => form.LoadFilePath(args[0]);
            }
            Application.Run(form);
        }

        static void RunBenchmark(string gifPath, string outGifPath)
        {
            byte[] raw = File.ReadAllBytes(gifPath);
            var cp = new ChromaParams
            {
                AutoEnabled = true,
                KeyR = 0,
                KeyG = 255,
                KeyB = 0,
                Intensity = 42,
                Smoothness = 18,
                Despill = 65,
                Choke = 0
            };

            var sw = Stopwatch.StartNew();
            var decoded = GifEngine.DecodeGif(raw);
            double tDecode = sw.Elapsed.TotalMilliseconds;
            Console.WriteLine(string.Format("EXE DECODE: {0:F1} ms | {1}x{2} | {3} frames", tDecode, decoded.Width, decoded.Height, decoded.Frames.Count));

            sw.Restart();
            double avgStep;
            var loops = GifEngine.DetectLoops(decoded, cp, null, out avgStep, true);
            double tLoop = sw.Elapsed.TotalMilliseconds;

            if (loops.Count > 0)
            {
                var best = loops[0];
                Console.WriteLine(string.Format("EXE DETECT LOOP: {0:F1} ms | Best (1x Cycle): Frames {1}-{2} ({3}f, {4}% match, err={5:F3}, avgStep={6:F3})",
                    tLoop, best.Start + 1, best.End + 1, best.Length, best.Confidence, best.SeamErr, avgStep));
                for (int i = 1; i < loops.Count; i++)
                {
                    var c = loops[i];
                    Console.WriteLine(string.Format("  Alt {0}: Frames {1}-{2} ({3}f, {4}% match, err={5:F3})",
                        i, c.Start + 1, c.End + 1, c.Length, c.Confidence, c.SeamErr));
                }

                var swCrop = Stopwatch.StartNew();
                var unionCrop = GifEngine.ComputeGifUnionBounds(decoded, best.Start, best.End, cp, null);
                double tCrop = swCrop.Elapsed.TotalMilliseconds;
                int savedPct = (int)Math.Round((1.0 - (double)(unionCrop.Width * unionCrop.Height) / (decoded.Width * decoded.Height)) * 100.0);
                Console.WriteLine(string.Format(
                    "REMOVE EXTRA SPACE: {0:F1} ms | {1}x{2} -> {3}x{4} (offset {5},{6}) | -{7}% empty canvas area",
                    tCrop, decoded.Width, decoded.Height, unionCrop.Width, unionCrop.Height, unionCrop.X, unionCrop.Y, savedPct));

                // Benchmark 100%, 75%, and 50% scale with Remove Extra Space ON + verify Estimated MB vs Actual MB!
                double[] scales = { 1.0, 0.75, 0.50 };
                foreach (double sc in scales)
                {
                    var encOpts = new GifEncodeOptions
                    {
                        MaxColors = 255,
                        Scale = sc,
                        FrameStep = 1,
                        LossyFuzz = 0,
                        Dither = false,
                        AlphaCutoff = 128,
                        TrimSpace = true,
                        CropRect = unionCrop
                    };

                    var swEst = Stopwatch.StartNew();
                    long estBytes = GifEngine.EstimateGifSizeBytes(decoded, best.Start, best.End, cp, null, encOpts);
                    double tEst = swEst.Elapsed.TotalMilliseconds;

                    sw.Restart();
                    byte[] outBytes = GifEngine.EncodeGifParallel(decoded, best.Start, best.End, cp, null, encOpts, null);
                    double tEncode = sw.Elapsed.TotalMilliseconds;

                    int ow = Math.Max(1, (int)Math.Round(unionCrop.Width * sc));
                    int oh = Math.Max(1, (int)Math.Round(unionCrop.Height * sc));
                    Console.WriteLine(string.Format(
                        "TRIMMED SCALE {0,3}% ({1}x{2}) | Est: {3:F2} MB ({4:F0} ms) vs Actual: {5:F2} MB | Encode ({6}f): {7:F1} ms ({8:F2} ms/f)",
                        (int)(sc * 100), ow, oh, estBytes / (1024.0 * 1024.0), tEst, outBytes.Length / (1024.0 * 1024.0),
                        best.Length, tEncode, tEncode / Math.Max(1, best.Length)));

                    if (sc == 1.0 && !string.IsNullOrEmpty(outGifPath))
                    {
                        File.WriteAllBytes(outGifPath, outBytes);
                        Console.WriteLine("Saved trimmed 1x-loop GIF to: " + outGifPath);
                    }
                }
            }
            else
            {
                Console.WriteLine(string.Format("EXE DETECT LOOP: {0:F1} ms | No loop found.", tLoop));
            }
        }
    }

    public class MainForm : Form
    {
        // Solarized Dark Palette matching NORTHSTAR Tools
        private static readonly Color BgPrimary = Color.FromArgb(0x00, 0x2B, 0x36);
        private static readonly Color BgSurface = Color.FromArgb(0x07, 0x36, 0x42);
        private static readonly Color BgInset = Color.FromArgb(0x00, 0x1F, 0x27);
        private static readonly Color BorderCol = Color.FromArgb(0x1B, 0x53, 0x61);
        private static readonly Color TextPrimary = Color.FromArgb(0xEE, 0xE8, 0xD5);
        private static readonly Color TextSecondary = Color.FromArgb(0x93, 0xA1, 0xA1);
        private static readonly Color Accent = Color.FromArgb(0x2A, 0xA1, 0x98);

        // Media state
        private bool isLoaded = false;
        private bool isGif = false;
        private string fileName = "chroma-forever";
        private long originalBytes = 0;
        private int imgW = 0, imgH = 0;
        private byte[] staticBgra = null;
        private DecodedGif decodedGif = null;
        private int gifIndex = 0;
        private int loopStart = 0, loopEnd = 0;
        private List<LoopCandidate> loopCandidates = new List<LoopCandidate>();
        private Timer gifTimer = new Timer();

        // Chroma & Manual state
        private ChromaParams cp = new ChromaParams
        {
            AutoEnabled = true,
            KeyR = 0, KeyG = 255, KeyB = 0,
            Intensity = 42, Smoothness = 18, Despill = 65, Choke = 0
        };
        private string activeTool = "auto"; // auto, eyedropper, wand, color, erase, restore
        private int manualTol = 32;
        private int brushSize = 24;
        private List<ManualOp> manualOps = new List<ManualOp>();
        private List<ManualOp> redoOps = new List<ManualOp>();
        private bool isDrawing = false;
        private ManualOp activeBrush = null;
        private bool compareHold = false;
        private string bgMode = "checker-dark";

        // Display buffers
        private byte[] processedBgra = null;
        private Bitmap displayBmp = null;

        // Export & Estimate state
        private int scalePercent = 100;
        private bool trimExtraSpace = false;
        private Rectangle trimCropRect = Rectangle.Empty;
        private Timer estimateTimer = new Timer { Interval = 180 };
        private int estimateVersion = 0;

        // UI Controls
        private Panel canvasPanel;
        private Label lblStatus;
        private Label lblMeta;
        private CheckBox chkAuto, chkSingleCycle, chkTrimSpace;
        private TrackBar trkIntensity, trkSmooth, trkDespill, trkChoke, trkManualTol, trkBrush, trkScale;
        private Label valIntensity, valSmooth, valDespill, valChoke, valManualTol, valBrush, valScale;
        private Label lblOutputDims, lblEstSize;
        private Panel gifBar;
        private Button btnPlay, btnDetectLoop, btnResetLoop, btnUndo, btnRedo, btnClearManual;
        private TrackBar trkScrubber;
        private NumericUpDown numStart, numEnd;
        private Label lblGifInfo, lblLoopStatus;
        private ComboBox cmbCandidates, cmbCompression, cmbBg;
        private Button btnExportMain, btnCopyPng;
        private ProgressBar progressBar;

        public MainForm()
        {
            Text = "Chroma Forever — Native Lossless Chroma Key & GIF Looper";
            Size = new Size(1160, 780);
            MinimumSize = new Size(920, 620);
            BackColor = BgPrimary;
            ForeColor = TextPrimary;
            Font = new Font("Segoe UI", 9f);
            AllowDrop = true;
            KeyPreview = true;

            BuildUI();

            DragEnter += (s, e) =>
            {
                if (e.Data.GetDataPresent(DataFormats.FileDrop)) e.Effect = DragDropEffects.Copy;
            };
            DragDrop += (s, e) =>
            {
                var files = (string[])e.Data.GetData(DataFormats.FileDrop);
                if (files != null && files.Length > 0) LoadFilePath(files[0]);
            };
            KeyDown += OnFormKeyDown;

            estimateTimer.Tick += async (s, e) =>
            {
                estimateTimer.Stop();
                await UpdateEstimatedSizeAsync();
            };

            gifTimer.Tick += (s, e) =>
            {
                if (!isGif || decodedGif == null) return;
                int next = gifIndex + 1;
                if (next > loopEnd || next < loopStart) next = loopStart;
                gifIndex = next;
                gifTimer.Interval = Math.Max(20, decodedGif.Frames[gifIndex].DelayMs);
                UpdateGifFrameUI();
                RenderFrame();
            };
        }

        private void BuildUI()
        {
            // Top Toolbar
            var topBar = new FlowLayoutPanel
            {
                Dock = DockStyle.Top,
                Height = 44,
                BackColor = BgSurface,
                Padding = new Padding(8, 7, 8, 6),
                WrapContents = false
            };

            var btnOpen = MakeBtn("Open Image / GIF", true);
            btnOpen.Click += (s, e) => OpenFileDialogAction();

            var btnPaste = MakeBtn("Paste (Ctrl+V)", false);
            btnPaste.Click += (s, e) => PasteFromClipboard();

            var btnCompare = MakeBtn("Hold: Compare", false);
            btnCompare.MouseDown += (s, e) => { compareHold = true; RenderFrame(); };
            btnCompare.MouseUp += (s, e) => { compareHold = false; RenderFrame(); };
            btnCompare.MouseLeave += (s, e) => { if (compareHold) { compareHold = false; RenderFrame(); } };

            var lblBg = new Label { Text = "BG:", AutoSize = true, ForeColor = TextSecondary, Margin = new Padding(10, 6, 2, 0) };
            cmbBg = MakeCombo(new[] { "Dark Grid", "Light Grid", "Solid Black", "Solid White", "Solid Magenta" }, 0);
            cmbBg.Width = 105;
            cmbBg.SelectedIndexChanged += (s, e) =>
            {
                string[] modes = { "checker-dark", "checker-light", "black", "white", "magenta" };
                bgMode = modes[cmbBg.SelectedIndex];
                canvasPanel.Invalidate();
            };

            lblMeta = new Label { Text = "Drop a screenshot/GIF or press Ctrl+V", AutoSize = true, ForeColor = Accent, Font = new Font("Consolas", 9f), Margin = new Padding(14, 6, 4, 0) };

            topBar.Controls.AddRange(new Control[] { btnOpen, btnPaste, btnCompare, lblBg, cmbBg, lblMeta });

            // Right Controls Sidebar
            var side = new Panel
            {
                Dock = DockStyle.Right,
                Width = 310,
                BackColor = BgSurface,
                Padding = new Padding(12),
                AutoScroll = true
            };

            int y = 8;
            AddSectionHeader(side, "AUTO CHROMA KEY", ref y);

            chkAuto = new CheckBox { Text = "Enable Auto Chroma Key", Checked = true, Location = new Point(12, y), AutoSize = true, ForeColor = TextPrimary };
            chkAuto.CheckedChanged += (s, e) => { cp.AutoEnabled = chkAuto.Checked; RenderFrame(); };
            side.Controls.Add(chkAuto);
            y += 28;

            var colorRow = new FlowLayoutPanel { Location = new Point(10, y), Size = new Size(280, 32), BackColor = Color.Transparent };
            var btnGreen = MakeSmallBtn("Green"); btnGreen.Click += (s, e) => SetKeyColor(0, 255, 0);
            var btnBlue = MakeSmallBtn("Blue"); btnBlue.Click += (s, e) => SetKeyColor(0, 0, 255);
            var btnMag = MakeSmallBtn("Magenta"); btnMag.Click += (s, e) => SetKeyColor(255, 0, 255);
            var btnPick = MakeSmallBtn("Pick"); btnPick.Click += (s, e) => { activeTool = "eyedropper"; SetStatus("Click on the image to pick key color"); };
            colorRow.Controls.AddRange(new Control[] { btnGreen, btnBlue, btnMag, btnPick });
            side.Controls.Add(colorRow);
            y += 34;

            trkIntensity = AddSlider(side, "Key Intensity", 0, 100, 42, "%", ref y, out valIntensity, v => { cp.Intensity = v; RenderFrame(); ScheduleSizeEstimate(); });
            trkSmooth = AddSlider(side, "Edge Smoothness", 0, 100, 18, "%", ref y, out valSmooth, v => { cp.Smoothness = v; RenderFrame(); ScheduleSizeEstimate(); });
            trkDespill = AddSlider(side, "Spill Suppression", 0, 100, 65, "%", ref y, out valDespill, v => { cp.Despill = v; RenderFrame(); ScheduleSizeEstimate(); });
            trkChoke = AddSlider(side, "Edge Choke", 0, 4, 0, " px", ref y, out valChoke, v => { cp.Choke = v; RenderFrame(); ScheduleSizeEstimate(); });

            y += 6;
            AddSectionHeader(side, "MANUAL SELECT (PHOTOSHOP-STYLE)", ref y);

            var toolRow1 = new FlowLayoutPanel { Location = new Point(10, y), Size = new Size(284, 30), BackColor = Color.Transparent };
            var btnWand = MakeSmallBtn("Magic Wand"); btnWand.Click += (s, e) => { activeTool = "wand"; SetStatus("Magic Wand: Click region to flood-remove"); };
            var btnColSel = MakeSmallBtn("Color Select"); btnColSel.Click += (s, e) => { activeTool = "color"; SetStatus("Color Select: Click color to remove globally"); };
            toolRow1.Controls.AddRange(new Control[] { btnWand, btnColSel });
            side.Controls.Add(toolRow1);
            y += 32;

            var toolRow2 = new FlowLayoutPanel { Location = new Point(10, y), Size = new Size(284, 30), BackColor = Color.Transparent };
            var btnErase = MakeSmallBtn("Erase Brush"); btnErase.Click += (s, e) => { activeTool = "erase"; SetStatus("Erase Brush: Drag to erase pixels"); };
            var btnRestore = MakeSmallBtn("Restore Brush"); btnRestore.Click += (s, e) => { activeTool = "restore"; SetStatus("Restore Brush: Drag to restore original pixels"); };
            toolRow2.Controls.AddRange(new Control[] { btnErase, btnRestore });
            side.Controls.Add(toolRow2);
            y += 34;

            trkManualTol = AddSlider(side, "Selection Tolerance", 1, 100, 32, "", ref y, out valManualTol, v => manualTol = v);
            trkBrush = AddSlider(side, "Brush Size", 4, 120, 24, " px", ref y, out valBrush, v => brushSize = v);

            var histRow = new FlowLayoutPanel { Location = new Point(10, y), Size = new Size(284, 32), BackColor = Color.Transparent };
            btnUndo = MakeSmallBtn("Undo"); btnUndo.Enabled = false; btnUndo.Click += (s, e) => UndoManual();
            btnRedo = MakeSmallBtn("Redo"); btnRedo.Enabled = false; btnRedo.Click += (s, e) => RedoManual();
            btnClearManual = MakeSmallBtn("Clear Manual"); btnClearManual.Enabled = false; btnClearManual.Click += (s, e) =>
            {
                manualOps.Clear(); redoOps.Clear(); UpdateManualButtons(); RenderFrame();
            };
            histRow.Controls.AddRange(new Control[] { btnUndo, btnRedo, btnClearManual });
            side.Controls.Add(histRow);
            y += 38;

            AddSectionHeader(side, "POST-PROCESSING & EXPORT", ref y);

            chkTrimSpace = new CheckBox
            {
                Text = "Remove extra space (auto-crop canvas)",
                Checked = false,
                Location = new Point(12, y),
                AutoSize = true,
                ForeColor = TextPrimary
            };
            chkTrimSpace.CheckedChanged += (s, e) =>
            {
                trimExtraSpace = chkTrimSpace.Checked;
                if (!trimExtraSpace)
                {
                    trimCropRect = Rectangle.Empty;
                    UpdateOutputDimsLabel();
                    canvasPanel.Invalidate();
                }
                ScheduleSizeEstimate();
            };
            side.Controls.Add(chkTrimSpace);
            y += 26;

            // Resolution Downscale Slider + Quick Presets
            trkScale = AddSlider(side, "Resolution Scale", 20, 100, 100, "%", ref y, out valScale, v =>
            {
                scalePercent = v;
                UpdateOutputDimsLabel();
                ScheduleSizeEstimate();
            });

            var scalePresetRow = new FlowLayoutPanel { Location = new Point(10, y - 4), Size = new Size(284, 30), BackColor = Color.Transparent };
            foreach (int pct in new[] { 100, 75, 50, 25 })
            {
                int captured = pct;
                var b = MakeSmallBtn(pct + "%");
                b.Click += (s, e) => SetScalePercent(captured);
                scalePresetRow.Controls.Add(b);
            }
            side.Controls.Add(scalePresetRow);
            y += 30;

            lblOutputDims = new Label
            {
                Text = "Output: --",
                Location = new Point(12, y),
                AutoSize = true,
                ForeColor = TextSecondary,
                Font = new Font("Consolas", 8.5f)
            };
            side.Controls.Add(lblOutputDims);
            y += 20;

            var lblComp = new Label { Text = "GIF Compression Level:", Location = new Point(12, y), AutoSize = true, ForeColor = TextSecondary };
            side.Controls.Add(lblComp);
            y += 18;

            cmbCompression = MakeCombo(new[] {
                "None (Lossless, 255 colors, all frames)",
                "Light (128 colors, light LZW)",
                "Medium (64 colors, dither, med LZW)",
                "Heavy (32 colors, half frames, max LZW)"
            }, 0);
            cmbCompression.Location = new Point(12, y);
            cmbCompression.Width = 276;
            cmbCompression.SelectedIndexChanged += (s, e) => ScheduleSizeEstimate();
            side.Controls.Add(cmbCompression);
            y += 30;

            // Live Estimated Post-Processing MB Box
            lblEstSize = new Label
            {
                Text = "Est. Size: --",
                Location = new Point(12, y),
                Size = new Size(276, 26),
                BackColor = BgInset,
                ForeColor = Accent,
                Font = new Font("Consolas", 8.5f, FontStyle.Bold),
                TextAlign = ContentAlignment.MiddleLeft,
                Padding = new Padding(6, 0, 6, 0),
                BorderStyle = BorderStyle.FixedSingle
            };
            side.Controls.Add(lblEstSize);
            y += 32;

            btnExportMain = MakeBtn("Save Lossless PNG", true);
            btnExportMain.Location = new Point(12, y);
            btnExportMain.Size = new Size(276, 34);
            btnExportMain.Click += (s, e) => ExportMainAction();
            side.Controls.Add(btnExportMain);
            y += 40;

            btnCopyPng = MakeBtn("Copy Frame PNG to Clipboard", false);
            btnCopyPng.Location = new Point(12, y);
            btnCopyPng.Size = new Size(276, 30);
            btnCopyPng.Click += (s, e) => CopyFrameToClipboard();
            side.Controls.Add(btnCopyPng);
            y += 38;

            progressBar = new ProgressBar { Location = new Point(12, y), Size = new Size(276, 16), Visible = false };
            side.Controls.Add(progressBar);

            // Bottom GIF Playback & Detect Loop Bar
            gifBar = new Panel
            {
                Dock = DockStyle.Bottom,
                Height = 84,
                BackColor = BgSurface,
                Padding = new Padding(10, 6, 10, 6),
                Visible = false
            };

            var row1 = new FlowLayoutPanel { Dock = DockStyle.Top, Height = 34, WrapContents = false };
            btnPlay = MakeSmallBtn("Pause");
            btnPlay.Click += (s, e) => { if (gifTimer.Enabled) PauseGif(); else PlayGif(); };
            var btnPrev = MakeSmallBtn("<"); btnPrev.Width = 30; btnPrev.Click += (s, e) => StepGif(-1);
            var btnNext = MakeSmallBtn(">"); btnNext.Width = 30; btnNext.Click += (s, e) => StepGif(1);
            trkScrubber = new TrackBar { Width = 360, TickStyle = TickStyle.None, AutoSize = false, Height = 26 };
            trkScrubber.Scroll += (s, e) => { PauseGif(); gifIndex = trkScrubber.Value; UpdateGifFrameUI(); RenderFrame(); };
            lblGifInfo = new Label { Text = "Frame 1 / 1", AutoSize = true, ForeColor = Accent, Font = new Font("Consolas", 9f), Margin = new Padding(8, 6, 4, 0) };
            row1.Controls.AddRange(new Control[] { btnPlay, btnPrev, btnNext, trkScrubber, lblGifInfo });

            var row2 = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 36, WrapContents = false };
            btnDetectLoop = MakeBtn("Detect Loop", true);
            btnDetectLoop.Height = 28;
            btnDetectLoop.Click += async (s, e) => await RunDetectLoopUI();
            chkSingleCycle = new CheckBox { Text = "1x Cycle", Checked = true, AutoSize = true, ForeColor = TextSecondary, Margin = new Padding(6, 5, 4, 0) };
            btnResetLoop = MakeSmallBtn("Reset Range");
            btnResetLoop.Visible = false;
            btnResetLoop.Click += (s, e) => ResetLoopRange();

            var lblS = new Label { Text = "Start:", AutoSize = true, ForeColor = TextSecondary, Margin = new Padding(6, 6, 2, 0) };
            numStart = new NumericUpDown { Width = 58, Minimum = 1, Maximum = 1, Value = 1, BackColor = BgInset, ForeColor = TextPrimary };
            numStart.ValueChanged += (s, e) => OnTrimInputChanged();

            var lblE = new Label { Text = "End:", AutoSize = true, ForeColor = TextSecondary, Margin = new Padding(6, 6, 2, 0) };
            numEnd = new NumericUpDown { Width = 58, Minimum = 1, Maximum = 1, Value = 1, BackColor = BgInset, ForeColor = TextPrimary };
            numEnd.ValueChanged += (s, e) => OnTrimInputChanged();

            cmbCandidates = MakeCombo(new string[0], -1);
            cmbCandidates.Width = 175;
            cmbCandidates.Visible = false;
            cmbCandidates.SelectedIndexChanged += (s, e) =>
            {
                if (cmbCandidates.SelectedIndex >= 0 && cmbCandidates.SelectedIndex < loopCandidates.Count)
                {
                    var c = loopCandidates[cmbCandidates.SelectedIndex];
                    ApplyLoopRange(c.Start, c.End, string.Format("Loop: {0}-{1} ({2}f, {3}% match)", c.Start + 1, c.End + 1, c.Length, c.Confidence));
                    PlayGif();
                }
            };

            lblLoopStatus = new Label { Text = "Full GIF", AutoSize = true, ForeColor = TextSecondary, Font = new Font("Consolas", 8.5f), Margin = new Padding(8, 6, 4, 0) };
            row2.Controls.AddRange(new Control[] { btnDetectLoop, chkSingleCycle, btnResetLoop, lblS, numStart, lblE, numEnd, cmbCandidates, lblLoopStatus });

            gifBar.Controls.Add(row1);
            gifBar.Controls.Add(row2);

            // Status strip
            lblStatus = new Label
            {
                Dock = DockStyle.Bottom,
                Height = 24,
                BackColor = BgInset,
                ForeColor = TextSecondary,
                Font = new Font("Consolas", 8.5f),
                TextAlign = ContentAlignment.MiddleLeft,
                Padding = new Padding(10, 0, 0, 0),
                Text = "Ready — Drag & drop an image or GIF, or press Ctrl+V to paste a screenshot."
            };

            // Center Canvas Viewport
            canvasPanel = new DoubleBufferedPanel { Dock = DockStyle.Fill, BackColor = BgInset };
            canvasPanel.Paint += OnCanvasPaint;
            canvasPanel.MouseDown += OnCanvasMouseDown;
            canvasPanel.MouseMove += OnCanvasMouseMove;
            canvasPanel.MouseUp += (s, e) => { isDrawing = false; activeBrush = null; };

            Controls.Add(canvasPanel);
            Controls.Add(side);
            Controls.Add(gifBar);
            Controls.Add(topBar);
            Controls.Add(lblStatus);
        }

        private class DoubleBufferedPanel : Panel
        {
            public DoubleBufferedPanel() { DoubleBuffered = true; ResizeRedraw = true; }
        }

        private Button MakeBtn(string text, bool primary)
        {
            return new Button
            {
                Text = text,
                AutoSize = true,
                FlatStyle = FlatStyle.Flat,
                BackColor = primary ? Accent : BgInset,
                ForeColor = primary ? BgPrimary : TextPrimary,
                Font = new Font("Consolas", 8.5f, primary ? FontStyle.Bold : FontStyle.Regular),
                Padding = new Padding(6, 2, 6, 2),
                Cursor = Cursors.Hand
            };
        }

        private Button MakeSmallBtn(string text)
        {
            var b = MakeBtn(text, false);
            b.Height = 26;
            b.Margin = new Padding(2);
            return b;
        }

        private ComboBox MakeCombo(string[] items, int sel)
        {
            var c = new ComboBox
            {
                DropDownStyle = ComboBoxStyle.DropDownList,
                BackColor = BgInset,
                ForeColor = TextPrimary,
                FlatStyle = FlatStyle.Flat,
                Font = new Font("Consolas", 8.5f)
            };
            if (items.Length > 0) { c.Items.AddRange(items); c.SelectedIndex = sel; }
            return c;
        }

        private void AddSectionHeader(Panel parent, string text, ref int y)
        {
            var l = new Label
            {
                Text = text,
                Location = new Point(12, y),
                AutoSize = true,
                ForeColor = Accent,
                Font = new Font("Consolas", 8.5f, FontStyle.Bold)
            };
            parent.Controls.Add(l);
            y += 22;
        }

        private TrackBar AddSlider(Panel parent, string label, int min, int max, int val, string unit, ref int y, out Label valLbl, Action<int> onChange)
        {
            var lbl = new Label { Text = label, Location = new Point(12, y), AutoSize = true, ForeColor = TextPrimary };
            valLbl = new Label { Text = val + unit, Location = new Point(236, y), Width = 52, TextAlign = ContentAlignment.TopRight, ForeColor = Accent, Font = new Font("Consolas", 8.5f) };
            parent.Controls.Add(lbl);
            parent.Controls.Add(valLbl);
            y += 18;
            var trk = new TrackBar { Location = new Point(8, y), Width = 282, Minimum = min, Maximum = max, Value = val, TickStyle = TickStyle.None, AutoSize = false, Height = 24 };
            var capLbl = valLbl;
            trk.Scroll += (s, e) => { capLbl.Text = trk.Value + unit; onChange(trk.Value); };
            parent.Controls.Add(trk);
            y += 28;
            return trk;
        }

        private void SetStatus(string msg) { lblStatus.Text = msg; }

        private void SetKeyColor(byte r, byte g, byte b)
        {
            cp.KeyR = r; cp.KeyG = g; cp.KeyB = b;
            SetStatus(string.Format("Key color set to #{0:X2}{1:X2}{2:X2}", r, g, b));
            RenderFrame();
        }

        private void OnFormKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Control && e.KeyCode == Keys.V) { PasteFromClipboard(); e.Handled = true; }
            else if (e.Control && e.KeyCode == Keys.Z) { UndoManual(); e.Handled = true; }
            else if (e.Control && e.KeyCode == Keys.Y) { RedoManual(); e.Handled = true; }
        }

        private void OpenFileDialogAction()
        {
            using (var ofd = new OpenFileDialog { Filter = "Images & GIFs|*.png;*.jpg;*.jpeg;*.webp;*.bmp;*.gif|All Files|*.*" })
            {
                if (ofd.ShowDialog() == DialogResult.OK) LoadFilePath(ofd.FileName);
            }
        }

        private void PasteFromClipboard()
        {
            if (Clipboard.ContainsImage())
            {
                using (var img = Clipboard.GetImage())
                {
                    LoadBitmap(new Bitmap(img), "clipboard-screenshot", 0);
                }
            }
            else if (Clipboard.ContainsFileDropList())
            {
                var files = Clipboard.GetFileDropList();
                if (files.Count > 0) LoadFilePath(files[0]);
            }
            else
            {
                SetStatus("No image found in clipboard.");
            }
        }

        public async void LoadFilePath(string path)
        {
            try
            {
                PauseGif();
                SetStatus("Loading " + Path.GetFileName(path) + "...");
                byte[] bytes = File.ReadAllBytes(path);
                originalBytes = bytes.Length;
                fileName = Path.GetFileNameWithoutExtension(path);

                bool headerGif = bytes.Length >= 6 &&
                    bytes[0] == 'G' && bytes[1] == 'I' && bytes[2] == 'F' && bytes[3] == '8';

                if (headerGif)
                {
                    var sw = Stopwatch.StartNew();
                    var gif = await Task.Run(() => GifEngine.DecodeGif(bytes));
                    sw.Stop();

                    isLoaded = true;
                    isGif = true;
                    decodedGif = gif;
                    staticBgra = null;
                    imgW = gif.Width;
                    imgH = gif.Height;
                    gifIndex = 0;
                    loopStart = 0;
                    loopEnd = gif.Frames.Count - 1;
                    loopCandidates.Clear();
                    manualOps.Clear();
                    redoOps.Clear();
                    InitDisplayBuffers();

                    gifBar.Visible = true;
                    btnExportMain.Text = "Export Transparent GIF";
                    trkScrubber.Maximum = Math.Max(0, gif.Frames.Count - 1);
                    trkScrubber.Value = 0;
                    numStart.Maximum = gif.Frames.Count; numStart.Value = 1;
                    numEnd.Maximum = gif.Frames.Count; numEnd.Value = gif.Frames.Count;
                    cmbCandidates.Visible = false;
                    btnResetLoop.Visible = false;
                    lblLoopStatus.Text = string.Format("Full GIF ({0} frames)", gif.Frames.Count);
                    lblMeta.Text = string.Format("{0}x{1} px | GIF ({2} frames) | {3:F1} MB", imgW, imgH, gif.Frames.Count, originalBytes / (1024.0 * 1024.0));
                    SetStatus(string.Format("Decoded {0} frames in {1:F0} ms!", gif.Frames.Count, sw.Elapsed.TotalMilliseconds));

                    UpdateManualButtons();
                    UpdateGifFrameUI();
                    UpdateOutputDimsLabel();
                    RenderFrame();
                    ScheduleSizeEstimate();
                    PlayGif();
                }
                else
                {
                    using (var ms = new MemoryStream(bytes))
                    using (var bmp = new Bitmap(ms))
                    {
                        LoadBitmap(bmp, fileName, originalBytes);
                    }
                }
            }
            catch (Exception ex)
            {
                SetStatus("Error loading file: " + ex.Message);
            }
        }

        private void LoadBitmap(Bitmap bmp, string name, long byteLen)
        {
            PauseGif();
            isLoaded = true;
            isGif = false;
            decodedGif = null;
            fileName = name;
            originalBytes = byteLen;
            imgW = bmp.Width;
            imgH = bmp.Height;

            var conv = new Bitmap(imgW, imgH, PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(conv)) g.DrawImage(bmp, 0, 0, imgW, imgH);
            staticBgra = new byte[imgW * imgH * 4];
            var bd = conv.LockBits(new Rectangle(0, 0, imgW, imgH), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            Marshal.Copy(bd.Scan0, staticBgra, 0, staticBgra.Length);
            conv.UnlockBits(bd);
            conv.Dispose();

            manualOps.Clear();
            redoOps.Clear();
            InitDisplayBuffers();

            gifBar.Visible = false;
            btnExportMain.Text = "Save Lossless PNG (Original Res)";
            lblMeta.Text = string.Format("{0}x{1} px | Lossless PNG", imgW, imgH);
            SetStatus(string.Format("Loaded {0}x{1} px image at original resolution.", imgW, imgH));
            UpdateManualButtons();
            UpdateOutputDimsLabel();
            RenderFrame();
            ScheduleSizeEstimate();
        }

        private void SetScalePercent(int pct)
        {
            scalePercent = Math.Max(20, Math.Min(100, pct));
            trkScale.Value = scalePercent;
            valScale.Text = scalePercent + "%";
            UpdateOutputDimsLabel();
            ScheduleSizeEstimate();
        }

        private void UpdateOutputDimsLabel()
        {
            if (!isLoaded || imgW == 0 || imgH == 0)
            {
                lblOutputDims.Text = "Output: --";
                return;
            }
            int baseW = (trimExtraSpace && trimCropRect.Width > 0) ? trimCropRect.Width : imgW;
            int baseH = (trimExtraSpace && trimCropRect.Height > 0) ? trimCropRect.Height : imgH;
            int ow = Math.Max(1, (int)Math.Round(baseW * (scalePercent / 100.0)));
            int oh = Math.Max(1, (int)Math.Round(baseH * (scalePercent / 100.0)));
            if (trimExtraSpace && trimCropRect.Width > 0)
            {
                lblOutputDims.Text = string.Format("Output: {0}x{1} px (trimmed from {2}x{3})", ow, oh, imgW, imgH);
            }
            else if (scalePercent == 100)
            {
                lblOutputDims.Text = string.Format("Output: {0}x{1} px (Original)", ow, oh);
            }
            else
            {
                lblOutputDims.Text = string.Format("Output: {0}x{1} px (from {2}x{3})", ow, oh, imgW, imgH);
            }
        }

        private GifEncodeOptions GetCurrentEncodeOptions()
        {
            double sc = scalePercent / 100.0;
            GifEncodeOptions o;
            switch (cmbCompression.SelectedIndex)
            {
                case 1: o = new GifEncodeOptions { MaxColors = 128, Scale = sc, FrameStep = 1, LossyFuzz = 6, Dither = false, AlphaCutoff = 128 }; break;
                case 2: o = new GifEncodeOptions { MaxColors = 64, Scale = sc, FrameStep = 1, LossyFuzz = 14, Dither = true, AlphaCutoff = 128 }; break;
                case 3: o = new GifEncodeOptions { MaxColors = 32, Scale = sc, FrameStep = 2, LossyFuzz = 24, Dither = true, AlphaCutoff = 128 }; break;
                default: o = new GifEncodeOptions { MaxColors = 255, Scale = sc, FrameStep = 1, LossyFuzz = 0, Dither = false, AlphaCutoff = 128 }; break;
            }
            o.TrimSpace = trimExtraSpace;
            o.CropRect = trimCropRect;
            return o;
        }

        private void ScheduleSizeEstimate()
        {
            if (!isLoaded) return;
            lblEstSize.Text = "Est. Size: calculating...";
            estimateTimer.Stop();
            estimateTimer.Start();
        }

        private static string FormatSizeMB(long bytes)
        {
            if (bytes >= 1024 * 1024) return string.Format("{0:F2} MB", bytes / (1024.0 * 1024.0));
            return string.Format("{0:F1} KB", bytes / 1024.0);
        }

        private async Task UpdateEstimatedSizeAsync()
        {
            if (!isLoaded) return;
            int myVer = ++estimateVersion;

            if (isGif && decodedGif != null)
            {
                var snapCp = cp;
                var snapOps = new List<ManualOp>(manualOps);
                int s = loopStart, e = loopEnd;
                bool doTrim = trimExtraSpace;

                Rectangle computedCrop = Rectangle.Empty;
                if (doTrim)
                {
                    computedCrop = await Task.Run(() => GifEngine.ComputeGifUnionBounds(decodedGif, s, e, snapCp, snapOps));
                    if (myVer != estimateVersion) return;
                    trimCropRect = computedCrop;
                    UpdateOutputDimsLabel();
                    canvasPanel.Invalidate();
                }

                var opts = GetCurrentEncodeOptions();
                opts.TrimSpace = doTrim;
                opts.CropRect = computedCrop;

                long estBytes = await Task.Run(() => GifEngine.EstimateGifSizeBytes(decodedGif, s, e, snapCp, snapOps, opts));
                if (myVer != estimateVersion) return;

                string estStr = FormatSizeMB(estBytes);
                if (originalBytes > 0)
                {
                    int deltaPct = (int)Math.Round((1.0 - (double)estBytes / originalBytes) * 100.0);
                    string sign = deltaPct >= 0 ? "-" + deltaPct + "%" : "+" + (-deltaPct) + "%";
                    lblEstSize.Text = string.Format("Est. Output: ~{0} ({1})", estStr, sign);
                }
                else
                {
                    lblEstSize.Text = string.Format("Est. Output: ~{0}", estStr);
                }
            }
            else if (staticBgra != null)
            {
                var snapCp = cp;
                var snapOps = new List<ManualOp>(manualOps);
                double sc = scalePercent / 100.0;
                int w = imgW, h = imgH;
                bool doTrim = trimExtraSpace;
                Rectangle computedCrop = Rectangle.Empty;

                long pngBytes = await Task.Run(() =>
                {
                    byte[] keyed = new byte[w * h * 4];
                    GifEngine.ProcessFrame(staticBgra, keyed, w, h, snapCp, snapOps);
                    byte[] work = keyed;
                    int cw = w, ch = h;
                    if (doTrim)
                    {
                        computedCrop = GifEngine.ComputeFrameBounds(keyed, w, h);
                        work = GifEngine.CropBgra(keyed, w, h, computedCrop);
                        cw = computedCrop.Width;
                        ch = computedCrop.Height;
                    }
                    int ow = Math.Max(1, (int)Math.Round(cw * sc));
                    int oh = Math.Max(1, (int)Math.Round(ch * sc));
                    byte[] finalBgra = (ow != cw || oh != ch) ? GifEngine.ResizeBgraBox(work, cw, ch, ow, oh) : work;
                    using (var bmp = new Bitmap(ow, oh, PixelFormat.Format32bppArgb))
                    {
                        var bd = bmp.LockBits(new Rectangle(0, 0, ow, oh), ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
                        Marshal.Copy(finalBgra, 0, bd.Scan0, finalBgra.Length);
                        bmp.UnlockBits(bd);
                        using (var ms = new MemoryStream())
                        {
                            bmp.Save(ms, ImageFormat.Png);
                            return ms.Length;
                        }
                    }
                });
                if (myVer != estimateVersion) return;
                if (doTrim)
                {
                    trimCropRect = computedCrop;
                    UpdateOutputDimsLabel();
                    canvasPanel.Invalidate();
                }
                lblEstSize.Text = string.Format("Est. PNG: {0}", FormatSizeMB(pngBytes));
            }
        }

        private void InitDisplayBuffers()
        {
            processedBgra = new byte[imgW * imgH * 4];
            if (displayBmp != null) displayBmp.Dispose();
            displayBmp = new Bitmap(imgW, imgH, PixelFormat.Format32bppArgb);
        }

        private byte[] GetCurrentSourceBgra()
        {
            if (!isLoaded) return null;
            return isGif ? decodedGif.Frames[gifIndex].Bgra : staticBgra;
        }

        private void RenderFrame()
        {
            var src = GetCurrentSourceBgra();
            if (src == null || displayBmp == null) return;

            byte[] toShow;
            if (compareHold)
            {
                toShow = src;
            }
            else
            {
                GifEngine.ProcessFrame(src, processedBgra, imgW, imgH, cp, manualOps);
                toShow = processedBgra;
            }

            var bd = displayBmp.LockBits(new Rectangle(0, 0, imgW, imgH), ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
            Marshal.Copy(toShow, 0, bd.Scan0, toShow.Length);
            displayBmp.UnlockBits(bd);
            canvasPanel.Invalidate();
        }

        private Rectangle GetImageDisplayRect()
        {
            if (!isLoaded || imgW == 0 || imgH == 0) return Rectangle.Empty;
            int pad = 16;
            int availW = Math.Max(1, canvasPanel.ClientSize.Width - pad * 2);
            int availH = Math.Max(1, canvasPanel.ClientSize.Height - pad * 2);
            double scale = Math.Min((double)availW / imgW, (double)availH / imgH);
            int dw = Math.Max(1, (int)(imgW * scale));
            int dh = Math.Max(1, (int)(imgH * scale));
            return new Rectangle((canvasPanel.ClientSize.Width - dw) / 2, (canvasPanel.ClientSize.Height - dh) / 2, dw, dh);
        }

        private void OnCanvasPaint(object sender, PaintEventArgs e)
        {
            var g = e.Graphics;
            var rect = GetImageDisplayRect();
            if (rect.IsEmpty || displayBmp == null)
            {
                using (var b = new SolidBrush(TextSecondary))
                using (var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
                {
                    g.DrawString("Drop a Screenshot or GIF here — or press Ctrl+V", new Font("Segoe UI", 12f), b, canvasPanel.ClientRectangle, sf);
                }
                return;
            }

            // Draw transparency background inside image rect
            if (bgMode == "checker-dark" || bgMode == "checker-light")
            {
                Color c1 = bgMode == "checker-dark" ? Color.FromArgb(0x16, 0x26, 0x2C) : Color.FromArgb(0xD4, 0xD4, 0xD4);
                Color c2 = bgMode == "checker-dark" ? Color.FromArgb(0x0D, 0x1A, 0x20) : Color.FromArgb(0xF4, 0xF4, 0xF4);
                using (var hatch = new HatchBrush(HatchStyle.LargeCheckerBoard, c1, c2))
                {
                    g.FillRectangle(hatch, rect);
                }
            }
            else
            {
                Color solid = bgMode == "black" ? Color.Black : bgMode == "white" ? Color.White : Color.Magenta;
                using (var sb = new SolidBrush(solid)) g.FillRectangle(sb, rect);
            }

            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.DrawImage(displayBmp, rect);
            using (var pen = new Pen(BorderCol)) g.DrawRectangle(pen, rect);

            // Visual dashed crop overlay when "Remove extra space" is enabled
            if (trimExtraSpace && trimCropRect.Width > 0 && trimCropRect.Height > 0 && imgW > 0 && imgH > 0)
            {
                float sx = (float)rect.Width / imgW;
                float sy = (float)rect.Height / imgH;
                var cropScreen = new RectangleF(
                    rect.Left + trimCropRect.X * sx,
                    rect.Top + trimCropRect.Y * sy,
                    trimCropRect.Width * sx,
                    trimCropRect.Height * sy);

                // Slightly dim the trimmed-away outer margins
                using (var dim = new SolidBrush(Color.FromArgb(115, 0, 18, 24)))
                using (var rgn = new Region(rect))
                {
                    rgn.Exclude(cropScreen);
                    g.FillRegion(dim, rgn);
                }
                using (var cropPen = new Pen(Accent, 1.8f) { DashStyle = DashStyle.Dash })
                {
                    g.DrawRectangle(cropPen, cropScreen.X, cropScreen.Y, cropScreen.Width, cropScreen.Height);
                }
            }
        }

        private bool TryMapMouseToPixel(Point mouse, out int px, out int py)
        {
            px = py = 0;
            var r = GetImageDisplayRect();
            if (r.IsEmpty || !r.Contains(mouse)) return false;
            px = Math.Max(0, Math.Min(imgW - 1, (int)((mouse.X - r.Left) * (double)imgW / r.Width)));
            py = Math.Max(0, Math.Min(imgH - 1, (int)((mouse.Y - r.Top) * (double)imgH / r.Height)));
            return true;
        }

        private void OnCanvasMouseDown(object sender, MouseEventArgs e)
        {
            if (e.Button != MouseButtons.Left || !isLoaded) return;
            int px, py;
            if (!TryMapMouseToPixel(e.Location, out px, out py)) return;
            var src = GetCurrentSourceBgra();
            int off = (py * imgW + px) * 4;

            if (activeTool == "eyedropper")
            {
                SetKeyColor(src[off + 2], src[off + 1], src[off]);
                activeTool = "auto";
                return;
            }
            if (activeTool == "wand" || activeTool == "color")
            {
                if (isGif) PauseGif();
                manualOps.Add(new ManualOp
                {
                    Type = activeTool, X = px, Y = py,
                    B = src[off], G = src[off + 1], R = src[off + 2],
                    Tolerance = manualTol, Softness = 10
                });
                redoOps.Clear();
                UpdateManualButtons();
                RenderFrame();
            }
            else if (activeTool == "erase" || activeTool == "restore")
            {
                if (isGif) PauseGif();
                isDrawing = true;
                activeBrush = new ManualOp
                {
                    Type = activeTool, BrushSize = brushSize,
                    Points = new List<Point> { new Point(px, py) }
                };
                manualOps.Add(activeBrush);
                redoOps.Clear();
                UpdateManualButtons();
                RenderFrame();
            }
        }

        private void OnCanvasMouseMove(object sender, MouseEventArgs e)
        {
            if (!isDrawing || activeBrush == null) return;
            int px, py;
            if (!TryMapMouseToPixel(e.Location, out px, out py)) return;
            activeBrush.Points.Add(new Point(px, py));
            RenderFrame();
        }

        private void UndoManual()
        {
            if (manualOps.Count == 0) return;
            redoOps.Add(manualOps[manualOps.Count - 1]);
            manualOps.RemoveAt(manualOps.Count - 1);
            UpdateManualButtons();
            RenderFrame();
        }

        private void RedoManual()
        {
            if (redoOps.Count == 0) return;
            manualOps.Add(redoOps[redoOps.Count - 1]);
            redoOps.RemoveAt(redoOps.Count - 1);
            UpdateManualButtons();
            RenderFrame();
        }

        private void UpdateManualButtons()
        {
            btnUndo.Enabled = manualOps.Count > 0;
            btnRedo.Enabled = redoOps.Count > 0;
            btnClearManual.Enabled = manualOps.Count > 0;
        }

        // GIF Playback & Detect Loop
        private void PlayGif()
        {
            if (!isGif || decodedGif == null || decodedGif.Frames.Count <= 1) return;
            if (gifIndex < loopStart || gifIndex > loopEnd) gifIndex = loopStart;
            gifTimer.Interval = Math.Max(20, decodedGif.Frames[gifIndex].DelayMs);
            gifTimer.Start();
            btnPlay.Text = "Pause";
        }

        private void PauseGif()
        {
            gifTimer.Stop();
            if (btnPlay != null) btnPlay.Text = "Play";
        }

        private void StepGif(int delta)
        {
            if (!isGif || decodedGif == null) return;
            PauseGif();
            int next = gifIndex + delta;
            if (next < loopStart) next = loopEnd;
            if (next > loopEnd) next = loopStart;
            gifIndex = next;
            UpdateGifFrameUI();
            RenderFrame();
        }

        private void UpdateGifFrameUI()
        {
            if (!isGif || decodedGif == null) return;
            trkScrubber.Value = Math.Max(0, Math.Min(trkScrubber.Maximum, gifIndex));
            lblGifInfo.Text = string.Format("Frame {0} / {1} ({2}ms)", gifIndex + 1, decodedGif.Frames.Count, decodedGif.Frames[gifIndex].DelayMs);
        }

        private bool suppressTrimEvent = false;
        private void OnTrimInputChanged()
        {
            if (suppressTrimEvent || !isGif || decodedGif == null) return;
            int s = (int)numStart.Value - 1;
            int en = (int)numEnd.Value - 1;
            if (s > en) { en = s; suppressTrimEvent = true; numEnd.Value = en + 1; suppressTrimEvent = false; }
            ApplyLoopRange(s, en, string.Format("Loop: {0}-{1} ({2}f)", s + 1, en + 1, en - s + 1));
        }

        private void ApplyLoopRange(int s, int e, string statusText)
        {
            loopStart = Math.Max(0, Math.Min(decodedGif.Frames.Count - 1, s));
            loopEnd = Math.Max(loopStart, Math.Min(decodedGif.Frames.Count - 1, e));
            suppressTrimEvent = true;
            numStart.Value = loopStart + 1;
            numEnd.Value = loopEnd + 1;
            suppressTrimEvent = false;

            bool trimmed = loopStart > 0 || loopEnd < decodedGif.Frames.Count - 1;
            btnResetLoop.Visible = trimmed;
            lblLoopStatus.Text = statusText;
            if (gifIndex < loopStart || gifIndex > loopEnd) gifIndex = loopStart;
            UpdateGifFrameUI();
            RenderFrame();
            ScheduleSizeEstimate();
        }

        private void ResetLoopRange()
        {
            if (!isGif || decodedGif == null) return;
            cmbCandidates.Visible = false;
            ApplyLoopRange(0, decodedGif.Frames.Count - 1, string.Format("Full GIF ({0} frames)", decodedGif.Frames.Count));
        }

        private async Task RunDetectLoopUI()
        {
            if (!isGif || decodedGif == null) return;
            PauseGif();
            btnDetectLoop.Enabled = false;
            btnDetectLoop.Text = "Analyzing...";
            SetStatus("Running multi-threaded loop detection across all CPU cores...");

            bool singleCycle = chkSingleCycle.Checked;
            var sw = Stopwatch.StartNew();
            double avgStep = 0;
            var cands = await Task.Run(() => GifEngine.DetectLoops(decodedGif, cp, manualOps, out avgStep, singleCycle));
            sw.Stop();

            btnDetectLoop.Enabled = true;
            btnDetectLoop.Text = "Detect Loop";

            if (cands.Count == 0)
            {
                SetStatus("No repeating loop found.");
                return;
            }

            loopCandidates = cands;
            cmbCandidates.Items.Clear();
            for (int i = 0; i < cands.Count; i++)
            {
                var c = cands[i];
                cmbCandidates.Items.Add(string.Format("{0}: {1}-{2} ({3}f, {4}%)", i == 0 ? "Best" : "Alt " + i, c.Start + 1, c.End + 1, c.Length, c.Confidence));
            }
            cmbCandidates.Visible = cands.Count > 1;
            cmbCandidates.SelectedIndex = 0;

            var best = cands[0];
            ApplyLoopRange(best.Start, best.End, string.Format("Loop: {0}-{1} ({2}f, {3}% match)", best.Start + 1, best.End + 1, best.Length, best.Confidence));
            SetStatus(string.Format("Detected seamless loop in {0:F0} ms — Frames {1}-{2} ({3} frames, {4}% match)!", sw.Elapsed.TotalMilliseconds, best.Start + 1, best.End + 1, best.Length, best.Confidence));
            PlayGif();
        }

        // Export Actions
        private async void ExportMainAction()
        {
            if (!isLoaded) return;

            if (!isGif)
            {
                using (var sfd = new SaveFileDialog { Filter = "PNG Image|*.png", FileName = fileName + "-chroma-key.png" })
                {
                    if (sfd.ShowDialog() == DialogResult.OK)
                    {
                        RenderFrame();
                        byte[] work = processedBgra;
                        int cw = imgW, ch = imgH;
                        if (trimExtraSpace)
                        {
                            var crop = GifEngine.ComputeFrameBounds(processedBgra, imgW, imgH);
                            work = GifEngine.CropBgra(processedBgra, imgW, imgH, crop);
                            cw = crop.Width;
                            ch = crop.Height;
                        }
                        int ow = Math.Max(1, (int)Math.Round(cw * (scalePercent / 100.0)));
                        int oh = Math.Max(1, (int)Math.Round(ch * (scalePercent / 100.0)));
                        byte[] finalBgra = (ow != cw || oh != ch) ? GifEngine.ResizeBgraBox(work, cw, ch, ow, oh) : work;
                        using (var outBmp = new Bitmap(ow, oh, PixelFormat.Format32bppArgb))
                        {
                            var bd = outBmp.LockBits(new Rectangle(0, 0, ow, oh), ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
                            Marshal.Copy(finalBgra, 0, bd.Scan0, finalBgra.Length);
                            outBmp.UnlockBits(bd);
                            outBmp.Save(sfd.FileName, ImageFormat.Png);
                        }
                        SetStatus(string.Format("Saved PNG ({0}x{1} px): {2}", ow, oh, sfd.FileName));
                    }
                }
                return;
            }

            bool trimmed = loopStart > 0 || loopEnd < decodedGif.Frames.Count - 1;
            using (var sfd = new SaveFileDialog { Filter = "Animated GIF|*.gif", FileName = fileName + (trimmed ? "-chroma-key-loop.gif" : "-chroma-key.gif") })
            {
                if (sfd.ShowDialog() != DialogResult.OK) return;

                PauseGif();
                btnExportMain.Enabled = false;
                progressBar.Visible = true;
                progressBar.Value = 0;

                if (trimExtraSpace && (trimCropRect.Width <= 0 || trimCropRect.Height <= 0))
                {
                    SetStatus("Computing tight canvas bounds across all frames...");
                    trimCropRect = await Task.Run(() => GifEngine.ComputeGifUnionBounds(decodedGif, loopStart, loopEnd, cp, manualOps));
                }

                var opts = GetCurrentEncodeOptions();

                var sw = Stopwatch.StartNew();
                byte[] outBytes = await Task.Run(() => GifEngine.EncodeGifParallel(
                    decodedGif, loopStart, loopEnd, cp, manualOps, opts,
                    (done, total) => BeginInvoke(new Action(() =>
                    {
                        progressBar.Maximum = total;
                        progressBar.Value = Math.Min(total, done);
                        SetStatus(string.Format("Encoding GIF frame {0} / {1}...", done, total));
                    }))
                ));
                sw.Stop();

                File.WriteAllBytes(sfd.FileName, outBytes);
                progressBar.Visible = false;
                btnExportMain.Enabled = true;
                SetStatus(string.Format("Exported GIF ({0}) in {1:F0} ms: {2}", FormatSizeMB(outBytes.Length), sw.Elapsed.TotalMilliseconds, sfd.FileName));
            }
        }

        private void CopyFrameToClipboard()
        {
            if (!isLoaded || displayBmp == null) return;
            RenderFrame();
            Clipboard.SetImage(displayBmp);
            SetStatus("Copied current frame to clipboard.");
        }
    }
}
