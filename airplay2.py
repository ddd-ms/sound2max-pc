"""Pure-Python AirPlay 2 realtime lossless ALAC audio sender for Xiaomi Sound 2 Max."""

from __future__ import annotations

import hashlib
import logging
import os
import plistlib
import select
import socket
import struct
import threading
import time
import uuid
from collections import deque
from dataclasses import dataclass
from typing import Callable

import numpy as np
from cryptography.hazmat.primitives import hashes
from cryptography.hazmat.primitives.ciphers.aead import ChaCha20Poly1305
from cryptography.hazmat.primitives.kdf.hkdf import HKDF

log = logging.getLogger("sound2max.airplay2")

SAMPLE_RATE = 44100
CHANNELS = 2
SPF = 352  # Samples per ALAC/RTP frame (~7.98 ms)
FRAME_BYTES = SPF * CHANNELS * 2  # 1408 bytes s16le

# RFC 5054 3072-bit SRP-6a prime
_SRP_N = int(
    "FFFFFFFFFFFFFFFFC90FDAA22168C234C4C6628B80DC1CD129024E08"
    "8A67CC74020BBEA63B139B22514A08798E3404DDEF9519B3CD3A431B"
    "302B0A6DF25F14374FE1356D6D51C245E485B576625E7EC6F44C42E9"
    "A637ED6B0BFF5CB6F406B7EDEE386BFB5A899FA5AE9F24117C4B1FE6"
    "49286651ECE45B3DC2007CB8A163BF0598DA48361C55D39A69163FA8"
    "FD24CF5F83655D23DCA3AD961C62F356208552BB9ED529077096966D"
    "670C354E4ABC9804F1746C08CA18217C32905E462E36CE3BE39E772C"
    "180E86039B2783A2EC07A28FB5C55DF06F4C52C9DE2BCBF695581718"
    "3995497CEA956AE515D2261898FA051015728E5A8AAAC42DAD33170D"
    "04507A33A85521ABDF1CBA64ECFB850458DBEF0A8AEA71575D060C7D"
    "B3970F85A6E1E4C7ABF5AE8CDB0933D71E8C94E04A25619DCEE3D226"
    "1AD2EE6BF12FFA06D98A0864D87602733EC86A64521F2B18177B200C"
    "BBE117577A615D6C770988C0BAD946E208E24FA074E5AB3143DB5BFC"
    "E0FD108E4B82D120A93AD2CAFFFFFFFFFFFFFFFF",
    16,
)
_SRP_G = 5


def _sha512(*parts: bytes) -> bytes:
    h = hashlib.sha512()
    for p in parts:
        h.update(p)
    return h.digest()


def _i2b(val: int, length: int | None = None) -> bytes:
    b = val.to_bytes((val.bit_length() + 7) // 8, "big") if val > 0 else b"\x00"
    if length is not None and len(b) < length:
        b = b"\x00" * (length - len(b)) + b
    return b


def _tlv_encode(items: list[tuple[int, bytes]]) -> bytes:
    out = bytearray()
    for tag, val in items:
        if not val:
            out.extend((tag, 0))
        else:
            for i in range(0, len(val), 255):
                chunk = val[i : i + 255]
                out.extend((tag, len(chunk)))
                out.extend(chunk)
    return bytes(out)


def _tlv_decode(data: bytes) -> dict[int, bytes]:
    res: dict[int, bytes] = {}
    i = 0
    while i + 2 <= len(data):
        tag, length = data[i], data[i + 1]
        val = data[i + 2 : i + 2 + length]
        i += 2 + length
        res[tag] = res.get(tag, b"") + val
    return res


def ntp_now() -> bytes:
    t = time.time() + 2208988800.0
    sec = int(t)
    frac = int((t - sec) * (1 << 32))
    return struct.pack(">II", sec & 0xFFFFFFFF, frac & 0xFFFFFFFF)


def encode_alac_352(pcm_s16le: bytes) -> bytes:
    """Bit-exact lossless verbatim ALAC encoder for 352 stereo 16-bit LE samples (1408 bytes)."""
    arr = np.frombuffer(pcm_s16le, dtype="<u2").byteswap().view(np.uint8)
    out = np.empty(len(arr) + 4, dtype=np.uint8)
    out[0] = 0x20
    out[1] = 0x00
    out[2] = 0x02 | (arr[0] >> 7)
    out[3:-2] = ((arr[:-1] << 1) & 0xFF) | (arr[1:] >> 7)
    out[-2] = ((arr[-1] << 1) & 0xFF) | 0x01
    out[-1] = 0xC0
    return out.tobytes()


def get_local_ip_for(target_host: str = "", target_port: int = 7000) -> str:
    s = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
    try:
        dest = (target_host, target_port) if target_host else ("224.0.0.251", 5353)
        s.connect(dest)
        return s.getsockname()[0]
    except OSError:
        return "0.0.0.0"
    finally:
        s.close()


def _parse_dns_name(data: bytes, off: int) -> tuple[str, int]:
    labels: list[str] = []
    jumped = False
    orig = off
    seen: set[int] = set()
    while off < len(data) and off not in seen:
        seen.add(off)
        length = data[off]
        if length == 0:
            off += 1
            break
        if (length & 0xC0) == 0xC0:
            ptr = ((length & 0x3F) << 8) | data[off + 1]
            if not jumped:
                orig = off + 2
                jumped = True
            off = ptr
        else:
            off += 1
            labels.append(data[off : off + length].decode("utf-8", errors="replace"))
            off += length
    return ".".join(labels), (orig if jumped else off)


@dataclass
class SpeakerEndpoint:
    host: str
    port: int
    name: str = "Xiaomi Sound 2 Max"
    device_id: str = ""


def discover_speaker(
    mac: str = "",
    name_hint: str = "Sound 2 Max",
    fallback_host: str = "",
    fallback_port: int = 7000,
    timeout: float = 1.5,
) -> SpeakerEndpoint:
    """Locate the AirPlay 2 speaker via mDNS _airplay._tcp.local, with optional IP fallback."""
    mac_upper = mac.upper()
    name_lower = name_hint.lower()

    qname = b"\x08_airplay\x04_tcp\x05local\x00"
    pkt = struct.pack(">HHHHHH", 0, 0, 1, 0, 0, 0) + qname + struct.pack(">HH", 12, 0x8001)

    local_ip = get_local_ip_for(fallback_host, fallback_port)
    s = socket.socket(socket.AF_INET, socket.SOCK_DGRAM, socket.IPPROTO_UDP)
    s.setsockopt(socket.IPPROTO_IP, socket.IP_MULTICAST_TTL, 2)
    try:
        s.bind((local_ip, 0))
        s.sendto(pkt, ("224.0.0.251", 5353))
        end = time.monotonic() + timeout
        while time.monotonic() < end:
            r, _, _ = select.select([s], [], [], max(0.05, end - time.monotonic()))
            if not r:
                break
            data, addr = s.recvfrom(8192)
            if len(data) < 12:
                continue
            _, _, qd, an, ns, ar = struct.unpack(">HHHHHH", data[:12])
            off = 12
            for _ in range(qd):
                _, off = _parse_dns_name(data, off)
                off += 4
            srv_port: int | None = None
            inst_name = ""
            txt_devid = ""
            txt_model = ""
            ipv4 = addr[0]
            for _ in range(an + ns + ar):
                if off >= len(data):
                    break
                rname, off = _parse_dns_name(data, off)
                if off + 10 > len(data):
                    break
                rtype, _, _, rdlen = struct.unpack(">HHIH", data[off : off + 10])
                off += 10
                rdata = data[off : off + rdlen]
                if rtype == 33 and rdlen >= 6:
                    _, _, srv_port = struct.unpack(">HHH", rdata[:6])
                    inst_name = rname.split("._airplay.")[0]
                elif rtype == 16:
                    idx = 0
                    while idx < len(rdata):
                        tlen = rdata[idx]
                        idx += 1
                        entry = rdata[idx : idx + tlen].decode("utf-8", errors="replace")
                        idx += tlen
                        if entry.lower().startswith("deviceid="):
                            txt_devid = entry.split("=", 1)[1].strip().upper()
                        elif entry.lower().startswith("model="):
                            txt_model = entry.split("=", 1)[1].strip().upper()
                elif rtype == 1 and rdlen == 4:
                    ipv4 = socket.inet_ntoa(rdata)
                off += rdlen

            mac_match = bool(mac_upper and txt_devid == mac_upper)
            name_match = bool(not mac_upper and name_lower and name_lower in inst_name.lower())
            model_match = bool(not mac_upper and txt_model == "OH1M")
            if srv_port and (mac_match or name_match or model_match):
                log.info("Discovered speaker via mDNS: %s (%s:%d)", inst_name, ipv4, srv_port)
                return SpeakerEndpoint(ipv4, srv_port, inst_name or name_hint, txt_devid)
    except OSError as exc:
        log.debug("mDNS discovery error: %s", exc)
    finally:
        s.close()

    if not fallback_host:
        for hostname in ("oh1m.local", "MiAiSoundbox-OH1M"):
            try:
                resolved = socket.gethostbyname(hostname)
                if resolved and not resolved.startswith("127."):
                    return SpeakerEndpoint(resolved, fallback_port, name_hint, mac_upper)
            except OSError:
                pass

    return SpeakerEndpoint(fallback_host, fallback_port, name_hint, mac_upper)


class _HAPClient:
    """HAP Transient Pairing (X-Apple-HKP: 4) + ChaCha20-Poly1305 encrypted RTSP transport."""

    def __init__(self, host: str, port: int = 7000, timeout: float = 5.0):
        self.sock = socket.create_connection((host, port), timeout=timeout)
        self.sock.settimeout(timeout)
        self.sock.setsockopt(socket.IPPROTO_TCP, socket.TCP_NODELAY, 1)
        self._enc: ChaCha20Poly1305 | None = None
        self._dec: ChaCha20Poly1305 | None = None
        self._wcnt = 0
        self._rcnt = 0
        self._cseq = 0
        self._rbuf = b""
        self._lock = threading.Lock()

    def _recv_exact(self, n: int) -> bytes:
        chunks = bytearray()
        while len(chunks) < n:
            d = self.sock.recv(n - len(chunks))
            if not d:
                raise EOFError("AirPlay RTSP connection closed")
            chunks.extend(d)
        return bytes(chunks)

    def _read_plain(self) -> bytes:
        if self._dec is None:
            d = self.sock.recv(4096)
            if not d:
                raise EOFError("AirPlay RTSP connection closed")
            return d
        aad = self._recv_exact(2)
        plen = struct.unpack("<H", aad)[0]
        ct = self._recv_exact(plen + 16)
        nonce = b"\x00\x00\x00\x00" + struct.pack("<Q", self._rcnt)
        self._rcnt += 1
        return self._dec.decrypt(nonce, ct, aad)

    def _send_raw(self, data: bytes) -> None:
        if self._enc is None:
            self.sock.sendall(data)
            return
        for i in range(0, len(data), 1024):
            chunk = data[i : i + 1024]
            aad = struct.pack("<H", len(chunk))
            nonce = b"\x00\x00\x00\x00" + struct.pack("<Q", self._wcnt)
            self._wcnt += 1
            self.sock.sendall(aad + self._enc.encrypt(nonce, chunk, aad))

    def request(
        self,
        method: str,
        path: str,
        body: bytes = b"",
        content_type: str | None = None,
        extra_headers: list[str] | None = None,
    ) -> tuple[int, str, bytes]:
        with self._lock:
            self._cseq += 1
            hdrs = [
                f"{method} {path} RTSP/1.0",
                f"CSeq: {self._cseq}",
                "User-Agent: AirPlay/366.0",
            ]
            if extra_headers:
                hdrs.extend(extra_headers)
            if body:
                if content_type:
                    hdrs.append(f"Content-Type: {content_type}")
                hdrs.append(f"Content-Length: {len(body)}")
            self._send_raw(("\r\n".join(hdrs) + "\r\n\r\n").encode("ascii") + body)

            while b"\r\n\r\n" not in self._rbuf:
                self._rbuf += self._read_plain()
            head_raw, _, rest = self._rbuf.partition(b"\r\n\r\n")
            head_str = head_raw.decode("utf-8", errors="replace")
            clen = 0
            for line in head_str.splitlines():
                if line.lower().startswith("content-length:"):
                    clen = int(line.split(":", 1)[1].strip())
            while len(rest) < clen:
                rest += self._read_plain()
            resp_body = rest[:clen]
            self._rbuf = rest[clen:]

            first = head_str.splitlines()[0] if head_str else ""
            parts = first.split()
            status = int(parts[1]) if len(parts) >= 2 and parts[1].isdigit() else 0
            return status, head_str, resp_body

    def pair_transient(self) -> None:
        m1 = _tlv_encode([(0x00, b"\x00"), (0x06, b"\x01"), (0x13, b"\x10\x00\x00\x00")])
        st, _, b2 = self.request(
            "POST", "/pair-setup", m1, "application/octet-stream", ["X-Apple-HKP: 4"]
        )
        if st != 200:
            raise RuntimeError(f"HAP pair-setup M1 failed: RTSP {st}")
        d2 = _tlv_decode(b2)
        salt = d2[0x02]
        b_pub = int.from_bytes(d2[0x03], "big")

        n_bytes = _i2b(_SRP_N, 384)
        k = int.from_bytes(_sha512(n_bytes, _i2b(_SRP_G, 384)), "big")
        a_priv = int.from_bytes(os.urandom(32), "big")
        a_pub = pow(_SRP_G, a_priv, _SRP_N)
        u = int.from_bytes(_sha512(_i2b(a_pub, 384), _i2b(b_pub, 384)), "big")
        x = int.from_bytes(_sha512(salt, _sha512(b"Pair-Setup:3939")), "big")
        s_val = pow((b_pub - k * pow(_SRP_G, x, _SRP_N)) % _SRP_N, a_priv + u * x, _SRP_N)
        key_k = _sha512(_i2b(s_val))
        xor_ng = bytes(b1 ^ b2_ for b1, b2_ in zip(_sha512(n_bytes), _sha512(_i2b(_SRP_G))))
        m1_proof = _sha512(xor_ng, _sha512(b"Pair-Setup"), salt, _i2b(a_pub), _i2b(b_pub), key_k)

        m3 = _tlv_encode([(0x06, b"\x03"), (0x03, _i2b(a_pub)), (0x04, m1_proof)])
        st, _, b4 = self.request(
            "POST", "/pair-setup", m3, "application/octet-stream", ["X-Apple-HKP: 4"]
        )
        if st != 200:
            raise RuntimeError(f"HAP pair-setup M3 failed: RTSP {st}")
        d4 = _tlv_decode(b4)
        expected_m2 = _sha512(_i2b(a_pub), m1_proof, key_k)
        if d4.get(0x04) != expected_m2:
            raise RuntimeError("HAP pair-setup M4 server proof mismatch")

        wkey = HKDF(hashes.SHA512(), 32, b"Control-Salt", b"Control-Write-Encryption-Key").derive(
            key_k
        )
        rkey = HKDF(hashes.SHA512(), 32, b"Control-Salt", b"Control-Read-Encryption-Key").derive(
            key_k
        )
        self._enc = ChaCha20Poly1305(wkey)
        self._dec = ChaCha20Poly1305(rkey)

    def close(self) -> None:
        try:
            self.sock.close()
        except OSError:
            pass


class AirPlay2Sender:
    """Real-time lossless ALAC AirPlay 2 streaming session."""

    def __init__(
        self,
        host: str,
        port: int = 7000,
        volume_db: float = -6.0,
        latency_samples: int = 22050,
        client_name: str | None = None,
        on_disconnect: Callable[[str], None] | None = None,
    ):
        self.host = host
        self.port = port
        self.volume_db = volume_db
        self.latency_samples = max(11025, min(88200, latency_samples))
        self.client_name = client_name or socket.gethostname() or "Windows PC"
        self.on_disconnect = on_disconnect

        self.local_ip = get_local_ip_for(host, port)
        self._conn: _HAPClient | None = None
        self._event_sock: socket.socket | None = None
        self._timing_sock: socket.socket | None = None
        self._ctrl_sock: socket.socket | None = None
        self._data_sock: socket.socket | None = None

        self._rtsp_url = ""
        self._data_port = 0
        self._ctrl_port = 0
        self._audio_cipher: ChaCha20Poly1305 | None = None

        self._seq = 1
        self._rtp_ts = int(time.time() * SAMPLE_RATE) & 0x7FFFFFFF
        self._ssrc = int.from_bytes(os.urandom(4), "big")
        self._pkt_idx = 0
        self._ring: dict[int, bytes] = {}
        self._ring_order: deque[int] = deque()
        self._ring_lock = threading.Lock()
        self._send_lock = threading.Lock()

        self._stop = threading.Event()
        self._connected = False
        self._threads: list[threading.Thread] = []

    @property
    def connected(self) -> bool:
        return self._connected and not self._stop.is_set()

    def connect(self) -> None:
        self._stop.clear()
        self._ring.clear()
        self._ring_order.clear()
        self._seq = 1
        self._pkt_idx = 0
        self._rtp_ts = int(time.time() * SAMPLE_RATE) & 0x7FFFFFFF

        self._timing_sock = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
        self._timing_sock.bind((self.local_ip, 0))
        self._timing_sock.settimeout(0.25)
        timing_local_port = self._timing_sock.getsockname()[1]

        self._ctrl_sock = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
        self._ctrl_sock.bind((self.local_ip, 0))
        self._ctrl_sock.settimeout(0.25)
        ctrl_local_port = self._ctrl_sock.getsockname()[1]

        self._data_sock = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
        self._data_sock.bind((self.local_ip, 0))

        self._conn = _HAPClient(self.host, self.port, timeout=5.0)
        self._conn.pair_transient()

        session_id = int.from_bytes(os.urandom(4), "big")
        self._rtsp_url = f"rtsp://{self.local_ip}/{session_id}"
        mac_str = ":".join(f"{b:02X}" for b in uuid.getnode().to_bytes(6, "big"))

        # Start NTP timing responder before SETUP phase 1
        t_timing = threading.Thread(target=self._timing_loop, name="ap2-timing", daemon=True)
        t_timing.start()
        self._threads.append(t_timing)

        s1_payload = plistlib.dumps(
            {
                "deviceID": mac_str,
                "macAddress": mac_str,
                "model": "MacBookPro18,1",
                "name": self.client_name,
                "osBuildVersion": "26100",
                "osName": "Windows",
                "osVersion": "11.0",
                "sessionUUID": str(uuid.uuid4()).upper(),
                "sourceVersion": "366.0",
                "timingProtocol": "NTP",
                "timingPort": timing_local_port,
            },
            fmt=plistlib.FMT_BINARY,
        )
        st, _, b1 = self._conn.request(
            "SETUP", self._rtsp_url, s1_payload, "application/x-apple-binary-plist"
        )
        if st != 200:
            raise RuntimeError(f"AirPlay SETUP phase 1 failed: RTSP {st}")
        p1 = plistlib.loads(b1)
        remote_timing_port = p1.get("timingPort", 0)
        remote_event_port = p1.get("eventPort", 0)

        # Punch Windows stateful firewall for inbound NTP timing queries from speaker
        if remote_timing_port:
            probe = bytes([0x80, 0xD2, 0x00, 0x07]) + b"\x00" * 20 + ntp_now()
            self._timing_sock.sendto(probe, (self.host, remote_timing_port))

        if remote_event_port:
            self._event_sock = socket.create_connection((self.host, remote_event_port), timeout=3.0)
            self._event_sock.settimeout(0.5)
            t_ev = threading.Thread(target=self._event_loop, name="ap2-event", daemon=True)
            t_ev.start()
            self._threads.append(t_ev)

        time.sleep(0.15)

        shk = os.urandom(32)
        self._audio_cipher = ChaCha20Poly1305(shk)
        s2_payload = plistlib.dumps(
            {
                "streams": [
                    {
                        "type": 96,
                        "ct": 2,  # ALAC
                        "audioFormat": 0x40000,  # 44100 Hz 16-bit stereo ALAC
                        "spf": SPF,
                        "sr": SAMPLE_RATE,
                        "shk": shk,
                        "controlPort": ctrl_local_port,
                        "latencyMin": 11025,
                        "latencyMax": 88200,
                        "supportsDynamicStreamID": False,
                        "isMedia": True,
                        "streamConnectionID": session_id,
                        "audioMode": "default",
                    }
                ]
            },
            fmt=plistlib.FMT_BINARY,
        )
        st, _, b2 = self._conn.request(
            "SETUP", self._rtsp_url, s2_payload, "application/x-apple-binary-plist"
        )
        if st != 200:
            raise RuntimeError(f"AirPlay SETUP phase 2 failed: RTSP {st}")
        stream_resp = plistlib.loads(b2)["streams"][0]
        self._data_port = stream_resp["dataPort"]
        self._ctrl_port = stream_resp["controlPort"]

        st, _, _ = self._conn.request("RECORD", self._rtsp_url)
        if st != 200:
            raise RuntimeError(f"AirPlay RECORD failed: RTSP {st}")

        self.set_volume(self.volume_db)

        t_ctrl = threading.Thread(target=self._control_loop, name="ap2-ctrl", daemon=True)
        t_ctrl.start()
        self._threads.append(t_ctrl)

        t_fb = threading.Thread(target=self._feedback_loop, name="ap2-feedback", daemon=True)
        t_fb.start()
        self._threads.append(t_fb)

        self._connected = True
        self._synced = False
        log.info(
            "AirPlay 2 connected to %s:%d (data=%d, ctrl=%d, vol=%.1fdB)",
            self.host,
            self.port,
            self._data_port,
            self._ctrl_port,
            self.volume_db,
        )

    def set_volume(self, volume_db: float) -> None:
        self.volume_db = max(-144.0, min(0.0, float(volume_db)))
        if self._conn is None:
            return
        body = f"volume: {self.volume_db:.6f}\r\n".encode("ascii")
        try:
            self._conn.request("SET_PARAMETER", self._rtsp_url, body, "text/parameters")
        except Exception as exc:
            log.warning("SET_PARAMETER volume failed: %s", exc)

    def send_initial_sync(self, prefill_frames: int = 0) -> None:
        """Send initial RTP sync anchored to the live frontier after prefill frames."""
        ref_ts = (self._rtp_ts + prefill_frames * SPF) & 0xFFFFFFFF
        self._send_sync(first=True, rtp_ref=ref_ts)
        self._synced = True

    def _send_sync(self, first: bool = False, rtp_ref: int | None = None) -> None:
        if self._ctrl_sock is None or not self._ctrl_port:
            return
        ref = self._rtp_ts if rtp_ref is None else rtp_ref
        pkt = struct.pack(
            ">BBHI8sI",
            0x90 if first else 0x80,
            0xD4,
            7,
            (ref - self.latency_samples) & 0xFFFFFFFF,
            ntp_now(),
            ref & 0xFFFFFFFF,
        )
        try:
            self._ctrl_sock.sendto(pkt, (self.host, self._ctrl_port))
        except OSError:
            pass

    def send_pcm_frame(self, pcm_s16le: bytes) -> None:
        """Encode and transmit one 352-sample stereo s16le PCM frame (1408 bytes)."""
        if not self.connected or self._audio_cipher is None or self._data_sock is None:
            raise RuntimeError("AirPlay 2 session is not connected")
        if len(pcm_s16le) != FRAME_BYTES:
            raise ValueError(f"Expected {FRAME_BYTES} PCM bytes, got {len(pcm_s16le)}")

        with self._send_lock:
            if not self._synced:
                self._send_sync(first=True)
                self._synced = True

            idx = self._pkt_idx
            seq = self._seq & 0xFFFF
            ts = self._rtp_ts & 0xFFFFFFFF

            if idx > 0 and idx % 125 == 0:
                self._send_sync(first=False)

            alac = encode_alac_352(pcm_s16le)
            rtp_hdr = struct.pack(">BBHII", 0x80, 0xE0 if idx == 0 else 0x60, seq, ts, self._ssrc)
            nonce8 = struct.pack("<Q", idx)
            enc = self._audio_cipher.encrypt(b"\x00\x00\x00\x00" + nonce8, alac, rtp_hdr[4:12])
            full_pkt = rtp_hdr + enc + nonce8

            with self._ring_lock:
                self._ring[seq] = full_pkt
                self._ring_order.append(seq)
                while len(self._ring_order) > 512:
                    old = self._ring_order.popleft()
                    self._ring.pop(old, None)

            self._data_sock.sendto(full_pkt, (self.host, self._data_port))
            self._seq = (self._seq + 1) & 0xFFFF
            self._rtp_ts = (self._rtp_ts + SPF) & 0xFFFFFFFF
            self._pkt_idx += 1

    def _timing_loop(self) -> None:
        assert self._timing_sock is not None
        while not self._stop.is_set():
            try:
                data, addr = self._timing_sock.recvfrom(1024)
                recv_ts = ntp_now()
                if len(data) == 32 and data[1] == 0xD2:
                    resp = (
                        bytes([0x80, 0xD3, 0x00, 0x07, 0, 0, 0, 0])
                        + data[24:32]
                        + recv_ts
                        + ntp_now()
                    )
                    self._timing_sock.sendto(resp, addr)
            except socket.timeout:
                continue
            except OSError:
                break

    def _control_loop(self) -> None:
        assert self._ctrl_sock is not None
        while not self._stop.is_set():
            try:
                data, addr = self._ctrl_sock.recvfrom(1024)
                if len(data) >= 8 and data[1] == 0xD5:
                    first_seq, count = struct.unpack(">HH", data[4:8])
                    with self._ring_lock:
                        for i in range(min(count, 64)):
                            req_seq = (first_seq + i) & 0xFFFF
                            orig = self._ring.get(req_seq)
                            if orig is not None:
                                reply = struct.pack(">BBH", 0x80, 0xD6, req_seq) + orig
                                self._ctrl_sock.sendto(reply, addr)
            except socket.timeout:
                continue
            except OSError:
                break

    def _event_loop(self) -> None:
        assert self._event_sock is not None
        while not self._stop.is_set():
            try:
                data = self._event_sock.recv(4096)
                if not data:
                    break
            except socket.timeout:
                continue
            except OSError:
                break

    def _feedback_loop(self) -> None:
        while not self._stop.wait(2.0):
            if self._conn is None or not self._connected:
                break
            try:
                st, _, _ = self._conn.request("POST", "/feedback")
                if st != 200:
                    raise RuntimeError(f"/feedback returned RTSP {st}")
            except Exception as exc:
                if not self._stop.is_set():
                    log.warning("AirPlay 2 session lost: %s", exc)
                    self._connected = False
                    if self.on_disconnect:
                        self.on_disconnect(str(exc))
                break

    def close(self) -> None:
        was_connected = self._connected
        self._connected = False
        self._stop.set()

        if self._conn is not None:
            if was_connected:
                try:
                    self._conn.request(
                        "FLUSH",
                        self._rtsp_url,
                        extra_headers=[
                            f"RTP-Info: seq={self._seq & 0xFFFF};rtptime={self._rtp_ts & 0xFFFFFFFF}"
                        ],
                    )
                except Exception:
                    pass
                try:
                    self._conn.request(
                        "TEARDOWN",
                        self._rtsp_url,
                        plistlib.dumps({"streams": [{"type": 96}]}, fmt=plistlib.FMT_BINARY),
                        "application/x-apple-binary-plist",
                    )
                except Exception:
                    pass
            self._conn.close()
            self._conn = None

        for sock_attr in ("_event_sock", "_timing_sock", "_ctrl_sock", "_data_sock"):
            s = getattr(self, sock_attr, None)
            if s is not None:
                try:
                    s.close()
                except OSError:
                    pass
                setattr(self, sock_attr, None)

        for th in self._threads:
            if th.is_alive() and th is not threading.current_thread():
                th.join(timeout=0.5)
        self._threads.clear()


def play_test_chime(host: str, port: int = 7000, volume_db: float = -15.0) -> None:
    """Play a gentle 1.3s C-major chime on the AirPlay 2 speaker to verify audio output."""
    sender = AirPlay2Sender(host, port, volume_db=volume_db)
    sender.connect()
    try:
        dur = 1.3
        total_samples = ((int(SAMPLE_RATE * dur) + SPF - 1) // SPF) * SPF
        t = np.arange(total_samples, dtype=np.float64) / SAMPLE_RATE
        wave = np.zeros(total_samples, dtype=np.float64)
        for start_t, freq in [(0.05, 523.25), (0.24, 659.25), (0.43, 783.99), (0.62, 1046.50)]:
            mask = t >= start_t
            dt = t[mask] - start_t
            env = np.minimum(dt / 0.015, 1.0) * np.exp(-dt * 4.5)
            wave[mask] += 0.22 * env * np.sin(2 * np.pi * freq * dt)
        wave = np.concatenate([wave, np.zeros(SPF * 75, dtype=np.float64)])
        pcm_i16 = np.clip(wave * 32767.0, -32768, 32767).astype("<i2")
        stereo = np.empty(len(pcm_i16) * 2, dtype="<i2")
        stereo[0::2] = pcm_i16
        stereo[1::2] = pcm_i16

        t0 = time.perf_counter()
        n_frames = len(pcm_i16) // SPF
        for idx in range(n_frames):
            chunk = stereo[idx * SPF * 2 : (idx + 1) * SPF * 2].tobytes()
            sender.send_pcm_frame(chunk)
            target_t = t0 + max(0, idx - 25) * (SPF / SAMPLE_RATE)
            now = time.perf_counter()
            if target_t > now:
                time.sleep(target_t - now)
        time.sleep(0.25)
    finally:
        sender.close()
