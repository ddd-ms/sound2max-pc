"""Windows virtual audio output bridge -> Xiaomi Sound 2 Max (AirPlay 2)."""

from __future__ import annotations

import argparse
import ctypes
import json
import logging
import os
import queue
import sys
import threading
import time
from collections import deque
from pathlib import Path

import numpy as np
import pyaudiowpatch as pyaudio

from airplay2 import (
    CHANNELS,
    FRAME_BYTES,
    SAMPLE_RATE,
    SPF,
    AirPlay2Sender,
    SpeakerEndpoint,
    discover_speaker,
    play_test_chime,
)

log = logging.getLogger("sound2max.bridge")

def _app_dir() -> Path:
    if getattr(sys, "frozen", False):
        return Path(sys.executable).resolve().parent
    return Path(__file__).resolve().parent


def _data_dir() -> Path:
    app = _app_dir()
    # Use the app folder if writable, otherwise %LOCALAPPDATA%\Sound2Max
    try:
        probe = app / ".write_test"
        probe.write_text("", encoding="utf-8")
        probe.unlink()
        return app
    except OSError:
        fallback = Path(os.environ.get("LOCALAPPDATA", str(Path.home()))) / "Sound2Max"
        fallback.mkdir(parents=True, exist_ok=True)
        return fallback


STARTUP_SHORTCUT_NAME = "Xiaomi Sound 2 Max Audio Bridge.lnk"
MUTEX_NAME = "Local\\Sound2MaxAirPlayBridgeMutex"
DATA_DIR = _data_dir()
CONFIG_PATH = DATA_DIR / "config.json"


def pct_to_db(pct: int) -> float:
    pct = max(0, min(100, int(pct)))
    if pct == 0:
        return -144.0
    return -30.0 + (pct / 100.0) * 30.0


def db_to_pct(db: float) -> int:
    if db <= -30.0:
        return 0
    return max(1, min(100, int(round((db + 30.0) / 30.0 * 100.0))))


def load_saved_volume_pct(default: int = 80) -> int:
    try:
        if CONFIG_PATH.exists():
            data = json.loads(CONFIG_PATH.read_text(encoding="utf-8"))
            return max(0, min(100, int(data.get("volume_pct", default))))
    except Exception:
        pass
    return default


def save_volume_pct(pct: int) -> None:
    try:
        CONFIG_PATH.write_text(
            json.dumps({"volume_pct": max(0, min(100, int(pct)))}, indent=2),
            encoding="utf-8",
        )
    except Exception as exc:
        log.debug("Failed to save config.json: %s", exc)


class StreamingResampler:
    """Phase-continuous stereo Blackman-sinc resampler (passthrough when src_rate == 44100)."""

    def __init__(self, src_rate: int, dst_rate: int = SAMPLE_RATE, half_taps: int = 16):
        self.src_rate = int(src_rate)
        self.dst_rate = int(dst_rate)
        self.passthrough = self.src_rate == self.dst_rate
        self.ratio = self.src_rate / self.dst_rate
        self.half_taps = half_taps
        self._buf = np.zeros((half_taps * 2, 2), dtype=np.float32)
        self._pos = float(half_taps)
        self._cutoff = min(1.0, self.dst_rate / self.src_rate) * 0.94

    def process(self, stereo_f32: np.ndarray) -> np.ndarray:
        if self.passthrough or len(stereo_f32) == 0:
            return stereo_f32

        data = np.vstack((self._buf, stereo_f32))
        max_pos = len(data) - self.half_taps - 1
        if self._pos >= max_pos:
            self._buf = data
            return np.empty((0, 2), dtype=np.float32)

        n_out = int((max_pos - self._pos) / self.ratio) + 1
        positions = self._pos + np.arange(n_out, dtype=np.float64) * self.ratio
        positions = positions[positions < max_pos]
        if len(positions) == 0:
            self._buf = data
            return np.empty((0, 2), dtype=np.float32)

        base = np.floor(positions).astype(np.int64)
        frac = positions - base

        taps = np.arange(-self.half_taps + 1, self.half_taps + 1, dtype=np.float64)
        dist = taps[None, :] - frac[:, None]
        sinc = np.sinc(dist * self._cutoff)
        angle = np.pi * dist / self.half_taps
        win = 0.42 + 0.50 * np.cos(angle) + 0.08 * np.cos(2.0 * angle)
        weights = sinc * win
        weights /= np.sum(weights, axis=1, keepdims=True)
        weights_f32 = weights.astype(np.float32)

        idx = base[:, None] + taps.astype(np.int64)[None, :]
        out = np.einsum("ij,ijk->ik", weights_f32, data[idx], optimize=True)

        consumed = int(base[-1] - self.half_taps + 1)
        next_pos = positions[-1] + self.ratio
        if consumed > 0:
            self._buf = data[consumed:]
            self._pos = next_pos - consumed
        else:
            self._buf = data
            self._pos = next_pos
        return out


def find_capture_device(
    p: pyaudio.PyAudio,
    device_hint: str | None = None,
    use_loopback: bool = False,
) -> dict:
    """Find the virtual audio cable capture endpoint (or WASAPI loopback device)."""
    wasapi_info = p.get_host_api_info_by_type(pyaudio.paWASAPI)
    wasapi_idx = wasapi_info["index"]

    candidates: list[dict] = []
    for i in range(p.get_device_count()):
        info = p.get_device_info_by_index(i)
        if info["hostApi"] != wasapi_idx:
            continue
        if info["maxInputChannels"] <= 0:
            continue
        candidates.append(info)

    if device_hint:
        hint_l = device_hint.lower()
        for info in candidates:
            is_lb = bool(info.get("isLoopbackDevice", False))
            if use_loopback != is_lb:
                continue
            if hint_l in info["name"].lower():
                return info
        for info in candidates:
            if hint_l in info["name"].lower():
                return info
        raise RuntimeError(f"Audio device matching {device_hint!r} not found")

    if not use_loopback:
        # 1. Prefer VB-Audio Virtual Cable recording side (CABLE Output)
        for keyword in ("cable output", "vb-audio virtual cable", "sound 2 max"):
            for info in candidates:
                if not info.get("isLoopbackDevice", False) and keyword in info["name"].lower():
                    return info

    # 2. Fallback: WASAPI Loopback on renamed "Xiaomi Sound 2 Max" or "CABLE Input"
    for keyword in ("sound 2 max", "cable input"):
        for info in candidates:
            if info.get("isLoopbackDevice", False) and keyword in info["name"].lower():
                return info

    # 3. Last resort: WASAPI Loopback on current default output
    default_out = p.get_device_info_by_index(wasapi_info["defaultOutputDevice"])
    for info in candidates:
        if info.get("isLoopbackDevice", False) and default_out["name"] in info["name"]:
            return info

    raise RuntimeError("No suitable virtual audio capture or WASAPI loopback device found")


def list_audio_devices() -> None:
    p = pyaudio.PyAudio()
    try:
        wasapi_idx = p.get_host_api_info_by_type(pyaudio.paWASAPI)["index"]
        print("=== WASAPI Audio Devices ===")
        for i in range(p.get_device_count()):
            info = p.get_device_info_by_index(i)
            if info["hostApi"] != wasapi_idx:
                continue
            kind = (
                "LOOPBACK"
                if info.get("isLoopbackDevice")
                else ("CAPTURE" if info["maxInputChannels"] > 0 else "RENDER")
            )
            ch = info["maxInputChannels"] or info["maxOutputChannels"]
            print(f"[{i:2d}] {kind:8s} | {int(info['defaultSampleRate'])}Hz {ch}ch | {info['name']}")
    finally:
        p.terminate()


class Sound2MaxBridge:
    """Captures audio from the virtual sound card and streams to Xiaomi Sound 2 Max on demand."""

    def __init__(
        self,
        host: str = "",
        port: int = 7000,
        mac: str = "",
        name_hint: str = "Sound 2 Max",
        device_hint: str | None = None,
        use_loopback: bool = False,
        volume_db: float = -6.0,
        idle_seconds: float = 12.0,
        latency_ms: int = 500,
        on_status: callable | None = None,
    ):
        self.fallback_host = host
        self.fallback_port = port
        self.mac = mac
        self.name_hint = name_hint
        self.device_hint = device_hint
        self.use_loopback = use_loopback
        self.volume_db = volume_db
        self.volume_pct = db_to_pct(volume_db)
        self.idle_seconds = idle_seconds
        self.latency_samples = int(SAMPLE_RATE * latency_ms / 1000)
        self.on_status = on_status

        self.endpoint = SpeakerEndpoint(host, port)
        self.capture_device_name = ""
        self.state = "standby"  # standby | connecting | streaming | error
        self.status_text = "初始化中..."

        self._stop = threading.Event()
        self._force_disconnect = threading.Event()
        self._frame_queue: queue.Queue[bytes] = queue.Queue(maxsize=200)
        self._sender: AirPlay2Sender | None = None
        self._sender_lock = threading.Lock()
        self._pcm_remainder = bytearray()
        self._resampler: StreamingResampler | None = None
        self._src_channels = 2
        self._pa: pyaudio.PyAudio | None = None
        self._stream = None
        self._worker_thread: threading.Thread | None = None

    def _set_status(self, state: str, text: str) -> None:
        self.state = state
        self.status_text = text
        log.info("[%s] %s", state.upper(), text)
        if self.on_status:
            try:
                self.on_status(state, text)
            except Exception:
                pass

    def start(self) -> None:
        self._stop.clear()
        self.endpoint = discover_speaker(
            mac=self.mac,
            name_hint=self.name_hint,
            fallback_host=self.fallback_host,
            fallback_port=self.fallback_port,
        )

        self._pa = pyaudio.PyAudio()
        dev = find_capture_device(self._pa, self.device_hint, self.use_loopback)
        self.capture_device_name = dev["name"]
        src_rate = int(dev["defaultSampleRate"])
        self._src_channels = min(max(1, int(dev["maxInputChannels"])), 8)

        # Prefer opening directly at 44100 Hz if supported cleanly, else use device default rate
        open_rate = src_rate
        if src_rate != SAMPLE_RATE and not dev.get("isLoopbackDevice", False):
            try:
                if self._pa.is_format_supported(
                    SAMPLE_RATE,
                    input_device=dev["index"],
                    input_channels=2,
                    input_format=pyaudio.paFloat32,
                ):
                    open_rate = SAMPLE_RATE
                    self._src_channels = 2
            except Exception:
                pass

        self._resampler = StreamingResampler(open_rate, SAMPLE_RATE)
        frames_per_buf = max(256, int(open_rate * 0.01))  # ~10 ms capture chunks

        self._stream = self._pa.open(
            format=pyaudio.paFloat32,
            channels=self._src_channels,
            rate=open_rate,
            input=True,
            input_device_index=dev["index"],
            frames_per_buffer=frames_per_buf,
            stream_callback=self._audio_callback,
        )
        self._stream.start_stream()

        self._worker_thread = threading.Thread(target=self._stream_worker, name="ap2-worker", daemon=True)
        self._worker_thread.start()

        self._set_status(
            "standby",
            f"待机中 | 采集: {self.capture_device_name} ({open_rate}Hz) -> {self.endpoint.host}",
        )

    def _audio_callback(self, in_data, frame_count, time_info, status_flags):
        if self._stop.is_set() or not in_data:
            return (None, pyaudio.paComplete)

        samples = np.frombuffer(in_data, dtype=np.float32)
        if self._src_channels == 1:
            stereo = np.column_stack((samples, samples))
        elif self._src_channels == 2:
            stereo = samples.reshape(-1, 2)
        else:
            stereo = samples.reshape(-1, self._src_channels)[:, :2]

        assert self._resampler is not None
        resampled = self._resampler.process(stereo)
        if len(resampled) > 0:
            pcm_i16 = np.clip(resampled * 32767.0, -32768.0, 32767.0).astype("<i2").tobytes()
            self._pcm_remainder.extend(pcm_i16)
            while len(self._pcm_remainder) >= FRAME_BYTES:
                frame = bytes(self._pcm_remainder[:FRAME_BYTES])
                del self._pcm_remainder[:FRAME_BYTES]
                try:
                    self._frame_queue.put_nowait(frame)
                except queue.Full:
                    try:
                        self._frame_queue.get_nowait()
                        self._frame_queue.put_nowait(frame)
                    except queue.Empty:
                        pass

        return (None, pyaudio.paContinue)

    def _connect_sender(self) -> AirPlay2Sender:
        self._set_status("connecting", f"正在连接 {self.endpoint.name} ({self.endpoint.host})...")
        try:
            sender = AirPlay2Sender(
                self.endpoint.host,
                self.endpoint.port,
                volume_db=self.volume_db,
                latency_samples=self.latency_samples,
            )
            sender.connect()
            return sender
        except Exception:
            # Rediscover in case speaker IP changed via DHCP
            self.endpoint = discover_speaker(
                mac=self.mac,
                name_hint=self.name_hint,
                fallback_host=self.fallback_host,
                fallback_port=self.fallback_port,
            )
            sender = AirPlay2Sender(
                self.endpoint.host,
                self.endpoint.port,
                volume_db=self.volume_db,
                latency_samples=self.latency_samples,
            )
            sender.connect()
            return sender

    def _close_sender(self) -> None:
        with self._sender_lock:
            if self._sender is not None:
                try:
                    self._sender.close()
                finally:
                    self._sender = None

    def _stream_worker(self) -> None:
        silence_threshold = 24  # ~ -63 dBFS peak (int16)
        prebuf: deque[bytes] = deque(maxlen=25)  # ~200 ms preroll (safe within 500 ms latency)
        last_active_ts = 0.0
        reconnect_backoff = 0.0
        silent_frame = b"\x00" * FRAME_BYTES

        while not self._stop.is_set():
            if self._force_disconnect.is_set():
                self._force_disconnect.clear()
                self._close_sender()
                prebuf.clear()
                self._set_status("standby", f"已断开 | 待机中 ({self.endpoint.host})")

            try:
                frame = self._frame_queue.get(timeout=0.1)
            except queue.Empty:
                # If streaming in WASAPI loopback mode and playback paused, feed silence until idle timeout
                with self._sender_lock:
                    active_sender = self._sender
                if active_sender is not None and active_sender.connected:
                    if time.monotonic() - last_active_ts >= self.idle_seconds:
                        self._close_sender()
                        self._set_status("standby", f"无声音自动待机 ({self.endpoint.host})")
                    else:
                        try:
                            active_sender.send_pcm_frame(silent_frame)
                        except Exception:
                            self._close_sender()
                continue

            peak = int(np.max(np.abs(np.frombuffer(frame, dtype="<i2"))))
            now = time.monotonic()
            is_active = peak > silence_threshold

            with self._sender_lock:
                active_sender = self._sender

            if active_sender is None or not active_sender.connected:
                if active_sender is not None:
                    self._close_sender()

                prebuf.append(frame)
                if not is_active:
                    if self.state != "standby":
                        self._set_status("standby", f"待机中 ({self.endpoint.host})")
                    continue

                if now < reconnect_backoff:
                    continue

                try:
                    sender = self._connect_sender()
                    with self._sender_lock:
                        self._sender = sender
                    last_active_ts = time.monotonic()
                    self._set_status(
                        "streaming",
                        f"正在输出到 {self.endpoint.name} ({self.endpoint.host})",
                    )
                    # Collect frames buffered while connecting and keep only the newest ~280ms
                    # so playback starts cleanly aligned to live wall clock with zero burst drift
                    pending = list(prebuf)
                    prebuf.clear()
                    while True:
                        try:
                            pending.append(self._frame_queue.get_nowait())
                        except queue.Empty:
                            break
                    max_prefill = max(1, min(35, (self.latency_samples // SPF) - 20))
                    burst = pending[-max_prefill:]
                    sender.send_initial_sync(prefill_frames=len(burst))
                    for f in burst:
                        sender.send_pcm_frame(f)
                except Exception as exc:
                    log.error("Failed to connect AirPlay 2: %s", exc)
                    self._set_status("error", f"连接失败，稍后重试: {exc}")
                    reconnect_backoff = time.monotonic() + 3.0
                    prebuf.clear()
                continue

            if is_active:
                last_active_ts = now

            if now - last_active_ts >= self.idle_seconds:
                self._close_sender()
                prebuf.clear()
                self._set_status("standby", f"无声音自动待机 ({self.endpoint.host})")
                continue

            try:
                active_sender.send_pcm_frame(frame)
            except Exception as exc:
                log.warning("Audio send failed: %s", exc)
                self._close_sender()
                self._set_status("error", f"连接中断，准备重连: {exc}")
                reconnect_backoff = time.monotonic() + 1.5

        self._close_sender()

    def set_volume(self, volume_db: float) -> None:
        self.volume_db = volume_db
        self.volume_pct = db_to_pct(volume_db)
        with self._sender_lock:
            if self._sender is not None and self._sender.connected:
                self._sender.set_volume(volume_db)

    def set_volume_pct(self, pct: int, persist: bool = True) -> None:
        pct = max(0, min(100, int(pct)))
        self.volume_pct = pct
        self.volume_db = pct_to_db(pct)
        if persist:
            save_volume_pct(pct)
        with self._sender_lock:
            if self._sender is not None and self._sender.connected:
                self._sender.set_volume(self.volume_db)

    def disconnect_now(self) -> None:
        self._force_disconnect.set()

    def trigger_test_chime(self) -> None:
        def _run():
            was_streaming = self.state == "streaming"
            if was_streaming:
                self.disconnect_now()
                time.sleep(0.4)
            try:
                self._set_status("connecting", "正在播放测试提示音...")
                play_test_chime(self.endpoint.host, self.endpoint.port, volume_db=min(self.volume_db, -12.0))
            except Exception as exc:
                log.error("Test chime failed: %s", exc)
            finally:
                self._set_status("standby", f"待机中 ({self.endpoint.host})")

        threading.Thread(target=_run, daemon=True).start()

    def stop(self) -> None:
        self._stop.set()
        if self._stream is not None:
            try:
                self._stream.stop_stream()
                self._stream.close()
            except Exception:
                pass
            self._stream = None
        if self._worker_thread is not None and self._worker_thread.is_alive():
            self._worker_thread.join(timeout=2.0)
        self._close_sender()
        if self._pa is not None:
            try:
                self._pa.terminate()
            except Exception:
                pass
            self._pa = None


def _startup_shortcut_path() -> Path:
    appdata = os.environ.get("APPDATA", "")
    return Path(appdata) / "Microsoft" / "Windows" / "Start Menu" / "Programs" / "Startup" / STARTUP_SHORTCUT_NAME


def is_autostart_enabled() -> bool:
    return _startup_shortcut_path().exists()


def set_autostart(enabled: bool) -> None:
    lnk = _startup_shortcut_path()
    if not enabled:
        if lnk.exists():
            lnk.unlink()
        return
    import subprocess

    app_dir = _app_dir()
    if getattr(sys, "frozen", False):
        target = str(Path(sys.executable).resolve())
        args = "--tray"
    else:
        vbs = app_dir / "start_tray.vbs"
        target = "wscript.exe"
        args = f'"{vbs}"'

    ps = (
        f'$s=(New-Object -ComObject WScript.Shell).CreateShortcut("{lnk}");'
        f'$s.TargetPath="{target}";'
        f"$s.Arguments='{args}';"
        f'$s.WorkingDirectory="{app_dir}";'
        f'$s.Description="Xiaomi Sound 2 Max AirPlay 2 Virtual Output Bridge";'
        f"$s.Save()"
    )
    subprocess.run(["powershell", "-NoProfile", "-Command", ps], check=True)


def run_tray(bridge: Sound2MaxBridge) -> None:
    from tray_ui import Sound2MaxFlyout

    flyout = Sound2MaxFlyout(bridge, is_autostart_enabled, set_autostart)
    flyout.run()


def acquire_single_instance() -> int | None:
    kernel32 = ctypes.windll.kernel32
    handle = kernel32.CreateMutexW(None, False, MUTEX_NAME)
    if kernel32.GetLastError() == 183:  # ERROR_ALREADY_EXISTS
        return None
    return handle


def main() -> int:
    parser = argparse.ArgumentParser(description="Xiaomi Sound 2 Max AirPlay 2 Virtual Output Bridge")
    parser.add_argument("--host", default="", help="Optional fallback speaker IP")
    parser.add_argument("--port", type=int, default=7000, help="AirPlay 2 port")
    parser.add_argument("--mac", default="", help="Optional speaker MAC for mDNS auto-discovery")
    parser.add_argument("--name", default="Sound 2 Max", help="Speaker name substring for mDNS discovery")
    parser.add_argument("--device", default=None, help="Audio capture device substring")
    parser.add_argument("--loopback", action="store_true", help="Use WASAPI loopback instead of capture endpoint")
    parser.add_argument("--volume", type=float, default=None, help="AirPlay speaker volume in dB (-144..0)")
    parser.add_argument("--idle", type=float, default=12.0, help="Seconds of silence before releasing speaker")
    parser.add_argument("--latency", type=int, default=500, help="AirPlay buffer latency in ms (250..2000)")
    parser.add_argument("--tray", action="store_true", help="Run with Windows system tray icon")
    parser.add_argument("--console", action="store_true", help="Force foreground console mode")
    parser.add_argument("--list-devices", action="store_true", help="List WASAPI audio devices and exit")
    parser.add_argument("--test-chime", action="store_true", help="Play a short test chime on speaker and exit")
    args = parser.parse_args()

    # Packaged GUI .exe defaults to tray mode when double-clicked directly
    use_tray = args.tray or (getattr(sys, "frozen", False) and not args.console)
    vol_db = pct_to_db(load_saved_volume_pct(80)) if args.volume is None else args.volume

    if sys.stdout is not None and hasattr(sys.stdout, "reconfigure"):
        try:
            sys.stdout.reconfigure(encoding="utf-8", errors="replace")
        except Exception:
            pass

    log_path = DATA_DIR / "sound2max.log"
    handlers: list[logging.Handler] = [logging.FileHandler(log_path, encoding="utf-8")]
    if not use_tray and sys.stdout is not None:
        handlers.append(logging.StreamHandler(sys.stdout))
    logging.basicConfig(
        level=logging.INFO,
        format="%(asctime)s [%(levelname)s] %(message)s",
        handlers=handlers,
    )

    if args.list_devices:
        list_audio_devices()
        return 0

    if args.test_chime:
        ep = discover_speaker(mac=args.mac, name_hint=args.name, fallback_host=args.host, fallback_port=args.port)
        if not ep.host:
            print("No AirPlay 2 speaker found on LAN (pass --host <ip>).")
            return 1
        print(f"Playing test chime on {ep.name} ({ep.host}:{ep.port})...")
        play_test_chime(ep.host, ep.port, volume_db=min(vol_db, -12.0))
        print("Done.")
        return 0

    mutex = acquire_single_instance()
    if mutex is None:
        log.info("Another instance is already running; exiting.")
        return 0

    bridge = Sound2MaxBridge(
        host=args.host,
        port=args.port,
        mac=args.mac,
        name_hint=args.name,
        device_hint=args.device,
        use_loopback=args.loopback,
        volume_db=vol_db,
        idle_seconds=args.idle,
        latency_ms=args.latency,
    )

    if use_tray:
        run_tray(bridge)
    else:
        bridge.start()
        print("Press Ctrl+C to stop.")
        try:
            while True:
                time.sleep(0.5)
        except KeyboardInterrupt:
            pass
        finally:
            bridge.stop()

    return 0


if __name__ == "__main__":
    raise SystemExit(main())
