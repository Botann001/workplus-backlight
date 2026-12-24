using System;
using System.Diagnostics;
using System.IO;
using System.Management;
using System.Security.Principal;
using System.ServiceProcess;
using System.Text;
using System.Threading;

namespace WorkplusBacklight
{
    public class DeviceInfo
    {
        public string SystemManufacturer = "Tidak diketahui";
        public string SystemModel = "Tidak diketahui";
        public string SystemFamily = "Tidak diketahui";
        public string BoardManufacturer = "Tidak diketahui";
        public string BoardProduct = "Tidak diketahui";
        public string BiosVersion = "Tidak diketahui";
        public string BiosDate = "Tidak diketahui";
        public bool IsAdmin = false;
        public bool IsPawnIoInstalled = false;
        public bool IsPawnIoEnabled = false;
        public string PawnIoInstanceId = HardwareInfo.DEFAULT_PAWNIO_INSTANCE_ID;
        public string PawnIoServiceState = "Belum terpasang";
        public bool IsVanguardInstalled = false;

        public bool IsSupportedBoard
        {
            get
            {
                return !string.IsNullOrEmpty(BoardProduct) &&
                       BoardProduct.IndexOf("ARN39", StringComparison.OrdinalIgnoreCase) >= 0;
            }
        }

        public string SummaryText()
        {
            return string.Format(
                "Laptop: {0} {1} ({2})\r\nMotherboard: {3} {4}\r\nBIOS: {5} ({6})\r\nAdmin: {7}\r\nPawnIO: {8} [{9}]\r\nRiot Vanguard: {10}",
                SystemManufacturer, SystemModel, SystemFamily,
                BoardManufacturer, BoardProduct,
                BiosVersion, BiosDate,
                IsAdmin ? "Ya" : "Tidak",
                PawnIoServiceState,
                PawnIoInstanceId,
                IsVanguardInstalled ? "Terdeteksi" : "Tidak terdeteksi"
            );
        }
    }

    public static class HardwareInfo
    {
        public const string DEFAULT_PAWNIO_INSTANCE_ID = @"ROOT\PAWNIO\0000";
        private const uint CM_PROB_DISABLED = 22;

        public static bool IsAdministrator()
        {
            try
            {
                WindowsIdentity identity = WindowsIdentity.GetCurrent();
                WindowsPrincipal principal = new WindowsPrincipal(identity);
                return principal.IsInRole(WindowsBuiltInRole.Administrator);
            }
            catch
            {
                return false;
            }
        }

        public static DeviceInfo Collect()
        {
            DeviceInfo info = new DeviceInfo();
            info.IsAdmin = IsAdministrator();

            try
            {
                using (ManagementObjectSearcher searcher = new ManagementObjectSearcher(
                    "SELECT Manufacturer, Model, SystemFamily FROM Win32_ComputerSystem"))
                {
                    foreach (ManagementObject obj in searcher.Get())
                    {
                        info.SystemManufacturer = SafeString(obj["Manufacturer"]);
                        info.SystemModel = SafeString(obj["Model"]);
                        info.SystemFamily = SafeString(obj["SystemFamily"]);
                        break;
                    }
                }
            }
            catch { }

            try
            {
                using (ManagementObjectSearcher searcher = new ManagementObjectSearcher(
                    "SELECT Manufacturer, Product FROM Win32_BaseBoard"))
                {
                    foreach (ManagementObject obj in searcher.Get())
                    {
                        info.BoardManufacturer = SafeString(obj["Manufacturer"]);
                        info.BoardProduct = SafeString(obj["Product"]);
                        break;
                    }
                }
            }
            catch { }

            try
            {
                using (ManagementObjectSearcher searcher = new ManagementObjectSearcher(
                    "SELECT SMBIOSBIOSVersion, ReleaseDate FROM Win32_BIOS"))
                {
                    foreach (ManagementObject obj in searcher.Get())
                    {
                        info.BiosVersion = SafeString(obj["SMBIOSBIOSVersion"]);
                        string rawDate = SafeString(obj["ReleaseDate"]);
                        if (rawDate.Length >= 8)
                        {
                            info.BiosDate = rawDate.Substring(0, 4) + "-" +
                                            rawDate.Substring(4, 2) + "-" +
                                            rawDate.Substring(6, 2);
                        }
                        else
                        {
                            info.BiosDate = rawDate;
                        }
                        break;
                    }
                }
            }
            catch { }

            RefreshDriverStatus(info);
            info.IsVanguardInstalled = ServiceExists("vgk");
            return info;
        }

        public static bool TryQueryPawnIoPnp(out string instanceId, out string pnpStatus, out uint errorCode)
        {
            instanceId = DEFAULT_PAWNIO_INSTANCE_ID;
            pnpStatus = null;
            errorCode = 0;

            try
            {
                using (ManagementObjectSearcher searcher = new ManagementObjectSearcher(
                    @"SELECT DeviceID, Status, ConfigManagerErrorCode FROM Win32_PnPEntity WHERE DeviceID LIKE 'ROOT\\PAWNIO\\%'"))
                {
                    foreach (ManagementObject obj in searcher.Get())
                    {
                        object idObj = obj["DeviceID"];
                        if (idObj != null && !string.IsNullOrEmpty(idObj.ToString()))
                            instanceId = idObj.ToString().Trim();
                        object stObj = obj["Status"];
                        pnpStatus = stObj != null ? stObj.ToString().Trim() : "";
                        object errObj = obj["ConfigManagerErrorCode"];
                        errorCode = errObj != null ? Convert.ToUInt32(errObj) : 0;
                        return true;
                    }
                }
            }
            catch { }
            return false;
        }

        public static void RefreshDriverStatus(DeviceInfo info)
        {
            info.IsAdmin = IsAdministrator();

            string instanceId;
            string pnpStatus;
            uint cmErr;
            bool hasPnp = TryQueryPawnIoPnp(out instanceId, out pnpStatus, out cmErr);
            info.PawnIoInstanceId = instanceId;

            ServiceControllerStatus svcStatus;
            bool hasSvc = TryGetServiceStatus("PawnIO", out svcStatus);

            if (!hasPnp && !hasSvc)
            {
                info.IsPawnIoInstalled = false;
                info.IsPawnIoEnabled = false;
                info.PawnIoServiceState = "Belum terpasang";
                return;
            }

            info.IsPawnIoInstalled = true;
            if (hasPnp && cmErr == CM_PROB_DISABLED)
            {
                info.IsPawnIoEnabled = false;
                info.PawnIoServiceState = "Terpasang (Dinonaktifkan)";
                return;
            }

            if (hasSvc && svcStatus == ServiceControllerStatus.Running)
            {
                info.IsPawnIoEnabled = true;
                info.PawnIoServiceState = "Terpasang (Aktif)";
            }
            else if (hasSvc && svcStatus == ServiceControllerStatus.Stopped)
            {
                info.IsPawnIoEnabled = hasPnp && cmErr == 0;
                info.PawnIoServiceState = "Terpasang (Berhenti / Siaga)";
            }
            else if (hasPnp)
            {
                info.IsPawnIoEnabled = cmErr == 0;
                info.PawnIoServiceState = string.Format("Terpasang ({0}, kode {1})", string.IsNullOrEmpty(pnpStatus) ? "Unknown" : pnpStatus, cmErr);
            }
            else
            {
                info.IsPawnIoEnabled = svcStatus == ServiceControllerStatus.Running;
                info.PawnIoServiceState = "Terpasang (" + svcStatus.ToString() + ")";
            }
        }

        public static bool ServiceExists(string serviceName)
        {
            ServiceControllerStatus status;
            return TryGetServiceStatus(serviceName, out status);
        }

        public static bool TryGetServiceStatus(string serviceName, out ServiceControllerStatus status)
        {
            status = ServiceControllerStatus.Stopped;
            try
            {
                using (ServiceController sc = new ServiceController(serviceName))
                {
                    status = sc.Status;
                    return true;
                }
            }
            catch
            {
                return false;
            }
        }

        private static bool IsValidInstanceId(string instanceId)
        {
            if (string.IsNullOrEmpty(instanceId))
                return false;
            foreach (char c in instanceId)
            {
                bool ok = (c >= 'A' && c <= 'Z') ||
                          (c >= 'a' && c <= 'z') ||
                          (c >= '0' && c <= '9') ||
                          c == '\\' || c == '_' || c == '&' || c == '-';
                if (!ok)
                    return false;
            }
            return true;
        }

        private static bool RunTool(string filePath, string arguments, int timeoutMs, out int exitCode, out string output)
        {
            exitCode = -1;
            output = string.Empty;

            StringBuilder errBuf = new StringBuilder();
            ProcessStartInfo psi = new ProcessStartInfo();
            psi.FileName = filePath;
            psi.Arguments = arguments;
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;
            psi.RedirectStandardOutput = true;
            psi.RedirectStandardError = true;

            using (Process p = new Process())
            {
                p.StartInfo = psi;
                p.ErrorDataReceived += delegate(object sender, DataReceivedEventArgs e)
                {
                    if (!string.IsNullOrEmpty(e.Data))
                    {
                        lock (errBuf)
                        {
                            if (errBuf.Length > 0) errBuf.Append(" ");
                            errBuf.Append(e.Data.Trim());
                        }
                    }
                };

                p.Start();
                p.BeginErrorReadLine();
                string stdOut = p.StandardOutput.ReadToEnd();
                if (!p.WaitForExit(timeoutMs))
                {
                    try { p.Kill(); } catch { }
                    output = string.Format("Timeout menjalankan {0} ({1}ms).", Path.GetFileName(filePath), timeoutMs);
                    return false;
                }
                p.WaitForExit();
                exitCode = p.ExitCode;

                string combined = (stdOut ?? string.Empty).Replace("\r\n", " ").Replace("\n", " ").Trim();
                lock (errBuf)
                {
                    if (errBuf.Length > 0)
                    {
                        if (combined.Length > 0) combined += " | ";
                        combined += errBuf.ToString();
                    }
                }
                while (combined.Contains("  "))
                    combined = combined.Replace("  ", " ");
                output = combined;
                return exitCode == 0;
            }
        }

        private static bool RunPnputil(string arguments, int timeoutMs, out int exitCode, out string output)
        {
            string pnputilPath = Path.Combine(Environment.SystemDirectory, "pnputil.exe");
            if (!File.Exists(pnputilPath))
                pnputilPath = "pnputil.exe";
            return RunTool(pnputilPath, arguments, timeoutMs, out exitCode, out output);
        }

        private static bool RunEnablePnpDevicePowerShell(string instanceId, int timeoutMs, out int exitCode, out string output)
        {
            string psPath = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe");
            if (!File.Exists(psPath))
                psPath = "powershell.exe";
            string psCmd = "Enable-PnpDevice -InstanceId '" + instanceId + "' -Confirm:$false -ErrorAction Stop";
            string args = "-NoProfile -NonInteractive -ExecutionPolicy Bypass -Command \"" + psCmd + "\"";
            return RunTool(psPath, args, timeoutMs, out exitCode, out output);
        }

        public static bool EnablePawnIoDevice(string instanceId, int timeoutMs, out string detail, out string error)
        {
            detail = string.Empty;
            error = null;
            if (string.IsNullOrEmpty(instanceId))
                instanceId = DEFAULT_PAWNIO_INSTANCE_ID;
            if (!IsValidInstanceId(instanceId))
            {
                error = "Instance ID perangkat PawnIO tidak valid: " + instanceId;
                return false;
            }

            try
            {
                int exitCode;
                string output;
                string method = "enabled_via_pnputil";
                bool ok = RunPnputil("/enable-device \"" + instanceId + "\"", 15000, out exitCode, out output);

                if (!ok && (exitCode == 1167 || (output != null && output.IndexOf("not connected", StringComparison.OrdinalIgnoreCase) >= 0)))
                {
                    int scanExit;
                    string scanOut;
                    RunPnputil("/scan-devices", 15000, out scanExit, out scanOut);

                    int psExit;
                    string psOut;
                    if (RunEnablePnpDevicePowerShell(instanceId, 15000, out psExit, out psOut))
                    {
                        ok = true;
                        method = "enabled_after_scan_pnpdevice";
                    }
                    else
                    {
                        int retryExit;
                        string retryOut;
                        if (RunPnputil("/enable-device \"" + instanceId + "\"", 15000, out retryExit, out retryOut))
                        {
                            ok = true;
                            method = "enabled_after_scan_pnputil";
                        }
                        else
                        {
                            error = string.Format(
                                "pnputil /enable-device gagal (exit={0}): {1} | scan (exit={2}): {3} | Enable-PnpDevice (exit={4}): {5} | retry pnputil (exit={6}): {7}",
                                exitCode, output, scanExit, scanOut, psExit, psOut, retryExit, retryOut);
                            return false;
                        }
                    }
                }
                else if (!ok)
                {
                    error = string.Format("pnputil /enable-device gagal (exit={0}): {1}", exitCode, output);
                    return false;
                }

                Stopwatch sw = Stopwatch.StartNew();
                while (sw.ElapsedMilliseconds < timeoutMs)
                {
                    ServiceControllerStatus svcStatus;
                    if (TryGetServiceStatus("PawnIO", out svcStatus) && svcStatus == ServiceControllerStatus.Running)
                    {
                        detail = string.Format("{0} ({1})", method, instanceId);
                        return true;
                    }
                    Thread.Sleep(150);
                }

                string svcNote = StartServiceIfNeeded("PawnIO", 3000);
                detail = string.Format("{0} ({1}, svc={2})", method, instanceId, svcNote);
                return true;
            }
            catch (Exception ex)
            {
                error = FormatException(ex);
                return false;
            }
        }

        public static bool DisablePawnIoDevice(string instanceId, int timeoutMs, out string detail, out string error)
        {
            detail = string.Empty;
            error = null;
            if (string.IsNullOrEmpty(instanceId))
                instanceId = DEFAULT_PAWNIO_INSTANCE_ID;

            try
            {
                string checkId;
                string checkStatus;
                uint cmErr;
                if (TryQueryPawnIoPnp(out checkId, out checkStatus, out cmErr))
                {
                    instanceId = checkId;
                    if (cmErr == CM_PROB_DISABLED)
                    {
                        detail = string.Format("already_disabled ({0})", instanceId);
                        return true;
                    }
                }

                int exitCode;
                string output;
                bool ok = RunPnputil("/disable-device \"" + instanceId + "\"", 15000, out exitCode, out output);
                if (exitCode == 3010)
                {
                    error = string.Format("pnputil /disable-device meminta restart (exit=3010, mungkin handle PawnIO masih dipakai aplikasi lain): {0}", output);
                    return false;
                }
                if (!ok)
                {
                    error = string.Format("pnputil /disable-device gagal (exit={0}): {1}", exitCode, output);
                    return false;
                }

                Stopwatch sw = Stopwatch.StartNew();
                while (sw.ElapsedMilliseconds < timeoutMs)
                {
                    string idNow, stNow;
                    uint errNow;
                    if (TryQueryPawnIoPnp(out idNow, out stNow, out errNow) && errNow == CM_PROB_DISABLED)
                    {
                        detail = string.Format("disabled_via_pnputil ({0})", instanceId);
                        return true;
                    }
                    Thread.Sleep(150);
                }

                detail = string.Format("disabled_via_pnputil ({0}, exit=0)", instanceId);
                return true;
            }
            catch (Exception ex)
            {
                error = FormatException(ex);
                return false;
            }
        }

        public static bool EnsurePawnIoReady(string instanceId, int timeoutMs, out string statusMsg, out string error)
        {
            statusMsg = string.Empty;
            error = null;

            string queriedId;
            string pnpStatus;
            uint cmErr;
            bool hasPnp = TryQueryPawnIoPnp(out queriedId, out pnpStatus, out cmErr);
            if (hasPnp)
                instanceId = queriedId;
            else if (string.IsNullOrEmpty(instanceId))
                instanceId = DEFAULT_PAWNIO_INSTANCE_ID;

            if (hasPnp && cmErr == CM_PROB_DISABLED)
            {
                return EnablePawnIoDevice(instanceId, timeoutMs, out statusMsg, out error);
            }

            try
            {
                statusMsg = StartServiceIfNeeded("PawnIO", timeoutMs);
                return true;
            }
            catch (Exception ex)
            {
                error = FormatException(ex);
                return false;
            }
        }

        public static string StartServiceIfNeeded(string serviceName, int timeoutMs)
        {
            using (ServiceController sc = new ServiceController(serviceName))
            {
                sc.Refresh();
                if (sc.Status == ServiceControllerStatus.Running)
                    return "already_running";

                if (sc.Status == ServiceControllerStatus.StopPending)
                    sc.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromMilliseconds(timeoutMs));

                if (sc.Status == ServiceControllerStatus.Stopped)
                {
                    sc.Start();
                    sc.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromMilliseconds(timeoutMs));
                    return "started";
                }

                sc.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromMilliseconds(timeoutMs));
                return "running";
            }
        }

        private static string FormatException(Exception ex)
        {
            string msg = ex.GetType().Name + ": " + ex.Message;
            if (ex.InnerException != null)
            {
                msg += " (" + ex.InnerException.GetType().Name + ": " + ex.InnerException.Message + ")";
            }
            return msg;
        }

        private static string SafeString(object val)
        {
            if (val == null) return "Tidak diketahui";
            string s = val.ToString().Trim();
            return string.IsNullOrEmpty(s) ? "Tidak diketahui" : s;
        }
    }
}
