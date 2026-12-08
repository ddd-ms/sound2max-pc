using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Threading;

namespace Sound2Max
{
    internal sealed class SpeakerEndpoint
    {
        public string Host;
        public int Port;
        public string Name;
        public string DeviceId;

        public SpeakerEndpoint(string host, int port, string name, string deviceId)
        {
            Host = host;
            Port = port;
            Name = name;
            DeviceId = deviceId;
        }
    }

    internal sealed class AudioStreamProfile
    {
        public readonly string Key;
        public readonly string ShortLabel;
        public readonly string SpecSummary;
        public readonly string Tooltip;
        public readonly int SampleRate;
        public readonly int BitDepth;      // 16 or 24
        public readonly int Spf;           // samples per RTP frame
        public readonly int CompressionType; // 2=ALAC, 4=AAC-LC
        public readonly long AudioFormat;  // AirPlay 2 audioFormat bitmask
        public readonly int BitrateKbps;   // >0 for AAC-LC, 0 for lossless ALAC
        public readonly int FrameBytes;    // raw stereo PCM bytes per frame (s16le for 16b/AAC, s24be for 24b)
        public readonly int LatencyMinSamples;
        public readonly int LatencyMaxSamples;

        public bool IsAac { get { return CompressionType == 4; } }

        private AudioStreamProfile(
            string key, string shortLabel, string specSummary, string tooltip,
            int sr, int bits, int spf, int ct, long audioFormat, int bitrateKbps)
        {
            Key = key;
            ShortLabel = shortLabel;
            SpecSummary = specSummary;
            Tooltip = tooltip;
            SampleRate = sr;
            BitDepth = bits;
            Spf = spf;
            CompressionType = ct;
            AudioFormat = audioFormat;
            BitrateKbps = bitrateKbps;
            FrameBytes = spf * (bits / 8) * 2;
            LatencyMinSamples = sr / 10; // 100 ms floor (verified accepted on Xiaomi Sound 2 Max)
            LatencyMaxSamples = sr * 2;  // 2000 ms ceiling
        }

        // Verified on Xiaomi Sound 2 Max (OH1M, AirPlay 2.7.1):
        public static readonly AudioStreamProfile Aac48k192 = new AudioStreamProfile(
            "aac192", "192k", "48kHz · AAC 流畅", "AAC-LC 192 kbps · 极流畅（弱网/在线视频推荐）", 48000, 16, 1024, 4, 0x800000L, 192);
        public static readonly AudioStreamProfile Aac48k320 = new AudioStreamProfile(
            "aac320", "320k", "48kHz · AAC 高清", "AAC-LC 320 kbps · 高清流畅（兼顾清晰与稳定）", 48000, 16, 1024, 4, 0x800000L, 320);
        public static readonly AudioStreamProfile Alac48k16 = new AudioStreamProfile(
            "48k16", "16-bit", "48kHz · ALAC 无损", "ALAC 48kHz / 16-bit 无损（1.54 Mbps）", 48000, 16, 352, 2, 0x100000L, 0);
        public static readonly AudioStreamProfile Alac48k24 = new AudioStreamProfile(
            "48k24", "24-bit", "48kHz · ALAC 母带", "ALAC 48kHz / 24-bit 无损母带（2.30 Mbps）", 48000, 24, 224, 2, 0x200000L, 0);
        public static readonly AudioStreamProfile Alac44k16 = new AudioStreamProfile(
            "44k16", "44.1k", "44.1kHz · ALAC 无损", "ALAC 44.1kHz / 16-bit 无损（1.41 Mbps）", 44100, 16, 352, 2, 0x040000L, 0);

        public static readonly AudioStreamProfile[] SelectableProfiles =
        {
            Aac48k192, Aac48k320, Alac48k16, Alac48k24
        };

        public static AudioStreamProfile Parse(string key)
        {
            if (string.IsNullOrEmpty(key)) return Alac48k16;
            string k = key.Trim().ToLowerInvariant();
            if (k == "aac192" || k == "192k") return Aac48k192;
            if (k == "aac320" || k == "320k" || k == "aac256") return Aac48k320;
            if (k == "48k24" || k == "24b") return Alac48k24;
            if (k == "44k16" || k == "44100") return Alac44k16;
            return Alac48k16;
        }
    }

    internal static class AirPlay2Util
    {
        public const int Channels = 2;
        private static readonly DateTime NtpEpoch = new DateTime(1900, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        public static byte[] NtpNow()
        {
            double secs = (DateTime.UtcNow - NtpEpoch).TotalSeconds;
            uint s = (uint)Math.Floor(secs);
            uint f = (uint)((secs - s) * 4294967296.0);
            byte[] buf = new byte[8];
            ByteUtil.WriteBE32(buf, 0, s);
            ByteUtil.WriteBE32(buf, 4, f);
            return buf;
        }

        /// <summary>Bit-exact lossless verbatim ALAC encoder for stereo s16le samples (spf=352 -> 1412B).</summary>
        public static byte[] EncodeAlac16(byte[] pcmS16Le, int spf)
        {
            int expected = spf * 4;
            if (pcmS16Le.Length != expected)
                throw new ArgumentException("Expected " + expected + " PCM bytes");

            byte[] outBuf = new byte[expected + 4];
            byte b0 = pcmS16Le[1];
            outBuf[0] = 0x20;
            outBuf[1] = 0x00;
            outBuf[2] = (byte)(0x02 | (b0 >> 7));

            byte prev = b0;
            int outIdx = 3;
            for (int i = 0; i < expected; i += 2)
            {
                if (i > 0)
                {
                    byte hi = pcmS16Le[i + 1];
                    outBuf[outIdx++] = (byte)(((prev << 1) & 0xFF) | (hi >> 7));
                    prev = hi;
                }
                byte lo = pcmS16Le[i];
                outBuf[outIdx++] = (byte)(((prev << 1) & 0xFF) | (lo >> 7));
                prev = lo;
            }
            outBuf[outIdx++] = (byte)(((prev << 1) & 0xFF) | 0x01);
            outBuf[outIdx] = 0xC0;
            return outBuf;
        }

        /// <summary>
        /// Bit-exact lossless verbatim ALAC encoder for stereo 24-bit big-endian samples with explicit hasSize=1
        /// (decodes bit-exact under any decoder cookie frameLength: 224, 352, or 4096).
        /// </summary>
        public static byte[] EncodeAlac24(byte[] pcmS24Be, int spf)
        {
            int expected = spf * 6;
            if (pcmS24Be.Length != expected)
                throw new ArgumentException("Expected " + expected + " 24-bit PCM bytes");

            ulong hdrBits = ((1UL << 52) | (1UL << 35) | (1UL << 32) | (uint)spf) << 1;
            byte[] outBuf = new byte[expected + 8];
            outBuf[0] = (byte)((hdrBits >> 48) & 0xFF);
            outBuf[1] = (byte)((hdrBits >> 40) & 0xFF);
            outBuf[2] = (byte)((hdrBits >> 32) & 0xFF);
            outBuf[3] = (byte)((hdrBits >> 24) & 0xFF);
            outBuf[4] = (byte)((hdrBits >> 16) & 0xFF);
            outBuf[5] = (byte)((hdrBits >> 8) & 0xFF);
            byte first = pcmS24Be[0];
            outBuf[6] = (byte)((hdrBits & 0xFF) | (uint)(first >> 7));

            byte prev = first;
            for (int i = 1; i < expected; i++)
            {
                byte cur = pcmS24Be[i];
                outBuf[6 + i] = (byte)(((prev << 1) & 0xFF) | (cur >> 7));
                prev = cur;
            }
            outBuf[expected + 6] = (byte)(((prev << 1) & 0xFF) | 0x01);
            outBuf[expected + 7] = 0xC0;
            return outBuf;
        }

        public static byte[] EncodeAlac(AudioStreamProfile profile, byte[] rawFrame)
        {
            if (profile.BitDepth == 24) return EncodeAlac24(rawFrame, profile.Spf);
            return EncodeAlac16(rawFrame, profile.Spf);
        }

        public static bool IsLanIpv4(IPAddress ip)
        {
            if (ip == null || ip.AddressFamily != AddressFamily.InterNetwork) return false;
            byte[] b = ip.GetAddressBytes();
            if (b[0] == 127) return false;
            if (b[0] == 169 && b[1] == 254) return false;
            if (b[0] == 198 && (b[1] == 18 || b[1] == 19)) return false; // Clash/Mihomo TUN range
            if (b[0] == 100 && (b[1] >= 64 && b[1] <= 127)) return false; // CGNAT / Tailscale
            return true;
        }

        public static List<IPAddress> GetActiveLanIpv4Addresses()
        {
            var list = new List<IPAddress>();
            try
            {
                foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (ni.OperationalStatus != OperationalStatus.Up) continue;
                    if (ni.NetworkInterfaceType == NetworkInterfaceType.Loopback ||
                        ni.NetworkInterfaceType == NetworkInterfaceType.Tunnel) continue;

                    string desc = (ni.Description + " " + ni.Name).ToLowerInvariant();
                    if (desc.Contains("wintun") || desc.Contains("clash") || desc.Contains("mihomo") ||
                        desc.Contains("sing-box") || desc.Contains("wireguard") || desc.Contains("tailscale") ||
                        desc.Contains("zerotier") || desc.Contains("vmware") || desc.Contains("virtualbox") ||
                        desc.Contains("vethernet"))
                        continue;

                    var props = ni.GetIPProperties();
                    foreach (var ua in props.UnicastAddresses)
                    {
                        if (IsLanIpv4(ua.Address))
                            list.Add(ua.Address);
                    }
                }
            }
            catch { }
            return list;
        }

        public static string GetLocalIpFor(string targetHost, int targetPort)
        {
            if (!string.IsNullOrEmpty(targetHost))
            {
                try
                {
                    using (var s = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp))
                    {
                        s.Connect(targetHost, targetPort);
                        var ep = s.LocalEndPoint as IPEndPoint;
                        if (ep != null && IsLanIpv4(ep.Address)) return ep.Address.ToString();
                    }
                }
                catch { }
            }
            var lans = GetActiveLanIpv4Addresses();
            if (lans.Count > 0) return lans[0].ToString();
            return "0.0.0.0";
        }

        private static string _fallbackRandomMac;

        public static string GetLocalMacString()
        {
            try
            {
                foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (ni.OperationalStatus == OperationalStatus.Up &&
                        ni.NetworkInterfaceType != NetworkInterfaceType.Loopback &&
                        ni.NetworkInterfaceType != NetworkInterfaceType.Tunnel)
                    {
                        byte[] bytes = ni.GetPhysicalAddress().GetAddressBytes();
                        if (bytes != null && bytes.Length == 6)
                        {
                            return string.Format("{0:X2}:{1:X2}:{2:X2}:{3:X2}:{4:X2}:{5:X2}",
                                bytes[0], bytes[1], bytes[2], bytes[3], bytes[4], bytes[5]);
                        }
                    }
                }
            }
            catch { }

            if (_fallbackRandomMac == null)
            {
                byte[] rnd = ByteUtil.RandomBytes(6);
                rnd[0] = (byte)((rnd[0] & 0xFE) | 0x02); // locally administered unicast MAC
                _fallbackRandomMac = string.Format("{0:X2}:{1:X2}:{2:X2}:{3:X2}:{4:X2}:{5:X2}",
                    rnd[0], rnd[1], rnd[2], rnd[3], rnd[4], rnd[5]);
            }
            return _fallbackRandomMac;
        }

        private static string ParseDnsName(byte[] data, ref int off)
        {
            var labels = new List<string>();
            bool jumped = false;
            int orig = off;
            var seen = new HashSet<int>();
            while (off < data.Length && !seen.Contains(off))
            {
                seen.Add(off);
                int len = data[off];
                if (len == 0)
                {
                    off++;
                    break;
                }
                if ((len & 0xC0) == 0xC0)
                {
                    if (off + 1 >= data.Length) break;
                    int ptr = ((len & 0x3F) << 8) | data[off + 1];
                    if (!jumped)
                    {
                        orig = off + 2;
                        jumped = true;
                    }
                    off = ptr;
                }
                else
                {
                    off++;
                    if (off + len > data.Length) break;
                    labels.Add(Encoding.UTF8.GetString(data, off, len));
                    off += len;
                }
            }
            if (jumped) off = orig;
            return string.Join(".", labels.ToArray());
        }

        public static SpeakerEndpoint DiscoverSpeaker(
            string mac,
            string nameHint,
            string fallbackHost,
            int fallbackPort,
            int timeoutMs)
        {
            string macUpper = (mac ?? "").ToUpperInvariant();
            string nameLower = (nameHint ?? "").ToLowerInvariant();

            byte[] qname = new byte[] {
                8, (byte)'_', (byte)'a', (byte)'i', (byte)'r', (byte)'p', (byte)'l', (byte)'a', (byte)'y',
                4, (byte)'_', (byte)'t', (byte)'c', (byte)'p',
                5, (byte)'l', (byte)'o', (byte)'c', (byte)'a', (byte)'l', 0
            };
            byte[] pkt = new byte[12 + qname.Length + 4];
            ByteUtil.WriteBE16(pkt, 4, 1);
            Buffer.BlockCopy(qname, 0, pkt, 12, qname.Length);
            ByteUtil.WriteBE16(pkt, 12 + qname.Length, 12);     // PTR
            ByteUtil.WriteBE16(pkt, 12 + qname.Length + 2, 0x8001);

            var localIps = GetActiveLanIpv4Addresses();
            if (localIps.Count == 0)
            {
                IPAddress parsed;
                if (IPAddress.TryParse(GetLocalIpFor(fallbackHost, fallbackPort), out parsed))
                    localIps.Add(parsed);
            }

            var sockets = new List<Socket>();
            var mdnsDest = new IPEndPoint(IPAddress.Parse("224.0.0.251"), 5353);
            try
            {
                for (int i = 0; i < localIps.Count; i++)
                {
                    try
                    {
                        var s = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
                        s.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastTimeToLive, 2);
                        s.Bind(new IPEndPoint(localIps[i], 0));
                        s.SendTo(pkt, mdnsDest);
                        sockets.Add(s);
                    }
                    catch { }
                }

                var sw = Stopwatch.StartNew();
                byte[] rx = new byte[8192];
                while (sockets.Count > 0 && sw.ElapsedMilliseconds < timeoutMs)
                {
                    int remainUs = (int)Math.Max(40, timeoutMs - sw.ElapsedMilliseconds) * 1000;
                    var readList = new List<Socket>(sockets);
                    try { Socket.Select(readList, null, null, remainUs); }
                    catch { break; }
                    if (readList.Count == 0) break;

                    for (int si = 0; si < readList.Count; si++)
                    {
                        var s = readList[si];
                        EndPoint remote = new IPEndPoint(IPAddress.Any, 0);
                        int n;
                        try { n = s.ReceiveFrom(rx, ref remote); }
                        catch { continue; }
                        if (n < 12) continue;

                        int qd = ByteUtil.ReadBE16(rx, 4);
                        int an = ByteUtil.ReadBE16(rx, 6);
                        int ns = ByteUtil.ReadBE16(rx, 8);
                        int ar = ByteUtil.ReadBE16(rx, 10);
                        int off = 12;
                        for (int i = 0; i < qd; i++) { ParseDnsName(rx, ref off); off += 4; }

                        int srvPort = 0;
                        string instName = "";
                        string txtDevId = "";
                        string txtModel = "";
                        string ipv4 = ((IPEndPoint)remote).Address.ToString();

                        for (int i = 0; i < an + ns + ar && off < n; i++)
                        {
                            string rname = ParseDnsName(rx, ref off);
                            if (off + 10 > n) break;
                            int rtype = ByteUtil.ReadBE16(rx, off);
                            int rdlen = ByteUtil.ReadBE16(rx, off + 8);
                            off += 10;
                            if (off + rdlen > n) break;

                            if (rtype == 33 && rdlen >= 6)
                            {
                                srvPort = ByteUtil.ReadBE16(rx, off + 4);
                                int pIdx = rname.IndexOf("._airplay.", StringComparison.OrdinalIgnoreCase);
                                instName = pIdx > 0 ? rname.Substring(0, pIdx) : rname;
                            }
                            else if (rtype == 16)
                            {
                                int idx = off;
                                int end = off + rdlen;
                                while (idx < end)
                                {
                                    int tl = rx[idx++];
                                    if (idx + tl > end) break;
                                    string entry = Encoding.UTF8.GetString(rx, idx, tl);
                                    idx += tl;
                                    if (entry.StartsWith("deviceid=", StringComparison.OrdinalIgnoreCase))
                                        txtDevId = entry.Substring(9).Trim().ToUpperInvariant();
                                    else if (entry.StartsWith("model=", StringComparison.OrdinalIgnoreCase))
                                        txtModel = entry.Substring(6).Trim().ToUpperInvariant();
                                }
                            }
                            else if (rtype == 1 && rdlen == 4)
                            {
                                ipv4 = new IPAddress(new byte[] { rx[off], rx[off + 1], rx[off + 2], rx[off + 3] }).ToString();
                            }
                            off += rdlen;
                        }

                        bool macMatch = macUpper.Length > 0 && txtDevId == macUpper;
                        bool nameMatch = macUpper.Length == 0 && nameLower.Length > 0 && instName.ToLowerInvariant().Contains(nameLower);
                        bool modelMatch = macUpper.Length == 0 && txtModel == "OH1M";
                        if (srvPort > 0 && (macMatch || nameMatch || modelMatch))
                        {
                            Logger.Info("Discovered speaker via mDNS: " + instName + " (" + ipv4 + ":" + srvPort + ")");
                            return new SpeakerEndpoint(ipv4, srvPort, instName.Length > 0 ? instName : nameHint, txtDevId);
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Logger.Info("mDNS discovery fallback: " + ex.Message);
            }
            finally
            {
                for (int i = 0; i < sockets.Count; i++)
                {
                    try { sockets[i].Close(); } catch { }
                }
            }

            string[] hostnames = { "oh1m.local", "MiAiSoundbox-OH1M" };
            for (int h = 0; h < hostnames.Length; h++)
            {
                try
                {
                    var addrs = Dns.GetHostAddresses(hostnames[h]);
                    for (int i = 0; i < addrs.Length; i++)
                    {
                        if (IsLanIpv4(addrs[i]))
                        {
                            string resolved = addrs[i].ToString();
                            Logger.Info("Resolved speaker via DNS (" + hostnames[h] + "): " + resolved);
                            return new SpeakerEndpoint(resolved, fallbackPort, nameHint, macUpper);
                        }
                    }
                }
                catch { }
            }

            return new SpeakerEndpoint(fallbackHost, fallbackPort, nameHint, macUpper);
        }
    }

    internal sealed class HapRtspClient : IDisposable
    {
        private readonly TcpClient _tcp;
        private readonly NetworkStream _stream;
        private readonly object _lock = new object();
        private ChaCha20Poly1305Cipher _enc;
        private ChaCha20Poly1305Cipher _dec;
        private ulong _wcnt;
        private ulong _rcnt;
        private int _cseq;
        private byte[] _rbuf = new byte[0];

        public HapRtspClient(string host, int port, int connectTimeoutMs, int ioTimeoutMs)
        {
            _tcp = new TcpClient();
            var ar = _tcp.BeginConnect(host, port, null, null);
            if (!ar.AsyncWaitHandle.WaitOne(connectTimeoutMs, false))
            {
                _tcp.Close();
                throw new TimeoutException("RTSP connect timeout to " + host + ":" + port);
            }
            _tcp.EndConnect(ar);
            _tcp.NoDelay = true;
            _tcp.ReceiveTimeout = ioTimeoutMs;
            _tcp.SendTimeout = ioTimeoutMs;
            _stream = _tcp.GetStream();
        }

        private byte[] RecvExact(int n)
        {
            byte[] buf = new byte[n];
            int got = 0;
            while (got < n)
            {
                int r = _stream.Read(buf, got, n - got);
                if (r <= 0) throw new EndOfStreamException("AirPlay RTSP closed");
                got += r;
            }
            return buf;
        }

        private byte[] ReadPlainChunk()
        {
            if (_dec == null)
            {
                byte[] tmp = new byte[4096];
                int r = _stream.Read(tmp, 0, tmp.Length);
                if (r <= 0) throw new EndOfStreamException("AirPlay RTSP closed");
                byte[] res = new byte[r];
                Buffer.BlockCopy(tmp, 0, res, 0, r);
                return res;
            }
            byte[] aad = RecvExact(2);
            int plen = aad[0] | (aad[1] << 8);
            byte[] ct = RecvExact(plen + 16);
            byte[] nonce = new byte[12];
            ByteUtil.WriteLE64(nonce, 4, _rcnt++);
            return _dec.Decrypt(nonce, ct, aad);
        }

        private void SendRaw(byte[] data)
        {
            if (_enc == null)
            {
                _stream.Write(data, 0, data.Length);
                return;
            }
            for (int off = 0; off < data.Length; off += 1024)
            {
                int len = Math.Min(1024, data.Length - off);
                byte[] chunk = new byte[len];
                Buffer.BlockCopy(data, off, chunk, 0, len);
                byte[] aad = new byte[] { (byte)(len & 0xFF), (byte)((len >> 8) & 0xFF) };
                byte[] nonce = new byte[12];
                ByteUtil.WriteLE64(nonce, 4, _wcnt++);
                byte[] enc = _enc.Encrypt(nonce, chunk, aad);
                _stream.Write(aad, 0, 2);
                _stream.Write(enc, 0, enc.Length);
            }
        }

        private static int FindHeaderEnd(byte[] buf)
        {
            for (int i = 0; i <= buf.Length - 4; i++)
            {
                if (buf[i] == 13 && buf[i + 1] == 10 && buf[i + 2] == 13 && buf[i + 3] == 10)
                    return i;
            }
            return -1;
        }

        public int Request(string method, string path, byte[] body, string contentType, string[] extraHeaders, out byte[] respBody)
        {
            lock (_lock)
            {
                _cseq++;
                var sb = new StringBuilder();
                sb.Append(method).Append(' ').Append(path).Append(" RTSP/1.0\r\n");
                sb.Append("CSeq: ").Append(_cseq).Append("\r\n");
                sb.Append("User-Agent: AirPlay/366.0\r\n");
                if (extraHeaders != null)
                {
                    for (int i = 0; i < extraHeaders.Length; i++)
                        sb.Append(extraHeaders[i]).Append("\r\n");
                }
                if (body != null && body.Length > 0)
                {
                    if (!string.IsNullOrEmpty(contentType))
                        sb.Append("Content-Type: ").Append(contentType).Append("\r\n");
                    sb.Append("Content-Length: ").Append(body.Length).Append("\r\n");
                }
                sb.Append("\r\n");
                byte[] hdrBytes = Encoding.ASCII.GetBytes(sb.ToString());
                SendRaw(body != null && body.Length > 0 ? ByteUtil.Concat(hdrBytes, body) : hdrBytes);

                int hdrEnd;
                while ((hdrEnd = FindHeaderEnd(_rbuf)) < 0)
                    _rbuf = ByteUtil.Concat(_rbuf, ReadPlainChunk());

                string headStr = Encoding.UTF8.GetString(_rbuf, 0, hdrEnd);
                int clen = 0;
                string[] lines = headStr.Split(new[] { "\r\n" }, StringSplitOptions.None);
                for (int i = 1; i < lines.Length; i++)
                {
                    if (lines[i].StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                        int.TryParse(lines[i].Substring(15).Trim(), out clen);
                }

                int bodyStart = hdrEnd + 4;
                while (_rbuf.Length < bodyStart + clen)
                    _rbuf = ByteUtil.Concat(_rbuf, ReadPlainChunk());

                respBody = new byte[clen];
                if (clen > 0) Buffer.BlockCopy(_rbuf, bodyStart, respBody, 0, clen);

                int rem = _rbuf.Length - (bodyStart + clen);
                byte[] nextBuf = new byte[rem];
                if (rem > 0) Buffer.BlockCopy(_rbuf, bodyStart + clen, nextBuf, 0, rem);
                _rbuf = nextBuf;

                int status = 0;
                if (lines.Length > 0)
                {
                    string[] parts = lines[0].Split(' ');
                    if (parts.Length >= 2) int.TryParse(parts[1], out status);
                }
                return status;
            }
        }

        public void PairTransient()
        {
            byte[] m1 = Tlv8.Encode(
                new KeyValuePair<byte, byte[]>(0x00, new byte[] { 0x00 }),
                new KeyValuePair<byte, byte[]>(0x06, new byte[] { 0x01 }),
                new KeyValuePair<byte, byte[]>(0x13, new byte[] { 0x10, 0x00, 0x00, 0x00 })
            );
            byte[] b2;
            int st = Request("POST", "/pair-setup", m1, "application/octet-stream", new[] { "X-Apple-HKP: 4" }, out b2);
            if (st != 200) throw new InvalidOperationException("HAP pair-setup M1 failed: RTSP " + st);

            var d2 = Tlv8.Decode(b2);
            byte[] clientA, proofM1, expectedM2, keyK;
            Srp6a.ComputeClientStep(d2[0x02], d2[0x03], out clientA, out proofM1, out expectedM2, out keyK);

            byte[] m3 = Tlv8.Encode(
                new KeyValuePair<byte, byte[]>(0x06, new byte[] { 0x03 }),
                new KeyValuePair<byte, byte[]>(0x03, clientA),
                new KeyValuePair<byte, byte[]>(0x04, proofM1)
            );
            byte[] b4;
            st = Request("POST", "/pair-setup", m3, "application/octet-stream", new[] { "X-Apple-HKP: 4" }, out b4);
            if (st != 200) throw new InvalidOperationException("HAP pair-setup M3 failed: RTSP " + st);

            var d4 = Tlv8.Decode(b4);
            byte[] serverM2;
            if (!d4.TryGetValue(0x04, out serverM2) || serverM2.Length != expectedM2.Length)
                throw new InvalidOperationException("HAP M4 missing server proof");
            for (int i = 0; i < expectedM2.Length; i++)
                if (serverM2[i] != expectedM2[i])
                    throw new InvalidOperationException("HAP M4 server proof mismatch");

            byte[] salt = Encoding.ASCII.GetBytes("Control-Salt");
            byte[] wkey = HkdfSha512.DeriveKey(keyK, salt, Encoding.ASCII.GetBytes("Control-Write-Encryption-Key"), 32);
            byte[] rkey = HkdfSha512.DeriveKey(keyK, salt, Encoding.ASCII.GetBytes("Control-Read-Encryption-Key"), 32);
            _enc = new ChaCha20Poly1305Cipher(wkey);
            _dec = new ChaCha20Poly1305Cipher(rkey);
        }

        public void Dispose()
        {
            try { _stream.Close(); } catch { }
            try { _tcp.Close(); } catch { }
        }
    }

    internal sealed class AirPlay2Sender : IDisposable
    {
        public readonly string Host;
        public readonly int Port;
        public readonly AudioStreamProfile Profile;
        public double VolumeDb;
        public readonly int LatencySamples;
        public readonly string ClientName;

        private readonly string _localIp;
        private HapRtspClient _conn;
        private TcpClient _eventTcp;
        private Socket _timingSock;
        private Socket _ctrlSock;
        private Socket _dataSock;
        private IPEndPoint _dataRemote;
        private IPEndPoint _ctrlRemote;

        private string _rtspUrl;
        private ChaCha20Poly1305Cipher _audioCipher;
        private MfAacEncoder _aacEncoder;

        private ushort _seq = 1;
        private uint _rtpTs;
        private uint _ssrc;
        private ulong _pktIdx;
        private bool _synced;
        private volatile bool _connected;
        private readonly ManualResetEventSlim _stop = new ManualResetEventSlim(false);
        private readonly ManualResetEventSlim _timingSeen = new ManualResetEventSlim(false);

        private readonly object _sendLock = new object();
        private readonly object _ringLock = new object();
        private readonly Dictionary<ushort, byte[]> _ring = new Dictionary<ushort, byte[]>(512);
        private readonly Queue<ushort> _ringOrder = new Queue<ushort>(512);
        private readonly List<Thread> _threads = new List<Thread>();

        // Live telemetry counters
        private volatile int _rttMs = -1;
        private volatile int _liveKbps;
        private long _retransCount;
        private long _bytesWindow;
        private readonly Stopwatch _rateSw = Stopwatch.StartNew();
        private double _lastRateSec;

        public int RttMs { get { return _rttMs; } }
        public int LiveKbps { get { return _liveKbps; } }
        public long RetransCount { get { return Interlocked.Read(ref _retransCount); } }

        public AirPlay2Sender(string host, int port, double volumeDb, int latencySamples, AudioStreamProfile profile)
        {
            Host = host;
            Port = port;
            Profile = profile ?? AudioStreamProfile.Alac48k24;
            VolumeDb = volumeDb;
            LatencySamples = Math.Max(Profile.LatencyMinSamples, Math.Min(Profile.LatencyMaxSamples, latencySamples));
            ClientName = Environment.MachineName ?? "Windows PC";
            _localIp = AirPlay2Util.GetLocalIpFor(host, port);
        }

        public bool Connected { get { return _connected && !_stop.IsSet; } }

        public void Connect()
        {
            _stop.Reset();
            _timingSeen.Reset();
            _ring.Clear();
            _ringOrder.Clear();
            _seq = 1;
            _pktIdx = 0;
            _synced = false;
            _rtpTs = (uint)((DateTime.UtcNow.Ticks / 10000L) * (Profile.SampleRate / 1000)) & 0x7FFFFFFFU;
            _ssrc = ByteUtil.ReadBE32(ByteUtil.RandomBytes(4), 0);

            IPAddress bindAddr = IPAddress.Parse(_localIp);
            _timingSock = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            _timingSock.Bind(new IPEndPoint(bindAddr, 0));
            _timingSock.ReceiveTimeout = 250;
            int timingLocalPort = ((IPEndPoint)_timingSock.LocalEndPoint).Port;

            _ctrlSock = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            _ctrlSock.Bind(new IPEndPoint(bindAddr, 0));
            _ctrlSock.ReceiveTimeout = 250;
            int ctrlLocalPort = ((IPEndPoint)_ctrlSock.LocalEndPoint).Port;

            _dataSock = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            _dataSock.Bind(new IPEndPoint(bindAddr, 0));

            _conn = new HapRtspClient(Host, Port, 2000, 4000);
            _conn.PairTransient();

            uint sessionId = ByteUtil.ReadBE32(ByteUtil.RandomBytes(4), 0) & 0x7FFFFFFFU;
            _rtspUrl = "rtsp://" + _localIp + "/" + sessionId;
            string macStr = AirPlay2Util.GetLocalMacString();

            StartThread("ap2-timing", TimingLoop);

            var s1Dict = new Dictionary<string, object>();
            s1Dict["deviceID"] = macStr;
            s1Dict["macAddress"] = macStr;
            s1Dict["model"] = "MacBookPro18,1";
            s1Dict["name"] = ClientName;
            s1Dict["osBuildVersion"] = "26100";
            s1Dict["osName"] = "Windows";
            s1Dict["osVersion"] = "11.0";
            s1Dict["sessionUUID"] = Guid.NewGuid().ToString().ToUpperInvariant();
            s1Dict["sourceVersion"] = "366.0";
            s1Dict["timingProtocol"] = "NTP";
            s1Dict["timingPort"] = (long)timingLocalPort;

            byte[] b1;
            int st = _conn.Request("SETUP", _rtspUrl, BPlist.Encode(s1Dict), "application/x-apple-binary-plist", null, out b1);
            if (st != 200) throw new InvalidOperationException("SETUP phase 1 failed: RTSP " + st);

            var p1 = (Dictionary<string, object>)BPlist.Decode(b1);
            int remoteTimingPort = p1.ContainsKey("timingPort") ? Convert.ToInt32(p1["timingPort"]) : 0;
            int remoteEventPort = p1.ContainsKey("eventPort") ? Convert.ToInt32(p1["eventPort"]) : 0;

            if (remoteTimingPort > 0)
            {
                byte[] probe = new byte[32];
                probe[0] = 0x80; probe[1] = 0xD2; probe[2] = 0x00; probe[3] = 0x07;
                Buffer.BlockCopy(AirPlay2Util.NtpNow(), 0, probe, 24, 8);
                _timingSock.SendTo(probe, new IPEndPoint(IPAddress.Parse(Host), remoteTimingPort));
            }

            if (remoteEventPort > 0)
            {
                _eventTcp = new TcpClient();
                var ar = _eventTcp.BeginConnect(Host, remoteEventPort, null, null);
                if (ar.AsyncWaitHandle.WaitOne(2000, false))
                {
                    _eventTcp.EndConnect(ar);
                    _eventTcp.ReceiveTimeout = 500;
                    StartThread("ap2-event", EventLoop);
                }
            }

            _timingSeen.Wait(60);

            byte[] shk = ByteUtil.RandomBytes(32);
            _audioCipher = new ChaCha20Poly1305Cipher(shk);
            if (Profile.IsAac)
                _aacEncoder = new MfAacEncoder(Profile.SampleRate, Profile.BitrateKbps);

            int negotiatedLatencyMin = Math.Min(LatencySamples, Profile.SampleRate / 4);
            var streamCfg = new Dictionary<string, object>();
            streamCfg["type"] = 96L;
            streamCfg["ct"] = (long)Profile.CompressionType;
            streamCfg["audioFormat"] = Profile.AudioFormat;
            streamCfg["spf"] = (long)Profile.Spf;
            streamCfg["sr"] = (long)Profile.SampleRate;
            streamCfg["shk"] = shk;
            streamCfg["controlPort"] = (long)ctrlLocalPort;
            streamCfg["latencyMin"] = (long)negotiatedLatencyMin;
            streamCfg["latencyMax"] = (long)Profile.LatencyMaxSamples;
            streamCfg["supportsDynamicStreamID"] = false;
            streamCfg["isMedia"] = true;
            streamCfg["streamConnectionID"] = (long)sessionId;
            streamCfg["audioMode"] = "default";

            var s2Dict = new Dictionary<string, object>();
            s2Dict["streams"] = new List<object> { streamCfg };

            byte[] b2;
            st = _conn.Request("SETUP", _rtspUrl, BPlist.Encode(s2Dict), "application/x-apple-binary-plist", null, out b2);
            if (st != 200) throw new InvalidOperationException("SETUP phase 2 failed: RTSP " + st);

            var p2 = (Dictionary<string, object>)BPlist.Decode(b2);
            var streams = (List<object>)p2["streams"];
            var sresp = (Dictionary<string, object>)streams[0];
            int dataPort = Convert.ToInt32(sresp["dataPort"]);
            int ctrlPort = Convert.ToInt32(sresp["controlPort"]);
            _dataRemote = new IPEndPoint(IPAddress.Parse(Host), dataPort);
            _ctrlRemote = new IPEndPoint(IPAddress.Parse(Host), ctrlPort);

            byte[] dummy;
            var swRtt = Stopwatch.StartNew();
            st = _conn.Request("RECORD", _rtspUrl, null, null, null, out dummy);
            swRtt.Stop();
            if (st != 200) throw new InvalidOperationException("RECORD failed: RTSP " + st);
            _rttMs = Math.Max(1, (int)Math.Round(swRtt.Elapsed.TotalMilliseconds));
            _bytesWindow = 0;
            _liveKbps = 0;
            Interlocked.Exchange(ref _retransCount, 0);
            _lastRateSec = _rateSw.Elapsed.TotalSeconds;

            SetVolume(VolumeDb);

            StartThread("ap2-ctrl", ControlLoop);
            StartThread("ap2-feedback", FeedbackLoop);

            _connected = true;
            Logger.Info(string.Format("AirPlay 2 connected to {0}:{1} ({2}, data={3}, ctrl={4}, vol={5:F1}dB)",
                Host, Port, Profile.Key, dataPort, ctrlPort, VolumeDb));
        }

        private void StartThread(string name, ThreadStart entry)
        {
            var th = new Thread(entry);
            th.Name = name;
            th.IsBackground = true;
            th.Start();
            _threads.Add(th);
        }

        public void SetVolume(double volumeDb)
        {
            VolumeDb = Math.Max(-144.0, Math.Min(0.0, volumeDb));
            if (_conn == null) return;
            try
            {
                string line = string.Format(System.Globalization.CultureInfo.InvariantCulture, "volume: {0:F6}\r\n", VolumeDb);
                byte[] dummy;
                _conn.Request("SET_PARAMETER", _rtspUrl, Encoding.ASCII.GetBytes(line), "text/parameters", null, out dummy);
            }
            catch (Exception ex)
            {
                Logger.Info("SET_PARAMETER volume error: " + ex.Message);
            }
        }

        public void SendInitialSync(int prefillFrames)
        {
            uint refTs = unchecked(_rtpTs + (uint)(prefillFrames * Profile.Spf));
            SendSync(true, refTs);
            _synced = true;
        }

        private void SendSync(bool first, uint rtpRef)
        {
            if (_ctrlSock == null || _ctrlRemote == null) return;
            byte[] pkt = new byte[20];
            pkt[0] = first ? (byte)0x90 : (byte)0x80;
            pkt[1] = 0xD4;
            ByteUtil.WriteBE16(pkt, 2, 7);
            ByteUtil.WriteBE32(pkt, 4, unchecked(rtpRef - (uint)LatencySamples));
            Buffer.BlockCopy(AirPlay2Util.NtpNow(), 0, pkt, 8, 8);
            ByteUtil.WriteBE32(pkt, 16, rtpRef);
            try { _ctrlSock.SendTo(pkt, _ctrlRemote); } catch { }
        }

        public void SendPcmFrame(byte[] rawFrame)
        {
            if (!Connected || _audioCipher == null || _dataSock == null)
                throw new InvalidOperationException("Not connected");

            lock (_sendLock)
            {
                if (!_synced)
                {
                    SendSync(true, _rtpTs);
                    _synced = true;
                }

                ulong idx = _pktIdx;
                ushort seq = _seq;
                uint ts = _rtpTs;

                ulong syncInterval = (ulong)Math.Max(1, Profile.SampleRate / Profile.Spf);
                if (idx > 0 && (idx % syncInterval) == 0UL)
                    SendSync(false, ts);

                byte[] payload;
                if (Profile.IsAac)
                {
                    payload = _aacEncoder != null ? _aacEncoder.Encode(rawFrame) : null;
                    if (payload == null || payload.Length == 0)
                        return;
                }
                else
                {
                    payload = AirPlay2Util.EncodeAlac(Profile, rawFrame);
                }

                byte[] hdr = new byte[12];
                hdr[0] = 0x80;
                hdr[1] = idx == 0 ? (byte)0xE0 : (byte)0x60;
                ByteUtil.WriteBE16(hdr, 2, seq);
                ByteUtil.WriteBE32(hdr, 4, ts);
                ByteUtil.WriteBE32(hdr, 8, _ssrc);

                byte[] aad = new byte[8];
                Buffer.BlockCopy(hdr, 4, aad, 0, 8);
                byte[] nonce12 = new byte[12];
                ByteUtil.WriteLE64(nonce12, 4, idx);
                byte[] enc = _audioCipher.Encrypt(nonce12, payload, aad);

                byte[] fullPkt = new byte[12 + enc.Length + 8];
                Buffer.BlockCopy(hdr, 0, fullPkt, 0, 12);
                Buffer.BlockCopy(enc, 0, fullPkt, 12, enc.Length);
                Buffer.BlockCopy(nonce12, 4, fullPkt, 12 + enc.Length, 8);

                lock (_ringLock)
                {
                    _ring[seq] = fullPkt;
                    _ringOrder.Enqueue(seq);
                    while (_ringOrder.Count > 512)
                    {
                        ushort old = _ringOrder.Dequeue();
                        _ring.Remove(old);
                    }
                }

                _dataSock.SendTo(fullPkt, _dataRemote);
                _seq = unchecked((ushort)(_seq + 1));
                _rtpTs = unchecked(_rtpTs + (uint)Profile.Spf);
                _pktIdx++;

                _bytesWindow += fullPkt.Length;
                double elapsed = _rateSw.Elapsed.TotalSeconds - _lastRateSec;
                if (elapsed >= 0.5)
                {
                    _liveKbps = (int)Math.Round((_bytesWindow * 8.0) / (elapsed * 1000.0));
                    _bytesWindow = 0;
                    _lastRateSec = _rateSw.Elapsed.TotalSeconds;
                }
            }
        }

        private void TimingLoop()
        {
            byte[] buf = new byte[1024];
            while (!_stop.IsSet)
            {
                try
                {
                    EndPoint remote = new IPEndPoint(IPAddress.Any, 0);
                    int n = _timingSock.ReceiveFrom(buf, ref remote);
                    byte[] recvTs = AirPlay2Util.NtpNow();
                    if (n == 32 && buf[1] == 0xD2)
                    {
                        byte[] resp = new byte[32];
                        resp[0] = 0x80; resp[1] = 0xD3; resp[2] = 0x00; resp[3] = 0x07;
                        Buffer.BlockCopy(buf, 24, resp, 8, 8);
                        Buffer.BlockCopy(recvTs, 0, resp, 16, 8);
                        Buffer.BlockCopy(AirPlay2Util.NtpNow(), 0, resp, 24, 8);
                        _timingSock.SendTo(resp, remote);
                        _timingSeen.Set();
                    }
                }
                catch (SocketException se)
                {
                    if (se.SocketErrorCode == SocketError.TimedOut) continue;
                    break;
                }
                catch { break; }
            }
        }

        private void ControlLoop()
        {
            byte[] buf = new byte[1024];
            while (!_stop.IsSet)
            {
                try
                {
                    EndPoint remote = new IPEndPoint(IPAddress.Any, 0);
                    int n = _ctrlSock.ReceiveFrom(buf, ref remote);
                    if (n >= 8 && buf[1] == 0xD5)
                    {
                        ushort firstSeq = ByteUtil.ReadBE16(buf, 4);
                        ushort count = ByteUtil.ReadBE16(buf, 6);
                        int lim = Math.Min((int)count, 64);
                        lock (_ringLock)
                        {
                            for (int i = 0; i < lim; i++)
                            {
                                ushort reqSeq = unchecked((ushort)(firstSeq + i));
                                byte[] orig;
                                if (_ring.TryGetValue(reqSeq, out orig))
                                {
                                    byte[] reply = new byte[4 + orig.Length];
                                    reply[0] = 0x80; reply[1] = 0xD6;
                                    ByteUtil.WriteBE16(reply, 2, reqSeq);
                                    Buffer.BlockCopy(orig, 0, reply, 4, orig.Length);
                                    _ctrlSock.SendTo(reply, remote);
                                    Interlocked.Increment(ref _retransCount);
                                }
                            }
                        }
                    }
                }
                catch (SocketException se)
                {
                    if (se.SocketErrorCode == SocketError.TimedOut) continue;
                    break;
                }
                catch { break; }
            }
        }

        private void EventLoop()
        {
            byte[] buf = new byte[4096];
            try
            {
                var st = _eventTcp.GetStream();
                while (!_stop.IsSet)
                {
                    try
                    {
                        int n = st.Read(buf, 0, buf.Length);
                        if (n <= 0) break;
                    }
                    catch (IOException) { continue; }
                }
            }
            catch { }
        }

        private void FeedbackLoop()
        {
            while (!_stop.Wait(2000))
            {
                if (_conn == null || !_connected) break;
                try
                {
                    byte[] dummy;
                    var sw = Stopwatch.StartNew();
                    int st = _conn.Request("POST", "/feedback", null, null, null, out dummy);
                    sw.Stop();
                    if (st != 200) throw new InvalidOperationException("/feedback returned RTSP " + st);
                    _rttMs = Math.Max(1, (int)Math.Round(sw.Elapsed.TotalMilliseconds));
                }
                catch (Exception ex)
                {
                    if (!_stop.IsSet)
                    {
                        Logger.Info("AirPlay 2 session lost: " + ex.Message);
                        _connected = false;
                    }
                    break;
                }
            }
        }

        public void Dispose()
        {
            bool wasConn = _connected;
            _connected = false;
            _stop.Set();

            if (_conn != null)
            {
                if (wasConn)
                {
                    try
                    {
                        byte[] d;
                        string rtpInfo = string.Format("RTP-Info: seq={0};rtptime={1}", _seq, _rtpTs);
                        _conn.Request("FLUSH", _rtspUrl, null, null, new[] { rtpInfo }, out d);
                    }
                    catch { }
                    try
                    {
                        byte[] d;
                        var td = new Dictionary<string, object>();
                        td["streams"] = new List<object> { new Dictionary<string, object> { { "type", 96L } } };
                        _conn.Request("TEARDOWN", _rtspUrl, BPlist.Encode(td), "application/x-apple-binary-plist", null, out d);
                    }
                    catch { }
                }
                _conn.Dispose();
                _conn = null;
            }

            try { if (_eventTcp != null) _eventTcp.Close(); } catch { }
            try { if (_timingSock != null) _timingSock.Close(); } catch { }
            try { if (_ctrlSock != null) _ctrlSock.Close(); } catch { }
            try { if (_dataSock != null) _dataSock.Close(); } catch { }
            try { if (_aacEncoder != null) _aacEncoder.Dispose(); } catch { }
            _eventTcp = null; _timingSock = null; _ctrlSock = null; _dataSock = null; _aacEncoder = null;

            for (int i = 0; i < _threads.Count; i++)
            {
                var th = _threads[i];
                if (th.IsAlive && th != Thread.CurrentThread)
                    th.Join(400);
            }
            _threads.Clear();
        }

        public static void PlayTestChime(string host, int port, double volumeDb, AudioStreamProfile profile)
        {
            AudioStreamProfile prof = profile ?? AudioStreamProfile.Alac48k16;
            int latSamples = (int)(prof.SampleRate * 0.45);
            using (var sender = new AirPlay2Sender(host, port, volumeDb, latSamples, prof))
            {
                sender.Connect();
                int spf = prof.Spf;
                int sr = prof.SampleRate;
                int soundFrames = ((int)(sr * 1.25) + spf - 1) / spf;
                int tailFrames = (int)(sr * 0.55) / spf;
                int totalFrames = soundFrames + tailFrames;
                double[] notesStart = { 0.05, 0.24, 0.43, 0.62 };
                double[] notesFreq = { 523.25, 659.25, 783.99, 1046.50 };

                int prefill = Math.Min(20, Math.Max(1, (latSamples / spf) - 8));
                sender.SendInitialSync(prefill);
                var sw = Stopwatch.StartNew();
                byte[] frameBuf = new byte[prof.FrameBytes];

                for (int f = 0; f < totalFrames; f++)
                {
                    if (f < soundFrames)
                    {
                        for (int s = 0; s < spf; s++)
                        {
                            double t = (double)(f * spf + s) / sr;
                            double val = 0.0;
                            for (int n = 0; n < notesStart.Length; n++)
                            {
                                if (t >= notesStart[n])
                                {
                                    double dt = t - notesStart[n];
                                    double env = Math.Min(dt / 0.015, 1.0) * Math.Exp(-dt * 4.5);
                                    val += 0.22 * env * Math.Sin(2.0 * Math.PI * notesFreq[n] * dt);
                                }
                            }
                            if (prof.BitDepth == 24)
                            {
                                int iv = (int)Math.Round(val * 8388607.0);
                                if (iv > 8388607) iv = 8388607;
                                else if (iv < -8388608) iv = -8388608;
                                uint u = unchecked((uint)iv);
                                byte hi = (byte)((u >> 16) & 0xFF);
                                byte mi = (byte)((u >> 8) & 0xFF);
                                byte lo = (byte)(u & 0xFF);
                                int o = s * 6;
                                frameBuf[o] = hi; frameBuf[o + 1] = mi; frameBuf[o + 2] = lo;
                                frameBuf[o + 3] = hi; frameBuf[o + 4] = mi; frameBuf[o + 5] = lo;
                            }
                            else
                            {
                                int iv = (int)Math.Round(val * 32767.0);
                                if (iv > 32767) iv = 32767;
                                else if (iv < -32768) iv = -32768;
                                short sv = (short)iv;
                                int o = s * 4;
                                frameBuf[o] = (byte)(sv & 0xFF);
                                frameBuf[o + 1] = (byte)((sv >> 8) & 0xFF);
                                frameBuf[o + 2] = frameBuf[o];
                                frameBuf[o + 3] = frameBuf[o + 1];
                            }
                        }
                    }
                    else
                    {
                        Array.Clear(frameBuf, 0, frameBuf.Length);
                    }

                    sender.SendPcmFrame(frameBuf);
                    double targetMs = Math.Max(0, f - prefill) * ((double)spf / sr) * 1000.0;
                    int waitMs = (int)(targetMs - sw.Elapsed.TotalMilliseconds);
                    if (waitMs > 1) Thread.Sleep(waitMs);
                }
                Thread.Sleep(250);
            }
        }
    }
}
