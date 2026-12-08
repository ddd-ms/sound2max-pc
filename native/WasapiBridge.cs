using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Microsoft.Win32;

namespace Sound2Max
{
    internal static class Logger
    {
        private static readonly object LockObj = new object();
        public static string LogPath;
        public static bool ConsoleOutput;

        public static void Info(string msg)
        {
            string line = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff") + " [INFO] " + msg;
            lock (LockObj)
            {
                if (ConsoleOutput)
                {
                    try { Console.WriteLine(line); } catch { }
                }
                if (!string.IsNullOrEmpty(LogPath))
                {
                    try { File.AppendAllText(LogPath, line + Environment.NewLine, Encoding.UTF8); } catch { }
                }
            }
        }
    }

    internal static class AppConfig
    {
        public static readonly string AppDir = Path.GetDirectoryName(typeof(AppConfig).Assembly.Location) ?? ".";
        public static readonly string DataDir = ResolveDataDir();
        public static readonly string ConfigPath = Path.Combine(DataDir, "config.json");
        public const string StartupShortcutName = "Xiaomi Sound 2 Max Audio Bridge.lnk";

        private static string ResolveDataDir()
        {
            try
            {
                string probe = Path.Combine(AppDir, ".write_test");
                File.WriteAllText(probe, "");
                File.Delete(probe);
                return AppDir;
            }
            catch
            {
                string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Sound2Max");
                Directory.CreateDirectory(dir);
                return dir;
            }
        }

        public static double PctToDb(int pct)
        {
            pct = Math.Max(0, Math.Min(100, pct));
            if (pct == 0) return -144.0;
            return -30.0 + (pct / 100.0) * 30.0;
        }

        public static int DbToPct(double db)
        {
            if (db <= -30.0) return 0;
            int p = (int)Math.Round((db + 30.0) / 30.0 * 100.0);
            return Math.Max(1, Math.Min(100, p));
        }

        public static int LoadVolumePct(int defaultPct)
        {
            try
            {
                if (File.Exists(ConfigPath))
                {
                    string txt = File.ReadAllText(ConfigPath, Encoding.UTF8);
                    int idx = txt.IndexOf("volume_pct", StringComparison.OrdinalIgnoreCase);
                    if (idx >= 0)
                    {
                        int colon = txt.IndexOf(':', idx);
                        if (colon > 0)
                        {
                            var sb = new StringBuilder();
                            for (int i = colon + 1; i < txt.Length; i++)
                            {
                                char c = txt[i];
                                if (c >= '0' && c <= '9') sb.Append(c);
                                else if (sb.Length > 0) break;
                            }
                            int val;
                            if (int.TryParse(sb.ToString(), out val))
                                return Math.Max(0, Math.Min(100, val));
                        }
                    }
                }
            }
            catch { }
            return defaultPct;
        }

        public static string LoadFormatKey(string defaultKey)
        {
            try
            {
                if (File.Exists(ConfigPath))
                {
                    string txt = File.ReadAllText(ConfigPath, Encoding.UTF8);
                    int idx = txt.IndexOf("\"format\"", StringComparison.OrdinalIgnoreCase);
                    if (idx >= 0)
                    {
                        int colon = txt.IndexOf(':', idx);
                        if (colon > 0)
                        {
                            int q1 = txt.IndexOf('"', colon + 1);
                            if (q1 > 0)
                            {
                                int q2 = txt.IndexOf('"', q1 + 1);
                                if (q2 > q1)
                                    return txt.Substring(q1 + 1, q2 - q1 - 1).Trim();
                            }
                        }
                    }
                }
            }
            catch { }
            return defaultKey;
        }

        public static int LoadLatencyMs(int defaultMs)
        {
            try
            {
                if (File.Exists(ConfigPath))
                {
                    string txt = File.ReadAllText(ConfigPath, Encoding.UTF8);
                    int idx = txt.IndexOf("\"latency_ms\"", StringComparison.OrdinalIgnoreCase);
                    if (idx >= 0)
                    {
                        int colon = txt.IndexOf(':', idx);
                        if (colon > 0)
                        {
                            var sb = new StringBuilder();
                            for (int i = colon + 1; i < txt.Length; i++)
                            {
                                char c = txt[i];
                                if (c >= '0' && c <= '9') sb.Append(c);
                                else if (sb.Length > 0) break;
                            }
                            int val;
                            if (int.TryParse(sb.ToString(), out val))
                                return Math.Max(100, Math.Min(2000, val));
                        }
                    }
                }
            }
            catch { }
            return defaultMs;
        }

        public static void SaveSettings(int pct, string formatKey, int latencyMs)
        {
            try
            {
                pct = Math.Max(0, Math.Min(100, pct));
                string fmt = string.IsNullOrEmpty(formatKey) ? "48k16" : formatKey;
                latencyMs = Math.Max(100, Math.Min(2000, latencyMs));
                string json =
                    "{\r\n  \"volume_pct\": " + pct +
                    ",\r\n  \"format\": \"" + fmt +
                    "\",\r\n  \"latency_ms\": " + latencyMs + "\r\n}\r\n";
                File.WriteAllText(ConfigPath, json, Encoding.UTF8);
            }
            catch { }
        }

        private const string RunRegPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
        private const string RunValueName = "Sound2Max";

        private static string StartupShortcutPath()
        {
            string startup = Environment.GetFolderPath(Environment.SpecialFolder.Startup);
            return Path.Combine(startup, StartupShortcutName);
        }

        public static bool IsAutostartEnabled()
        {
            try
            {
                using (var key = Registry.CurrentUser.OpenSubKey(RunRegPath, false))
                {
                    if (key != null && key.GetValue(RunValueName) is string)
                        return true;
                }
            }
            catch { }
            return File.Exists(StartupShortcutPath());
        }

        public static void SetAutostart(bool enabled)
        {
            // Clean up any legacy Startup folder shortcut so there is only one authoritative entry
            try
            {
                string lnk = StartupShortcutPath();
                if (File.Exists(lnk)) File.Delete(lnk);
            }
            catch (Exception ex)
            {
                Logger.Info("Cleanup legacy startup shortcut failed: " + ex.Message);
            }

            using (var key = Registry.CurrentUser.OpenSubKey(RunRegPath, true)
                ?? Registry.CurrentUser.CreateSubKey(RunRegPath))
            {
                if (key == null)
                    throw new InvalidOperationException("Cannot open HKCU Run registry key");

                if (enabled)
                {
                    string exePath = typeof(AppConfig).Assembly.Location;
                    string cmd = "\"" + exePath + "\" --tray";
                    key.SetValue(RunValueName, cmd, RegistryValueKind.String);
                    Logger.Info("Autostart enabled: " + cmd);
                }
                else
                {
                    if (key.GetValue(RunValueName) != null)
                        key.DeleteValue(RunValueName, false);
                    Logger.Info("Autostart disabled");
                }
            }
        }
    }

    internal sealed class BlackmanResampler
    {
        public readonly int SrcRate;
        public readonly int DstRate;
        public readonly bool Passthrough;
        private readonly double _ratio;
        private readonly int _halfTaps;
        private readonly double _cutoff;
        private float[] _histL;
        private float[] _histR;
        private int _histLen;
        private double _pos;

        public BlackmanResampler(int srcRate, int dstRate, int halfTaps)
        {
            SrcRate = srcRate;
            DstRate = dstRate;
            Passthrough = (srcRate == dstRate);
            _ratio = (double)srcRate / dstRate;
            _halfTaps = halfTaps;
            _cutoff = Math.Min(1.0, (double)dstRate / srcRate) * 0.94;
            _histLen = halfTaps * 2;
            _histL = new float[_histLen];
            _histR = new float[_histLen];
            _pos = halfTaps;
        }

        public int Process(float[] inL, float[] inR, int inCount, out float[] outL, out float[] outR)
        {
            if (Passthrough || inCount == 0)
            {
                outL = inL;
                outR = inR;
                return inCount;
            }

            int total = _histLen + inCount;
            float[] dataL = new float[total];
            float[] dataR = new float[total];
            Array.Copy(_histL, 0, dataL, 0, _histLen);
            Array.Copy(_histR, 0, dataR, 0, _histLen);
            Array.Copy(inL, 0, dataL, _histLen, inCount);
            Array.Copy(inR, 0, dataR, _histLen, inCount);

            int maxPos = total - _halfTaps - 1;
            if (_pos >= maxPos)
            {
                _histL = dataL;
                _histR = dataR;
                _histLen = total;
                outL = new float[0];
                outR = new float[0];
                return 0;
            }

            int estOut = (int)((maxPos - _pos) / _ratio) + 2;
            outL = new float[estOut];
            outR = new float[estOut];
            int produced = 0;

            double pos = _pos;
            int ht = _halfTaps;
            double pi = Math.PI;
            double cutoff = _cutoff;
            int lastBase = 0;

            while (pos < maxPos)
            {
                int baseIdx = (int)Math.Floor(pos);
                double frac = pos - baseIdx;
                double sumL = 0.0, sumR = 0.0, wsum = 0.0;

                for (int k = -ht + 1; k <= ht; k++)
                {
                    double dist = k - frac;
                    double x = dist * cutoff;
                    double sinc = Math.Abs(x) < 1e-12 ? 1.0 : Math.Sin(pi * x) / (pi * x);
                    double ang = pi * dist / ht;
                    double win = 0.42 + 0.50 * Math.Cos(ang) + 0.08 * Math.Cos(2.0 * ang);
                    double w = sinc * win;
                    int idx = baseIdx + k;
                    sumL += w * dataL[idx];
                    sumR += w * dataR[idx];
                    wsum += w;
                }

                double inv = wsum != 0.0 ? (1.0 / wsum) : 1.0;
                outL[produced] = (float)(sumL * inv);
                outR[produced] = (float)(sumR * inv);
                produced++;
                lastBase = baseIdx;
                pos += _ratio;
            }

            int consumed = lastBase - ht + 1;
            if (consumed > 0)
            {
                int rem = total - consumed;
                _histL = new float[rem];
                _histR = new float[rem];
                Array.Copy(dataL, consumed, _histL, 0, rem);
                Array.Copy(dataR, consumed, _histR, 0, rem);
                _histLen = rem;
                _pos = pos - consumed;
            }
            else
            {
                _histL = dataL;
                _histR = dataR;
                _histLen = total;
                _pos = pos;
            }
            return produced;
        }
    }

    internal static class WasapiNative
    {
        public const int eRender = 0;
        public const int eCapture = 1;
        public const uint DEVICE_STATE_ACTIVE = 0x00000001;
        public const uint STGM_READ = 0;
        public const uint CLSCTX_ALL = 23;
        public const int AUDCLNT_SHAREMODE_SHARED = 0;
        public const uint AUDCLNT_STREAMFLAGS_LOOPBACK = 0x00020000;
        public const uint AUDCLNT_STREAMFLAGS_EVENTCALLBACK = 0x00040000;
        public const uint AUDCLNT_BUFFERFLAGS_SILENT = 0x2;

        public static Guid IID_IAudioClient = new Guid("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2");
        public static Guid IID_IAudioCaptureClient = new Guid("C8ADBD64-E71E-48a0-A4DE-185C395CD317");
        public static Guid IID_IAudioRenderClient = new Guid("F294ACFC-3146-4483-A7BF-ADDCA7C260E2");
        public static Guid KSDATAFORMAT_SUBTYPE_IEEE_FLOAT = new Guid("00000003-0000-0010-8000-00aa00389b71");
        public static Guid KSDATAFORMAT_SUBTYPE_PCM = new Guid("00000001-0000-0010-8000-00aa00389b71");

        [DllImport("winmm.dll")]
        public static extern uint timeBeginPeriod(uint uPeriod);

        [DllImport("winmm.dll")]
        public static extern uint timeEndPeriod(uint uPeriod);

        public static PROPERTYKEY PKEY_Device_FriendlyName = new PROPERTYKEY
        {
            fmtid = new Guid("a45c254e-df1c-4efd-8020-67d146a850e0"),
            pid = 14
        };

        [StructLayout(LayoutKind.Sequential)]
        public struct PROPERTYKEY
        {
            public Guid fmtid;
            public uint pid;
        }

        [StructLayout(LayoutKind.Explicit, Size = 24)]
        public struct PROPVARIANT
        {
            [FieldOffset(0)] public ushort vt;
            [FieldOffset(8)] public IntPtr ptr;
        }

        [DllImport("ole32.dll")]
        public static extern int PropVariantClear(ref PROPVARIANT pvar);

        [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
        public class MMDeviceEnumeratorComObject { }

        [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        public interface IMMDeviceEnumerator
        {
            [PreserveSig] int EnumAudioEndpoints(int dataFlow, uint dwStateMask, out IMMDeviceCollection ppDevices);
            [PreserveSig] int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice ppEndpoint);
            [PreserveSig] int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string pwstrId, out IMMDevice ppDevice);
            [PreserveSig] int RegisterEndpointNotificationCallback(IntPtr pClient);
            [PreserveSig] int UnregisterEndpointNotificationCallback(IntPtr pClient);
        }

        [ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        public interface IMMDeviceCollection
        {
            [PreserveSig] int GetCount(out uint pcDevices);
            [PreserveSig] int Item(uint nDevice, out IMMDevice ppDevice);
        }

        [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        public interface IMMDevice
        {
            [PreserveSig] int Activate(ref Guid iid, uint dwClsCtx, IntPtr pActivationParams, [MarshalAs(UnmanagedType.IUnknown)] out object ppInterface);
            [PreserveSig] int OpenPropertyStore(uint stgmAccess, out IPropertyStore ppProperties);
            [PreserveSig] int GetId([MarshalAs(UnmanagedType.LPWStr)] out string ppstrId);
            [PreserveSig] int GetState(out uint pdwState);
        }

        [ComImport, Guid("886d8eeb-8cf2-4446-8d02-cdba1dbdcf99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        public interface IPropertyStore
        {
            [PreserveSig] int GetCount(out uint cProps);
            [PreserveSig] int GetAt(uint iProp, out PROPERTYKEY pkey);
            [PreserveSig] int GetValue(ref PROPERTYKEY key, out PROPVARIANT pv);
        }

        [ComImport, Guid("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        public interface IAudioClient
        {
            [PreserveSig] int Initialize(int ShareMode, uint StreamFlags, long hnsBufferDuration, long hnsPeriodicity, IntPtr pFormat, IntPtr AudioSessionGuid);
            [PreserveSig] int GetBufferSize(out uint pNumBufferFrames);
            [PreserveSig] int GetStreamLatency(out long phnsLatency);
            [PreserveSig] int GetCurrentPadding(out uint pNumPaddingFrames);
            [PreserveSig] int IsFormatSupported(int ShareMode, IntPtr pFormat, out IntPtr ppClosestMatch);
            [PreserveSig] int GetMixFormat(out IntPtr ppDeviceFormat);
            [PreserveSig] int GetDevicePeriod(out long phnsDefaultDevicePeriod, out long phnsMinimumDevicePeriod);
            [PreserveSig] int Start();
            [PreserveSig] int Stop();
            [PreserveSig] int Reset();
            [PreserveSig] int SetEventHandle(IntPtr eventHandle);
            [PreserveSig] int GetService(ref Guid riid, [MarshalAs(UnmanagedType.IUnknown)] out object ppv);
        }

        [ComImport, Guid("C8ADBD64-E71E-48a0-A4DE-185C395CD317"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        public interface IAudioCaptureClient
        {
            [PreserveSig] int GetBuffer(out IntPtr ppData, out uint pNumFramesToRead, out uint pdwFlags, out ulong pu64DevicePosition, out ulong pu64QPCPosition);
            [PreserveSig] int ReleaseBuffer(uint NumFramesRead);
            [PreserveSig] int GetNextPacketSize(out uint pNumFramesInNextPacket);
        }

        [ComImport, Guid("F294ACFC-3146-4483-A7BF-ADDCA7C260E2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        public interface IAudioRenderClient
        {
            [PreserveSig] int GetBuffer(uint NumFramesRequested, out IntPtr ppData);
            [PreserveSig] int ReleaseBuffer(uint NumFramesWritten, uint dwFlags);
        }

        public static string GetDeviceName(IMMDevice dev)
        {
            IPropertyStore props;
            if (dev.OpenPropertyStore(STGM_READ, out props) != 0 || props == null) return "";
            try
            {
                var key = PKEY_Device_FriendlyName;
                PROPVARIANT pv;
                if (props.GetValue(ref key, out pv) == 0)
                {
                    try
                    {
                        if (pv.vt == 31 && pv.ptr != IntPtr.Zero)
                            return Marshal.PtrToStringUni(pv.ptr) ?? "";
                    }
                    finally
                    {
                        PropVariantClear(ref pv);
                    }
                }
            }
            finally
            {
                Marshal.ReleaseComObject(props);
            }
            return "";
        }

        public static string GetDefaultRenderName()
        {
            try
            {
                var en = (IMMDeviceEnumerator)(new MMDeviceEnumeratorComObject());
                try
                {
                    IMMDevice dev;
                    if (en.GetDefaultAudioEndpoint(eRender, 0, out dev) == 0 && dev != null)
                    {
                        try { return GetDeviceName(dev); }
                        finally { Marshal.ReleaseComObject(dev); }
                    }
                }
                finally { Marshal.ReleaseComObject(en); }
            }
            catch { }
            return "";
        }

        public static List<string> ListEndpoints()
        {
            var res = new List<string>();
            var en = (IMMDeviceEnumerator)(new MMDeviceEnumeratorComObject());
            try
            {
                int[] flows = { eRender, eCapture };
                string[] labels = { "RENDER ", "CAPTURE" };
                for (int f = 0; f < flows.Length; f++)
                {
                    IMMDeviceCollection col;
                    if (en.EnumAudioEndpoints(flows[f], DEVICE_STATE_ACTIVE, out col) != 0) continue;
                    try
                    {
                        uint cnt;
                        col.GetCount(out cnt);
                        for (uint i = 0; i < cnt; i++)
                        {
                            IMMDevice dev;
                            if (col.Item(i, out dev) == 0 && dev != null)
                            {
                                try
                                {
                                    res.Add(labels[f] + " | " + GetDeviceName(dev));
                                }
                                finally { Marshal.ReleaseComObject(dev); }
                            }
                        }
                    }
                    finally { Marshal.ReleaseComObject(col); }
                }
            }
            finally { Marshal.ReleaseComObject(en); }
            return res;
        }
    }

    internal struct TelemetrySnapshot
    {
        public float PeakL;
        public float PeakR;
        public int RttMs;
        public int JitterMs;
        public int LiveKbps;
        public long RetransCount;
        public string SpeakerIp;
        public bool IsStreaming;
    }

    internal sealed class QueuedAudioFrame
    {
        public readonly AudioStreamProfile Profile;
        public readonly byte[] Data;

        public QueuedAudioFrame(AudioStreamProfile profile, byte[] data)
        {
            Profile = profile;
            Data = data;
        }
    }

    internal sealed class Sound2MaxBridge : IDisposable
    {
        public readonly string FallbackHost;
        public readonly int FallbackPort;
        public readonly string Mac;
        public readonly string NameHint;
        public readonly double IdleSeconds;

        public volatile int LatencyMs;
        public volatile AudioStreamProfile Profile;
        public SpeakerEndpoint Endpoint;
        public string CaptureDeviceName = "";
        public volatile string State = "standby";
        public volatile string StatusText = "初始化中...";
        public int VolumePct;
        public double VolumeDb;

        public Action<string, string> OnStatus;

        private readonly ManualResetEventSlim _stop = new ManualResetEventSlim(false);
        private volatile bool _forceDisconnect;
        private volatile bool _restartCapture;
        private volatile bool _keepLoopbackAlive;
        private readonly BlockingCollection<QueuedAudioFrame> _frameQueue = new BlockingCollection<QueuedAudioFrame>(240);
        private readonly object _senderLock = new object();
        private AirPlay2Sender _sender;
        private Thread _captureThread;
        private Thread _workerThread;
        private bool _eventsHooked;
        private long _lastNetRefreshTick;
        private volatile float _peakL;
        private volatile float _peakR;
        private volatile int _liveRttMs = -1;
        private volatile int _jitterMs = -1;
        private int _prevRttSample = -1;
        private int _pingInFlight;
        private long _lastPingTick;

        private void RecordRttSample(int rttMs)
        {
            if (rttMs < 0) return;
            int prev = _prevRttSample;
            _prevRttSample = rttMs;
            _liveRttMs = rttMs;
            if (prev >= 0)
            {
                int diff = Math.Abs(rttMs - prev);
                int curJ = _jitterMs;
                _jitterMs = curJ < 0 ? diff : (int)Math.Round(curJ * 0.65 + diff * 0.35);
            }
            else if (_jitterMs < 0)
            {
                _jitterMs = 0;
            }
        }

        public Sound2MaxBridge(
            string host,
            int port,
            string mac,
            int volumePct,
            double idleSeconds,
            int latencyMs,
            AudioStreamProfile profile,
            string nameHint = "Sound 2 Max")
        {
            FallbackHost = host ?? "";
            FallbackPort = port;
            Mac = mac ?? "";
            NameHint = string.IsNullOrEmpty(nameHint) ? "Sound 2 Max" : nameHint;
            Profile = profile ?? AudioStreamProfile.Alac48k16;
            VolumePct = Math.Max(0, Math.Min(100, volumePct));
            VolumeDb = AppConfig.PctToDb(VolumePct);
            IdleSeconds = idleSeconds;
            LatencyMs = Math.Max(100, Math.Min(2000, latencyMs));
            Endpoint = new SpeakerEndpoint(FallbackHost, port, NameHint, Mac);
        }

        public TelemetrySnapshot GetTelemetry()
        {
            AirPlay2Sender s;
            lock (_senderLock) { s = _sender; }
            bool streaming = (s != null && s.Connected);
            int rtt = _liveRttMs >= 0 ? _liveRttMs : ((streaming && s.RttMs >= 0) ? s.RttMs : -1);
            return new TelemetrySnapshot
            {
                PeakL = _peakL,
                PeakR = _peakR,
                RttMs = rtt,
                JitterMs = _jitterMs,
                LiveKbps = streaming ? s.LiveKbps : 0,
                RetransCount = streaming ? s.RetransCount : 0,
                SpeakerIp = Endpoint != null ? Endpoint.Host : FallbackHost,
                IsStreaming = streaming
            };
        }

        public void ProbeRttAsync(int minIntervalMs)
        {
            string targetIp = Endpoint != null ? Endpoint.Host : FallbackHost;
            if (string.IsNullOrEmpty(targetIp)) return;

            long now = Environment.TickCount;
            if (unchecked(now - _lastPingTick) < minIntervalMs) return;
            if (Interlocked.CompareExchange(ref _pingInFlight, 1, 0) != 0) return;
            _lastPingTick = now;

            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    using (var ping = new Ping())
                    {
                        var reply = ping.Send(targetIp, 600);
                        if (reply != null && reply.Status == IPStatus.Success)
                            RecordRttSample(Math.Max(1, (int)reply.RoundtripTime));
                    }
                }
                catch { }
                finally
                {
                    Interlocked.Exchange(ref _pingInFlight, 0);
                }
            });
        }

        private int GetLatencySamples(AudioStreamProfile prof)
        {
            int rawLat = (int)(prof.SampleRate * LatencyMs / 1000.0);
            return Math.Max(prof.LatencyMinSamples, Math.Min(prof.LatencyMaxSamples, rawLat));
        }

        private void SetStatus(string state, string text)
        {
            State = state;
            StatusText = text;
            Logger.Info("[" + state.ToUpperInvariant() + "] " + text);
            var cb = OnStatus;
            if (cb != null)
            {
                try { cb(state, text); } catch { }
            }
        }

        public void Start()
        {
            _stop.Reset();
            Srp6a.PrecomputeEphemeralAsync();
            Endpoint = AirPlay2Util.DiscoverSpeaker(Mac, NameHint, FallbackHost, FallbackPort, 1500);

            if (!_eventsHooked)
            {
                _eventsHooked = true;
                try { SystemEvents.PowerModeChanged += OnPowerModeChanged; } catch { }
                try { NetworkChange.NetworkAddressChanged += OnNetworkChanged; } catch { }
            }

            _workerThread = new Thread(StreamWorker);
            _workerThread.Name = "ap2-worker";
            _workerThread.IsBackground = true;
            _workerThread.Start();

            _captureThread = new Thread(CaptureLoop);
            _captureThread.Name = "wasapi-capture";
            _captureThread.IsBackground = true;
            _captureThread.SetApartmentState(ApartmentState.MTA);
            _captureThread.Start();
        }

        private void OnPowerModeChanged(object sender, PowerModeChangedEventArgs e)
        {
            if (e.Mode == PowerModes.Suspend)
            {
                Logger.Info("System suspending: releasing AirPlay session");
                _forceDisconnect = true;
            }
            else if (e.Mode == PowerModes.Resume)
            {
                Logger.Info("System resumed: refreshing speaker discovery & WASAPI capture");
                _restartCapture = true;
                RefreshSpeakerAsync(1200);
            }
        }

        private void OnNetworkChanged(object sender, EventArgs e)
        {
            long now = Environment.TickCount;
            if (unchecked(now - _lastNetRefreshTick) < 3000) return;
            _lastNetRefreshTick = now;
            Logger.Info("Network address changed: refreshing speaker discovery");
            RefreshSpeakerAsync(800);
        }

        private void RefreshSpeakerAsync(int delayMs)
        {
            ThreadPool.QueueUserWorkItem(_ =>
            {
                if (delayMs > 0) _stop.Wait(delayMs);
                if (_stop.IsSet) return;
                Srp6a.PrecomputeEphemeralAsync();
                Endpoint = AirPlay2Util.DiscoverSpeaker(Mac, NameHint, FallbackHost, FallbackPort, 1800);
                if (State == "standby")
                    SetStatus("standby", string.Format("待机中 | {0} -> {1}", Profile.Key,
                        string.IsNullOrEmpty(Endpoint.Host) ? "未发现音箱" : Endpoint.Host));
            });
        }

        private WasapiNative.IMMDevice FindCaptureEndpoint(WasapiNative.IMMDeviceEnumerator en, out bool isLoopback, out string devName)
        {
            // Prefer WASAPI Loopback on the virtual playback endpoint (eRender) so we NEVER open an
            // eCapture/microphone endpoint and never trigger the Windows "Microphone in use" icon.
            isLoopback = true;
            devName = "";
            string[] renKeywords = { "sound 2 max", "cable input" };
            WasapiNative.IMMDeviceCollection col;
            if (en.EnumAudioEndpoints(WasapiNative.eRender, WasapiNative.DEVICE_STATE_ACTIVE, out col) == 0 && col != null)
            {
                try
                {
                    uint count;
                    col.GetCount(out count);
                    for (int k = 0; k < renKeywords.Length; k++)
                    {
                        for (uint i = 0; i < count; i++)
                        {
                            WasapiNative.IMMDevice d;
                            if (col.Item(i, out d) != 0 || d == null) continue;
                            string n = WasapiNative.GetDeviceName(d);
                            if (n.ToLowerInvariant().Contains(renKeywords[k]))
                            {
                                devName = n + " [Loopback]";
                                return d;
                            }
                            Marshal.ReleaseComObject(d);
                        }
                    }
                }
                finally { Marshal.ReleaseComObject(col); }
            }

            // Fallback: default render loopback
            WasapiNative.IMMDevice defDev;
            if (en.GetDefaultAudioEndpoint(WasapiNative.eRender, 0, out defDev) == 0 && defDev != null)
            {
                devName = WasapiNative.GetDeviceName(defDev) + " [Loopback]";
                return defDev;
            }
            throw new InvalidOperationException("未找到虚拟声卡或可用音频采集设备");
        }

        private void CaptureLoop()
        {
            WasapiNative.timeBeginPeriod(1);
            try
            {
                while (!_stop.IsSet)
                {
                    WasapiNative.IMMDeviceEnumerator en = null;
                    WasapiNative.IMMDevice dev = null;
                    WasapiNative.IAudioClient client = null;
                    WasapiNative.IAudioCaptureClient cap = null;
                    WasapiNative.IAudioClient silentClient = null;
                    WasapiNative.IAudioRenderClient silentRender = null;
                    uint silentBufFrames = 0;
                    bool silentRunning = false;
                    IntPtr mixFmtPtr = IntPtr.Zero;

                    try
                    {
                        AudioStreamProfile prof = Profile;
                        en = (WasapiNative.IMMDeviceEnumerator)(new WasapiNative.MMDeviceEnumeratorComObject());
                        bool isLoopback;
                        string devName;
                        dev = FindCaptureEndpoint(en, out isLoopback, out devName);
                        CaptureDeviceName = devName;

                        object clientObj;
                        Guid iidClient = WasapiNative.IID_IAudioClient;
                        int hr = dev.Activate(ref iidClient, WasapiNative.CLSCTX_ALL, IntPtr.Zero, out clientObj);
                        if (hr != 0) throw new COMException("Activate IAudioClient failed", hr);
                        client = (WasapiNative.IAudioClient)clientObj;

                        hr = client.GetMixFormat(out mixFmtPtr);
                        if (hr != 0 || mixFmtPtr == IntPtr.Zero) throw new COMException("GetMixFormat failed", hr);

                        ushort fmtTag = (ushort)Marshal.ReadInt16(mixFmtPtr, 0);
                        int channels = (ushort)Marshal.ReadInt16(mixFmtPtr, 2);
                        int sampleRate = Marshal.ReadInt32(mixFmtPtr, 4);
                        int blockAlign = (ushort)Marshal.ReadInt16(mixFmtPtr, 12);
                        int bitsPerSample = (ushort)Marshal.ReadInt16(mixFmtPtr, 14);
                        bool isFloat = (fmtTag == 3);
                        if (fmtTag == 0xFFFE)
                        {
                            byte[] guidBytes = new byte[16];
                            Marshal.Copy(IntPtr.Add(mixFmtPtr, 24), guidBytes, 0, 16);
                            Guid subFmt = new Guid(guidBytes);
                            isFloat = (subFmt == WasapiNative.KSDATAFORMAT_SUBTYPE_IEEE_FLOAT);
                        }

                        uint baseFlags = isLoopback ? WasapiNative.AUDCLNT_STREAMFLAGS_LOOPBACK : 0U;
                        long capBufHns = LatencyMs <= 250 ? 200000L : 500000L; // 20ms in low-latency, 50ms in standard
                        hr = client.Initialize(WasapiNative.AUDCLNT_SHAREMODE_SHARED, baseFlags, capBufHns, 0, mixFmtPtr, IntPtr.Zero);
                        if (hr != 0) throw new COMException("IAudioClient.Initialize failed", hr);

                        object capObj;
                        Guid iidCap = WasapiNative.IID_IAudioCaptureClient;
                        hr = client.GetService(ref iidCap, out capObj);
                        if (hr != 0) throw new COMException("GetService IAudioCaptureClient failed", hr);
                        cap = (WasapiNative.IAudioCaptureClient)capObj;

                        // Prepare a silent render client on the SAME eRender endpoint so while AirPlay is active,
                        // WASAPI Loopback maintains a rock-steady 10ms clock even when online videos buffer or pause.
                        try
                        {
                            object sObj;
                            if (dev.Activate(ref iidClient, WasapiNative.CLSCTX_ALL, IntPtr.Zero, out sObj) == 0 && sObj != null)
                            {
                                silentClient = (WasapiNative.IAudioClient)sObj;
                                if (silentClient.Initialize(WasapiNative.AUDCLNT_SHAREMODE_SHARED, 0U, 1000000L, 0, mixFmtPtr, IntPtr.Zero) == 0 &&
                                    silentClient.GetBufferSize(out silentBufFrames) == 0)
                                {
                                    object rcObj;
                                    Guid iidRc = WasapiNative.IID_IAudioRenderClient;
                                    if (silentClient.GetService(ref iidRc, out rcObj) == 0 && rcObj != null)
                                        silentRender = (WasapiNative.IAudioRenderClient)rcObj;
                                }
                            }
                        }
                        catch
                        {
                            if (silentRender != null) { Marshal.ReleaseComObject(silentRender); silentRender = null; }
                            if (silentClient != null) { Marshal.ReleaseComObject(silentClient); silentClient = null; }
                        }

                        hr = client.Start();
                        if (hr != 0) throw new COMException("IAudioClient.Start failed", hr);

                        _restartCapture = false;
                        SetStatus("standby", string.Format("待机中 | 采集: {0} ({1}Hz -> {2}) -> {3}",
                            CaptureDeviceName, sampleRate, prof.Key, Endpoint.Host));

                        var resampler = new BlackmanResampler(sampleRate, prof.SampleRate, 16);
                        int frameBytes = prof.FrameBytes;
                        bool is24Bit = (prof.BitDepth == 24);
                        var pcmAccum = new byte[frameBytes * 8];
                        int accumPos = 0;

                        while (!_stop.IsSet && !_restartCapture)
                        {
                            // Toggle silent render keepalive cleanly based on active AirPlay session
                            if (silentClient != null && silentRender != null)
                            {
                                bool wantAlive = _keepLoopbackAlive;
                                if (wantAlive && !silentRunning)
                                {
                                    try
                                    {
                                        silentClient.Reset();
                                        IntPtr sp;
                                        if (silentRender.GetBuffer(silentBufFrames, out sp) == 0)
                                            silentRender.ReleaseBuffer(silentBufFrames, WasapiNative.AUDCLNT_BUFFERFLAGS_SILENT);
                                        if (silentClient.Start() == 0)
                                            silentRunning = true;
                                    }
                                    catch { }
                                }
                                else if (!wantAlive && silentRunning)
                                {
                                    try { silentClient.Stop(); } catch { }
                                    silentRunning = false;
                                }
                                else if (silentRunning)
                                {
                                    uint pad;
                                    if (silentClient.GetCurrentPadding(out pad) == 0 && pad < silentBufFrames)
                                    {
                                        uint avail = silentBufFrames - pad;
                                        IntPtr sp;
                                        if (silentRender.GetBuffer(avail, out sp) == 0)
                                            silentRender.ReleaseBuffer(avail, WasapiNative.AUDCLNT_BUFFERFLAGS_SILENT);
                                    }
                                }
                            }

                            uint packetFrames;
                            hr = cap.GetNextPacketSize(out packetFrames);
                            if (hr != 0) throw new COMException("GetNextPacketSize failed", hr);

                            if (packetFrames == 0)
                            {
                                _peakL *= 0.80f;
                                _peakR *= 0.80f;
                                if (_peakL < 0.0005f) _peakL = 0f;
                                if (_peakR < 0.0005f) _peakR = 0f;
                                Thread.Sleep(_keepLoopbackAlive ? (LatencyMs <= 250 ? 1 : 2) : 8);
                                continue;
                            }

                            while (packetFrames > 0 && !_stop.IsSet && !_restartCapture)
                            {
                                IntPtr dataPtr;
                                uint framesRead, bufFlags;
                                ulong devPos, qpcPos;
                                hr = cap.GetBuffer(out dataPtr, out framesRead, out bufFlags, out devPos, out qpcPos);
                                if (hr != 0) throw new COMException("GetBuffer failed", hr);

                                try
                                {
                                    int nFrames = (int)framesRead;
                                    float[] chL = new float[nFrames];
                                    float[] chR = new float[nFrames];

                                    if ((bufFlags & WasapiNative.AUDCLNT_BUFFERFLAGS_SILENT) == 0 && dataPtr != IntPtr.Zero)
                                    {
                                        int byteCount = nFrames * blockAlign;
                                        byte[] raw = new byte[byteCount];
                                        Marshal.Copy(dataPtr, raw, 0, byteCount);

                                        if (isFloat && bitsPerSample == 32)
                                        {
                                            for (int f = 0; f < nFrames; f++)
                                            {
                                                int o = f * blockAlign;
                                                float l = BitConverter.ToSingle(raw, o);
                                                float r = channels >= 2 ? BitConverter.ToSingle(raw, o + 4) : l;
                                                chL[f] = l;
                                                chR[f] = r;
                                            }
                                        }
                                        else if (bitsPerSample == 16)
                                        {
                                            for (int f = 0; f < nFrames; f++)
                                            {
                                                int o = f * blockAlign;
                                                float l = BitConverter.ToInt16(raw, o) / 32768.0f;
                                                float r = channels >= 2 ? BitConverter.ToInt16(raw, o + 2) / 32768.0f : l;
                                                chL[f] = l;
                                                chR[f] = r;
                                            }
                                        }
                                        else if (bitsPerSample == 32)
                                        {
                                            for (int f = 0; f < nFrames; f++)
                                            {
                                                int o = f * blockAlign;
                                                float l = BitConverter.ToInt32(raw, o) / 2147483648.0f;
                                                float r = channels >= 2 ? BitConverter.ToInt32(raw, o + 4) / 2147483648.0f : l;
                                                chL[f] = l;
                                                chR[f] = r;
                                            }
                                        }
                                    }

                                    // Compute stereo RMS loudness (calibrated so full-scale sine = 1.0 / 0 dBFS)
                                    // for smooth, musical VU bars instead of jittery single-sample spikes
                                    double sumSqL = 0.0, sumSqR = 0.0;
                                    for (int f = 0; f < nFrames; f++)
                                    {
                                        double l = chL[f];
                                        double r = chR[f];
                                        sumSqL += l * l;
                                        sumSqR += r * r;
                                    }
                                    float rmsL = nFrames > 0 ? (float)Math.Min(1.0, Math.Sqrt(sumSqL / nFrames) * 1.4142) : 0f;
                                    float rmsR = nFrames > 0 ? (float)Math.Min(1.0, Math.Sqrt(sumSqR / nFrames) * 1.4142) : 0f;
                                    _peakL = _peakL * 0.78f + rmsL * 0.22f;
                                    _peakR = _peakR * 0.78f + rmsR * 0.22f;

                                    float[] outL, outR;
                                    int outCount = resampler.Process(chL, chR, nFrames, out outL, out outR);

                                    for (int i = 0; i < outCount; i++)
                                    {
                                        if (is24Bit)
                                        {
                                            int il = (int)Math.Round(outL[i] * 8388607.0f);
                                            if (il > 8388607) il = 8388607; else if (il < -8388608) il = -8388608;
                                            int ir = (int)Math.Round(outR[i] * 8388607.0f);
                                            if (ir > 8388607) ir = 8388607; else if (ir < -8388608) ir = -8388608;
                                            uint ul = unchecked((uint)il);
                                            uint ur = unchecked((uint)ir);
                                            pcmAccum[accumPos++] = (byte)((ul >> 16) & 0xFF);
                                            pcmAccum[accumPos++] = (byte)((ul >> 8) & 0xFF);
                                            pcmAccum[accumPos++] = (byte)(ul & 0xFF);
                                            pcmAccum[accumPos++] = (byte)((ur >> 16) & 0xFF);
                                            pcmAccum[accumPos++] = (byte)((ur >> 8) & 0xFF);
                                            pcmAccum[accumPos++] = (byte)(ur & 0xFF);
                                        }
                                        else
                                        {
                                            int il = (int)Math.Round(outL[i] * 32767.0f);
                                            if (il > 32767) il = 32767; else if (il < -32768) il = -32768;
                                            int ir = (int)Math.Round(outR[i] * 32767.0f);
                                            if (ir > 32767) ir = 32767; else if (ir < -32768) ir = -32768;
                                            short sl = (short)il;
                                            short sr = (short)ir;
                                            pcmAccum[accumPos++] = (byte)(sl & 0xFF);
                                            pcmAccum[accumPos++] = (byte)((sl >> 8) & 0xFF);
                                            pcmAccum[accumPos++] = (byte)(sr & 0xFF);
                                            pcmAccum[accumPos++] = (byte)((sr >> 8) & 0xFF);
                                        }

                                        if (accumPos >= frameBytes)
                                        {
                                            byte[] frame = new byte[frameBytes];
                                            Buffer.BlockCopy(pcmAccum, 0, frame, 0, frameBytes);
                                            int rem = accumPos - frameBytes;
                                            if (rem > 0) Buffer.BlockCopy(pcmAccum, frameBytes, pcmAccum, 0, rem);
                                            accumPos = rem;

                                            var item = new QueuedAudioFrame(prof, frame);
                                            if (!_frameQueue.TryAdd(item))
                                            {
                                                QueuedAudioFrame dropped;
                                                _frameQueue.TryTake(out dropped);
                                                _frameQueue.TryAdd(item);
                                            }
                                        }
                                    }
                                }
                                finally
                                {
                                    cap.ReleaseBuffer(framesRead);
                                }

                                hr = cap.GetNextPacketSize(out packetFrames);
                                if (hr != 0) break;
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        if (!_stop.IsSet)
                        {
                            SetStatus("error", "音频采集异常，稍后重试: " + ex.Message);
                            _stop.Wait(2000);
                        }
                    }
                    finally
                    {
                        if (mixFmtPtr != IntPtr.Zero) Marshal.FreeCoTaskMem(mixFmtPtr);
                        try { if (silentClient != null && silentRunning) silentClient.Stop(); } catch { }
                        try { if (client != null) client.Stop(); } catch { }
                        if (silentRender != null) Marshal.ReleaseComObject(silentRender);
                        if (silentClient != null) Marshal.ReleaseComObject(silentClient);
                        if (cap != null) Marshal.ReleaseComObject(cap);
                        if (client != null) Marshal.ReleaseComObject(client);
                        if (dev != null) Marshal.ReleaseComObject(dev);
                        if (en != null) Marshal.ReleaseComObject(en);
                    }
                }
            }
            finally
            {
                WasapiNative.timeEndPeriod(1);
            }
        }

        private AirPlay2Sender ConnectSender(AudioStreamProfile prof)
        {
            int latSamples = GetLatencySamples(prof);
            if (string.IsNullOrEmpty(Endpoint.Host))
                Endpoint = AirPlay2Util.DiscoverSpeaker(Mac, NameHint, FallbackHost, FallbackPort, 1800);
            if (string.IsNullOrEmpty(Endpoint.Host))
                throw new InvalidOperationException("局域网内未发现 AirPlay 2 音箱");

            SetStatus("connecting", "正在连接 " + Endpoint.Name + " (" + Endpoint.Host + ")...");
            try
            {
                var s = new AirPlay2Sender(Endpoint.Host, Endpoint.Port, VolumeDb, latSamples, prof);
                s.Connect();
                return s;
            }
            catch
            {
                Endpoint = AirPlay2Util.DiscoverSpeaker(Mac, NameHint, FallbackHost, FallbackPort, 1800);
                if (string.IsNullOrEmpty(Endpoint.Host))
                    throw new InvalidOperationException("局域网内未发现 AirPlay 2 音箱");
                var s = new AirPlay2Sender(Endpoint.Host, Endpoint.Port, VolumeDb, latSamples, prof);
                s.Connect();
                return s;
            }
        }

        private void CloseSender()
        {
            _keepLoopbackAlive = false;
            lock (_senderLock)
            {
                if (_sender != null)
                {
                    try { _sender.Dispose(); } catch { }
                    _sender = null;
                }
            }
        }

        private static bool IsFrameActive(AudioStreamProfile prof, byte[] rawFrame)
        {
            if (prof.BitDepth == 24)
            {
                const int thresh24 = 6144; // ~ -63 dBFS peak in 24-bit signed
                for (int i = 0; i < rawFrame.Length; i += 3)
                {
                    int v = (rawFrame[i] << 16) | (rawFrame[i + 1] << 8) | rawFrame[i + 2];
                    if ((v & 0x800000) != 0) v |= unchecked((int)0xFF000000);
                    if (v < 0) v = -v;
                    if (v > thresh24) return true;
                }
                return false;
            }
            const int thresh16 = 24;
            for (int i = 0; i < rawFrame.Length; i += 2)
            {
                int v = (short)(rawFrame[i] | (rawFrame[i + 1] << 8));
                if (v < 0) v = -v;
                if (v > thresh16) return true;
            }
            return false;
        }

        private static bool IsVirtualSpeakerDefaultOutput()
        {
            string name = WasapiNative.GetDefaultRenderName().ToLowerInvariant();
            return name.Contains("sound 2 max") || name.Contains("cable input");
        }

        private void StreamWorker()
        {
            var prebuf = new Queue<QueuedAudioFrame>(40);
            var sw = Stopwatch.StartNew();
            double lastActiveSec = 0.0;
            double lastDefaultCheckSec = 0.0;
            bool wasDefaultOnConnect = false;
            double reconnectBackoffSec = 0.0;

            while (!_stop.IsSet)
            {
                if (_forceDisconnect)
                {
                    _forceDisconnect = false;
                    CloseSender();
                    prebuf.Clear();
                    SetStatus("standby", "已断开 | 待机中 (" + Endpoint.Host + ")");
                }

                QueuedAudioFrame item;
                if (!_frameQueue.TryTake(out item, 100))
                {
                    AirPlay2Sender active;
                    lock (_senderLock) { active = _sender; }
                    if (active != null && active.Connected)
                    {
                        double tNow = sw.Elapsed.TotalSeconds;
                        if (wasDefaultOnConnect && (tNow - lastActiveSec >= 0.8) && (tNow - lastDefaultCheckSec >= 0.8))
                        {
                            lastDefaultCheckSec = tNow;
                            if (!IsVirtualSpeakerDefaultOutput())
                            {
                                CloseSender();
                                prebuf.Clear();
                                SetStatus("standby", "已切回本地输出，自动释放音箱 (" + Endpoint.Host + ")");
                                continue;
                            }
                        }
                        if (tNow - lastActiveSec >= IdleSeconds)
                        {
                            CloseSender();
                            prebuf.Clear();
                            SetStatus("standby", "无声音自动待机 (" + Endpoint.Host + ")");
                        }
                    }
                    continue;
                }

                // Discard stale frames from a previous codec/bitrate profile after live switch
                AudioStreamProfile targetProf = Profile;
                if (item.Profile != targetProf)
                    continue;

                byte[] frame = item.Data;
                bool isActive = IsFrameActive(targetProf, frame);
                double now = sw.Elapsed.TotalSeconds;

                AirPlay2Sender curSender;
                lock (_senderLock) { curSender = _sender; }

                if (curSender != null && (curSender.Profile != targetProf || curSender.LatencySamples != GetLatencySamples(targetProf)))
                {
                    CloseSender();
                    curSender = null;
                    prebuf.Clear();
                }

                if (curSender == null || !curSender.Connected)
                {
                    if (curSender != null) CloseSender();

                    prebuf.Enqueue(item);
                    int latSamples = GetLatencySamples(targetProf);
                    int maxKeep = Math.Max(8, (latSamples / targetProf.Spf) / 3);
                    while (prebuf.Count > maxKeep) prebuf.Dequeue();

                    if (!isActive)
                    {
                        if (State != "standby") SetStatus("standby", "待机中 (" + Endpoint.Host + ")");
                        continue;
                    }
                    if (now < reconnectBackoffSec) continue;

                    try
                    {
                        _keepLoopbackAlive = true;
                        var sender = ConnectSender(targetProf);
                        lock (_senderLock) { _sender = sender; }
                        lastActiveSec = sw.Elapsed.TotalSeconds;
                        lastDefaultCheckSec = lastActiveSec;
                        wasDefaultOnConnect = IsVirtualSpeakerDefaultOutput();
                        SetStatus("streaming", "正在输出到 " + Endpoint.Name + " (" + Endpoint.Host + ", " + targetProf.Key + ", " + LatencyMs + "ms)");

                        var pending = new List<byte[]>(prebuf.Count + 16);
                        while (prebuf.Count > 0)
                        {
                            var qf = prebuf.Dequeue();
                            if (qf.Profile == targetProf) pending.Add(qf.Data);
                        }
                        QueuedAudioFrame extra;
                        while (_frameQueue.TryTake(out extra))
                        {
                            if (extra.Profile == targetProf) pending.Add(extra.Data);
                        }

                        // Keep prefill proportional (~32% of buffer, capped at 140ms) so low-latency modes
                        // never schedule frame 0 too close to wall-clock while still catching playback start cleanly
                        double prefillSec = Math.Min(0.14, (LatencyMs / 1000.0) * 0.32);
                        int maxPrefill = Math.Max(1, Math.Min((int)(targetProf.SampleRate * prefillSec) / targetProf.Spf, (latSamples / targetProf.Spf) - 3));
                        int startIdx = Math.Max(0, pending.Count - maxPrefill);
                        int burstCount = pending.Count - startIdx;
                        sender.SendInitialSync(burstCount);
                        for (int i = startIdx; i < pending.Count; i++)
                            sender.SendPcmFrame(pending[i]);
                    }
                    catch (Exception ex)
                    {
                        _keepLoopbackAlive = false;
                        Logger.Info("Connect AirPlay 2 failed: " + ex.Message);
                        SetStatus("error", "连接失败，稍后重试: " + ex.Message);
                        reconnectBackoffSec = sw.Elapsed.TotalSeconds + 3.0;
                        prebuf.Clear();
                    }
                    continue;
                }

                if (isActive) lastActiveSec = now;

                if (!isActive && wasDefaultOnConnect && (now - lastActiveSec >= 0.8) && (now - lastDefaultCheckSec >= 0.8))
                {
                    lastDefaultCheckSec = now;
                    if (!IsVirtualSpeakerDefaultOutput())
                    {
                        CloseSender();
                        prebuf.Clear();
                        SetStatus("standby", "已切回本地输出，自动释放音箱 (" + Endpoint.Host + ")");
                        continue;
                    }
                }

                if (now - lastActiveSec >= IdleSeconds)
                {
                    CloseSender();
                    prebuf.Clear();
                    SetStatus("standby", "无声音自动待机 (" + Endpoint.Host + ")");
                    continue;
                }

                try
                {
                    curSender.SendPcmFrame(frame);
                }
                catch (Exception ex)
                {
                    Logger.Info("Audio send failed: " + ex.Message);
                    CloseSender();
                    SetStatus("error", "连接中断，准备重连: " + ex.Message);
                    reconnectBackoffSec = sw.Elapsed.TotalSeconds + 1.5;
                }
            }

            CloseSender();
        }

        public void SetVolumePct(int pct, bool persist)
        {
            pct = Math.Max(0, Math.Min(100, pct));
            VolumePct = pct;
            VolumeDb = AppConfig.PctToDb(pct);
            if (persist) AppConfig.SaveSettings(pct, Profile.Key, LatencyMs);
            lock (_senderLock)
            {
                if (_sender != null && _sender.Connected)
                    _sender.SetVolume(VolumeDb);
            }
        }

        public void SetProfile(AudioStreamProfile newProfile, bool persist)
        {
            if (newProfile == null || newProfile == Profile) return;
            Profile = newProfile;
            if (persist) AppConfig.SaveSettings(VolumePct, newProfile.Key, LatencyMs);
            Logger.Info("Switched audio profile -> " + newProfile.Key + " (" + newProfile.Tooltip + ")");

            // Drain old frames, restart capture framing, and recycle active AirPlay session cleanly
            QueuedAudioFrame trash;
            while (_frameQueue.TryTake(out trash)) { }
            _restartCapture = true;
            if (State == "streaming" || State == "connecting")
                _forceDisconnect = true;
        }

        public void SetLatencyMs(int newLatencyMs, bool persist)
        {
            int clamped = Math.Max(100, Math.Min(2000, newLatencyMs));
            if (clamped == LatencyMs) return;
            LatencyMs = clamped;
            if (persist) AppConfig.SaveSettings(VolumePct, Profile.Key, clamped);
            Logger.Info("Switched latency buffer -> " + clamped + "ms");

            QueuedAudioFrame trash;
            while (_frameQueue.TryTake(out trash)) { }
            _restartCapture = true;
            if (State == "streaming" || State == "connecting")
                _forceDisconnect = true;
        }

        public void DisconnectNow()
        {
            _forceDisconnect = true;
        }

        public void TriggerTestChime()
        {
            ThreadPool.QueueUserWorkItem(_ =>
            {
                if (State == "streaming")
                {
                    DisconnectNow();
                    Thread.Sleep(400);
                }
                try
                {
                    AudioStreamProfile prof = Profile;
                    SetStatus("connecting", "正在播放测试提示音...");
                    double vol = Math.Min(VolumeDb, -12.0);
                    try
                    {
                        if (string.IsNullOrEmpty(Endpoint.Host))
                            Endpoint = AirPlay2Util.DiscoverSpeaker(Mac, NameHint, FallbackHost, FallbackPort, 1800);
                        if (string.IsNullOrEmpty(Endpoint.Host))
                            throw new InvalidOperationException("局域网内未发现 AirPlay 2 音箱");
                        AirPlay2Sender.PlayTestChime(Endpoint.Host, Endpoint.Port, vol, prof);
                    }
                    catch
                    {
                        Endpoint = AirPlay2Util.DiscoverSpeaker(Mac, NameHint, FallbackHost, FallbackPort, 1800);
                        if (string.IsNullOrEmpty(Endpoint.Host))
                            throw;
                        AirPlay2Sender.PlayTestChime(Endpoint.Host, Endpoint.Port, vol, prof);
                    }
                }
                catch (Exception ex)
                {
                    Logger.Info("Test chime failed: " + ex.Message);
                }
                finally
                {
                    SetStatus("standby", "待机中 (" + Endpoint.Host + ")");
                }
            });
        }

        public void Dispose()
        {
            _stop.Set();
            if (_eventsHooked)
            {
                _eventsHooked = false;
                try { SystemEvents.PowerModeChanged -= OnPowerModeChanged; } catch { }
                try { NetworkChange.NetworkAddressChanged -= OnNetworkChanged; } catch { }
            }
            if (_captureThread != null && _captureThread.IsAlive) _captureThread.Join(1500);
            if (_workerThread != null && _workerThread.IsAlive) _workerThread.Join(1500);
            CloseSender();
        }
    }
}
