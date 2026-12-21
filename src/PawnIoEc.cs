using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace WorkplusBacklight
{
    public class EcSnapshot
    {
        public byte BacklightLevel;
        public byte BacklightTimeout;
        public DateTime Timestamp;

        public bool IsLevelRecognized
        {
            get
            {
                return BacklightLevel == 0x00 || BacklightLevel == 0x5C || BacklightLevel == 0xB8;
            }
        }

        public bool IsTimeoutRecognized
        {
            get
            {
                return BacklightTimeout == 0x00 || BacklightTimeout == 0x01 || BacklightTimeout == 0xFF;
            }
        }

        public static string DescribeLevel(byte val)
        {
            if (val == 0x00) return "Mati (0x00)";
            if (val == 0x5C) return "Redup / Sedang (0x5C)";
            if (val == 0xB8) return "Terang / Maksimal (0xB8)";
            return string.Format("Nilai tidak standar (0x{0:X2})", val);
        }

        public static string DescribeTimeout(byte val)
        {
            if (val == 0xFF) return "Selalu Nyala / Tanpa Batas (0xFF)";
            if (val == 0x00) return "30 Detik (0x00)";
            if (val == 0x01) return "1 Menit (0x01)";
            return string.Format("Nilai kustom / belum dikenal (0x{0:X2} / {1})", val, (int)val);
        }
    }

    public sealed class PawnIoEc : IDisposable
    {
        public const byte REG_BACKLIGHT_LEVEL = 0x09;
        public const byte REG_BACKLIGHT_TIMEOUT = 0x34;

        public const byte TIMEOUT_30S = 0x00;
        public const byte TIMEOUT_1M = 0x01;
        public const byte TIMEOUT_ALWAYS_ON = 0xFF;

        private const ushort EC_DATA_PORT = 0x62;
        private const ushort EC_CMD_PORT = 0x66;
        private const byte EC_CMD_READ = 0x80;
        private const byte EC_CMD_WRITE = 0x81;
        private const byte EC_STATUS_OBF = 0x01;
        private const byte EC_STATUS_IBF = 0x02;

        // PawnIO.Modules 0.2.12 LpcACPIEC.bin SHA256
        public const string EXPECTED_MODULE_SHA256 =
            "C38FD116E7AFF4D1FDB0A494E296BE0A6708E5A22FC72F14587442FB7F8F7906";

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
        private const int EC_WAIT_SLEEP_MS = 5;
        private const int EC_READ_MAX_ATTEMPTS = 5;
        private const int EC_READ_IDLE_TIMEOUT_MS = 15;
        private const int EC_READ_SPIN_TIMEOUT_MS = 50;
        private const int EC_WRITE_MAX_ATTEMPTS = 5;
        private const int EC_WRITE_IDLE_TIMEOUT_MS = 15;
        private const int EC_WRITE_SPIN_TIMEOUT_MS = 50;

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
        private readonly byte[] _readInBuf;
        private readonly byte[] _readOutBuf;
        private readonly byte[] _writeInBuf;
        public uint DriverVersion { get; private set; }
        public string LastReadTrace { get; private set; }
        public string LastWriteTrace { get; private set; }

        private PawnIoEc()
        {
            _readInBuf = new byte[FN_NAME_LENGTH + 8];
            byte[] readName = Encoding.ASCII.GetBytes("ioctl_pio_read");
            Buffer.BlockCopy(readName, 0, _readInBuf, 0, readName.Length);
            _readOutBuf = new byte[8];

            _writeInBuf = new byte[FN_NAME_LENGTH + 16];
            byte[] writeName = Encoding.ASCII.GetBytes("ioctl_pio_write");
            Buffer.BlockCopy(writeName, 0, _writeInBuf, 0, writeName.Length);

            LastReadTrace = string.Empty;
            LastWriteTrace = string.Empty;
        }

        public static string FindModulePath()
        {
            string baseDir = AppDomain.CurrentDomain.BaseDirectory;
            string[] candidates = new string[]
            {
                Path.Combine(baseDir, "deps", "LpcACPIEC.bin"),
                Path.Combine(baseDir, "LpcACPIEC.bin"),
                Path.Combine(Environment.CurrentDirectory, "deps", "LpcACPIEC.bin"),
                Path.Combine(Environment.CurrentDirectory, "LpcACPIEC.bin")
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

        public static PawnIoEc Open(string modulePath, bool allowUnverifiedHash)
        {
            if (string.IsNullOrEmpty(modulePath) || !File.Exists(modulePath))
                throw new FileNotFoundException("File modul LpcACPIEC.bin tidak ditemukan di folder deps\\.");

            byte[] blob = File.ReadAllBytes(modulePath);
            string actualHash = ComputeSha256(blob);
            if (!allowUnverifiedHash && !string.Equals(actualHash, EXPECTED_MODULE_SHA256, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException(
                    "SHA256 modul LpcACPIEC.bin tidak cocok dengan versi resmi 0.2.12.\n" +
                    "Ditemukan: " + actualHash + "\n" +
                    "Diharapkan: " + EXPECTED_MODULE_SHA256);
            }

            PawnIoEc ec = new PawnIoEc();
            int openErr;
            SafeFileHandle handle = TryOpenDevice(out openErr);
            if (handle == null || handle.IsInvalid)
            {
                throw new Win32Exception(openErr, "Gagal membuka perangkat driver PawnIO (Pastikan berjalan sebagai Administrator dan PawnIO sudah terpasang). Kode: " + openErr);
            }
            ec._handle = handle;

            try
            {
                byte[] verBuf = new byte[4];
                uint retBytes = 0;
                if (DeviceIoControl(ec._handle, IOCTL_PIO_VERSION, null, 0, verBuf, 4, out retBytes, IntPtr.Zero) && retBytes == 4)
                {
                    ec.DriverVersion = BitConverter.ToUInt32(verBuf, 0);
                }

                if (!DeviceIoControl(ec._handle, IOCTL_PIO_LOAD_BINARY, blob, (uint)blob.Length, null, 0, out retBytes, IntPtr.Zero))
                {
                    int err = Marshal.GetLastWin32Error();
                    throw new Win32Exception(err, "Gagal memuat modul LpcACPIEC.bin ke driver PawnIO. Kode: " + err);
                }

                return ec;
            }
            catch
            {
                ec.Dispose();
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

        private Mutex AcquireEcMutex()
        {
            bool createdNew;
            Mutex mutex = new Mutex(false, @"Global\Access_EC", out createdNew);
            bool acquired = false;
            try
            {
                try
                {
                    acquired = mutex.WaitOne(2500);
                }
                catch (AbandonedMutexException)
                {
                    acquired = true;
                }
                if (!acquired)
                    throw new TimeoutException("Tidak bisa memperoleh kunci akses EC (Global\\Access_EC) karena sedang dipakai aplikasi lain.");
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

        private static void WriteUInt64LowBytes(byte[] buf, int offset, ushort val)
        {
            buf[offset] = (byte)(val & 0xFF);
            buf[offset + 1] = (byte)((val >> 8) & 0xFF);
            buf[offset + 2] = 0;
            buf[offset + 3] = 0;
            buf[offset + 4] = 0;
            buf[offset + 5] = 0;
            buf[offset + 6] = 0;
            buf[offset + 7] = 0;
        }

        private byte ReadPortFast(ushort port)
        {
            WriteUInt64LowBytes(_readInBuf, FN_NAME_LENGTH, port);
            uint retBytes = 0;
            if (!DeviceIoControl(_handle, IOCTL_PIO_EXECUTE_FN, _readInBuf, (uint)_readInBuf.Length, _readOutBuf, (uint)_readOutBuf.Length, out retBytes, IntPtr.Zero))
            {
                int err = Marshal.GetLastWin32Error();
                throw new Win32Exception(err, string.Format("Gagal membaca port 0x{0:X2}. Kode: {1}", port, err));
            }
            if (retBytes < 8)
                throw new IOException(string.Format("Respons port 0x{0:X2} tidak lengkap ({1} byte).", port, retBytes));

            return _readOutBuf[0];
        }

        private void WritePortFast(ushort port, byte value)
        {
            WriteUInt64LowBytes(_writeInBuf, FN_NAME_LENGTH, port);
            WriteUInt64LowBytes(_writeInBuf, FN_NAME_LENGTH + 8, value);
            uint retBytes = 0;
            if (!DeviceIoControl(_handle, IOCTL_PIO_EXECUTE_FN, _writeInBuf, (uint)_writeInBuf.Length, null, 0, out retBytes, IntPtr.Zero))
            {
                int err = Marshal.GetLastWin32Error();
                throw new Win32Exception(err, string.Format("Gagal menulis port 0x{0:X2} = 0x{1:X2}. Kode: {2}", port, value, err));
            }
        }

        private static void RecordStatus(byte[] seq, ref int count, byte st)
        {
            if (count == 0 || seq[count - 1] != st)
            {
                if (count < seq.Length)
                {
                    seq[count] = st;
                    count++;
                }
            }
        }

        private static string FormatStatusSeq(byte[] seq, int count)
        {
            if (count <= 0) return "-";
            StringBuilder sb = new StringBuilder(count * 5);
            for (int i = 0; i < count; i++)
            {
                if (i > 0) sb.Append("->");
                sb.Append("0x");
                sb.Append(seq[i].ToString("X2"));
            }
            return sb.ToString();
        }

        private bool SpinWaitStatus(int timeoutMs, byte mask, byte expected, byte[] seq, ref int seqCount, out int polls, out byte lastStatus)
        {
            long freq = Stopwatch.Frequency;
            long deadline = Stopwatch.GetTimestamp() + (freq * timeoutMs) / 1000;
            polls = 0;
            lastStatus = 0;
            while (true)
            {
                byte st = ReadPortFast(EC_CMD_PORT);
                polls++;
                lastStatus = st;
                RecordStatus(seq, ref seqCount, st);
                if (st != 0xFF && (st & mask) == expected)
                    return true;
                if (Stopwatch.GetTimestamp() >= deadline)
                    return false;
            }
        }

        public byte ReadRegister(byte address)
        {
            StringBuilder trace = new StringBuilder();
            byte[] seq = new byte[16];
            long freq = Stopwatch.Frequency;

            for (int attempt = 1; attempt <= EC_READ_MAX_ATTEMPTS; attempt++)
            {
                using (Mutex mutex = AcquireEcMutex())
                {
                    ThreadPriority prevPriority = Thread.CurrentThread.Priority;
                    try
                    {
                        Thread.CurrentThread.Priority = ThreadPriority.Highest;

                        int idlePolls, cmdPolls, obfPolls;
                        byte idleSt, cmdSt;
                        int idleSeqCount = 0, cmdSeqCount = 0;
                        byte[] idleSeq = new byte[8];
                        byte[] cmdSeq = new byte[8];
                        int seqCount = 0;

                        // 1. Tunggu EC idle (IBF=0 & OBF=0) tanpa mencuri byte ACPI.sys
                        bool idleOk = SpinWaitStatus(EC_READ_IDLE_TIMEOUT_MS, (byte)(EC_STATUS_IBF | EC_STATUS_OBF), 0x00, idleSeq, ref idleSeqCount, out idlePolls, out idleSt);
                        if (!idleOk)
                        {
                            trace.AppendFormat("reg=0x{0:X2} a{1}: idle TIMEOUT ({2} polls, seq={3}); ",
                                address, attempt, idlePolls, FormatStatusSeq(idleSeq, idleSeqCount));
                            continue;
                        }

                        long t0 = Stopwatch.GetTimestamp();

                        // 2. Kirim command RD_EC (0x80) ke port 0x66
                        WritePortFast(EC_CMD_PORT, EC_CMD_READ);

                        // 3. Tunggu IBF=0 (spin ketat, tanpa Thread.Sleep)
                        bool cmdOk = SpinWaitStatus(EC_READ_SPIN_TIMEOUT_MS, EC_STATUS_IBF, 0x00, cmdSeq, ref cmdSeqCount, out cmdPolls, out cmdSt);
                        if (!cmdOk)
                        {
                            trace.AppendFormat("reg=0x{0:X2} a{1}: cmd-IBF TIMEOUT (init={2}, cmdSeq={3}, {4} polls); ",
                                address, attempt, FormatStatusSeq(idleSeq, idleSeqCount), FormatStatusSeq(cmdSeq, cmdSeqCount), cmdPolls);
                            continue;
                        }

                        // 4. Kirim alamat register ke port 0x62
                        WritePortFast(EC_DATA_PORT, address);

                        // 5. Spin ketat tunggu OBF=1 (tanpa Thread.Sleep agar tidak didahului ACPI.sys)
                        long obfDeadline = Stopwatch.GetTimestamp() + (freq * EC_READ_SPIN_TIMEOUT_MS) / 1000;
                        obfPolls = 0;
                        bool obfOk = false;
                        while (true)
                        {
                            byte st = ReadPortFast(EC_CMD_PORT);
                            obfPolls++;
                            RecordStatus(seq, ref seqCount, st);
                            if (st != 0xFF && (st & EC_STATUS_OBF) != 0)
                            {
                                obfOk = true;
                                break;
                            }
                            if (Stopwatch.GetTimestamp() >= obfDeadline)
                                break;
                        }

                        double elapsedMs = (Stopwatch.GetTimestamp() - t0) * 1000.0 / freq;

                        if (obfOk)
                        {
                            byte data = ReadPortFast(EC_DATA_PORT);
                            trace.AppendFormat("reg=0x{0:X2} a{1}: OK val=0x{2:X2} (init=0x{3:X2}, afterCmd=0x{4:X2}, obfSeq={5}, polls={6}, dt={7:F2}ms)",
                                address, attempt, data, idleSt, cmdSt, FormatStatusSeq(seq, seqCount), obfPolls, elapsedMs);
                            LastReadTrace = trace.ToString();
                            return data;
                        }

                        trace.AppendFormat("reg=0x{0:X2} a{1}: OBF TIMEOUT (init=0x{2:X2}, afterCmd=0x{3:X2}, obfSeq={4}, polls={5}, dt={6:F2}ms); ",
                            address, attempt, idleSt, cmdSt, FormatStatusSeq(seq, seqCount), obfPolls, elapsedMs);
                    }
                    finally
                    {
                        try { Thread.CurrentThread.Priority = prevPriority; } catch { }
                        mutex.ReleaseMutex();
                    }
                }

                if (attempt < EC_READ_MAX_ATTEMPTS)
                {
                    Thread.Sleep(EC_WAIT_SLEEP_MS);
                }
            }

            LastReadTrace = trace.ToString().TrimEnd();
            throw new TimeoutException("Timeout menunggu data EC OBF siap dibaca. Detail: " + LastReadTrace);
        }

        public void WriteRegister(byte address, byte value)
        {
            StringBuilder trace = new StringBuilder();
            long freq = Stopwatch.Frequency;

            for (int attempt = 1; attempt <= EC_WRITE_MAX_ATTEMPTS; attempt++)
            {
                bool retryIdle = false;
                using (Mutex mutex = AcquireEcMutex())
                {
                    ThreadPriority prevPriority = Thread.CurrentThread.Priority;
                    try
                    {
                        Thread.CurrentThread.Priority = ThreadPriority.Highest;

                        int idlePolls, cmdPolls, addrPolls, valPolls;
                        byte idleSt, cmdSt, addrSt, valSt;
                        int idleSeqCount = 0, cmdSeqCount = 0, addrSeqCount = 0, valSeqCount = 0;
                        byte[] idleSeq = new byte[8];
                        byte[] cmdSeq = new byte[8];
                        byte[] addrSeq = new byte[8];
                        byte[] valSeq = new byte[8];

                        // 1. Tunggu EC idle (IBF=0 & OBF=0) tanpa Thread.Sleep agar tidak menabrak ACPI.sys
                        bool idleOk = SpinWaitStatus(EC_WRITE_IDLE_TIMEOUT_MS, (byte)(EC_STATUS_IBF | EC_STATUS_OBF), 0x00, idleSeq, ref idleSeqCount, out idlePolls, out idleSt);
                        if (!idleOk)
                        {
                            trace.AppendFormat("reg=0x{0:X2}<=0x{1:X2} a{2}: idle TIMEOUT ({3} polls, seq={4}); ",
                                address, value, attempt, idlePolls, FormatStatusSeq(idleSeq, idleSeqCount));
                            // Aman diulang karena command WR_EC (0x81) belum dikirim
                            retryIdle = true;
                        }
                        else
                        {
                            long t0 = Stopwatch.GetTimestamp();

                            // 2. Kirim command WR_EC (0x81) ke port 0x66
                            WritePortFast(EC_CMD_PORT, EC_CMD_WRITE);

                            // 3. Spin ketat tunggu IBF=0 (tanpa Thread.Sleep)
                            bool cmdOk = SpinWaitStatus(EC_WRITE_SPIN_TIMEOUT_MS, EC_STATUS_IBF, 0x00, cmdSeq, ref cmdSeqCount, out cmdPolls, out cmdSt);
                            if (!cmdOk)
                            {
                                double dtFail = (Stopwatch.GetTimestamp() - t0) * 1000.0 / freq;
                                trace.AppendFormat("reg=0x{0:X2}<=0x{1:X2} a{2}: cmd-IBF TIMEOUT (init={3}, cmdSeq={4}, polls={5}, dt={6:F2}ms)",
                                    address, value, attempt, FormatStatusSeq(idleSeq, idleSeqCount), FormatStatusSeq(cmdSeq, cmdSeqCount), cmdPolls, dtFail);
                                LastWriteTrace = trace.ToString();
                                throw new TimeoutException("Timeout menunggu EC IBF kosong setelah WR_EC (0x81). Detail: " + LastWriteTrace);
                            }

                            // 4. Kirim alamat register ke port 0x62
                            WritePortFast(EC_DATA_PORT, address);

                            // 5. Spin ketat tunggu IBF=0 (tanpa Thread.Sleep)
                            bool addrOk = SpinWaitStatus(EC_WRITE_SPIN_TIMEOUT_MS, EC_STATUS_IBF, 0x00, addrSeq, ref addrSeqCount, out addrPolls, out addrSt);
                            if (!addrOk)
                            {
                                double dtFail = (Stopwatch.GetTimestamp() - t0) * 1000.0 / freq;
                                trace.AppendFormat("reg=0x{0:X2}<=0x{1:X2} a{2}: addr-IBF TIMEOUT (init={3}, afterCmd=0x{4:X2}, addrSeq={5}, polls={6}, dt={7:F2}ms)",
                                    address, value, attempt, FormatStatusSeq(idleSeq, idleSeqCount), cmdSt, FormatStatusSeq(addrSeq, addrSeqCount), addrPolls, dtFail);
                                LastWriteTrace = trace.ToString();
                                throw new TimeoutException("Timeout menunggu EC IBF kosong setelah alamat register. Detail: " + LastWriteTrace);
                            }

                            // 6. Kirim nilai byte ke port 0x62
                            WritePortFast(EC_DATA_PORT, value);

                            // 7. Spin ketat tunggu IBF=0 sampai EC selesai menerima nilai
                            bool valOk = SpinWaitStatus(EC_WRITE_SPIN_TIMEOUT_MS, EC_STATUS_IBF, 0x00, valSeq, ref valSeqCount, out valPolls, out valSt);
                            double elapsedMs = (Stopwatch.GetTimestamp() - t0) * 1000.0 / freq;
                            if (!valOk)
                            {
                                trace.AppendFormat("reg=0x{0:X2}<=0x{1:X2} a{2}: val-IBF TIMEOUT (init={3}, afterCmd=0x{4:X2}, afterAddr=0x{5:X2}, valSeq={6}, polls={7}, dt={8:F2}ms)",
                                    address, value, attempt, FormatStatusSeq(idleSeq, idleSeqCount), cmdSt, addrSt, FormatStatusSeq(valSeq, valSeqCount), valPolls, elapsedMs);
                                LastWriteTrace = trace.ToString();
                                throw new TimeoutException("Timeout menunggu EC IBF kosong setelah menulis nilai. Detail: " + LastWriteTrace);
                            }

                            trace.AppendFormat("reg=0x{0:X2}<=0x{1:X2} a{2}: OK (init=0x{3:X2}, afterCmd=0x{4:X2}[{5}], afterAddr=0x{6:X2}[{7}], afterVal=0x{8:X2}[{9}], polls={10}/{11}/{12}, dt={13:F2}ms)",
                                address, value, attempt, idleSt,
                                cmdSt, FormatStatusSeq(cmdSeq, cmdSeqCount),
                                addrSt, FormatStatusSeq(addrSeq, addrSeqCount),
                                valSt, FormatStatusSeq(valSeq, valSeqCount),
                                cmdPolls, addrPolls, valPolls, elapsedMs);
                            LastWriteTrace = trace.ToString();
                            return;
                        }
                    }
                    finally
                    {
                        try { Thread.CurrentThread.Priority = prevPriority; } catch { }
                        mutex.ReleaseMutex();
                    }
                }

                if (retryIdle && attempt < EC_WRITE_MAX_ATTEMPTS)
                {
                    Thread.Sleep(EC_WAIT_SLEEP_MS);
                }
            }

            LastWriteTrace = trace.ToString().TrimEnd();
            throw new TimeoutException("Timeout menunggu EC idle sebelum menulis register. Detail: " + LastWriteTrace);
        }

        public EcSnapshot ReadSnapshot()
        {
            EcSnapshot snap = new EcSnapshot();
            StringBuilder full = new StringBuilder();
            try
            {
                snap.BacklightLevel = ReadRegister(REG_BACKLIGHT_LEVEL);
                full.Append(LastReadTrace);
                snap.BacklightTimeout = ReadRegister(REG_BACKLIGHT_TIMEOUT);
                full.Append(" | ");
                full.Append(LastReadTrace);
                snap.Timestamp = DateTime.Now;
                LastReadTrace = full.ToString();
                return snap;
            }
            catch
            {
                if (full.Length > 0)
                {
                    full.Append(" | ");
                    full.Append(LastReadTrace);
                    LastReadTrace = full.ToString();
                }
                throw;
            }
        }

        public byte WriteTimeoutAndVerify(byte value)
        {
            WriteRegister(REG_BACKLIGHT_TIMEOUT, value);
            Thread.Sleep(50);
            return ReadRegister(REG_BACKLIGHT_TIMEOUT);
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
