using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

namespace WorkplusBacklight
{
    public class BackupStore
    {
        public static string BackupFilePath
        {
            get { return Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "ec_backup.txt"); }
        }

        public static bool HasBackup()
        {
            byte val;
            return TryLoadOriginalTimeout(out val);
        }

        public static void SaveOriginalTimeoutIfAbsent(byte timeoutVal, byte levelVal)
        {
            if (File.Exists(BackupFilePath))
                return;

            string content = string.Format(
                "original_timeout=0x{0:X2}\r\noriginal_level=0x{1:X2}\r\nsaved_at={2:yyyy-MM-dd HH:mm:ss}\r\n",
                timeoutVal, levelVal, DateTime.Now);
            File.WriteAllText(BackupFilePath, content);
        }

        public static bool TryLoadOriginalTimeout(out byte value)
        {
            value = 0;
            try
            {
                if (!File.Exists(BackupFilePath))
                    return false;
                string[] lines = File.ReadAllLines(BackupFilePath);
                foreach (string raw in lines)
                {
                    string line = raw.Trim();
                    if (line.StartsWith("original_timeout=", StringComparison.OrdinalIgnoreCase))
                    {
                        string hex = line.Substring("original_timeout=".Length).Trim();
                        if (hex.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
                            hex = hex.Substring(2);
                        return byte.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out value);
                    }
                }
                return false;
            }
            catch
            {
                return false;
            }
        }
    }

    public class MainForm : Form
    {
        private DeviceInfo _info;
        private EcSnapshot _lastSnapshot;

        private Label _lblDevice;
        private Label _lblBoard;
        private Label _lblBios;
        private Label _lblAdmin;
        private Label _lblPawnIo;
        private Label _lblLevelValue;
        private Label _lblTimeoutValue;
        private Label _lblNotice;

        private RadioButton _rbAlwaysOn;
        private RadioButton _rb30s;
        private RadioButton _rb1m;

        private CheckBox _chkAutoStop;
        private Button _btnRead;
        private Button _btnApply;
        private Button _btnRestore;
        private Button _btnInstallPawnIo;
        private Button _btnStopPawnIo;
        private Button _btnElevate;
        private Button _btnCopyLog;
        private TextBox _txtLog;

        // Mode Beat controls & state
        private RadioButton _rbBeatMode;
        private RadioButton _rbPulseMode;
        private TrackBar _tbSens;
        private Label _lblSensVal;
        private TrackBar _tbMin;
        private Label _lblMinVal;
        private Button _btnStartBeat;
        private Button _btnStopBeat;
        private Label _lblBeatStatus;
        private Panel _pnlBeatBarBg;
        private Panel _pnlBeatBarFill;

        private readonly BeatOptions _beatOptions = new BeatOptions();
        private readonly bool _autoStartBeat;
        private Thread _beatThread;
        private volatile bool _beatRunning = false;
        private volatile bool _beatCancelled = false;
        private bool _closeAfterBeatStop = false;
        private bool _allowCloseNow = false;
        private int _beatUiCount = 0;
        private long _lastBeatUiTick = 0;
        private bool _exitRequested = false;
        private bool _trayBalloonShown = false;

        private NotifyIcon _notifyIcon;
        private ContextMenuStrip _trayMenu;
        private ToolStripMenuItem _miTrayOpen;
        private ToolStripMenuItem _miTrayStopBeat;
        private ToolStripMenuItem _miTrayExit;
        private Icon _trayIconIdle;
        private Icon _trayIconActive;

        [DllImport("user32.dll", CharSet = CharSet.Auto)]
        private static extern bool DestroyIcon(IntPtr handle);

        private readonly Color BgColor = Color.FromArgb(24, 26, 32);
        private readonly Color CardColor = Color.FromArgb(34, 37, 46);
        private readonly Color BorderColor = Color.FromArgb(56, 61, 74);
        private readonly Color TextColor = Color.FromArgb(236, 239, 244);
        private readonly Color MutedColor = Color.FromArgb(164, 173, 190);
        private readonly Color AccentColor = Color.FromArgb(76, 154, 255);
        private readonly Color SuccessColor = Color.FromArgb(95, 211, 141);
        private readonly Color WarnColor = Color.FromArgb(247, 198, 99);
        private readonly Color DangerColor = Color.FromArgb(242, 109, 109);

        public MainForm() : this(null, false)
        {
        }

        public MainForm(BeatOptions initialBeatOptions, bool autoStartBeat)
        {
            _autoStartBeat = autoStartBeat;
            if (initialBeatOptions != null)
            {
                _beatOptions.SetMode(initialBeatOptions.Mode);
                _beatOptions.SetSensitivity(initialBeatOptions.Sensitivity);
                _beatOptions.SetMinLevel(initialBeatOptions.MinLevel);
                _beatOptions.IntervalMs = initialBeatOptions.IntervalMs;
            }

            Text = "Workplus Backlight Controller (IP3 ARN39)";
            ClientSize = new Size(1060, 508);
            StartPosition = FormStartPosition.CenterScreen;
            BackColor = BgColor;
            ForeColor = TextColor;
            Font = new Font("Segoe UI", 9.5f, FontStyle.Regular);
            FormBorderStyle = FormBorderStyle.FixedSingle;
            MaximizeBox = false;

            BuildUi();
            ApplyBeatOptionsToUi();
            RefreshSystemInfo();
            AppendLog("Aplikasi siap. Tidak ada perubahan EC yang dilakukan sampai Anda menekan \"Terapkan Mode\" atau \"Mulai Beat\".");
            if (_info.IsVanguardInstalled)
            {
                AppendLog("Info: Riot Vanguard terdeteksi. PawnIO otomatis dinonaktifkan kembali setelah selesai.");
            }
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            RefreshSystemInfo();
            if (_autoStartBeat)
            {
                if (HardwareInfo.IsAdministrator())
                {
                    AppendLog("Membuka ulang sebagai Administrator — memulai Mode Beat otomatis...");
                    StartBeatInternal();
                }
                else
                {
                    AppendLog("Peringatan: argumen --beat-gui diterima tetapi belum berjalan sebagai Administrator.");
                }
            }
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            if (_beatRunning && WindowState == FormWindowState.Minimized)
            {
                HideToTray();
            }
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (!_allowCloseNow && _beatRunning)
            {
                if (!_exitRequested && e.CloseReason == CloseReason.UserClosing)
                {
                    e.Cancel = true;
                    HideToTray();
                    return;
                }

                e.Cancel = true;
                _closeAfterBeatStop = true;
                _exitRequested = true;
                RequestStopBeat("Menutup aplikasi saat Mode Beat berjalan — menghentikan audio, memulihkan DCR1/GPCRA1, dan menonaktifkan PawnIO...");
                return;
            }
            CleanupTrayIcon();
            base.OnFormClosing(e);
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            CleanupTrayIcon();
            base.OnFormClosed(e);
        }

        private Panel CreateCard(int x, int y, int w, int h, string title)
        {
            Panel card = new Panel();
            card.Location = new Point(x, y);
            card.Size = new Size(w, h);
            card.BackColor = CardColor;
            card.BorderStyle = BorderStyle.FixedSingle;

            Label lblTitle = new Label();
            lblTitle.Text = title;
            lblTitle.Location = new Point(14, 10);
            lblTitle.Size = new Size(w - 28, 22);
            lblTitle.Font = new Font("Segoe UI", 9.5f, FontStyle.Bold);
            lblTitle.ForeColor = AccentColor;
            card.Controls.Add(lblTitle);

            Controls.Add(card);
            return card;
        }

        private Button CreateButton(string text, int x, int y, int w, int h, Color bg)
        {
            Button btn = new Button();
            btn.Text = text;
            btn.Location = new Point(x, y);
            btn.Size = new Size(w, h);
            btn.FlatStyle = FlatStyle.Flat;
            btn.FlatAppearance.BorderSize = 1;
            btn.FlatAppearance.BorderColor = BorderColor;
            btn.BackColor = bg;
            btn.ForeColor = TextColor;
            btn.Font = new Font("Segoe UI", 9f, FontStyle.Bold);
            btn.Cursor = Cursors.Hand;
            return btn;
        }

        private Label AddInfoRow(Panel parent, string label, int y, int valueWidth, out Label valueLabel)
        {
            Label lbl = new Label();
            lbl.Text = label;
            lbl.Location = new Point(14, y);
            lbl.Size = new Size(138, 20);
            lbl.ForeColor = MutedColor;
            lbl.AutoEllipsis = true;
            parent.Controls.Add(lbl);

            valueLabel = new Label();
            valueLabel.Text = "-";
            valueLabel.Location = new Point(156, y);
            valueLabel.Size = new Size(valueWidth, 20);
            valueLabel.ForeColor = TextColor;
            valueLabel.Font = new Font("Segoe UI", 9.5f, FontStyle.Bold);
            valueLabel.AutoEllipsis = true;
            parent.Controls.Add(valueLabel);

            return lbl;
        }

        private void BuildUi()
        {
            // Header
            Label lblHeader = new Label();
            lblHeader.Text = "Pengatur Backlight Keyboard — Advan Workplus";
            lblHeader.Location = new Point(20, 12);
            lblHeader.Size = new Size(1020, 28);
            lblHeader.Font = new Font("Segoe UI", 14f, FontStyle.Bold);
            lblHeader.ForeColor = TextColor;
            Controls.Add(lblHeader);

            Label lblSub = new Label();
            lblSub.Text = "Timeout EC 0x34 (LpcACPIEC) dan Mode Beat PWM ITE IT5570 (LpcIO) via driver bertanda tangan PawnIO";
            lblSub.Location = new Point(21, 41);
            lblSub.Size = new Size(1020, 19);
            lblSub.Font = new Font("Segoe UI", 8.8f, FontStyle.Regular);
            lblSub.ForeColor = MutedColor;
            Controls.Add(lblSub);

            // LEFT COLUMN (x=20, w=552, y=66..488)
            // Card 1: Hardware & Driver Status
            Panel cardHw = CreateCard(20, 66, 552, 156, "Informasi Laptop && Driver");
            AddInfoRow(cardHw, "Model Laptop", 36, 224, out _lblDevice);
            AddInfoRow(cardHw, "Motherboard", 59, 224, out _lblBoard);
            AddInfoRow(cardHw, "BIOS", 82, 224, out _lblBios);
            AddInfoRow(cardHw, "Hak Administrator", 105, 224, out _lblAdmin);
            AddInfoRow(cardHw, "Driver PawnIO", 128, 224, out _lblPawnIo);

            _btnInstallPawnIo = CreateButton("Pasang PawnIO", 392, 34, 144, 30, Color.FromArgb(48, 86, 138));
            _btnInstallPawnIo.Click += OnInstallPawnIo;
            cardHw.Controls.Add(_btnInstallPawnIo);
            _btnInstallPawnIo.BringToFront();

            _btnElevate = CreateButton("Restart sbg Admin", 392, 70, 144, 30, Color.FromArgb(90, 72, 36));
            _btnElevate.Click += OnElevateClick;
            cardHw.Controls.Add(_btnElevate);
            _btnElevate.BringToFront();

            _btnStopPawnIo = CreateButton("Nonaktifkan PawnIO", 392, 106, 144, 30, Color.FromArgb(62, 66, 78));
            _btnStopPawnIo.Click += OnStopPawnIoClick;
            cardHw.Controls.Add(_btnStopPawnIo);
            _btnStopPawnIo.BringToFront();

            // Card 2: Current EC State
            Panel cardEc = CreateCard(20, 232, 552, 110, "Status Embedded Controller (EC)");
            AddInfoRow(cardEc, "Kecerahan (EC 0x09)", 36, 224, out _lblLevelValue);
            AddInfoRow(cardEc, "Timeout (EC 0x34)", 60, 224, out _lblTimeoutValue);

            _lblNotice = new Label();
            _lblNotice.Text = "Klik \"Baca Status EC\" untuk memverifikasi register sebelum mengubah.";
            _lblNotice.Location = new Point(14, 83);
            _lblNotice.Size = new Size(524, 18);
            _lblNotice.Font = new Font("Segoe UI", 8.2f, FontStyle.Regular);
            _lblNotice.ForeColor = MutedColor;
            _lblNotice.AutoEllipsis = true;
            cardEc.Controls.Add(_lblNotice);

            _btnRead = CreateButton("Baca Status EC", 392, 38, 144, 38, Color.FromArgb(48, 86, 138));
            _btnRead.Click += OnReadClick;
            cardEc.Controls.Add(_btnRead);
            _btnRead.BringToFront();

            // Card 3: Mode Selection
            Panel cardMode = CreateCard(20, 352, 552, 136, "Mode Timeout Backlight");

            _rbAlwaysOn = new RadioButton();
            _rbAlwaysOn.Text = "Selalu Nyala (0xFF) — tidak mati otomatis";
            _rbAlwaysOn.Location = new Point(16, 36);
            _rbAlwaysOn.Size = new Size(364, 22);
            _rbAlwaysOn.Checked = true;
            _rbAlwaysOn.ForeColor = TextColor;
            cardMode.Controls.Add(_rbAlwaysOn);

            _rb30s = new RadioButton();
            _rb30s.Text = "30 Detik (0x00) — bawaan pabrik";
            _rb30s.Location = new Point(16, 60);
            _rb30s.Size = new Size(364, 22);
            _rb30s.ForeColor = TextColor;
            cardMode.Controls.Add(_rb30s);

            _rb1m = new RadioButton();
            _rb1m.Text = "1 Menit (0x01)";
            _rb1m.Location = new Point(16, 84);
            _rb1m.Size = new Size(364, 22);
            _rb1m.ForeColor = TextColor;
            cardMode.Controls.Add(_rb1m);

            _chkAutoStop = new CheckBox();
            _chkAutoStop.Text = "Otomatis nonaktifkan PawnIO (pnputil) setelah selesai (aman untuk game)";
            _chkAutoStop.Location = new Point(16, 110);
            _chkAutoStop.Size = new Size(522, 18);
            _chkAutoStop.Checked = true;
            _chkAutoStop.Font = new Font("Segoe UI", 8.2f, FontStyle.Regular);
            _chkAutoStop.ForeColor = MutedColor;
            cardMode.Controls.Add(_chkAutoStop);

            _btnApply = CreateButton("Terapkan Mode", 392, 34, 144, 34, Color.FromArgb(42, 128, 82));
            _btnApply.Click += OnApplyClick;
            cardMode.Controls.Add(_btnApply);
            _btnApply.BringToFront();

            _btnRestore = CreateButton("Kembalikan Asli", 392, 74, 144, 30, Color.FromArgb(72, 66, 86));
            _btnRestore.Click += OnRestoreClick;
            cardMode.Controls.Add(_btnRestore);
            _btnRestore.BringToFront();

            // RIGHT COLUMN (x=584, w=456, y=66..488)
            // Card 4: Mode Beat (Audio Loopback -> PWM ITE IT5570)
            Panel cardBeat = CreateCard(584, 66, 456, 162, "Mode Beat (Audio -> PWM ITE IT5570)");

            _rbBeatMode = new RadioButton();
            _rbBeatMode.Text = "Beat (fade)";
            _rbBeatMode.Location = new Point(14, 34);
            _rbBeatMode.Size = new Size(128, 22);
            _rbBeatMode.Checked = true;
            _rbBeatMode.ForeColor = TextColor;
            cardBeat.Controls.Add(_rbBeatMode);

            _rbPulseMode = new RadioButton();
            _rbPulseMode.Text = "Pulse (bass)";
            _rbPulseMode.Location = new Point(150, 34);
            _rbPulseMode.Size = new Size(128, 22);
            _rbPulseMode.ForeColor = TextColor;
            cardBeat.Controls.Add(_rbPulseMode);

            Label lblSens = new Label();
            lblSens.Text = "Sensitivitas";
            lblSens.Location = new Point(14, 67);
            lblSens.Size = new Size(76, 20);
            lblSens.ForeColor = MutedColor;
            cardBeat.Controls.Add(lblSens);

            _tbSens = new TrackBar();
            _tbSens.Location = new Point(92, 63);
            _tbSens.Size = new Size(152, 24);
            _tbSens.Minimum = 3;
            _tbSens.Maximum = 30;
            _tbSens.Value = 10;
            _tbSens.TickStyle = TickStyle.None;
            _tbSens.AutoSize = false;
            _tbSens.BackColor = CardColor;
            _tbSens.ValueChanged += OnBeatParamsChanged;
            cardBeat.Controls.Add(_tbSens);

            _lblSensVal = new Label();
            _lblSensVal.Text = "1.0x";
            _lblSensVal.Location = new Point(246, 67);
            _lblSensVal.Size = new Size(42, 20);
            _lblSensVal.ForeColor = TextColor;
            _lblSensVal.Font = new Font("Segoe UI", 9f, FontStyle.Bold);
            _lblSensVal.TextAlign = ContentAlignment.MiddleRight;
            cardBeat.Controls.Add(_lblSensVal);

            Label lblMin = new Label();
            lblMin.Text = "Min Bright";
            lblMin.Location = new Point(14, 96);
            lblMin.Size = new Size(76, 20);
            lblMin.ForeColor = MutedColor;
            cardBeat.Controls.Add(lblMin);

            _tbMin = new TrackBar();
            _tbMin.Location = new Point(92, 92);
            _tbMin.Size = new Size(152, 24);
            _tbMin.Minimum = 0;
            _tbMin.Maximum = 90;
            _tbMin.Value = 0;
            _tbMin.TickStyle = TickStyle.None;
            _tbMin.AutoSize = false;
            _tbMin.BackColor = CardColor;
            _tbMin.ValueChanged += OnBeatParamsChanged;
            cardBeat.Controls.Add(_tbMin);

            _lblMinVal = new Label();
            _lblMinVal.Text = "0%";
            _lblMinVal.Location = new Point(246, 96);
            _lblMinVal.Size = new Size(42, 20);
            _lblMinVal.ForeColor = TextColor;
            _lblMinVal.Font = new Font("Segoe UI", 9f, FontStyle.Bold);
            _lblMinVal.TextAlign = ContentAlignment.MiddleRight;
            cardBeat.Controls.Add(_lblMinVal);

            _rbBeatMode.CheckedChanged += OnBeatParamsChanged;
            _rbPulseMode.CheckedChanged += OnBeatParamsChanged;

            _lblBeatStatus = new Label();
            _lblBeatStatus.Text = "Siaga";
            _lblBeatStatus.Location = new Point(14, 129);
            _lblBeatStatus.Size = new Size(274, 20);
            _lblBeatStatus.ForeColor = MutedColor;
            _lblBeatStatus.Font = new Font("Segoe UI", 8.5f, FontStyle.Regular);
            _lblBeatStatus.AutoEllipsis = true;
            cardBeat.Controls.Add(_lblBeatStatus);

            _pnlBeatBarBg = new Panel();
            _pnlBeatBarBg.Location = new Point(298, 132);
            _pnlBeatBarBg.Size = new Size(142, 12);
            _pnlBeatBarBg.BackColor = Color.FromArgb(20, 22, 28);
            _pnlBeatBarBg.BorderStyle = BorderStyle.FixedSingle;
            cardBeat.Controls.Add(_pnlBeatBarBg);

            _pnlBeatBarFill = new Panel();
            _pnlBeatBarFill.Location = new Point(0, 0);
            _pnlBeatBarFill.Size = new Size(0, 10);
            _pnlBeatBarFill.BackColor = SuccessColor;
            _pnlBeatBarBg.Controls.Add(_pnlBeatBarFill);

            _btnStartBeat = CreateButton("Mulai Beat", 298, 30, 142, 32, Color.FromArgb(34, 118, 112));
            _btnStartBeat.Click += OnStartBeatClick;
            cardBeat.Controls.Add(_btnStartBeat);
            _btnStartBeat.BringToFront();

            _btnStopBeat = CreateButton("Berhenti", 298, 68, 142, 30, Color.FromArgb(128, 52, 52));
            _btnStopBeat.Enabled = false;
            _btnStopBeat.Click += OnStopBeatClick;
            cardBeat.Controls.Add(_btnStopBeat);
            _btnStopBeat.BringToFront();

            Label lblBeatHint = new Label();
            lblBeatHint.Text = "Stop sblm main game";
            lblBeatHint.Location = new Point(298, 103);
            lblBeatHint.Size = new Size(142, 18);
            lblBeatHint.Font = new Font("Segoe UI", 7.8f, FontStyle.Regular);
            lblBeatHint.ForeColor = MutedColor;
            lblBeatHint.TextAlign = ContentAlignment.MiddleCenter;
            cardBeat.Controls.Add(lblBeatHint);

            // Card 5: Full-height Diagnostic Log
            Panel cardLog = CreateCard(584, 238, 456, 250, "Log Diagnostik");

            _btnCopyLog = CreateButton("Salin Log", 344, 7, 96, 24, Color.FromArgb(48, 52, 64));
            _btnCopyLog.Font = new Font("Segoe UI", 8f, FontStyle.Regular);
            _btnCopyLog.Click += OnCopyLogClick;
            cardLog.Controls.Add(_btnCopyLog);
            _btnCopyLog.BringToFront();

            _txtLog = new TextBox();
            _txtLog.Location = new Point(12, 38);
            _txtLog.Size = new Size(432, 200);
            _txtLog.Multiline = true;
            _txtLog.WordWrap = true;
            _txtLog.ReadOnly = true;
            _txtLog.ScrollBars = ScrollBars.Vertical;
            _txtLog.BackColor = Color.FromArgb(18, 20, 25);
            _txtLog.ForeColor = Color.FromArgb(204, 212, 224);
            _txtLog.Font = new Font("Consolas", 8.2f);
            _txtLog.BorderStyle = BorderStyle.FixedSingle;
            cardLog.Controls.Add(_txtLog);

            InitTrayIcon();
        }

        private static GraphicsPath CreateRoundedRect(float x, float y, float w, float h, float r)
        {
            float d = r * 2f;
            GraphicsPath path = new GraphicsPath();
            path.AddArc(x, y, d, d, 180f, 90f);
            path.AddArc(x + w - d, y, d, d, 270f, 90f);
            path.AddArc(x + w - d, y + h - d, d, d, 0f, 90f);
            path.AddArc(x, y + h - d, d, d, 90f, 90f);
            path.CloseFigure();
            return path;
        }

        private static Icon RenderTrayIcon(bool active)
        {
            const int size = 32;
            using (Bitmap bmp = new Bitmap(size, size, System.Drawing.Imaging.PixelFormat.Format32bppArgb))
            using (Graphics g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.Clear(Color.Transparent);

                using (GraphicsPath bg = CreateRoundedRect(1.5f, 1.5f, size - 3f, size - 3f, 7f))
                using (LinearGradientBrush bgBrush = new LinearGradientBrush(
                    new PointF(0, 0),
                    new PointF(size, size),
                    active ? Color.FromArgb(255, 18, 42, 48) : Color.FromArgb(255, 24, 30, 40),
                    Color.FromArgb(255, 12, 16, 22)))
                using (Pen borderPen = new Pen(
                    active ? Color.FromArgb(230, 95, 211, 141) : Color.FromArgb(180, 92, 108, 130), 1.6f))
                {
                    g.FillPath(bgBrush, bg);
                    g.DrawPath(borderPen, bg);
                }

                float[] heights = new float[] { 0.24f, 0.44f, 0.62f, 0.44f, 0.24f };
                float barW = 3.2f;
                float gap = 1.8f;
                float totalW = 5 * barW + 4 * gap;
                float startX = (size - totalW) / 2f;
                float centerY = 14.0f;

                for (int i = 0; i < 5; i++)
                {
                    float bh = Math.Max(barW, size * heights[i]);
                    float bx = startX + i * (barW + gap);
                    float by = centerY - bh / 2f;
                    Color c;
                    if (active)
                        c = (i == 2) ? Color.FromArgb(255, 120, 238, 160) : Color.FromArgb(255, 72, 204, 186);
                    else
                        c = (i == 2) ? Color.FromArgb(255, 148, 166, 192) : Color.FromArgb(255, 106, 122, 146);

                    using (GraphicsPath bp = CreateRoundedRect(bx, by, barW, bh, barW / 2f))
                    using (SolidBrush bb = new SolidBrush(c))
                    {
                        g.FillPath(bb, bp);
                    }
                }

                using (GraphicsPath kp = CreateRoundedRect(6f, 25.0f, 20f, 2.6f, 1.3f))
                using (SolidBrush kb = new SolidBrush(
                    active ? Color.FromArgb(255, 247, 198, 99) : Color.FromArgb(190, 120, 132, 152)))
                {
                    g.FillPath(kb, kp);
                }

                if (active)
                {
                    using (SolidBrush dotOutline = new SolidBrush(Color.FromArgb(255, 14, 22, 26)))
                    using (SolidBrush dot = new SolidBrush(Color.FromArgb(255, 95, 230, 145)))
                    {
                        g.FillEllipse(dotOutline, 22f, 21f, 10f, 10f);
                        g.FillEllipse(dot, 23.5f, 22.5f, 7f, 7f);
                    }
                }

                IntPtr hIcon = bmp.GetHicon();
                try
                {
                    using (Icon temp = Icon.FromHandle(hIcon))
                    {
                        return (Icon)temp.Clone();
                    }
                }
                finally
                {
                    DestroyIcon(hIcon);
                }
            }
        }

        private void InitTrayIcon()
        {
            CleanupTrayIcon();

            _trayMenu = new ContextMenuStrip();
            _miTrayOpen = new ToolStripMenuItem("Buka WorkplusBacklight");
            _miTrayOpen.Click += delegate(object s, EventArgs e) { RestoreFromTray(); };

            _miTrayStopBeat = new ToolStripMenuItem("Berhenti Beat");
            _miTrayStopBeat.Enabled = false;
            _miTrayStopBeat.Click += OnTrayStopBeatClick;

            _miTrayExit = new ToolStripMenuItem("Berhenti && Keluar");
            _miTrayExit.Click += OnTrayExitClick;

            _trayMenu.Items.Add(_miTrayOpen);
            _trayMenu.Items.Add(new ToolStripSeparator());
            _trayMenu.Items.Add(_miTrayStopBeat);
            _trayMenu.Items.Add(_miTrayExit);

            try
            {
                Icon winIcon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
                if (winIcon != null)
                    this.Icon = winIcon;
            }
            catch { }

            try { _trayIconIdle = RenderTrayIcon(false); } catch { _trayIconIdle = null; }
            try { _trayIconActive = RenderTrayIcon(true); } catch { _trayIconActive = null; }

            _notifyIcon = new NotifyIcon();
            _notifyIcon.Icon = _trayIconIdle ?? this.Icon ?? SystemIcons.Application;
            _notifyIcon.ContextMenuStrip = _trayMenu;
            _notifyIcon.DoubleClick += delegate(object s, EventArgs e) { RestoreFromTray(); };
            SetTrayState(false, "WorkplusBacklight — Mode Beat berhenti");
            _notifyIcon.Visible = true;
        }

        private void SetTrayState(bool active, string text)
        {
            if (_notifyIcon == null) return;
            Icon targetIcon = active ? _trayIconActive : _trayIconIdle;
            if (targetIcon != null && _notifyIcon.Icon != targetIcon)
                _notifyIcon.Icon = targetIcon;
            SetTrayText(text);
        }

        private void SetTrayText(string text)
        {
            if (_notifyIcon == null) return;
            if (text == null) text = string.Empty;
            if (text.Length > 63) text = text.Substring(0, 63);
            _notifyIcon.Text = text;
        }

        private void HideToTray()
        {
            if (_notifyIcon == null)
                InitTrayIcon();
            else
                _notifyIcon.Visible = true;

            ShowInTaskbar = false;
            Hide();
            SetTrayState(true, "WorkplusBacklight — Mode Beat aktif (PawnIO menyala)");

            if (!_trayBalloonShown && _notifyIcon != null)
            {
                _trayBalloonShown = true;
                try
                {
                    _notifyIcon.ShowBalloonTip(
                        4000,
                        "WorkplusBacklight",
                        "Mode Beat tetap berjalan dan PawnIO aktif. Klik kanan ikon tray untuk Berhenti & Keluar.",
                        ToolTipIcon.Info);
                }
                catch { }
            }
        }

        private void RestoreFromTray()
        {
            ShowInTaskbar = true;
            if (!Visible)
                Show();
            if (WindowState == FormWindowState.Minimized)
                WindowState = FormWindowState.Normal;
            Activate();
            BringToFront();
        }

        private void CleanupTrayIcon()
        {
            if (_notifyIcon != null)
            {
                try { _notifyIcon.Visible = false; } catch { }
                try { _notifyIcon.Dispose(); } catch { }
                _notifyIcon = null;
            }
            if (_trayMenu != null)
            {
                try { _trayMenu.Dispose(); } catch { }
                _trayMenu = null;
            }
            if (_trayIconIdle != null)
            {
                try { _trayIconIdle.Dispose(); } catch { }
                _trayIconIdle = null;
            }
            if (_trayIconActive != null)
            {
                try { _trayIconActive.Dispose(); } catch { }
                _trayIconActive = null;
            }
        }

        private void OnTrayStopBeatClick(object sender, EventArgs e)
        {
            if (!_beatRunning)
            {
                RestoreFromTray();
                return;
            }
            _closeAfterBeatStop = false;
            _exitRequested = false;
            RequestStopBeat("Menghentikan Mode Beat dari system tray...");
        }

        private void OnTrayExitClick(object sender, EventArgs e)
        {
            if (_beatRunning)
            {
                _closeAfterBeatStop = true;
                _exitRequested = true;
                RequestStopBeat("Berhenti & Keluar dipilih — menghentikan audio, memulihkan DCR1/GPCRA1, dan menonaktifkan PawnIO...");
                return;
            }
            _exitRequested = true;
            _allowCloseNow = true;
            CleanupTrayIcon();
            Close();
        }

        private void RequestStopBeat(string logMessage)
        {
            _beatCancelled = true;
            _btnStopBeat.Enabled = false;
            if (_miTrayStopBeat != null) _miTrayStopBeat.Enabled = false;
            SetBeatStatus("Menghentikan & memulihkan register...", WarnColor);
            SetTrayText("WorkplusBacklight — Menghentikan Mode Beat...");
            if (!string.IsNullOrEmpty(logMessage))
                AppendLog(logMessage);
        }

        private void AppendLog(string msg)
        {
            string line = string.Format("[{0:HH:mm:ss}] {1}", DateTime.Now, msg);
            if (_txtLog.TextLength > 0)
                _txtLog.AppendText("\r\n");
            _txtLog.AppendText(line);
        }

        private void RefreshSystemInfo()
        {
            _info = HardwareInfo.Collect();
            _lblDevice.Text = string.Format("{0} {1} ({2})", _info.SystemManufacturer, _info.SystemModel, _info.SystemFamily);
            _lblBoard.Text = string.Format("{0} {1}", _info.BoardManufacturer, _info.BoardProduct);
            _lblBoard.ForeColor = _info.IsSupportedBoard ? SuccessColor : DangerColor;
            _lblBios.Text = string.Format("{0} ({1})", _info.BiosVersion, _info.BiosDate);

            _lblAdmin.Text = _info.IsAdmin ? "Ya (Administrator)" : "Tidak (Terbatas)";
            _lblAdmin.ForeColor = _info.IsAdmin ? SuccessColor : WarnColor;

            _lblPawnIo.Text = _info.PawnIoServiceState;
            _lblPawnIo.ForeColor = _info.IsPawnIoInstalled
                ? (_info.IsPawnIoEnabled ? SuccessColor : WarnColor)
                : WarnColor;

            _btnElevate.Enabled = !_beatRunning && !_info.IsAdmin;
            _btnStopPawnIo.Text = _info.IsPawnIoEnabled ? "Nonaktifkan PawnIO" : "Aktifkan PawnIO";
            _btnStopPawnIo.Enabled = !_beatRunning && _info.IsAdmin && _info.IsPawnIoInstalled;
            _btnRestore.Enabled = !_beatRunning && BackupStore.HasBackup();
        }

        private bool CheckPrerequisites()
        {
            RefreshSystemInfo();
            if (!_info.IsPawnIoInstalled)
            {
                MessageBox.Show(
                    "Driver PawnIO belum terpasang.\n\n" +
                    "Klik \"Pasang PawnIO\" untuk mengunduh dan memasang installer resmi PawnIO, " +
                    "lalu buka ulang aplikasi ini.",
                    "PawnIO Belum Terpasang",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Information);
                return false;
            }
            if (!_info.IsAdmin)
            {
                MessageBox.Show(
                    "Akses ke Embedded Controller membutuhkan hak Administrator.\n\n" +
                    "Klik \"Restart sbg Admin\" terlebih dahulu.",
                    "Butuh Hak Administrator",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Warning);
                return false;
            }
            string modPath = PawnIoEc.FindModulePath();
            if (modPath == null)
            {
                MessageBox.Show(
                    "File modul resmi deps\\LpcACPIEC.bin tidak ditemukan.\n" +
                    "Pastikan folder deps\\ berada satu direktori dengan WorkplusBacklight.exe.",
                    "Modul Tidak Ditemukan",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Error);
                return false;
            }
            return true;
        }

        private bool ConfirmBoardIfUnexpected()
        {
            if (_info.IsSupportedBoard)
                return true;

            DialogResult dr = MessageBox.Show(
                "PERINGATAN: Motherboard terdeteksi adalah \"" + _info.BoardProduct + "\".\n" +
                "Tool ini dirancang khusus untuk platform IP3 ARN39 (Advan Workplus / Mechrevo Wujie 14).\n\n" +
                "Tetap lanjutkan? (Tidak disarankan jika bukan IP3 xN39.)",
                "Motherboard Tidak Cocok",
                MessageBoxButtons.YesNo,
                MessageBoxIcon.Warning);
            return dr == DialogResult.Yes;
        }

        private void UpdateSnapshotUi(EcSnapshot snap)
        {
            _lastSnapshot = snap;
            _lblLevelValue.Text = EcSnapshot.DescribeLevel(snap.BacklightLevel);
            _lblLevelValue.ForeColor = snap.IsLevelRecognized ? SuccessColor : WarnColor;

            _lblTimeoutValue.Text = EcSnapshot.DescribeTimeout(snap.BacklightTimeout);
            _lblTimeoutValue.ForeColor = snap.IsTimeoutRecognized ? SuccessColor : WarnColor;

            if (snap.IsLevelRecognized && snap.IsTimeoutRecognized)
            {
                _lblNotice.Text = "Verifikasi cocok dengan peta register IP3 xN39 (Wujie 14 / Workplus).";
                _lblNotice.ForeColor = SuccessColor;
            }
            else
            {
                _lblNotice.Text = "Ada nilai register di luar pola standar — cek log sebelum menulis!";
                _lblNotice.ForeColor = WarnColor;
            }

            if (snap.BacklightTimeout == PawnIoEc.TIMEOUT_ALWAYS_ON)
                _rbAlwaysOn.Checked = true;
            else if (snap.BacklightTimeout == PawnIoEc.TIMEOUT_30S)
                _rb30s.Checked = true;
            else if (snap.BacklightTimeout == PawnIoEc.TIMEOUT_1M)
                _rb1m.Checked = true;
        }

        private void OnReadClick(object sender, EventArgs e)
        {
            if (!CheckPrerequisites()) return;
            if (!ConfirmBoardIfUnexpected()) return;

            bool pawnIoReady = false;
            try
            {
                string startState, startErr;
                if (!HardwareInfo.EnsurePawnIoReady(_info.PawnIoInstanceId, 5000, out startState, out startErr))
                    throw new InvalidOperationException("Gagal mengaktifkan PawnIO: " + (startErr ?? "alasan tidak diketahui"));
                pawnIoReady = true;
                AppendLog("PawnIO status: " + startState);

                string modPath = PawnIoEc.FindModulePath();
                using (PawnIoEc ec = PawnIoEc.Open(modPath, false))
                {
                    AppendLog(string.Format("PawnIO terbuka (v0x{0:X8}), modul LpcACPIEC.bin terverifikasi.", ec.DriverVersion));
                    EcSnapshot snap = ec.ReadSnapshot();
                    UpdateSnapshotUi(snap);
                    AppendLog("Trace EC: " + ec.LastReadTrace);
                    AppendLog(string.Format("Baca EC selesai -> 0x09=0x{0:X2} ({1}), 0x34=0x{2:X2} ({3})",
                        snap.BacklightLevel, EcSnapshot.DescribeLevel(snap.BacklightLevel),
                        snap.BacklightTimeout, EcSnapshot.DescribeTimeout(snap.BacklightTimeout)));
                }
            }
            catch (Exception ex)
            {
                AppendLog("ERROR: " + ex.Message);
                MessageBox.Show(ex.Message, "Gagal Membaca EC", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            finally
            {
                if (pawnIoReady)
                    MaybeAutoStopDriver();
                RefreshSystemInfo();
            }
        }

        private void OnApplyClick(object sender, EventArgs e)
        {
            byte target = PawnIoEc.TIMEOUT_ALWAYS_ON;
            if (_rb30s.Checked) target = PawnIoEc.TIMEOUT_30S;
            else if (_rb1m.Checked) target = PawnIoEc.TIMEOUT_1M;

            ApplyTimeoutValue(target);
        }

        private void OnRestoreClick(object sender, EventArgs e)
        {
            byte originalVal;
            if (!BackupStore.TryLoadOriginalTimeout(out originalVal))
            {
                MessageBox.Show("File backup ec_backup.txt belum tersedia.", "Tidak Ada Backup", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            ApplyTimeoutValue(originalVal);
        }

        private void ApplyTimeoutValue(byte target)
        {
            if (!CheckPrerequisites()) return;
            if (!ConfirmBoardIfUnexpected()) return;

            bool pawnIoReady = false;
            try
            {
                string startState, startErr;
                if (!HardwareInfo.EnsurePawnIoReady(_info.PawnIoInstanceId, 5000, out startState, out startErr))
                    throw new InvalidOperationException("Gagal mengaktifkan PawnIO: " + (startErr ?? "alasan tidak diketahui"));
                pawnIoReady = true;
                AppendLog("PawnIO status: " + startState);

                string modPath = PawnIoEc.FindModulePath();
                using (PawnIoEc ec = PawnIoEc.Open(modPath, false))
                {
                    EcSnapshot before = ec.ReadSnapshot();
                    UpdateSnapshotUi(before);
                    AppendLog(string.Format("Sebelum ubah -> 0x09=0x{0:X2}, 0x34=0x{1:X2}", before.BacklightLevel, before.BacklightTimeout));

                    if (!before.IsLevelRecognized || !before.IsTimeoutRecognized)
                    {
                        DialogResult dr = MessageBox.Show(
                            string.Format(
                                "PERINGATAN VERIFIKASI EC!\n\n" +
                                "Nilai saat ini berbeda dari pola standar IP3 xN39:\n" +
                                "  - EC 0x09 (kecerahan): 0x{0:X2} (umumnya 0x00, 0x5C, atau 0xB8)\n" +
                                "  - EC 0x34 (timeout):   0x{1:X2} (umumnya 0x00, 0x01, atau 0xFF)\n\n" +
                                "Apakah Anda yakin tetap ingin menulis EC 0x34 = 0x{2:X2}?\n" +
                                "(Disarankan klik NO dulu lalu kirim Log Diagnostik untuk dicek.)",
                                before.BacklightLevel, before.BacklightTimeout, target),
                            "Konfirmasi Keamanan EC",
                            MessageBoxButtons.YesNo,
                            MessageBoxIcon.Warning,
                            MessageBoxDefaultButton.Button2);
                        if (dr != DialogResult.Yes)
                        {
                            AppendLog("Dibatalkan oleh pengguna karena nilai EC tidak standar.");
                            return;
                        }
                    }

                    BackupStore.SaveOriginalTimeoutIfAbsent(before.BacklightTimeout, before.BacklightLevel);
                    byte afterTimeout = ec.WriteTimeoutAndVerify(target);
                    AppendLog("Trace Write: " + ec.LastWriteTrace);
                    AppendLog("Trace Readback 0x34: " + ec.LastReadTrace);
                    EcSnapshot after = new EcSnapshot();
                    after.BacklightLevel = ec.ReadRegister(PawnIoEc.REG_BACKLIGHT_LEVEL);
                    after.BacklightTimeout = afterTimeout;
                    after.Timestamp = DateTime.Now;
                    UpdateSnapshotUi(after);

                    if (afterTimeout == target)
                    {
                        AppendLog(string.Format("SUKSES: EC 0x34 diubah dari 0x{0:X2} menjadi 0x{1:X2} ({2}). Backup asli tersimpan di ec_backup.txt.",
                            before.BacklightTimeout, afterTimeout, EcSnapshot.DescribeTimeout(afterTimeout)));
                        MessageBox.Show(
                            "Berhasil!\n\n" +
                            "EC 0x34 sekarang: " + EcSnapshot.DescribeTimeout(afterTimeout) + "\n" +
                            "Nilai asli sudah disimpan di ec_backup.txt.\n\n" +
                            "Coba tunggu lebih dari 30 detik tanpa menyentuh keyboard untuk memastikan lampu tetap menyala.",
                            "Berhasil Diterapkan",
                            MessageBoxButtons.OK,
                            MessageBoxIcon.Information);
                    }
                    else
                    {
                        AppendLog(string.Format("PERINGATAN: Menulis 0x{0:X2} ke EC 0x34, tetapi terbaca kembali 0x{1:X2}.", target, afterTimeout));
                        MessageBox.Show(
                            string.Format("Nilai setelah ditulis terbaca 0x{0:X2} (bukan 0x{1:X2}). Firmware EC mungkin mengabaikan atau mengunci register tersebut.", afterTimeout, target),
                            "Hasil Tidak Sesuai",
                            MessageBoxButtons.OK,
                            MessageBoxIcon.Warning);
                    }
                }
            }
            catch (Exception ex)
            {
                AppendLog("ERROR: " + ex.Message);
                MessageBox.Show(ex.Message, "Gagal Mengubah EC", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            finally
            {
                if (pawnIoReady)
                    MaybeAutoStopDriver();
                RefreshSystemInfo();
            }
        }

        private void MaybeAutoStopDriver()
        {
            if (_chkAutoStop.Checked && _info.IsAdmin && _info.IsPawnIoInstalled)
            {
                string detail, stopErr;
                bool stopped = HardwareInfo.DisablePawnIoDevice(_info.PawnIoInstanceId, 5000, out detail, out stopErr);
                if (stopped)
                    AppendLog("Driver PawnIO dinonaktifkan kembali: " + detail);
                else
                    AppendLog("Gagal menonaktifkan PawnIO: " + (stopErr ?? "alasan tidak diketahui"));
            }
        }

        private void OnStopPawnIoClick(object sender, EventArgs e)
        {
            if (!HardwareInfo.IsAdministrator())
            {
                MessageBox.Show("Butuh hak Administrator untuk mengaktifkan/menonaktifkan perangkat PawnIO.", "Butuh Admin", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            RefreshSystemInfo();
            if (!_info.IsPawnIoInstalled)
            {
                MessageBox.Show("Driver PawnIO belum terpasang.", "PawnIO Tidak Ditemukan", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            string detail, err;
            if (_info.IsPawnIoEnabled)
            {
                bool ok = HardwareInfo.DisablePawnIoDevice(_info.PawnIoInstanceId, 5000, out detail, out err);
                if (ok)
                    AppendLog("PawnIO dinonaktifkan: " + detail);
                else
                    AppendLog("Gagal menonaktifkan PawnIO: " + (err ?? "alasan tidak diketahui"));
            }
            else
            {
                bool ok = HardwareInfo.EnablePawnIoDevice(_info.PawnIoInstanceId, 5000, out detail, out err);
                if (ok)
                    AppendLog("PawnIO diaktifkan: " + detail);
                else
                    AppendLog("Gagal mengaktifkan PawnIO: " + (err ?? "alasan tidak diketahui"));
            }
            RefreshSystemInfo();
        }

        private void OnInstallPawnIo(object sender, EventArgs e)
        {
            string localSetup = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "deps", "PawnIO_setup.exe");
            if (File.Exists(localSetup))
            {
                try
                {
                    ProcessStartInfo psi = new ProcessStartInfo(localSetup);
                    psi.UseShellExecute = true;
                    Process.Start(psi);
                    AppendLog("Menjalankan deps\\PawnIO_setup.exe ...");
                }
                catch (Exception ex)
                {
                    AppendLog("Gagal menjalankan PawnIO_setup.exe: " + ex.Message);
                }
                return;
            }

            string url = "https://github.com/namazso/PawnIO.Setup/releases/latest";
            DialogResult dr = MessageBox.Show(
                "Halaman rilis resmi PawnIO akan dibuka di browser:\n" + url + "\n\n" +
                "1. Unduh dan jalankan PawnIO_setup.exe (driver open-source bertanda tangan Microsoft, pengganti WinRing0).\n" +
                "2. Setelah selesai terpasang, kembali ke aplikasi ini dan klik \"Restart sbg Admin\".\n\n" +
                "Catatan: PawnIO menggunakan StartType=Manual dan aplikasi ini otomatis menghentikannya setelah selesai menulis EC.\n" +
                "Buka halaman unduhan sekarang?",
                "Pasang Driver PawnIO",
                MessageBoxButtons.YesNo,
                MessageBoxIcon.Information);
            if (dr == DialogResult.Yes)
            {
                try
                {
                    Process.Start(url);
                    AppendLog("Membuka halaman resmi PawnIO: " + url);
                }
                catch (Exception ex)
                {
                    AppendLog("Gagal membuka browser: " + ex.Message);
                }
            }
        }

        private void OnElevateClick(object sender, EventArgs e)
        {
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo(Application.ExecutablePath);
                psi.Verb = "runas";
                psi.UseShellExecute = true;
                Process.Start(psi);
                CleanupTrayIcon();
                _allowCloseNow = true;
                Close();
            }
            catch (Exception ex)
            {
                AppendLog("Elevasi dibatalkan atau gagal: " + ex.Message);
            }
        }

        private void OnCopyLogClick(object sender, EventArgs e)
        {
            string full = _info.SummaryText() + "\r\n---\r\n" + _txtLog.Text;
            Clipboard.SetText(full);
            AppendLog("Log diagnostik disalin ke clipboard.");
        }

        private void ApplyBeatOptionsToUi()
        {
            if (_beatOptions.Mode == "pulse")
                _rbPulseMode.Checked = true;
            else
                _rbBeatMode.Checked = true;

            int sensTick = (int)Math.Round(_beatOptions.Sensitivity * 10f);
            if (sensTick < _tbSens.Minimum) sensTick = _tbSens.Minimum;
            if (sensTick > _tbSens.Maximum) sensTick = _tbSens.Maximum;
            _tbSens.Value = sensTick;
            _lblSensVal.Text = string.Format(CultureInfo.InvariantCulture, "{0:F1}x", sensTick / 10f);

            int minTick = (int)Math.Round(_beatOptions.MinLevel * 100f);
            if (minTick < _tbMin.Minimum) minTick = _tbMin.Minimum;
            if (minTick > _tbMin.Maximum) minTick = _tbMin.Maximum;
            _tbMin.Value = minTick;
            _lblMinVal.Text = minTick.ToString() + "%";
        }

        private void OnBeatParamsChanged(object sender, EventArgs e)
        {
            if (_rbPulseMode == null || _tbSens == null || _tbMin == null || _lblSensVal == null || _lblMinVal == null)
                return;

            string mode = _rbPulseMode.Checked ? "pulse" : "beat";
            float sens = _tbSens.Value / 10f;
            float minLevel = _tbMin.Value / 100f;

            _beatOptions.SetMode(mode);
            _beatOptions.SetSensitivity(sens);
            _beatOptions.SetMinLevel(minLevel);

            _lblSensVal.Text = string.Format(CultureInfo.InvariantCulture, "{0:F1}x", sens);
            _lblMinVal.Text = _tbMin.Value.ToString() + "%";
        }

        private void SetBeatStatus(string text, Color color)
        {
            _lblBeatStatus.Text = text;
            _lblBeatStatus.ForeColor = color;
        }

        private void SetBeatBarDuty(byte duty)
        {
            int maxW = _pnlBeatBarBg.ClientSize.Width;
            int w = (int)Math.Round(duty * maxW / (double)PawnIoLpcIo.DUTY_MAX);
            if (w < 0) w = 0;
            if (w > maxW) w = maxW;
            _pnlBeatBarFill.Width = w;
        }

        private void SetBeatUiRunning(bool running)
        {
            _btnStartBeat.Enabled = !running;
            _btnStopBeat.Enabled = running;
            if (_miTrayStopBeat != null) _miTrayStopBeat.Enabled = running;

            // Nonaktifkan kontrol EC lain yang dapat bentrok selama Mode Beat berjalan.
            _btnRead.Enabled = !running;
            _btnApply.Enabled = !running;
            _btnRestore.Enabled = !running && BackupStore.HasBackup();
            _btnInstallPawnIo.Enabled = !running;
            _btnElevate.Enabled = !running && !_info.IsAdmin;
            _btnStopPawnIo.Enabled = !running && _info.IsAdmin && _info.IsPawnIoInstalled;
            _rbAlwaysOn.Enabled = !running;
            _rb30s.Enabled = !running;
            _rb1m.Enabled = !running;
            _chkAutoStop.Enabled = !running;
        }

        private void RefreshSystemInfoSafe()
        {
            if (IsDisposed || !IsHandleCreated) return;
            try
            {
                BeginInvoke(new Action(delegate()
                {
                    if (!IsDisposed)
                        RefreshSystemInfo();
                }));
            }
            catch { }
        }

        private void AppendLogSafe(string msg)
        {
            if (IsDisposed || !IsHandleCreated) return;
            try
            {
                BeginInvoke(new Action<string>(delegate(string m)
                {
                    if (!IsDisposed)
                        AppendLog(m);
                }), msg);
            }
            catch { }
        }

        private void OnStartBeatClick(object sender, EventArgs e)
        {
            if (_beatRunning) return;

            RefreshSystemInfo();
            if (!_info.IsPawnIoInstalled)
            {
                MessageBox.Show(
                    "Driver PawnIO belum terpasang.\n\n" +
                    "Klik \"Pasang PawnIO\" terlebih dahulu, lalu coba \"Mulai Beat\" lagi.",
                    "PawnIO Belum Terpasang",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Information);
                return;
            }

            if (!HardwareInfo.IsAdministrator())
            {
                string mode = _rbPulseMode.Checked ? "pulse" : "beat";
                string sens = (_tbSens.Value / 10f).ToString("F1", CultureInfo.InvariantCulture);
                int minPct = _tbMin.Value;
                string args = string.Format(CultureInfo.InvariantCulture, "--beat-gui {0} --sens {1} --min {2}", mode, sens, minPct);

                try
                {
                    ProcessStartInfo psi = new ProcessStartInfo(Application.ExecutablePath, args);
                    psi.Verb = "runas";
                    psi.UseShellExecute = true;
                    Process.Start(psi);
                    CleanupTrayIcon();
                    _allowCloseNow = true;
                    Close();
                }
                catch (Exception ex)
                {
                    AppendLog("Elevasi untuk Mode Beat dibatalkan atau gagal: " + ex.Message);
                    SetBeatStatus("Dibatalkan (butuh Admin)", WarnColor);
                }
                return;
            }

            StartBeatInternal();
        }

        private void StartBeatInternal()
        {
            if (_beatRunning) return;

            RefreshSystemInfo();
            if (!_info.IsPawnIoInstalled)
            {
                SetBeatStatus("PawnIO belum terpasang", DangerColor);
                AppendLog("ERROR: Driver PawnIO belum terpasang.");
                return;
            }
            if (!_info.IsSupportedBoard)
            {
                SetBeatStatus("Motherboard tidak cocok", DangerColor);
                AppendLog("ERROR: Motherboard \"" + _info.BoardProduct + "\" bukan ARN39. Mode Beat dibatalkan.");
                return;
            }

            OnBeatParamsChanged(null, EventArgs.Empty);
            _beatCancelled = false;
            _exitRequested = false;
            _closeAfterBeatStop = false;
            _trayBalloonShown = false;
            _beatRunning = true;
            _beatUiCount = 0;
            _lastBeatUiTick = 0;
            SetBeatUiRunning(true);
            SetBeatStatus("Mengaktifkan PawnIO & validasi EC...", AccentColor);
            SetTrayState(true, "WorkplusBacklight — Mode Beat aktif (PawnIO menyala)");

            DeviceInfo infoSnapshot = _info;
            _beatThread = new Thread(delegate()
            {
                BeatRunResult result = BeatEngine.RunBeatSession(
                    infoSnapshot,
                    _beatOptions,
                    delegate() { return _beatCancelled; },
                    true, // selalu nonaktifkan PawnIO saat Mode Beat berhenti/error/ditutup
                    delegate(string msg)
                    {
                        AppendLogSafe(msg);
                        if (msg != null &&
                            (msg.StartsWith("PawnIO status:", StringComparison.Ordinal) ||
                             msg.StartsWith("PawnIO dinonaktifkan:", StringComparison.Ordinal) ||
                             msg.StartsWith("Gagal menonaktifkan PawnIO:", StringComparison.Ordinal) ||
                             msg.StartsWith("VALIDASI LOLOS:", StringComparison.Ordinal) ||
                             msg.StartsWith("ERROR", StringComparison.Ordinal)))
                        {
                            RefreshSystemInfoSafe();
                        }
                    },
                    delegate(BeatFrame bf)
                    {
                        if (bf.IsBeat)
                            Interlocked.Increment(ref _beatUiCount);

                        long now = Environment.TickCount & 0x7FFFFFFF;
                        if (bf.IsBeat || Math.Abs(now - _lastBeatUiTick) >= 80)
                        {
                            _lastBeatUiTick = now;
                            if (IsDisposed || !IsHandleCreated) return;
                            try
                            {
                                byte dutyCopy = bf.Duty;
                                bool beatCopy = bf.IsBeat;
                                BeginInvoke(new Action(delegate()
                                {
                                    if (IsDisposed || !_beatRunning) return;
                                    SetBeatBarDuty(dutyCopy);
                                    SetBeatStatus(
                                        string.Format("Berjalan — 0x{0:X2} ({1} beat){2}", dutyCopy, _beatUiCount, beatCopy ? " •" : ""),
                                        SuccessColor);
                                }));
                            }
                            catch { }
                        }
                    });

                if (!IsDisposed && IsHandleCreated)
                {
                    try
                    {
                        BeginInvoke(new Action<BeatRunResult>(OnBeatFinished), result);
                    }
                    catch { }
                }
            });
            _beatThread.IsBackground = true;
            _beatThread.Name = "BeatWorker";
            _beatThread.Start();
        }

        private void OnStopBeatClick(object sender, EventArgs e)
        {
            if (!_beatRunning) return;
            _closeAfterBeatStop = false;
            _exitRequested = false;
            RequestStopBeat("Menghentikan Mode Beat...");
        }

        private void OnBeatFinished(BeatRunResult result)
        {
            _beatRunning = false;
            _beatThread = null;
            SetBeatBarDuty(0);
            RefreshSystemInfo();
            SetBeatUiRunning(false);
            SetTrayState(false, "WorkplusBacklight — Mode Beat berhenti");

            bool restoreFailed = result.RestoreAttempted && !result.RestoreSucceeded;
            if (restoreFailed)
            {
                // Jangan keluar diam-diam bila restore gagal; selalu tampilkan jendela dan error.
                _closeAfterBeatStop = false;
                _exitRequested = false;
                RestoreFromTray();
                SetBeatStatus("GAGAL restore DCR1/GPCRA1!", DangerColor);
                MessageBox.Show(
                    "PERINGATAN: Mode Beat berhenti, tetapi pemulihan register DCR1/GPCRA1 GAGAL setelah 2 percobaan.\n\n" +
                    "Silakan cek Log Diagnostik.\n" +
                    "Status PawnIO: " + (result.PawnIoDisabled ? ("dinonaktifkan (" + result.PawnIoDisableNote + ")") : ("gagal nonaktif (" + result.PawnIoDisableNote + ")")),
                    "Restore Register Gagal",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Error);
                return;
            }

            if (result.ExitCode == 0)
            {
                string note = result.PawnIoDisabled ? " • PawnIO off" : " • cek log PawnIO";
                SetBeatStatus("Berhenti — dipulihkan" + note, SuccessColor);
            }
            else
            {
                SetBeatStatus("Gagal/berhenti (kode " + result.ExitCode + ")", DangerColor);
                if (!string.IsNullOrEmpty(result.ErrorMessage) && !_closeAfterBeatStop)
                {
                    RestoreFromTray();
                    MessageBox.Show(result.SummaryMessage, "Mode Beat Berhenti", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                }
            }

            if (_closeAfterBeatStop)
            {
                _allowCloseNow = true;
                CleanupTrayIcon();
                Close();
            }
            else if (!Visible)
            {
                RestoreFromTray();
            }
        }
    }
}
