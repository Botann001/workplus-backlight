using System;
using System.Diagnostics;
using System.Globalization;
using System.Threading;

namespace WorkplusBacklight
{
    public sealed class BeatOptions
    {
        public volatile string Mode = "beat";
        public volatile float Sensitivity = 1.0f;
        public volatile float MinLevel = 0.0f;
        public int IntervalMs = 40;
        public bool ForceBoard = false;

        public void SetMode(string mode)
        {
            string m = string.IsNullOrEmpty(mode) ? "beat" : mode.Trim().ToLowerInvariant();
            Mode = (m == "pulse") ? "pulse" : "beat";
        }

        public void SetSensitivity(float sens)
        {
            if (sens < 0.3f) sens = 0.3f;
            if (sens > 3.0f) sens = 3.0f;
            Sensitivity = sens;
        }

        public void SetMinLevel(float minLevel)
        {
            if (minLevel < 0f) minLevel = 0f;
            if (minLevel > 0.9f) minLevel = 0.9f;
            MinLevel = minLevel;
        }
    }

    public sealed class BeatRunResult
    {
        public int ExitCode;
        public bool RestoreAttempted;
        public bool RestoreSucceeded;
        public bool PawnIoDisabled;
        public string PawnIoDisableNote = string.Empty;
        public string SummaryMessage = string.Empty;
        public string ErrorMessage;
    }

    public static class BeatEngine
    {
        public static void ParseBeatArgs(string[] args, out string mode, out float sensitivity, out float minLevel, out int intervalMs)
        {
            mode = "beat";
            sensitivity = 1.0f;
            minLevel = 0.0f;
            intervalMs = 40;

            if (args != null)
            {
                for (int i = 1; i < args.Length; i++)
                {
                    string a = args[i].Trim().ToLowerInvariant();
                    if (a == "beat" || a == "pulse")
                    {
                        mode = a;
                    }
                    else if (a == "--sens" && i + 1 < args.Length)
                    {
                        float v;
                        if (float.TryParse(args[i + 1], NumberStyles.Float, CultureInfo.InvariantCulture, out v))
                            sensitivity = v;
                        i++;
                    }
                    else if (a == "--min" && i + 1 < args.Length)
                    {
                        float v;
                        if (float.TryParse(args[i + 1], NumberStyles.Float, CultureInfo.InvariantCulture, out v))
                        {
                            // Terima 0..1 atau persen 0..100
                            minLevel = v > 1.0f ? (v / 100.0f) : v;
                        }
                        i++;
                    }
                    else if (a == "--interval" && i + 1 < args.Length)
                    {
                        int ms;
                        if (int.TryParse(args[i + 1], out ms))
                        {
                            if (ms < 25) ms = 25;
                            if (ms > 200) ms = 200;
                            intervalMs = ms;
                        }
                        i++;
                    }
                }
            }

            if (sensitivity < 0.3f) sensitivity = 0.3f;
            if (sensitivity > 3.0f) sensitivity = 3.0f;
            if (minLevel < 0f) minLevel = 0f;
            if (minLevel > 0.9f) minLevel = 0.9f;
        }

        public static bool SleepCancellable(int totalMs, Func<bool> isCancelled)
        {
            int elapsed = 0;
            while (elapsed < totalMs)
            {
                if (isCancelled != null && isCancelled())
                    return false;
                int slice = totalMs - elapsed;
                if (slice > 25) slice = 25;
                Thread.Sleep(slice);
                elapsed += slice;
            }
            return isCancelled == null || !isCancelled();
        }

        public static bool RestorePwmRegisters(PawnIoLpcIo lpc, int slot, byte origDcr1, byte origGpcra1, Action<string> log)
        {
            for (int attempt = 1; attempt <= 2; attempt++)
            {
                try
                {
                    // Selalu pulihkan DCR1 dulu, lalu GPCRA1 persis seperti nilai asli.
                    lpc.WritePwmRegister(slot, PawnIoLpcIo.REG_DCR1, origDcr1);
                    lpc.WritePwmRegister(slot, PawnIoLpcIo.REG_GPCRA1, origGpcra1);

                    byte rbDcr1 = lpc.ReadPwmRegister(slot, PawnIoLpcIo.REG_DCR1);
                    byte rbGpcra1 = lpc.ReadPwmRegister(slot, PawnIoLpcIo.REG_GPCRA1);
                    bool match = (rbDcr1 == origDcr1 && rbGpcra1 == origGpcra1);

                    SafeLog(log, string.Format(
                        "Restore percobaan {0}: DCR1=0x{1:X2} (target 0x{2:X2}), GPCRA1=0x{3:X2} (target 0x{4:X2}) -> {5}",
                        attempt, rbDcr1, origDcr1, rbGpcra1, origGpcra1, match ? "COCOK" : "TIDAK COCOK"));

                    if (match)
                        return true;
                }
                catch (Exception ex)
                {
                    SafeLog(log, string.Format("ERROR Restore percobaan {0}: {1}", attempt, ex.Message));
                }

                if (attempt == 1)
                {
                    Thread.Sleep(50);
                }
            }

            SafeLog(log, "ERROR: Gagal memulihkan DCR1/GPCRA1 ke nilai asli setelah 2 percobaan!");
            return false;
        }

        public static BeatRunResult RunBeatSession(
            DeviceInfo info,
            BeatOptions options,
            Func<bool> isCancelled,
            bool autoDisablePawnIo,
            Action<string> log,
            Action<BeatFrame> onFrame)
        {
            BeatRunResult res = new BeatRunResult();

            if (info == null)
                info = HardwareInfo.Collect();
            if (options == null)
                options = new BeatOptions();

            if (!info.IsPawnIoInstalled)
            {
                res.ExitCode = 3;
                res.ErrorMessage = "Driver PawnIO belum terpasang.";
                res.SummaryMessage = res.ErrorMessage;
                SafeLog(log, "ERROR: " + res.ErrorMessage);
                return res;
            }
            if (!info.IsAdmin)
            {
                res.ExitCode = 2;
                res.ErrorMessage = "Akses EC membutuhkan hak Administrator.";
                res.SummaryMessage = res.ErrorMessage;
                SafeLog(log, "ERROR: " + res.ErrorMessage);
                return res;
            }
            if (!info.IsSupportedBoard && !options.ForceBoard)
            {
                res.ExitCode = 4;
                res.ErrorMessage = "Motherboard \"" + info.BoardProduct + "\" bukan ARN39.";
                res.SummaryMessage = res.ErrorMessage;
                SafeLog(log, "ERROR: " + res.ErrorMessage);
                return res;
            }

            string lpcPath = PawnIoLpcIo.FindModulePath();
            if (lpcPath == null)
            {
                res.ExitCode = 5;
                res.ErrorMessage = "File deps\\LpcIO.bin tidak ditemukan.";
                res.SummaryMessage = res.ErrorMessage;
                SafeLog(log, "ERROR: " + res.ErrorMessage);
                return res;
            }

            int intervalMs = options.IntervalMs;
            if (intervalMs < 25) intervalMs = 25;
            if (intervalMs > 200) intervalMs = 200;

            bool pawnIoReady = false;
            try
            {
                string startState, startErr;
                if (!HardwareInfo.EnsurePawnIoReady(info.PawnIoInstanceId, 5000, out startState, out startErr))
                    throw new InvalidOperationException("Gagal mengaktifkan PawnIO: " + (startErr ?? "alasan tidak diketahui"));
                pawnIoReady = true;
                SafeLog(log, "PawnIO status: " + startState);

                using (PawnIoLpcIo lpc = PawnIoLpcIo.Open(lpcPath))
                {
                    SafeLog(log, string.Format("PawnIO terbuka (v0x{0:X8}), LpcIO.bin SHA-256 OK.", lpc.DriverVersion));

                    PwmDiagResult diag = lpc.RunReadOnlyDiagnostic();
                    string invalidReason;
                    if (!PawnIoLpcIo.ValidateForPwmTest(diag, out invalidReason))
                    {
                        res.ExitCode = 8;
                        res.ErrorMessage = "DITOLAK (sebelum ada penulisan apa pun): " + invalidReason;
                        res.SummaryMessage = res.ErrorMessage;
                        SafeLog(log, res.ErrorMessage);
                        return res;
                    }

                    int slot = diag.SelectedSlot;
                    byte origGpcra1 = diag.Gpcra1;
                    byte origDcr1 = diag.Dcr1;
                    byte pwmGpcra1 = (byte)((origGpcra1 & ~PawnIoLpcIo.GPCRA_MODE_MASK) | PawnIoLpcIo.GPCRA_PWM_MODE);
                    byte lastDuty = origDcr1;
                    bool failed = false;
                    bool restoreOk = false;

                    WasapiLoopback audio = null;
                    try
                    {
                        audio = WasapiLoopback.OpenDefault();
                        SafeLog(log, "Audio loopback: " + audio.FormatDescription);
                        SafeLog(log, string.Format(
                            "VALIDASI LOLOS: ITE IT{0:X2}{1:X2} rev 0x{2:X2} slot {3}. Mode={4}, Sens={5:F2}, Min={6:F0}%, Interval={7}ms",
                            diag.ChipId1, diag.ChipId2, diag.ChipRevision, slot,
                            options.Mode, options.Sensitivity, options.MinLevel * 100f, intervalMs));

                        BassBeatDetector det = new BassBeatDetector(
                            audio.SampleRate, audio.Channels, options.Mode, options.Sensitivity, options.MinLevel);
                        Stopwatch swTick = Stopwatch.StartNew();
                        Stopwatch swWrite = Stopwatch.StartNew();
                        Stopwatch swMux = Stopwatch.StartNew();
                        int audioPollMs = intervalMs < 15 ? intervalMs : 15;

                        res.RestoreAttempted = true;
                        lpc.WritePwmRegister(slot, PawnIoLpcIo.REG_GPCRA1, pwmGpcra1);

                        while (isCancelled == null || !isCancelled())
                        {
                            float[] samples;
                            bool silent;
                            int frames = audio.ReadAvailableSamples(out samples, out silent);
                            double dt = swTick.Elapsed.TotalMilliseconds;
                            if (frames > 0 || dt >= intervalMs)
                            {
                                swTick.Restart();
                                det.UpdateParameters(options.Mode, options.Sensitivity, options.MinLevel);
                                BeatFrame bf = det.ProcessFloatSamples(samples, frames, dt, silent);

                                if (onFrame != null)
                                    onFrame(bf);

                                // Pastikan pin tetap di mode PWM tiap 500 ms (bila Fn+F9 mengubahnya).
                                if (swMux.ElapsedMilliseconds >= 500)
                                {
                                    swMux.Restart();
                                    byte curGpcra = lpc.ReadPwmRegister(slot, PawnIoLpcIo.REG_GPCRA1);
                                    if ((curGpcra & PawnIoLpcIo.GPCRA_MODE_MASK) != PawnIoLpcIo.GPCRA_PWM_MODE)
                                    {
                                        byte fixedGpcra = (byte)((curGpcra & ~PawnIoLpcIo.GPCRA_MODE_MASK) | PawnIoLpcIo.GPCRA_PWM_MODE);
                                        lpc.WritePwmRegister(slot, PawnIoLpcIo.REG_GPCRA1, fixedGpcra);
                                    }
                                }

                                // Tulis DCR1 hanya saat nilai berubah dan sudah melewati batas throttle intervalMs.
                                if (bf.Duty != lastDuty && swWrite.ElapsedMilliseconds >= intervalMs)
                                {
                                    swWrite.Restart();
                                    lpc.WritePwmRegister(slot, PawnIoLpcIo.REG_DCR1, bf.Duty);
                                    lastDuty = bf.Duty;
                                }
                            }

                            SleepCancellable(audioPollMs, isCancelled);
                        }
                    }
                    catch (TimeoutException ex)
                    {
                        failed = true;
                        res.ExitCode = 9;
                        res.ErrorMessage = "ERROR (mutex/timeout, berhenti & restore): " + ex.Message;
                        SafeLog(log, res.ErrorMessage);
                    }
                    catch (Exception ex)
                    {
                        failed = true;
                        res.ExitCode = 10;
                        res.ErrorMessage = "ERROR di mode beat (berhenti & restore): " + ex.Message;
                        SafeLog(log, res.ErrorMessage);
                    }
                    finally
                    {
                        // Hentikan audio terlebih dahulu sebelum memulihkan register EC.
                        if (audio != null)
                        {
                            try { audio.Dispose(); } catch { }
                            audio = null;
                        }

                        if (res.RestoreAttempted)
                        {
                            restoreOk = RestorePwmRegisters(lpc, slot, origDcr1, origGpcra1, log);
                            res.RestoreSucceeded = restoreOk;
                        }
                    }

                    if (res.RestoreAttempted && !restoreOk)
                    {
                        res.ExitCode = 11;
                        res.SummaryMessage = "Mode beat berhenti, tetapi RESTORE DCR1/GPCRA1 GAGAL!";
                        if (string.IsNullOrEmpty(res.ErrorMessage))
                            res.ErrorMessage = res.SummaryMessage;
                    }
                    else if (!failed)
                    {
                        res.ExitCode = 0;
                        res.SummaryMessage = "Mode beat selesai. Register asli dipulihkan.";
                        SafeLog(log, res.SummaryMessage);
                    }
                    else
                    {
                        res.SummaryMessage = res.ErrorMessage + " (Register asli dipulihkan.)";
                    }

                    return res;
                }
            }
            catch (TimeoutException ex)
            {
                res.ExitCode = 9;
                res.ErrorMessage = ex.Message;
                res.SummaryMessage = "ERROR: " + ex.Message;
                SafeLog(log, "ERROR: " + ex.Message);
                return res;
            }
            catch (Exception ex)
            {
                res.ExitCode = 10;
                res.ErrorMessage = ex.Message;
                res.SummaryMessage = "ERROR: " + ex.Message;
                SafeLog(log, "ERROR: " + ex.Message);
                return res;
            }
            finally
            {
                if (autoDisablePawnIo && pawnIoReady)
                {
                    string detail, stopErr;
                    if (HardwareInfo.DisablePawnIoDevice(info.PawnIoInstanceId, 5000, out detail, out stopErr))
                    {
                        res.PawnIoDisabled = true;
                        res.PawnIoDisableNote = detail;
                        SafeLog(log, "PawnIO dinonaktifkan: " + detail);
                    }
                    else
                    {
                        res.PawnIoDisabled = false;
                        res.PawnIoDisableNote = stopErr ?? "alasan tidak diketahui";
                        SafeLog(log, "Gagal menonaktifkan PawnIO: " + res.PawnIoDisableNote);
                    }
                }
            }
        }

        private static void SafeLog(Action<string> log, string msg)
        {
            if (log != null)
            {
                try { log(msg); } catch { }
            }
        }
    }
}
