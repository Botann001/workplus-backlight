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

        [STAThread]
        static int Main(string[] args)
        {
            if (args != null && args.Length > 0)
            {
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
