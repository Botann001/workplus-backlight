using System;
using System.Runtime.InteropServices;

namespace WorkplusBacklight
{
    public struct BeatFrame
    {
        public float BassRms;
        public float RawRms;
        public float Peak;
        public float Level;
        public bool IsBeat;
        public byte Duty;
    }

    public sealed class BassBeatDetector
    {
        private readonly int _sampleRate;
        private readonly int _channels;
        private volatile float _sensitivity;
        private volatile float _minLevel;
        private volatile string _mode;

        // Biquad high-pass (~35 Hz) & low-pass (~160 Hz) untuk mengisolasi bass/kick.
        private float _hpB0, _hpB1, _hpB2, _hpA1, _hpA2;
        private float _hpX1, _hpX2, _hpY1, _hpY2;
        private float _lpB0, _lpB1, _lpB2, _lpA1, _lpA2;
        private float _lpX1, _lpX2, _lpY1, _lpY2;

        private float _peak = 0.02f;
        private float _avg = 0.01f;
        private float _prevBass = 0f;
        private float _level = 0f;
        private double _cooldownMs = 0;

        public BassBeatDetector(int sampleRate, int channels, string mode, float sensitivity, float minLevel)
        {
            _sampleRate = sampleRate > 0 ? sampleRate : 48000;
            _channels = channels > 0 ? channels : 2;
            _mode = string.IsNullOrEmpty(mode) ? "beat" : mode.Trim().ToLowerInvariant();
            _sensitivity = sensitivity < 0.3f ? 0.3f : (sensitivity > 3.0f ? 3.0f : sensitivity);
            _minLevel = minLevel < 0f ? 0f : (minLevel > 0.9f ? 0.9f : minLevel);

            ComputeHighPass(35.0, 0.707);
            ComputeLowPass(160.0, 0.707);
        }

        public void UpdateParameters(string mode, float sensitivity, float minLevel)
        {
            _mode = string.IsNullOrEmpty(mode) ? "beat" : mode.Trim().ToLowerInvariant();
            _sensitivity = sensitivity < 0.3f ? 0.3f : (sensitivity > 3.0f ? 3.0f : sensitivity);
            _minLevel = minLevel < 0f ? 0f : (minLevel > 0.9f ? 0.9f : minLevel);
        }

        private void ComputeHighPass(double cutoffHz, double q)
        {
            double w0 = 2.0 * Math.PI * cutoffHz / _sampleRate;
            double cosW0 = Math.Cos(w0);
            double sinW0 = Math.Sin(w0);
            double alpha = sinW0 / (2.0 * q);
            double a0 = 1.0 + alpha;

            _hpB0 = (float)(((1.0 + cosW0) / 2.0) / a0);
            _hpB1 = (float)(-(1.0 + cosW0) / a0);
            _hpB2 = (float)(((1.0 + cosW0) / 2.0) / a0);
            _hpA1 = (float)((-2.0 * cosW0) / a0);
            _hpA2 = (float)((1.0 - alpha) / a0);
        }

        private void ComputeLowPass(double cutoffHz, double q)
        {
            double w0 = 2.0 * Math.PI * cutoffHz / _sampleRate;
            double cosW0 = Math.Cos(w0);
            double sinW0 = Math.Sin(w0);
            double alpha = sinW0 / (2.0 * q);
            double a0 = 1.0 + alpha;

            _lpB0 = (float)(((1.0 - cosW0) / 2.0) / a0);
            _lpB1 = (float)((1.0 - cosW0) / a0);
            _lpB2 = (float)(((1.0 - cosW0) / 2.0) / a0);
            _lpA1 = (float)((-2.0 * cosW0) / a0);
            _lpA2 = (float)((1.0 - alpha) / a0);
        }

        private float FilterSample(float x)
        {
            float hp = _hpB0 * x + _hpB1 * _hpX1 + _hpB2 * _hpX2 - _hpA1 * _hpY1 - _hpA2 * _hpY2;
            _hpX2 = _hpX1; _hpX1 = x;
            _hpY2 = _hpY1; _hpY1 = hp;

            float lp = _lpB0 * hp + _lpB1 * _lpX1 + _lpB2 * _lpX2 - _lpA1 * _lpY1 - _lpA2 * _lpY2;
            _lpX2 = _lpX1; _lpX1 = hp;
            _lpY2 = _lpY1; _lpY1 = lp;

            return lp;
        }

        public BeatFrame ProcessFloatSamples(float[] samples, int frameCount, double dtMs, bool isSilent)
        {
            double sumRawSq = 0.0;
            double sumBassSq = 0.0;

            if (!isSilent && samples != null && frameCount > 0)
            {
                int ch = _channels;
                for (int i = 0; i < frameCount; i++)
                {
                    int baseIdx = i * ch;
                    float mono = 0f;
                    for (int c = 0; c < ch; c++)
                        mono += samples[baseIdx + c];
                    mono /= ch;

                    float bass = FilterSample(mono);
                    sumRawSq += mono * mono;
                    sumBassSq += bass * bass;
                }
            }
            else
            {
                // Jaga state filter tetap tenang saat silent packet.
                int n = frameCount > 0 ? Math.Min(frameCount, 64) : 1;
                for (int i = 0; i < n; i++)
                    FilterSample(0f);
            }

            float rawRms = frameCount > 0 ? (float)Math.Sqrt(sumRawSq / frameCount) : 0f;
            float bassRms = frameCount > 0 ? (float)Math.Sqrt(sumBassSq / frameCount) : 0f;

            double scale = dtMs / 40.0;
            if (scale < 0.2) scale = 0.2;
            if (scale > 3.0) scale = 3.0;

            float peakDecay = (float)Math.Pow(0.992, scale);
            _peak = Math.Max(bassRms, _peak * peakDecay);
            if (_peak < 0.015f) _peak = 0.015f;

            float avgAlpha = (float)Math.Min(0.4, 0.08 * scale);
            _avg = _avg * (1f - avgAlpha) + bassRms * avgAlpha;
            if (_avg < 0.002f) _avg = 0.002f;

            if (_cooldownMs > 0)
                _cooldownMs -= dtMs;

            float flux = bassRms - _prevBass;
            _prevBass = bassRms;

            // Semakin tinggi sensitivitas, semakin rendah ambang beat.
            float threshMul = 1.38f / _sensitivity;
            if (threshMul < 1.05f) threshMul = 1.05f;
            if (threshMul > 2.5f) threshMul = 2.5f;

            float minBass = 0.010f / _sensitivity;
            if (minBass < 0.004f) minBass = 0.004f;

            bool isBeat = false;
            if (flux > 0f && bassRms > _avg * threshMul && bassRms > minBass && _cooldownMs <= 0)
            {
                isBeat = true;
                _cooldownMs = 180.0; // refraktori 180 ms (~333 BPM max)
            }

            float norm = (bassRms * _sensitivity) / _peak;
            if (norm < 0f) norm = 0f;
            if (norm > 1f) norm = 1f;

            if (_mode == "pulse")
            {
                float target = norm;
                float attack = (float)Math.Min(1.0, 0.65 * scale);
                float release = (float)Math.Min(1.0, 0.22 * scale);
                float alpha = target > _level ? attack : release;
                _level = _level + (target - _level) * alpha;
            }
            else
            {
                // Mode "beat": loncat terang saat ketukan bass, lalu fade halus.
                if (isBeat)
                {
                    float strength = 0.72f + 0.28f * norm;
                    if (strength > _level) _level = strength;
                }
                else
                {
                    float decay = (float)Math.Pow(0.78, scale);
                    _level *= decay;
                }
            }

            if (_level < 0.005f) _level = 0f;
            if (_level > 1f) _level = 1f;

            float curved = (float)Math.Pow(_level, 1.35);
            float outLevel = _minLevel + (1f - _minLevel) * curved;
            if (outLevel < 0f) outLevel = 0f;
            if (outLevel > 1f) outLevel = 1f;

            int dutyInt = (int)Math.Round(PawnIoLpcIo.DUTY_MAX * outLevel);
            if (dutyInt < 0) dutyInt = 0;
            if (dutyInt > PawnIoLpcIo.DUTY_MAX) dutyInt = PawnIoLpcIo.DUTY_MAX;

            BeatFrame bf = new BeatFrame();
            bf.BassRms = bassRms;
            bf.RawRms = rawRms;
            bf.Peak = _peak;
            bf.Level = outLevel;
            bf.IsBeat = isBeat;
            bf.Duty = (byte)dutyInt;
            return bf;
        }
    }

    public sealed class WasapiLoopback : IDisposable
    {
        private const int eRender = 0;
        private const int eMultimedia = 1;
        private const int CLSCTX_ALL = 23;
        private const int AUDCLNT_SHAREMODE_SHARED = 0;
        private const uint AUDCLNT_STREAMFLAGS_LOOPBACK = 0x00020000;
        private const uint AUDCLNT_BUFFERFLAGS_SILENT = 0x00000002;
        private const ushort WAVE_FORMAT_PCM = 1;
        private const ushort WAVE_FORMAT_IEEE_FLOAT = 3;
        private const ushort WAVE_FORMAT_EXTENSIBLE = 0xFFFE;

        private static readonly Guid IID_IAudioClient = new Guid("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2");
        private static readonly Guid IID_IAudioCaptureClient = new Guid("C8ADBD64-E71E-48A0-A4DE-185C395CD317");
        private static readonly Guid KSDATAFORMAT_SUBTYPE_IEEE_FLOAT = new Guid("00000003-0000-0010-8000-00AA00389B71");
        private static readonly Guid KSDATAFORMAT_SUBTYPE_PCM = new Guid("00000001-0000-0010-8000-00AA00389B71");

        [ComImport]
        [Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
        private class MMDeviceEnumeratorComObject
        {
        }

        [ComImport]
        [Guid("A95664D2-9614-4F35-A746-DE8DB63617E6")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IMMDeviceEnumerator
        {
            int EnumAudioEndpoints(int dataFlow, int dwStateMask, out IntPtr ppDevices);
            int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice ppEndpoint);
        }

        [ComImport]
        [Guid("D666063F-1587-4E43-81F1-B948E807363F")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IMMDevice
        {
            int Activate(ref Guid iid, int dwClsCtx, IntPtr pActivationParams, [MarshalAs(UnmanagedType.IUnknown)] out object ppInterface);
        }

        [ComImport]
        [Guid("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IAudioClient
        {
            int Initialize(int shareMode, uint streamFlags, long hnsBufferDuration, long hnsPeriodicity, IntPtr pFormat, IntPtr audioSessionGuid);
            int GetBufferSize(out uint pNumBufferFrames);
            int GetStreamLatency(out long phnsLatency);
            int GetCurrentPadding(out uint pNumPaddingFrames);
            int IsFormatSupported(int shareMode, IntPtr pFormat, out IntPtr ppClosestMatch);
            int GetMixFormat(out IntPtr ppDeviceFormat);
            int GetDevicePeriod(out long phnsDefaultDevicePeriod, out long phnsMinimumDevicePeriod);
            int Start();
            int Stop();
            int Reset();
            int SetEventHandle(IntPtr eventHandle);
            int GetService(ref Guid riid, [MarshalAs(UnmanagedType.IUnknown)] out object ppv);
        }

        [ComImport]
        [Guid("C8ADBD64-E71E-48A0-A4DE-185C395CD317")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IAudioCaptureClient
        {
            [PreserveSig]
            int GetBuffer(out IntPtr ppData, out uint pNumFramesToRead, out uint pdwFlags, out ulong pu64DevicePosition, out ulong pu64QPCPosition);
            [PreserveSig]
            int ReleaseBuffer(uint numFramesRead);
            [PreserveSig]
            int GetNextPacketSize(out uint pNumFramesInNextPacket);
        }

        private IAudioClient _audioClient;
        private IAudioCaptureClient _captureClient;
        private IMMDevice _device;
        private IMMDeviceEnumerator _enumerator;
        private bool _started;
        private bool _disposed;

        private bool _isFloat;
        private int _bitsPerSample;
        private int _blockAlign;
        private float[] _scratch = new float[0];
        private byte[] _rawScratch = new byte[0];

        public int SampleRate { get; private set; }
        public int Channels { get; private set; }
        public string FormatDescription { get; private set; }

        public static WasapiLoopback OpenDefault()
        {
            WasapiLoopback w = new WasapiLoopback();
            try
            {
                w._enumerator = (IMMDeviceEnumerator)new MMDeviceEnumeratorComObject();
                Marshal.ThrowExceptionForHR(w._enumerator.GetDefaultAudioEndpoint(eRender, eMultimedia, out w._device));

                Guid iidClient = IID_IAudioClient;
                object clientObj;
                Marshal.ThrowExceptionForHR(w._device.Activate(ref iidClient, CLSCTX_ALL, IntPtr.Zero, out clientObj));
                w._audioClient = (IAudioClient)clientObj;

                IntPtr pFormat = IntPtr.Zero;
                try
                {
                    Marshal.ThrowExceptionForHR(w._audioClient.GetMixFormat(out pFormat));
                    w.ParseMixFormat(pFormat);

                    // Buffer 20 ms (dalam satuan 100 ns) untuk latensi rendah dan menghindari duplikasi paket loopback.
                    long hnsBufferDuration = 200000L;
                    Marshal.ThrowExceptionForHR(w._audioClient.Initialize(
                        AUDCLNT_SHAREMODE_SHARED,
                        AUDCLNT_STREAMFLAGS_LOOPBACK,
                        hnsBufferDuration,
                        0,
                        pFormat,
                        IntPtr.Zero));
                }
                finally
                {
                    if (pFormat != IntPtr.Zero)
                        Marshal.FreeCoTaskMem(pFormat);
                }

                Guid iidCap = IID_IAudioCaptureClient;
                object capObj;
                Marshal.ThrowExceptionForHR(w._audioClient.GetService(ref iidCap, out capObj));
                w._captureClient = (IAudioCaptureClient)capObj;

                Marshal.ThrowExceptionForHR(w._audioClient.Start());
                w._started = true;
                return w;
            }
            catch
            {
                w.Dispose();
                throw;
            }
        }

        private void ParseMixFormat(IntPtr pFormat)
        {
            ushort formatTag = (ushort)Marshal.ReadInt16(pFormat, 0);
            ushort channels = (ushort)Marshal.ReadInt16(pFormat, 2);
            uint sampleRate = (uint)Marshal.ReadInt32(pFormat, 4);
            ushort blockAlign = (ushort)Marshal.ReadInt16(pFormat, 12);
            ushort bitsPerSample = (ushort)Marshal.ReadInt16(pFormat, 14);
            ushort cbSize = (ushort)Marshal.ReadInt16(pFormat, 16);

            bool isFloat = false;
            if (formatTag == WAVE_FORMAT_IEEE_FLOAT)
            {
                isFloat = true;
            }
            else if (formatTag == WAVE_FORMAT_PCM)
            {
                isFloat = false;
            }
            else if (formatTag == WAVE_FORMAT_EXTENSIBLE && cbSize >= 22)
            {
                byte[] guidBytes = new byte[16];
                Marshal.Copy(IntPtr.Add(pFormat, 24), guidBytes, 0, 16);
                Guid subFormat = new Guid(guidBytes);
                if (subFormat == KSDATAFORMAT_SUBTYPE_IEEE_FLOAT)
                    isFloat = true;
                else if (subFormat == KSDATAFORMAT_SUBTYPE_PCM)
                    isFloat = false;
                else
                    throw new NotSupportedException("SubFormat audio WASAPI tidak didukung: " + subFormat.ToString());
            }
            else
            {
                throw new NotSupportedException("Format audio WASAPI tidak didukung (tag=0x" + formatTag.ToString("X4") + ").");
            }

            if (isFloat && bitsPerSample != 32)
                throw new NotSupportedException("Format float audio tidak didukung (" + bitsPerSample + "-bit).");
            if (!isFloat && bitsPerSample != 16)
                throw new NotSupportedException("Format PCM audio tidak didukung (" + bitsPerSample + "-bit).");

            SampleRate = (int)sampleRate;
            Channels = (int)channels;
            _isFloat = isFloat;
            _bitsPerSample = (int)bitsPerSample;
            _blockAlign = (int)blockAlign;
            FormatDescription = string.Format("{0} Hz, {1} ch, {2}-bit {3}",
                SampleRate, Channels, _bitsPerSample, _isFloat ? "IEEE Float" : "PCM");
        }

        public int ReadAvailableSamples(out float[] samples, out bool isSilent)
        {
            samples = _scratch;
            isSilent = true;

            int totalFrames = 0;
            bool anyNonSilent = false;

            while (true)
            {
                uint packetSize;
                int hr = _captureClient.GetNextPacketSize(out packetSize);
                if (hr < 0) Marshal.ThrowExceptionForHR(hr);
                if (packetSize == 0)
                    break;

                IntPtr pData;
                uint framesRead;
                uint flags;
                ulong devPos;
                ulong qpcPos;
                hr = _captureClient.GetBuffer(out pData, out framesRead, out flags, out devPos, out qpcPos);
                if (hr < 0) Marshal.ThrowExceptionForHR(hr);

                try
                {
                    if (framesRead > 0)
                    {
                        int neededFloats = (totalFrames + (int)framesRead) * Channels;
                        if (_scratch.Length < neededFloats)
                        {
                            int newLen = Math.Max(neededFloats, _scratch.Length * 2 + 1024);
                            Array.Resize(ref _scratch, newLen);
                        }

                        bool silentPacket = (flags & AUDCLNT_BUFFERFLAGS_SILENT) != 0 || pData == IntPtr.Zero;
                        if (silentPacket)
                        {
                            Array.Clear(_scratch, totalFrames * Channels, (int)framesRead * Channels);
                        }
                        else
                        {
                            anyNonSilent = true;
                            int byteCount = (int)framesRead * _blockAlign;
                            if (_rawScratch.Length < byteCount)
                                _rawScratch = new byte[Math.Max(byteCount, _rawScratch.Length * 2 + 4096)];
                            Marshal.Copy(pData, _rawScratch, 0, byteCount);

                            int dstOffset = totalFrames * Channels;
                            if (_isFloat)
                            {
                                Buffer.BlockCopy(_rawScratch, 0, _scratch, dstOffset * 4, byteCount);
                            }
                            else
                            {
                                int totalSamples = (int)framesRead * Channels;
                                for (int i = 0; i < totalSamples; i++)
                                {
                                    short s = BitConverter.ToInt16(_rawScratch, i * 2);
                                    _scratch[dstOffset + i] = s / 32768f;
                                }
                            }
                        }

                        totalFrames += (int)framesRead;
                    }
                }
                finally
                {
                    _captureClient.ReleaseBuffer(framesRead);
                }
            }

            samples = _scratch;
            isSilent = !anyNonSilent;
            return totalFrames;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;

            try
            {
                if (_started && _audioClient != null)
                    _audioClient.Stop();
            }
            catch { }

            if (_captureClient != null) { try { Marshal.ReleaseComObject(_captureClient); } catch { } _captureClient = null; }
            if (_audioClient != null) { try { Marshal.ReleaseComObject(_audioClient); } catch { } _audioClient = null; }
            if (_device != null) { try { Marshal.ReleaseComObject(_device); } catch { } _device = null; }
            if (_enumerator != null) { try { Marshal.ReleaseComObject(_enumerator); } catch { } _enumerator = null; }
        }
    }
}
