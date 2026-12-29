using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace WorkplusBacklight
{
    public class PwmSlotProbe
    {
        public int Slot;
        public ushort Port;
        public bool ReadSucceeded;
        public byte ChipId1;
        public byte ChipId2;
        public byte ChipRevision;
        public string ErrorMessage;
    }

    public class PwmDiagResult
    {
        public bool MatchedIt5570;
        public int SelectedSlot = -1;
        public ushort SelectedPort;
        public byte ChipId1;
        public byte ChipId2;
        public byte ChipRevision;
        public byte Kblt;
        public byte Gpcra1;
        public byte Ctr0;
        public byte Dcr1;
        public byte Ztier;
        public List<PwmSlotProbe> Probes = new List<PwmSlotProbe>();

        public bool PwmMuxActive
        {
            get { return (Gpcra1 & 0xC0) == 0x00; }
        }

        public bool PcceEnabled
        {
            get { return (Ztier & 0x02) != 0; }
        }

        public int BrightnessPercent
        {
            get
            {
                if (Ctr0 == 0) return 0;
                int pct = (int)Math.Round(Dcr1 * 100.0 / (Ctr0 + 1));
                if (pct < 0) return 0;
                if (pct > 100) return 100;
                return pct;
            }
        }
    }

    /// <summary>
    /// Akses EC ITE IT5570E melalui modul resmi PawnIO LpcIO.bin
    /// (akses indirect Super I/O di slot 0x2E atau 0x4E).
    /// --diag-pwm bersifat read-only; penulisan dibatasi hanya ke GPCRA1 (0x1611) dan DCR1 (0x1803).
    /// </summary>
    public sealed class PawnIoLpcIo : IDisposable
    {
        public const ushort REG_CHIP_ID_1 = 0x2000;
        public const ushort REG_CHIP_ID_2 = 0x2001;
        public const ushort REG_CHIP_VER  = 0x2002;

        public const ushort REG_KBLT   = 0x0409;
        public const ushort REG_GPCRA1 = 0x1611;
        public const ushort REG_CTR0   = 0x1801;
        public const ushort REG_DCR1   = 0x1803;
        public const ushort REG_ZTIER  = 0x1823;

        public const byte DUTY_OFF = 0x00;
        public const byte DUTY_DIM = 0x5C;
        public const byte DUTY_MAX = 0xB8;
        public const byte GPCRA_MODE_MASK = 0xC0;
        public const byte GPCRA_PWM_MODE  = 0x00;
        public const byte GPCRA_GPIO_MODE = 0x40;

        private const byte EXPECTED_CHIP_ID_1 = 0x55;
        private const byte EXPECTED_CHIP_ID_2 = 0x70;

        // PawnIO.Modules 0.2.12 LpcIO.bin SHA-256
        public const string EXPECTED_MODULE_SHA256 =
            "B3896A1CAB0D808FCA31FE2EBCAE045D59DAC690DA87B17C858BB8DA357EB45E";

        private const string ISABUS_MUTEX_NAME = @"Global\Access_ISABUS.HTP.Method";
        private const int ISABUS_MUTEX_TIMEOUT_MS = 2000;

        private const uint GENERIC_READ = 0x80000000;
        private const uint GENERIC_WRITE = 0x40000000;
        private const uint FILE_SHARE_READ = 0x00000001;
        private const uint FILE_SHARE_WRITE = 0x00000002;
        private const uint FILE_SHARE_DELETE = 0x00000004;
        private const uint OPEN_EXISTING = 3;

        // CTL_CODE(41394, func, METHOD_BUFFERED, FILE_ANY_ACCESS)
        private const uint IOCTL_PIO_LOAD_BINARY = (41394u << 16) | (0x821u << 2);
        private const uint IOCTL_PIO_EXECUTE_FN  = (41394u << 16) | (0x841u << 2);
        private const uint IOCTL_PIO_VERSION     = (41394u << 16) | (0x861u << 2);

        private const int FN_NAME_LENGTH = 32;

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern SafeFileHandle CreateFileW(
            string lpFileName,
            uint dwDesiredAccess,
            uint dwShareMode,
            IntPtr lpSecurityAttributes,
            uint dwCreationDisposition,
            uint dwFlagsAndAttributes,
            IntPtr hTemplateFile);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool DeviceIoControl(
            SafeFileHandle hDevice,
            uint dwIoControlCode,
            byte[] lpInBuffer,
            uint nInBufferSize,
            byte[] lpOutBuffer,
            uint nOutBufferSize,
            out uint lpBytesReturned,
            IntPtr lpOverlapped);

        private SafeFileHandle _handle;
        private bool _disposed;
        public uint DriverVersion { get; private set; }
        public string ModuleHash { get; private set; }

        private PawnIoLpcIo()
        {
        }

        public static string FindModulePath()
        {
            string baseDir = AppDomain.CurrentDomain.BaseDirectory;
            string[] candidates = new string[]
            {
                Path.Combine(baseDir, "deps", "LpcIO.bin"),
                Path.Combine(baseDir, "LpcIO.bin"),
                Path.Combine(Environment.CurrentDirectory, "deps", "LpcIO.bin"),
                Path.Combine(Environment.CurrentDirectory, "LpcIO.bin")
            };

            foreach (string path in candidates)
            {
                if (File.Exists(path))
                    return path;
            }
            return null;
        }

        public static string ComputeSha256(byte[] data)
        {
            using (SHA256 sha = SHA256.Create())
            {
                byte[] hash = sha.ComputeHash(data);
                StringBuilder sb = new StringBuilder(hash.Length * 2);
                foreach (byte b in hash)
                    sb.Append(b.ToString("X2"));
                return sb.ToString();
            }
        }

        public static PawnIoLpcIo Open(string modulePath)
        {
            if (string.IsNullOrEmpty(modulePath) || !File.Exists(modulePath))
                throw new FileNotFoundException("File modul LpcIO.bin tidak ditemukan di folder deps\\.");

            byte[] blob = File.ReadAllBytes(modulePath);
            string actualHash = ComputeSha256(blob);
            if (!string.Equals(actualHash, EXPECTED_MODULE_SHA256, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException(
                    "SHA-256 modul LpcIO.bin tidak cocok dengan versi resmi 0.2.12.\n" +
                    "Ditemukan: " + actualHash.ToLowerInvariant() + "\n" +
                    "Diharapkan: " + EXPECTED_MODULE_SHA256.ToLowerInvariant());
            }

            PawnIoLpcIo lpc = new PawnIoLpcIo();
            lpc.ModuleHash = actualHash.ToLowerInvariant();

            int openErr;
            SafeFileHandle handle = TryOpenDevice(out openErr);
            if (handle == null || handle.IsInvalid)
            {
                throw new Win32Exception(openErr, "Gagal membuka perangkat driver PawnIO (Pastikan berjalan sebagai Administrator dan PawnIO aktif). Kode: " + openErr);
            }
            lpc._handle = handle;

            try
            {
                byte[] verBuf = new byte[4];
                uint retBytes = 0;
                if (DeviceIoControl(lpc._handle, IOCTL_PIO_VERSION, null, 0, verBuf, 4, out retBytes, IntPtr.Zero) && retBytes == 4)
                {
                    lpc.DriverVersion = BitConverter.ToUInt32(verBuf, 0);
                }

                if (!DeviceIoControl(lpc._handle, IOCTL_PIO_LOAD_BINARY, blob, (uint)blob.Length, null, 0, out retBytes, IntPtr.Zero))
                {
                    int err = Marshal.GetLastWin32Error();
                    throw new Win32Exception(err, "Gagal memuat modul LpcIO.bin ke driver PawnIO. Kode: " + err);
                }

                return lpc;
            }
            catch
            {
                lpc.Dispose();
                throw;
            }
        }

        private static SafeFileHandle TryOpenDevice(out int lastError)
        {
            string[] paths = new string[]
            {
                @"\\.\GLOBALROOT\Device\PawnIO",
                @"\\.\PawnIO"
            };
            lastError = 0;
            foreach (string p in paths)
            {
                SafeFileHandle handle = CreateFileW(
                    p,
                    GENERIC_READ | GENERIC_WRITE,
                    FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
                    IntPtr.Zero,
                    OPEN_EXISTING,
                    0,
                    IntPtr.Zero);
                if (handle != null && !handle.IsInvalid)
                    return handle;
                lastError = Marshal.GetLastWin32Error();
                if (handle != null)
                    handle.Dispose();
            }
            return null;
        }

        private static Mutex AcquireIsaBusMutex()
        {
            bool createdNew;
            Mutex mutex = new Mutex(false, ISABUS_MUTEX_NAME, out createdNew);
            bool acquired = false;
            try
            {
                try
                {
                    acquired = mutex.WaitOne(ISABUS_MUTEX_TIMEOUT_MS);
                }
                catch (AbandonedMutexException)
                {
                    acquired = true;
                }
                if (!acquired)
                {
                    throw new TimeoutException(
                        "Timeout memperoleh mutex " + ISABUS_MUTEX_NAME +
                        " dalam " + ISABUS_MUTEX_TIMEOUT_MS + " ms. Diagnostik dibatalkan tanpa menyentuh port.");
                }
                return mutex;
            }
            catch
            {
                if (acquired)
                    mutex.ReleaseMutex();
                mutex.Dispose();
                throw;
            }
        }

        private void ExecuteVoid(string fnName, ulong[] args)
        {
            int inCount = args != null ? args.Length : 0;
            byte[] inBuf = new byte[FN_NAME_LENGTH + inCount * 8];
            byte[] nameBytes = Encoding.ASCII.GetBytes(fnName);
            Buffer.BlockCopy(nameBytes, 0, inBuf, 0, nameBytes.Length);
            for (int i = 0; i < inCount; i++)
            {
                Buffer.BlockCopy(BitConverter.GetBytes(args[i]), 0, inBuf, FN_NAME_LENGTH + i * 8, 8);
            }

            uint retBytes = 0;
            if (!DeviceIoControl(_handle, IOCTL_PIO_EXECUTE_FN, inBuf, (uint)inBuf.Length, null, 0, out retBytes, IntPtr.Zero))
            {
                int err = Marshal.GetLastWin32Error();
                throw new Win32Exception(err, string.Format("Gagal menjalankan {0}. Kode: {1}", fnName, err));
            }
        }

        private ulong ExecuteReadOne(string fnName, ulong[] args)
        {
            int inCount = args != null ? args.Length : 0;
            byte[] inBuf = new byte[FN_NAME_LENGTH + inCount * 8];
            byte[] nameBytes = Encoding.ASCII.GetBytes(fnName);
            Buffer.BlockCopy(nameBytes, 0, inBuf, 0, nameBytes.Length);
            for (int i = 0; i < inCount; i++)
            {
                Buffer.BlockCopy(BitConverter.GetBytes(args[i]), 0, inBuf, FN_NAME_LENGTH + i * 8, 8);
            }

            byte[] outBuf = new byte[8];
            uint retBytes = 0;
            if (!DeviceIoControl(_handle, IOCTL_PIO_EXECUTE_FN, inBuf, (uint)inBuf.Length, outBuf, (uint)outBuf.Length, out retBytes, IntPtr.Zero))
            {
                int err = Marshal.GetLastWin32Error();
                throw new Win32Exception(err, string.Format("Gagal menjalankan {0}. Kode: {1}", fnName, err));
            }
            if (retBytes < 8)
                throw new IOException(string.Format("Respons {0} tidak lengkap ({1} byte).", fnName, retBytes));

            return BitConverter.ToUInt64(outBuf, 0);
        }

        private void SelectSlot(int slot)
        {
            ExecuteVoid("ioctl_select_slot", new ulong[] { (ulong)slot });
        }

        private void SioOut(byte reg, byte value)
        {
            ExecuteVoid("ioctl_superio_outb", new ulong[] { reg, value });
        }

        private byte SioIn(byte reg)
        {
            return (byte)(ExecuteReadOne("ioctl_superio_inb", new ulong[] { reg }) & 0xFF);
        }

        // Hanya memakai selector Super I/O I2EC (0x2E/0x2F index 0x10/0x11/0x12) untuk membaca alamat EC.
        private byte ReadAbsRaw(ushort addr)
        {
            SioOut(0x2E, 0x11);
            SioOut(0x2F, (byte)(addr >> 8));
            SioOut(0x2E, 0x10);
            SioOut(0x2F, (byte)(addr & 0xFF));
            SioOut(0x2E, 0x12);
            return SioIn(0x2F);
        }

        // Guard keras: hanya izinkan tulis ke GPCRA1 (0x1611) atau DCR1 (0x1803).
        private void WriteAllowedPwmRegUnsafe(ushort addr, byte value)
        {
            if (addr != REG_GPCRA1 && addr != REG_DCR1)
            {
                throw new InvalidOperationException(
                    string.Format("Penulisan ke register 0x{0:X4} diblokir. Hanya GPCRA1 (0x1611) dan DCR1 (0x1803) yang diizinkan.", addr));
            }
            SioOut(0x2E, 0x11);
            SioOut(0x2F, (byte)(addr >> 8));
            SioOut(0x2E, 0x10);
            SioOut(0x2F, (byte)(addr & 0xFF));
            SioOut(0x2E, 0x12);
            SioOut(0x2F, value);
        }

        public static bool ValidateForPwmTest(PwmDiagResult diag, out string reason)
        {
            reason = null;
            if (diag == null || !diag.MatchedIt5570 || diag.ChipId1 != EXPECTED_CHIP_ID_1 || diag.ChipId2 != EXPECTED_CHIP_ID_2)
            {
                reason = "Chip EC ITE IT5570 (0x55 0x70) tidak cocok.";
                return false;
            }
            if (diag.Ctr0 != DUTY_MAX)
            {
                reason = string.Format("CTR0 (0x1801) = 0x{0:X2}, diharapkan 0xB8.", diag.Ctr0);
                return false;
            }
            if ((diag.Ztier & 0x02) == 0)
            {
                reason = string.Format("ZTIER (0x1823) = 0x{0:X2}, bit 1 (PCCE) tidak aktif.", diag.Ztier);
                return false;
            }
            if (diag.Kblt != DUTY_OFF && diag.Kblt != DUTY_DIM && diag.Kblt != DUTY_MAX)
            {
                reason = string.Format("KBLT (0x0409) = 0x{0:X2}, di luar nilai valid (0x00/0x5C/0xB8).", diag.Kblt);
                return false;
            }
            if (diag.Dcr1 > DUTY_MAX)
            {
                reason = string.Format("DCR1 (0x1803) = 0x{0:X2}, melebihi batas 0xB8.", diag.Dcr1);
                return false;
            }
            byte gpcraMode = (byte)(diag.Gpcra1 & GPCRA_MODE_MASK);
            if (gpcraMode != GPCRA_PWM_MODE && gpcraMode != GPCRA_GPIO_MODE)
            {
                reason = string.Format("Mode GPCRA1 (0x1611 & 0xC0) = 0x{0:X2}, di luar PWM (0x00) atau GPIO (0x40).", gpcraMode);
                return false;
            }
            return true;
        }

        // Pegang mutex Global\Access_ISABUS.HTP.Method hanya selama satu transaksi register utuh.
        public byte ReadPwmRegister(int slot, ushort addr)
        {
            using (Mutex mutex = AcquireIsaBusMutex())
            {
                try
                {
                    SelectSlot(slot);
                    return ReadAbsRaw(addr);
                }
                finally
                {
                    mutex.ReleaseMutex();
                }
            }
        }

        // Pegang mutex Global\Access_ISABUS.HTP.Method hanya selama satu transaksi register utuh.
        public void WritePwmRegister(int slot, ushort addr, byte value)
        {
            if (addr != REG_GPCRA1 && addr != REG_DCR1)
            {
                throw new InvalidOperationException(
                    string.Format("Penulisan ke register 0x{0:X4} diblokir. Hanya GPCRA1 (0x1611) dan DCR1 (0x1803) yang diizinkan.", addr));
            }
            using (Mutex mutex = AcquireIsaBusMutex())
            {
                try
                {
                    SelectSlot(slot);
                    WriteAllowedPwmRegUnsafe(addr, value);
                }
                finally
                {
                    mutex.ReleaseMutex();
                }
            }
        }

        public PwmDiagResult RunReadOnlyDiagnostic()
        {
            PwmDiagResult result = new PwmDiagResult();

            // Pegang mutex Global\Access_ISABUS.HTP.Method selama satu rangkaian transaksi indirect utuh.
            using (Mutex mutex = AcquireIsaBusMutex())
            {
                try
                {
                    for (int slot = 0; slot <= 1; slot++)
                    {
                        PwmSlotProbe probe = new PwmSlotProbe();
                        probe.Slot = slot;
                        probe.Port = (ushort)(slot == 0 ? 0x2E : 0x4E);
                        result.Probes.Add(probe);

                        try
                        {
                            SelectSlot(slot);
                            probe.ChipId1 = ReadAbsRaw(REG_CHIP_ID_1);
                            probe.ChipId2 = ReadAbsRaw(REG_CHIP_ID_2);
                            probe.ChipRevision = ReadAbsRaw(REG_CHIP_VER);
                            probe.ReadSucceeded = true;
                        }
                        catch (Exception ex)
                        {
                            probe.ErrorMessage = ex.Message;
                            continue;
                        }

                        // Hanya menerima chip ID persis 0x55 0x70 (ITE IT5570).
                        if (probe.ChipId1 == EXPECTED_CHIP_ID_1 && probe.ChipId2 == EXPECTED_CHIP_ID_2)
                        {
                            result.MatchedIt5570 = true;
                            result.SelectedSlot = slot;
                            result.SelectedPort = probe.Port;
                            result.ChipId1 = probe.ChipId1;
                            result.ChipId2 = probe.ChipId2;
                            result.ChipRevision = probe.ChipRevision;

                            result.Kblt = ReadAbsRaw(REG_KBLT);
                            result.Gpcra1 = ReadAbsRaw(REG_GPCRA1);
                            result.Ctr0 = ReadAbsRaw(REG_CTR0);
                            result.Dcr1 = ReadAbsRaw(REG_DCR1);
                            result.Ztier = ReadAbsRaw(REG_ZTIER);
                            break;
                        }
                    }

                    return result;
                }
                finally
                {
                    mutex.ReleaseMutex();
                }
            }
        }

        public void Dispose()
        {
            if (!_disposed)
            {
                _disposed = true;
                if (_handle != null && !_handle.IsInvalid)
                {
                    _handle.Dispose();
                    _handle = null;
                }
            }
        }
    }
}
