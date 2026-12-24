using System;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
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

        private readonly Color BgColor = Color.FromArgb(24, 26, 32);
        private readonly Color CardColor = Color.FromArgb(34, 37, 46);
        private readonly Color BorderColor = Color.FromArgb(56, 61, 74);
        private readonly Color TextColor = Color.FromArgb(236, 239, 244);
        private readonly Color MutedColor = Color.FromArgb(164, 173, 190);
        private readonly Color AccentColor = Color.FromArgb(76, 154, 255);
        private readonly Color SuccessColor = Color.FromArgb(95, 211, 141);
        private readonly Color WarnColor = Color.FromArgb(247, 198, 99);
        private readonly Color DangerColor = Color.FromArgb(242, 109, 109);

        public MainForm()
        {
            Text = "Workplus Backlight Controller (IP3 ARN39)";
            ClientSize = new Size(624, 628);
            StartPosition = FormStartPosition.CenterScreen;
            BackColor = BgColor;
            ForeColor = TextColor;
            Font = new Font("Segoe UI", 9.5f, FontStyle.Regular);
            FormBorderStyle = FormBorderStyle.FixedSingle;
            MaximizeBox = false;

            BuildUi();
            RefreshSystemInfo();
            AppendLog("Aplikasi siap. Tidak ada perubahan EC yang dilakukan sampai Anda menekan \"Terapkan Mode\".");
            if (_info.IsVanguardInstalled)
            {
                AppendLog("Info: Riot Vanguard terdeteksi. Opsi \"Otomatis nonaktifkan PawnIO (pnputil)\" aktif secara bawaan agar driver tidak tetap aktif saat bermain.");
            }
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
            lbl.Size = new Size(140, 20);
            lbl.ForeColor = MutedColor;
            lbl.AutoEllipsis = true;
            parent.Controls.Add(lbl);

            valueLabel = new Label();
            valueLabel.Text = "-";
            valueLabel.Location = new Point(158, y);
            valueLabel.Size = new Size(valueWidth, 20);
            valueLabel.ForeColor = TextColor;
            valueLabel.Font = new Font("Segoe UI", 9.5f, FontStyle.Bold);
            valueLabel.AutoEllipsis = true;
            parent.Controls.Add(valueLabel);

            return lbl;
        }

        private void BuildUi()
        {
            Label lblHeader = new Label();
            lblHeader.Text = "Pengatur Backlight Keyboard — Advan Workplus";
            lblHeader.Location = new Point(20, 14);
            lblHeader.Size = new Size(584, 28);
            lblHeader.Font = new Font("Segoe UI", 14f, FontStyle.Bold);
            lblHeader.ForeColor = TextColor;
            Controls.Add(lblHeader);

            Label lblSub = new Label();
            lblSub.Text = "Mengatur register EC 0x34 (timeout lampu keyboard) via driver bertanda tangan PawnIO + LpcACPIEC";
            lblSub.Location = new Point(21, 43);
            lblSub.Size = new Size(584, 20);
            lblSub.Font = new Font("Segoe UI", 8.8f, FontStyle.Regular);
            lblSub.ForeColor = MutedColor;
            Controls.Add(lblSub);

            // Card 1: Hardware & Driver Status
            Panel cardHw = CreateCard(20, 72, 584, 158, "Informasi Laptop && Driver");
            AddInfoRow(cardHw, "Model Laptop", 36, 248, out _lblDevice);
            AddInfoRow(cardHw, "Motherboard", 58, 248, out _lblBoard);
            AddInfoRow(cardHw, "BIOS", 80, 248, out _lblBios);
            AddInfoRow(cardHw, "Hak Administrator", 102, 248, out _lblAdmin);
            AddInfoRow(cardHw, "Driver PawnIO", 124, 248, out _lblPawnIo);

            _btnInstallPawnIo = CreateButton("Pasang PawnIO", 422, 34, 146, 30, Color.FromArgb(48, 86, 138));
            _btnInstallPawnIo.Click += OnInstallPawnIo;
            cardHw.Controls.Add(_btnInstallPawnIo);
            _btnInstallPawnIo.BringToFront();

            _btnElevate = CreateButton("Restart sbg Admin", 422, 70, 146, 30, Color.FromArgb(90, 72, 36));
            _btnElevate.Click += OnElevateClick;
            cardHw.Controls.Add(_btnElevate);
            _btnElevate.BringToFront();

            _btnStopPawnIo = CreateButton("Nonaktifkan PawnIO", 422, 106, 146, 30, Color.FromArgb(62, 66, 78));
            _btnStopPawnIo.Click += OnStopPawnIoClick;
            cardHw.Controls.Add(_btnStopPawnIo);
            _btnStopPawnIo.BringToFront();

            // Card 2: Current EC State
            Panel cardEc = CreateCard(20, 240, 584, 108, "Status Embedded Controller (EC) Saat Ini");
            AddInfoRow(cardEc, "Kecerahan (EC 0x09)", 36, 248, out _lblLevelValue);
            AddInfoRow(cardEc, "Timeout (EC 0x34)", 60, 248, out _lblTimeoutValue);

            _lblNotice = new Label();
            _lblNotice.Text = "Klik \"Baca Status EC\" untuk memverifikasi register sebelum mengubah pengaturan.";
            _lblNotice.Location = new Point(14, 84);
            _lblNotice.Size = new Size(392, 18);
            _lblNotice.Font = new Font("Segoe UI", 8.2f, FontStyle.Regular);
            _lblNotice.ForeColor = MutedColor;
            _lblNotice.AutoEllipsis = true;
            cardEc.Controls.Add(_lblNotice);

            _btnRead = CreateButton("Baca Status EC", 422, 40, 146, 36, Color.FromArgb(48, 86, 138));
            _btnRead.Click += OnReadClick;
            cardEc.Controls.Add(_btnRead);
            _btnRead.BringToFront();

            // Card 3: Mode Selection
            Panel cardMode = CreateCard(20, 358, 584, 132, "Mode Timeout Backlight");

            _rbAlwaysOn = new RadioButton();
            _rbAlwaysOn.Text = "Selalu Nyala (0xFF) — tidak mati otomatis";
            _rbAlwaysOn.Location = new Point(18, 36);
            _rbAlwaysOn.Size = new Size(390, 22);
            _rbAlwaysOn.Checked = true;
            _rbAlwaysOn.ForeColor = TextColor;
            cardMode.Controls.Add(_rbAlwaysOn);

            _rb30s = new RadioButton();
            _rb30s.Text = "30 Detik (0x00) — bawaan pabrik";
            _rb30s.Location = new Point(18, 60);
            _rb30s.Size = new Size(390, 22);
            _rb30s.ForeColor = TextColor;
            cardMode.Controls.Add(_rb30s);

            _rb1m = new RadioButton();
            _rb1m.Text = "1 Menit (0x01)";
            _rb1m.Location = new Point(18, 84);
            _rb1m.Size = new Size(390, 22);
            _rb1m.ForeColor = TextColor;
            cardMode.Controls.Add(_rb1m);

            _chkAutoStop = new CheckBox();
            _chkAutoStop.Text = "Otomatis nonaktifkan PawnIO (pnputil) setelah selesai (aman untuk game/anti-cheat)";
            _chkAutoStop.Location = new Point(18, 108);
            _chkAutoStop.Size = new Size(550, 18);
            _chkAutoStop.Checked = true;
            _chkAutoStop.Font = new Font("Segoe UI", 8.2f, FontStyle.Regular);
            _chkAutoStop.ForeColor = MutedColor;
            cardMode.Controls.Add(_chkAutoStop);

            _btnApply = CreateButton("Terapkan Mode", 422, 34, 146, 34, Color.FromArgb(42, 128, 82));
            _btnApply.Click += OnApplyClick;
            cardMode.Controls.Add(_btnApply);
            _btnApply.BringToFront();

            _btnRestore = CreateButton("Kembalikan Asli", 422, 72, 146, 30, Color.FromArgb(72, 66, 86));
            _btnRestore.Click += OnRestoreClick;
            cardMode.Controls.Add(_btnRestore);
            _btnRestore.BringToFront();

            // Log area
            Label lblLog = new Label();
            lblLog.Text = "Log Diagnostik";
            lblLog.Location = new Point(22, 500);
            lblLog.Size = new Size(200, 18);
            lblLog.Font = new Font("Segoe UI", 9f, FontStyle.Bold);
            lblLog.ForeColor = MutedColor;
            Controls.Add(lblLog);

            _btnCopyLog = CreateButton("Salin Log", 504, 496, 100, 24, Color.FromArgb(48, 52, 64));
            _btnCopyLog.Font = new Font("Segoe UI", 8f, FontStyle.Regular);
            _btnCopyLog.Click += OnCopyLogClick;
            Controls.Add(_btnCopyLog);
            _btnCopyLog.BringToFront();

            _txtLog = new TextBox();
            _txtLog.Location = new Point(20, 524);
            _txtLog.Size = new Size(584, 90);
            _txtLog.Multiline = true;
            _txtLog.ReadOnly = true;
            _txtLog.ScrollBars = ScrollBars.Vertical;
            _txtLog.BackColor = Color.FromArgb(18, 20, 25);
            _txtLog.ForeColor = Color.FromArgb(204, 212, 224);
            _txtLog.Font = new Font("Consolas", 8.5f);
            _txtLog.BorderStyle = BorderStyle.FixedSingle;
            Controls.Add(_txtLog);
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

            _btnElevate.Enabled = !_info.IsAdmin;
            _btnStopPawnIo.Text = _info.IsPawnIoEnabled ? "Nonaktifkan PawnIO" : "Aktifkan PawnIO";
            _btnStopPawnIo.Enabled = _info.IsAdmin && _info.IsPawnIoInstalled;
            _btnRestore.Enabled = BackupStore.HasBackup();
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
    }
}
