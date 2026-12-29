using System;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace WorkplusBacklight
{
    static class Program
    {
        [DllImport("kernel32.dll")]
        private static extern bool AttachConsole(int dwProcessId);

        [DllImport("kernel32.dll")]
        private static extern bool AllocConsole();

        private const int ATTACH_PARENT_PROCESS = -1;
        private static volatile bool _cancelPwmTest = false;

        [STAThread]
        static int Main(string[] args)
        {
            if (args != null && args.Length > 0)
            {
                string first = args[0].Trim().ToLowerInvariant();
                if (first == "--beat-gui")
                {
                    string mode;
                    float sens, minLevel;
                    int intervalMs;
                    BeatEngine.ParseBeatArgs(args, out mode, out sens, out minLevel, out intervalMs);
                    BeatOptions opts = new BeatOptions();
                    opts.SetMode(mode);
                    opts.SetSensitivity(sens);
                    opts.SetMinLevel(minLevel);
                    opts.IntervalMs = intervalMs;

                    Application.EnableVisualStyles();
                    Application.SetCompatibleTextRenderingDefault(false);
                    Application.Run(new MainForm(opts, true));
                    return 0;
                }

                if (!AttachConsole(ATTACH_PARENT_PROCESS))
                {
                    AllocConsole();
                }
                return RunCli(args);
            }

            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new MainForm());
            return 0;
        }

        private static int RunCli(string[] args)
        {
            string cmd = args[0].Trim().ToLowerInvariant();
            bool keepDriver = false;
            bool force = false;

            foreach (string a in args)
            {
                string low = a.Trim().ToLowerInvariant();
                if (low == "--keep-driver") keepDriver = true;
                if (low == "--force") force = true;
            }

            if (cmd == "--help" || cmd == "-h" || cmd == "/?")
            {
                Console.WriteLine("Workplus Backlight Controller (IP3 ARN39)");
                Console.WriteLine("Penggunaan:");
                Console.WriteLine("  WorkplusBacklight.exe                      (buka GUI)");
                Console.WriteLine("  WorkplusBacklight.exe --info               (tampilkan info laptop & driver, tanpa EC)");
                Console.WriteLine("  WorkplusBacklight.exe --status             (baca register EC 0x09 & 0x34, butuh Admin+PawnIO)");
                Console.WriteLine("  WorkplusBacklight.exe --diag-pwm           (diagnostik read-only EC ITE IT5570 via LpcIO.bin)");
                Console.WriteLine("  WorkplusBacklight.exe --test-pwm           (tes terkontrol PWM ~3,5 dtk & pulihkan GPCRA1/DCR1)");
                Console.WriteLine("  WorkplusBacklight.exe --audio-test         (tes meter bass WASAPI loopback 5 dtk, tanpa Admin/EC)");
                Console.WriteLine("  WorkplusBacklight.exe --beat [beat|pulse]  (mode ikuti beat lagu; Ctrl+C berhenti + restore + off PawnIO)");
                Console.WriteLine("    Opsi --beat: --sens 1.0  --min 0  --interval 40  --keep-driver");
                Console.WriteLine("  WorkplusBacklight.exe --set always         (ubah EC 0x34 = 0xFF selalu nyala)");
                Console.WriteLine("  WorkplusBacklight.exe --set 30s            (ubah EC 0x34 = 0x00 mati 30 detik)");
                Console.WriteLine("  WorkplusBacklight.exe --set 1m             (ubah EC 0x34 = 0x01 mati 1 menit)");
                Console.WriteLine("  WorkplusBacklight.exe --set 0xXX           (ubah EC 0x34 = byte hex tertentu)");
                Console.WriteLine("  WorkplusBacklight.exe --restore            (kembalikan nilai dari ec_backup.txt)");
                Console.WriteLine("  WorkplusBacklight.exe --stop-driver        (nonaktifkan perangkat PawnIO via pnputil)");
                Console.WriteLine("  WorkplusBacklight.exe --enable-driver      (aktifkan perangkat PawnIO via pnputil)");
                Console.WriteLine("Opsi tambahan: --keep-driver, --force");
                return 0;
            }

            DeviceInfo info = HardwareInfo.Collect();
            if (cmd == "--info")
            {
                Console.WriteLine(info.SummaryText());
                Console.WriteLine("Board ARN39 didukung: " + (info.IsSupportedBoard ? "Ya" : "Tidak"));
                string mod = PawnIoEc.FindModulePath();
                Console.WriteLine("Modul LpcACPIEC.bin: " + (mod ?? "Tidak ditemukan"));
                Console.WriteLine("Backup tersedia: " + (BackupStore.HasBackup() ? BackupStore.BackupFilePath : "Belum ada"));
                return 0;
            }

            if (cmd == "--audio-test")
            {
                return RunAudioTest(args);
            }

            if (cmd == "--stop-driver" || cmd == "--disable-driver")
            {
                if (!info.IsAdmin)
                {
                    Console.WriteLine("ERROR: Butuh hak Administrator.");
                    return 2;
                }
                string detail, stopErr;
                bool ok = HardwareInfo.DisablePawnIoDevice(info.PawnIoInstanceId, 5000, out detail, out stopErr);
                Console.WriteLine(ok ? ("PawnIO dinonaktifkan: " + detail) : ("Gagal menonaktifkan PawnIO: " + (stopErr ?? "alasan tidak diketahui")));
                return ok ? 0 : 1;
            }

            if (cmd == "--enable-driver")
            {
                if (!info.IsAdmin)
                {
                    Console.WriteLine("ERROR: Butuh hak Administrator.");
                    return 2;
                }
                string detail, enErr;
                bool ok = HardwareInfo.EnablePawnIoDevice(info.PawnIoInstanceId, 5000, out detail, out enErr);
                Console.WriteLine(ok ? ("PawnIO diaktifkan: " + detail) : ("Gagal mengaktifkan PawnIO: " + (enErr ?? "alasan tidak diketahui")));
                return ok ? 0 : 1;
            }

            if (!info.IsPawnIoInstalled)
            {
                Console.WriteLine("ERROR: Driver PawnIO belum terpasang. Unduh dari https://github.com/namazso/PawnIO.Setup/releases/latest");
                return 3;
            }
            if (!info.IsAdmin)
            {
                Console.WriteLine("ERROR: Akses EC membutuhkan hak Administrator.");
                return 2;
            }
            if (!info.IsSupportedBoard && !force)
            {
                Console.WriteLine("ERROR: Motherboard \"" + info.BoardProduct + "\" bukan ARN39. Gunakan --force hanya jika Anda yakin.");
                return 4;
            }

            if (cmd == "--diag-pwm")
            {
                return RunDiagPwm(info, keepDriver);
            }
            if (cmd == "--test-pwm")
            {
                return RunTestPwm(info, keepDriver);
            }
            if (cmd == "--beat")
            {
                return RunBeatMode(info, args, force, keepDriver);
            }

            string modPath = PawnIoEc.FindModulePath();
            if (modPath == null)
            {
                Console.WriteLine("ERROR: File deps\\LpcACPIEC.bin tidak ditemukan.");
                return 5;
            }

            bool pawnIoReady = false;
            try
            {
                string startState, startErr;
                if (!HardwareInfo.EnsurePawnIoReady(info.PawnIoInstanceId, 5000, out startState, out startErr))
                    throw new InvalidOperationException("Gagal mengaktifkan PawnIO: " + (startErr ?? "alasan tidak diketahui"));
                pawnIoReady = true;
                Console.WriteLine("PawnIO status: " + startState);
                using (PawnIoEc ec = PawnIoEc.Open(modPath, false))
                {
                    if (cmd == "--status" || cmd == "--read")
                    {
                        EcSnapshot snap = ec.ReadSnapshot();
                        Console.WriteLine("Trace EC: " + ec.LastReadTrace);
                        Console.WriteLine(string.Format("EC 0x09 (kecerahan): 0x{0:X2} - {1}", snap.BacklightLevel, EcSnapshot.DescribeLevel(snap.BacklightLevel)));
                        Console.WriteLine(string.Format("EC 0x34 (timeout):   0x{0:X2} - {1}", snap.BacklightTimeout, EcSnapshot.DescribeTimeout(snap.BacklightTimeout)));
                        Console.WriteLine("Pola IP3 xN39 cocok: " + ((snap.IsLevelRecognized && snap.IsTimeoutRecognized) ? "Ya" : "PERINGATAN - cek nilai di atas"));
                        return 0;
                    }

                    byte target;
                    if (cmd == "--set")
                    {
                        if (args.Length < 2)
                        {
                            Console.WriteLine("ERROR: Argumen --set butuh nilai: always, 30s, 1m, atau 0xXX.");
                            return 1;
                        }
                        if (!TryParseTimeoutArg(args[1], out target))
                        {
                            Console.WriteLine("ERROR: Nilai tidak dikenal: " + args[1]);
                            return 1;
                        }
                    }
                    else if (cmd == "--restore")
                    {
                        if (!BackupStore.TryLoadOriginalTimeout(out target))
                        {
                            Console.WriteLine("ERROR: File ec_backup.txt tidak ditemukan.");
                            return 1;
                        }
                    }
                    else
                    {
                        Console.WriteLine("ERROR: Perintah tidak dikenal: " + cmd + ". Gunakan --help.");
                        return 1;
                    }

                    EcSnapshot before = ec.ReadSnapshot();
                    Console.WriteLine(string.Format("Sebelum: 0x09=0x{0:X2}, 0x34=0x{1:X2}", before.BacklightLevel, before.BacklightTimeout));
                    if ((!before.IsLevelRecognized || !before.IsTimeoutRecognized) && !force)
                    {
                        Console.WriteLine("PERINGATAN: Nilai EC saat ini tidak sesuai pola standar IP3 xN39. Menulis dibatalkan demi keamanan.");
                        Console.WriteLine("Periksa dulu dengan --status; gunakan --force hanya jika sudah diverifikasi.");
                        return 6;
                    }

                    BackupStore.SaveOriginalTimeoutIfAbsent(before.BacklightTimeout, before.BacklightLevel);
                    byte after = ec.WriteTimeoutAndVerify(target);
                    Console.WriteLine("Trace Write: " + ec.LastWriteTrace);
                    Console.WriteLine("Trace Readback 0x34: " + ec.LastReadTrace);
                    Console.WriteLine(string.Format("Sesudah: 0x34=0x{0:X2} ({1})", after, EcSnapshot.DescribeTimeout(after)));
                    return after == target ? 0 : 7;
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine("ERROR: " + ex.Message);
                return 10;
            }
            finally
            {
                if (!keepDriver && pawnIoReady)
                {
                    string detail, stopErr;
                    if (HardwareInfo.DisablePawnIoDevice(info.PawnIoInstanceId, 5000, out detail, out stopErr))
                    {
                        Console.WriteLine("PawnIO dinonaktifkan: " + detail);
                    }
                    else
                    {
                        Console.WriteLine("Gagal menonaktifkan PawnIO: " + (stopErr ?? "alasan tidak diketahui"));
                    }
                }
            }
        }

        private static int RunDiagPwm(DeviceInfo info, bool keepDriver)
        {
            string lpcPath = PawnIoLpcIo.FindModulePath();
            if (lpcPath == null)
            {
                Console.WriteLine("ERROR: File deps\\LpcIO.bin tidak ditemukan.");
                return 5;
            }

            bool pawnIoReady = false;
            try
            {
                string startState, startErr;
                if (!HardwareInfo.EnsurePawnIoReady(info.PawnIoInstanceId, 5000, out startState, out startErr))
                    throw new InvalidOperationException("Gagal mengaktifkan PawnIO: " + (startErr ?? "alasan tidak diketahui"));
                pawnIoReady = true;
                Console.WriteLine("PawnIO status: " + startState);

                using (PawnIoLpcIo lpc = PawnIoLpcIo.Open(lpcPath))
                {
                    Console.WriteLine(string.Format("PawnIO terbuka (v0x{0:X8}), LpcIO.bin SHA-256 terverifikasi: {1}",
                        lpc.DriverVersion, lpc.ModuleHash));

                    PwmDiagResult diag = lpc.RunReadOnlyDiagnostic();
                    foreach (PwmSlotProbe p in diag.Probes)
                    {
                        if (p.ReadSucceeded)
                        {
                            Console.WriteLine(string.Format(
                                "Probe slot {0} (0x{1:X2}/0x{2:X2}): ChipID=0x{3:X2} 0x{4:X2}, Rev=0x{5:X2}",
                                p.Slot, p.Port, p.Port + 1, p.ChipId1, p.ChipId2, p.ChipRevision));
                        }
                        else
                        {
                            Console.WriteLine(string.Format(
                                "Probe slot {0} (0x{1:X2}/0x{2:X2}): gagal ({3})",
                                p.Slot, p.Port, p.Port + 1, p.ErrorMessage));
                        }
                    }

                    if (!diag.MatchedIt5570)
                    {
                        Console.WriteLine("DITOLAK: Chip EC ITE IT5570 (0x55 0x70) tidak ditemukan. Tidak ada register PWM yang dibaca/ditulis.");
                        return 8;
                    }

                    Console.WriteLine(string.Format("COCOK: ITE IT{0:X2}{1:X2} rev 0x{2:X2} di slot {3} (0x{4:X2}/0x{5:X2})",
                        diag.ChipId1, diag.ChipId2, diag.ChipRevision, diag.SelectedSlot, diag.SelectedPort, diag.SelectedPort + 1));
                    Console.WriteLine(string.Format("  KBLT   (0x0409): 0x{0:X2} ({1})", diag.Kblt, EcSnapshot.DescribeLevel(diag.Kblt)));
                    Console.WriteLine(string.Format("  GPCRA1 (0x1611): 0x{0:X2} ({1})", diag.Gpcra1, diag.PwmMuxActive ? "PWM mode" : "GPIO/non-PWM mode"));
                    Console.WriteLine(string.Format("  CTR0   (0x1801): 0x{0:X2} ({1})", diag.Ctr0, (int)diag.Ctr0));
                    Console.WriteLine(string.Format("  DCR1   (0x1803): 0x{0:X2} ({1}%, estimasi terhadap CTR0+1)", diag.Dcr1, diag.BrightnessPercent));
                    Console.WriteLine(string.Format("  ZTIER  (0x1823): 0x{0:X2} (PCCE={1})", diag.Ztier, diag.PcceEnabled ? "1" : "0"));
                    Console.WriteLine("Mode diagnostik read-only selesai: tidak ada register EC/PWM yang ditulis.");
                    return 0;
                }
            }
            catch (TimeoutException ex)
            {
                Console.WriteLine("ERROR: " + ex.Message);
                return 9;
            }
            catch (Exception ex)
            {
                Console.WriteLine("ERROR: " + ex.Message);
                return 10;
            }
            finally
            {
                if (!keepDriver && pawnIoReady)
                {
                    string detail, stopErr;
                    if (HardwareInfo.DisablePawnIoDevice(info.PawnIoInstanceId, 5000, out detail, out stopErr))
                    {
                        Console.WriteLine("PawnIO dinonaktifkan: " + detail);
                    }
                    else
                    {
                        Console.WriteLine("Gagal menonaktifkan PawnIO: " + (stopErr ?? "alasan tidak diketahui"));
                    }
                }
            }
        }

        private static bool SleepCancellable(int totalMs)
        {
            return BeatEngine.SleepCancellable(totalMs, delegate() { return _cancelPwmTest; });
        }

        private static bool RestorePwmRegisters(PawnIoLpcIo lpc, int slot, byte origDcr1, byte origGpcra1)
        {
            return BeatEngine.RestorePwmRegisters(lpc, slot, origDcr1, origGpcra1, delegate(string m) { Console.WriteLine(m); });
        }

        private static int RunTestPwm(DeviceInfo info, bool keepDriver)
        {
            string lpcPath = PawnIoLpcIo.FindModulePath();
            if (lpcPath == null)
            {
                Console.WriteLine("ERROR: File deps\\LpcIO.bin tidak ditemukan.");
                return 5;
            }

            _cancelPwmTest = false;
            ConsoleCancelEventHandler cancelHandler = delegate(object sender, ConsoleCancelEventArgs e)
            {
                e.Cancel = true;
                _cancelPwmTest = true;
                Console.WriteLine("\nPembatalan (Ctrl+C) diminta — menghentikan pola dan memulihkan register...");
            };
            Console.CancelKeyPress += cancelHandler;

            bool pawnIoReady = false;
            int exitCode = 0;

            try
            {
                string startState, startErr;
                if (!HardwareInfo.EnsurePawnIoReady(info.PawnIoInstanceId, 5000, out startState, out startErr))
                    throw new InvalidOperationException("Gagal mengaktifkan PawnIO: " + (startErr ?? "alasan tidak diketahui"));
                pawnIoReady = true;
                Console.WriteLine("PawnIO status: " + startState);

                using (PawnIoLpcIo lpc = PawnIoLpcIo.Open(lpcPath))
                {
                    Console.WriteLine(string.Format("PawnIO terbuka (v0x{0:X8}), LpcIO.bin SHA-256 terverifikasi: {1}",
                        lpc.DriverVersion, lpc.ModuleHash));

                    PwmDiagResult diag = lpc.RunReadOnlyDiagnostic();
                    foreach (PwmSlotProbe p in diag.Probes)
                    {
                        if (p.ReadSucceeded)
                        {
                            Console.WriteLine(string.Format(
                                "Probe slot {0} (0x{1:X2}/0x{2:X2}): ChipID=0x{3:X2} 0x{4:X2}, Rev=0x{5:X2}",
                                p.Slot, p.Port, p.Port + 1, p.ChipId1, p.ChipId2, p.ChipRevision));
                        }
                        else
                        {
                            Console.WriteLine(string.Format(
                                "Probe slot {0} (0x{1:X2}/0x{2:X2}): gagal ({3})",
                                p.Slot, p.Port, p.Port + 1, p.ErrorMessage));
                        }
                    }

                    string invalidReason;
                    if (!PawnIoLpcIo.ValidateForPwmTest(diag, out invalidReason))
                    {
                        Console.WriteLine("DITOLAK (sebelum ada penulisan apa pun): " + invalidReason);
                        exitCode = 8;
                        return exitCode;
                    }

                    Console.WriteLine(string.Format(
                        "VALIDASI LOLOS: ITE IT{0:X2}{1:X2} rev 0x{2:X2} slot {3} (0x{4:X2}/0x{5:X2})",
                        diag.ChipId1, diag.ChipId2, diag.ChipRevision, diag.SelectedSlot, diag.SelectedPort, diag.SelectedPort + 1));
                    Console.WriteLine(string.Format(
                        "Awal -> KBLT=0x{0:X2}, GPCRA1=0x{1:X2}, CTR0=0x{2:X2}, DCR1=0x{3:X2}, ZTIER=0x{4:X2}",
                        diag.Kblt, diag.Gpcra1, diag.Ctr0, diag.Dcr1, diag.Ztier));

                    int slot = diag.SelectedSlot;
                    byte origGpcra1 = diag.Gpcra1;
                    byte origDcr1 = diag.Dcr1;
                    byte pwmGpcra1 = (byte)((origGpcra1 & ~PawnIoLpcIo.GPCRA_MODE_MASK) | PawnIoLpcIo.GPCRA_PWM_MODE);
                    bool restoreOk = false;
                    bool testFailed = false;

                    Console.WriteLine(string.Format(
                        "Mulai tes PWM (~3,5 dtk; tekan Ctrl+C untuk batal aman). GPCRA1 paksa PWM = 0x{0:X2} (bit luar 0xC0 dipertahankan).",
                        pwmGpcra1));

                    try
                    {
                        // Paksa mode PWM sambil mempertahankan bit di luar mask 0xC0.
                        lpc.WritePwmRegister(slot, PawnIoLpcIo.REG_GPCRA1, pwmGpcra1);

                        // 1. DCR1 = 0x5C selama 700 ms
                        if (!_cancelPwmTest)
                        {
                            lpc.WritePwmRegister(slot, PawnIoLpcIo.REG_DCR1, PawnIoLpcIo.DUTY_DIM);
                            if (SleepCancellable(700))
                            {
                                byte rbDim = lpc.ReadPwmRegister(slot, PawnIoLpcIo.REG_DCR1);
                                Console.WriteLine(string.Format("Langkah 1 (Redup 0x5C, 700ms): read-back DCR1=0x{0:X2}", rbDim));
                            }
                        }

                        // 2. DCR1 = 0xB8 selama 700 ms
                        if (!_cancelPwmTest)
                        {
                            lpc.WritePwmRegister(slot, PawnIoLpcIo.REG_DCR1, PawnIoLpcIo.DUTY_MAX);
                            if (SleepCancellable(700))
                            {
                                byte rbMax = lpc.ReadPwmRegister(slot, PawnIoLpcIo.REG_DCR1);
                                Console.WriteLine(string.Format("Langkah 2 (Terang 0xB8, 700ms): read-back DCR1=0x{0:X2}", rbMax));
                            }
                        }

                        // 3. Fade turun 0xB8 -> 0x00 (~1000 ms, 20 langkah x 50 ms)
                        const int fadeSteps = 20;
                        if (!_cancelPwmTest)
                        {
                            Console.WriteLine("Langkah 3 (Fade turun 0xB8 -> 0x00, ~1 dtk)...");
                            for (int i = 1; i <= fadeSteps; i++)
                            {
                                if (_cancelPwmTest) break;
                                byte duty = (byte)Math.Round(PawnIoLpcIo.DUTY_MAX * (fadeSteps - i) / (double)fadeSteps);
                                lpc.WritePwmRegister(slot, PawnIoLpcIo.REG_DCR1, duty);
                                if (!SleepCancellable(50)) break;
                            }
                            if (!_cancelPwmTest)
                            {
                                byte rbLow = lpc.ReadPwmRegister(slot, PawnIoLpcIo.REG_DCR1);
                                Console.WriteLine(string.Format("  Selesai fade turun: read-back DCR1=0x{0:X2}", rbLow));
                            }
                        }

                        // 4. Fade naik 0x00 -> 0xB8 (~1000 ms, 20 langkah x 50 ms)
                        if (!_cancelPwmTest)
                        {
                            Console.WriteLine("Langkah 4 (Fade naik 0x00 -> 0xB8, ~1 dtk)...");
                            for (int i = 1; i <= fadeSteps; i++)
                            {
                                if (_cancelPwmTest) break;
                                byte duty = (byte)Math.Round(PawnIoLpcIo.DUTY_MAX * i / (double)fadeSteps);
                                lpc.WritePwmRegister(slot, PawnIoLpcIo.REG_DCR1, duty);
                                if (!SleepCancellable(50)) break;
                            }
                            if (!_cancelPwmTest)
                            {
                                byte rbUp = lpc.ReadPwmRegister(slot, PawnIoLpcIo.REG_DCR1);
                                Console.WriteLine(string.Format("  Selesai fade naik: read-back DCR1=0x{0:X2}", rbUp));
                            }
                        }
                    }
                    catch (TimeoutException ex)
                    {
                        testFailed = true;
                        exitCode = 9;
                        Console.WriteLine("ERROR (mutex/timeout, menghentikan tes & langsung restore): " + ex.Message);
                    }
                    catch (Exception ex)
                    {
                        testFailed = true;
                        exitCode = 10;
                        Console.WriteLine("ERROR di tengah tes (menghentikan tes & langsung restore): " + ex.Message);
                    }
                    finally
                    {
                        restoreOk = RestorePwmRegisters(lpc, slot, origDcr1, origGpcra1);
                    }

                    if (!restoreOk)
                    {
                        exitCode = 11;
                    }
                    else if (_cancelPwmTest && !testFailed)
                    {
                        Console.WriteLine("Tes dibatalkan oleh Ctrl+C; register asli sudah dipulihkan.");
                        exitCode = 130;
                    }
                    else if (!testFailed)
                    {
                        Console.WriteLine("Tes PWM selesai dan register asli sudah dipulihkan. (KBLT/CTR0/ZTIER tidak pernah diubah.)");
                        exitCode = 0;
                    }
                    return exitCode;
                }
            }
            catch (TimeoutException ex)
            {
                Console.WriteLine("ERROR: " + ex.Message);
                return 9;
            }
            catch (Exception ex)
            {
                Console.WriteLine("ERROR: " + ex.Message);
                return 10;
            }
            finally
            {
                Console.CancelKeyPress -= cancelHandler;
                if (!keepDriver && pawnIoReady)
                {
                    string detail, stopErr;
                    if (HardwareInfo.DisablePawnIoDevice(info.PawnIoInstanceId, 5000, out detail, out stopErr))
                    {
                        Console.WriteLine("PawnIO dinonaktifkan: " + detail);
                    }
                    else
                    {
                        Console.WriteLine("Gagal menonaktifkan PawnIO: " + (stopErr ?? "alasan tidak diketahui"));
                    }
                }
            }
        }

        private static string RenderBar(byte duty)
        {
            int filled = (int)Math.Round(duty * 16.0 / PawnIoLpcIo.DUTY_MAX);
            if (filled < 0) filled = 0;
            if (filled > 16) filled = 16;
            return new string('#', filled) + new string('-', 16 - filled);
        }

        private static int RunAudioTest(string[] args)
        {
            string mode;
            float sens, minLevel;
            int intervalMs;
            BeatEngine.ParseBeatArgs(args, out mode, out sens, out minLevel, out intervalMs);

            _cancelPwmTest = false;
            ConsoleCancelEventHandler cancelHandler = delegate(object sender, ConsoleCancelEventArgs e)
            {
                e.Cancel = true;
                _cancelPwmTest = true;
            };
            Console.CancelKeyPress += cancelHandler;

            try
            {
                using (WasapiLoopback audio = WasapiLoopback.OpenDefault())
                {
                    Console.WriteLine("WASAPI loopback aktif: " + audio.FormatDescription);
                    Console.WriteLine(string.Format("Mode={0}, Sens={1:F2}, Min={2:F0}%, Interval={3}ms (5 detik, tanpa akses EC)",
                        mode, sens, minLevel * 100f, intervalMs));

                    BassBeatDetector det = new BassBeatDetector(audio.SampleRate, audio.Channels, mode, sens, minLevel);
                    System.Diagnostics.Stopwatch swTotal = System.Diagnostics.Stopwatch.StartNew();
                    System.Diagnostics.Stopwatch swTick = System.Diagnostics.Stopwatch.StartNew();
                    System.Diagnostics.Stopwatch swPrint = System.Diagnostics.Stopwatch.StartNew();
                    int beats = 0;
                    int framesSeen = 0;
                    byte maxDuty = 0;
                    int audioPollMs = intervalMs < 15 ? intervalMs : 15;

                    while (!_cancelPwmTest && swTotal.ElapsedMilliseconds < 5000)
                    {
                        float[] samples;
                        bool silent;
                        int frames = audio.ReadAvailableSamples(out samples, out silent);
                        double dt = swTick.Elapsed.TotalMilliseconds;
                        if (frames > 0 || dt >= intervalMs)
                        {
                            swTick.Restart();
                            framesSeen += frames;
                            BeatFrame bf = det.ProcessFloatSamples(samples, frames, dt, silent);
                            if (bf.IsBeat) beats++;
                            if (bf.Duty > maxDuty) maxDuty = bf.Duty;
                            if (bf.IsBeat || swPrint.ElapsedMilliseconds >= 250)
                            {
                                swPrint.Restart();
                                Console.WriteLine(string.Format(
                                    "[{0,4}ms] [{1}] DCR1=0x{2:X2} bass={3:F3} raw={4:F3}{5}",
                                    swTotal.ElapsedMilliseconds, RenderBar(bf.Duty), bf.Duty,
                                    bf.BassRms, bf.RawRms, bf.IsBeat ? " BEAT!" : ""));
                            }
                        }

                        SleepCancellable(audioPollMs);
                    }

                    Console.WriteLine(string.Format("Selesai audio-test: frames={0}, beats={1}, maxDuty=0x{2:X2}",
                        framesSeen, beats, maxDuty));
                    return 0;
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine("ERROR audio-test: " + ex.Message);
                return 10;
            }
            finally
            {
                Console.CancelKeyPress -= cancelHandler;
            }
        }

        private static int RunBeatMode(DeviceInfo info, string[] args, bool forceBoard, bool keepDriver)
        {
            string mode;
            float sens, minLevel;
            int intervalMs;
            BeatEngine.ParseBeatArgs(args, out mode, out sens, out minLevel, out intervalMs);

            BeatOptions opts = new BeatOptions();
            opts.SetMode(mode);
            opts.SetSensitivity(sens);
            opts.SetMinLevel(minLevel);
            opts.IntervalMs = intervalMs;
            opts.ForceBoard = forceBoard;

            _cancelPwmTest = false;
            ConsoleCancelEventHandler cancelHandler = delegate(object sender, ConsoleCancelEventArgs e)
            {
                e.Cancel = true;
                _cancelPwmTest = true;
                Console.WriteLine("\nBerhenti (Ctrl+C) — memulihkan register asli dan menonaktifkan PawnIO...");
            };
            Console.CancelKeyPress += cancelHandler;

            Console.WriteLine("Penting: tekan Ctrl+C untuk berhenti sebelum bermain game anti-cheat (Valorant/Battlefield).");
            System.Diagnostics.Stopwatch swPrint = System.Diagnostics.Stopwatch.StartNew();
            int beats = 0;

            try
            {
                BeatRunResult res = BeatEngine.RunBeatSession(
                    info,
                    opts,
                    delegate() { return _cancelPwmTest; },
                    !keepDriver,
                    delegate(string msg) { Console.WriteLine(msg); },
                    delegate(BeatFrame bf)
                    {
                        if (bf.IsBeat) beats++;
                        if (bf.IsBeat || swPrint.ElapsedMilliseconds >= 500)
                        {
                            swPrint.Restart();
                            Console.WriteLine(string.Format(
                                "[{0}] DCR1=0x{1:X2} bass={2:F3} beats={3}{4}",
                                RenderBar(bf.Duty), bf.Duty, bf.BassRms, beats, bf.IsBeat ? " BEAT!" : ""));
                        }
                    });
                return res.ExitCode;
            }
            finally
            {
                Console.CancelKeyPress -= cancelHandler;
            }
        }

        private static bool TryParseTimeoutArg(string raw, out byte val)
        {
            val = 0;
            string s = raw.Trim().ToLowerInvariant();
            if (s == "always" || s == "on" || s == "never" || s == "selalu" || s == "-1")
            {
                val = PawnIoEc.TIMEOUT_ALWAYS_ON;
                return true;
            }
            if (s == "30s" || s == "0")
            {
                val = PawnIoEc.TIMEOUT_30S;
                return true;
            }
            if (s == "1m" || s == "60s" || s == "1")
            {
                val = PawnIoEc.TIMEOUT_1M;
                return true;
            }
            if (s.StartsWith("0x"))
            {
                return byte.TryParse(s.Substring(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out val);
            }
            return false;
        }
    }
}
