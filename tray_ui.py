"""Minimal dark Control-Center-style floating tray panel for Xiaomi Sound 2 Max."""

from __future__ import annotations

import ctypes
import ctypes.wintypes as wintypes
import logging
import queue
import threading
import time
import tkinter as tk
from typing import TYPE_CHECKING

import pystray
from PIL import Image, ImageDraw, ImageTk

if TYPE_CHECKING:
    from bridge import Sound2MaxBridge

log = logging.getLogger("sound2max.ui")

# Dark macOS/Win11 Control Center palette
BG = "#1E1E22"
BORDER = "#36363B"
TRACK_BG = "#323238"
ACCENT = "#0A84FF"
ACCENT_MUTED = "#5A5A62"
BTN_BG = "#2C2C32"
BTN_HOVER = "#3A3A42"
BTN_ACTIVE_BG = "#1A3A5C"
BTN_ACTIVE_FG = "#60A5FA"
TEXT_PRIMARY = "#F3F4F6"
TEXT_SECONDARY = "#9CA3AF"
DANGER_HOVER = "#4C1D24"
DANGER_FG = "#F87171"

STATE_COLORS = {
    "streaming": "#22C55E",   # green
    "connecting": "#F59E0B",  # amber
    "error": "#EF4444",       # red
    "standby": "#0A84FF",     # blue
}

STATE_LABELS = {
    "streaming": "播放中",
    "connecting": "连接中",
    "error": "连接异常",
    "standby": "待机中",
}

WM_LBUTTONUP = 0x0202
WM_RBUTTONUP = 0x0205


class _MONITORINFO(ctypes.Structure):
    _fields_ = [
        ("cbSize", wintypes.DWORD),
        ("rcMonitor", wintypes.RECT),
        ("rcWork", wintypes.RECT),
        ("dwFlags", wintypes.DWORD),
    ]


def enable_dpi_awareness() -> None:
    try:
        # Per-Monitor V2 DPI awareness for crisp HiDPI text & rendering
        ctypes.windll.user32.SetProcessDpiAwarenessContext(ctypes.c_void_p(-4))
    except Exception:
        try:
            ctypes.windll.shcore.SetProcessDpiAwareness(2)
        except Exception:
            pass


def _get_dpi_scale(hwnd: int) -> float:
    try:
        dpi = ctypes.windll.user32.GetDpiForWindow(hwnd)
        if dpi > 0:
            return dpi / 96.0
    except Exception:
        pass
    return 1.0


def _apply_win11_rounded_dark(hwnd: int) -> None:
    try:
        dwmapi = ctypes.windll.dwmapi
        dark = ctypes.c_int(1)
        dwmapi.DwmSetWindowAttribute(hwnd, 20, ctypes.byref(dark), ctypes.sizeof(dark))
        round_pref = ctypes.c_int(2)  # DWMWCP_ROUND
        dwmapi.DwmSetWindowAttribute(hwnd, 33, ctypes.byref(round_pref), ctypes.sizeof(round_pref))
        # Subtle border color matching BORDER (#36363B -> BGR 0x003B3636)
        border_col = ctypes.c_int(0x003B3636)
        dwmapi.DwmSetWindowAttribute(hwnd, 34, ctypes.byref(border_col), ctypes.sizeof(border_col))
    except Exception:
        pass


def _get_work_area_for_point(x: int, y: int) -> tuple[int, int, int, int]:
    try:
        user32 = ctypes.windll.user32
        pt = wintypes.POINT(x, y)
        hmon = user32.MonitorFromPoint(pt, 2)  # MONITOR_DEFAULTTONEAREST
        mi = _MONITORINFO()
        mi.cbSize = ctypes.sizeof(_MONITORINFO)
        if user32.GetMonitorInfoW(hmon, ctypes.byref(mi)):
            r = mi.rcWork
            return (r.left, r.top, r.right, r.bottom)
    except Exception:
        pass
    return (0, 0, 1920, 1040)


def make_tray_icon(state: str) -> Image.Image:
    hex_col = STATE_COLORS.get(state, "#64748B").lstrip("#")
    bg = tuple(int(hex_col[i : i + 2], 16) for i in (0, 2, 4))
    # 2x supersampled icon for crisp tray edges
    img = Image.new("RGBA", (128, 128), (0, 0, 0, 0))
    d = ImageDraw.Draw(img)
    d.rounded_rectangle((8, 8, 120, 120), radius=30, fill=bg)
    d.polygon([(32, 50), (52, 50), (74, 32), (74, 96), (52, 78), (32, 78)], fill=(255, 255, 255))
    d.arc((72, 44, 96, 84), start=-50, end=50, fill=(255, 255, 255), width=7)
    d.arc((80, 32, 112, 96), start=-50, end=50, fill=(255, 255, 255), width=7)
    return img.resize((64, 64), Image.Resampling.LANCZOS)


def render_capsule_slider(
    width: int,
    height: int,
    pct: int,
    muted: bool,
    bg_hex: str = BG,
) -> Image.Image:
    """Render an anti-aliased macOS Control Center style capsule volume slider."""
    ss = 3  # 3x supersampling for silky anti-aliased curves
    w, h = width * ss, height * ss
    img = Image.new("RGBA", (w, h), bg_hex)
    d = ImageDraw.Draw(img)

    radius = h // 2
    d.rounded_rectangle((0, 0, w - 1, h - 1), radius=radius, fill=TRACK_BG)

    eff_pct = 0 if muted else max(0, min(100, pct))
    # Fill width ranges from h (minimum circle at left) to w (100%)
    fill_w = h + int((w - h) * (eff_pct / 100.0))
    fill_color = ACCENT_MUTED if (muted or eff_pct == 0) else ACCENT

    if eff_pct > 0:
        d.rounded_rectangle((0, 0, fill_w - 1, h - 1), radius=radius, fill=fill_color)

    # Subtle glossy circular thumb at the right end of fill
    pad = max(2 * ss, int(h * 0.11))
    knob_d = h - 2 * pad
    knob_x1 = fill_w - pad
    knob_x0 = knob_x1 - knob_d
    if knob_x0 < pad:
        knob_x0 = pad
        knob_x1 = pad + knob_d
    # Soft dark halo behind thumb
    d.ellipse(
        (knob_x0 - ss, pad - ss, knob_x1 + ss, pad + knob_d + ss),
        fill=(0, 0, 0, 55),
    )
    d.ellipse((knob_x0, pad, knob_x1, pad + knob_d), fill="#FFFFFF")

    # Crisp speaker glyph on left end (dark when knob sits over it, white on blue fill)
    cx = int(h * 0.50)
    cy = h // 2
    s = h * 0.175
    on_knob = knob_x0 < int(h * 0.72)
    icon_color = "#1E1E22" if on_knob else "#FFFFFF"
    body = [
        (cx - s * 1.15, cy - s * 0.52),
        (cx - s * 0.50, cy - s * 0.52),
        (cx + s * 0.15, cy - s * 1.08),
        (cx + s * 0.15, cy + s * 1.08),
        (cx - s * 0.50, cy + s * 0.52),
        (cx - s * 1.15, cy + s * 0.52),
    ]
    d.polygon(body, fill=icon_color)
    if muted or eff_pct == 0:
        x0, y0 = cx + s * 0.42, cy - s * 0.48
        x1, y1 = cx + s * 1.15, cy + s * 0.48
        d.line((x0, y0, x1, y1), fill="#EF4444", width=max(2, int(ss * 1.15)))
        d.line((x0, y1, x1, y0), fill="#EF4444", width=max(2, int(ss * 1.15)))
    else:
        lw = max(2, int(ss * 1.0))
        d.arc(
            (cx + s * 0.12, cy - s * 0.68, cx + s * 0.88, cy + s * 0.68),
            start=-50,
            end=50,
            fill=icon_color,
            width=lw,
        )
        if eff_pct >= 45:
            d.arc(
                (cx + s * 0.35, cy - s * 1.05, cx + s * 1.38, cy + s * 1.05),
                start=-50,
                end=50,
                fill=icon_color,
                width=lw,
            )

    return img.resize((width, height), Image.Resampling.LANCZOS)


def render_pill_bg(width: int, height: int, fill_hex: str, bg_hex: str = BG) -> Image.Image:
    ss = 3
    w, h = width * ss, height * ss
    img = Image.new("RGBA", (w, h), bg_hex)
    d = ImageDraw.Draw(img)
    d.rounded_rectangle((0, 0, w - 1, h - 1), radius=int(h * 0.34), fill=fill_hex)
    return img.resize((width, height), Image.Resampling.LANCZOS)


def render_dot(size: int, color_hex: str, bg_hex: str = BG) -> Image.Image:
    ss = 3
    s = size * ss
    img = Image.new("RGBA", (s, s), bg_hex)
    d = ImageDraw.Draw(img)
    pad = ss
    d.ellipse((pad, pad, s - pad - 1, s - pad - 1), fill=color_hex)
    return img.resize((size, size), Image.Resampling.LANCZOS)


class _FlyoutTrayIcon(pystray.Icon):
    """pystray Icon where both left-click and right-click toggle the dark flyout panel."""

    def __init__(self, *args, on_click=None, **kwargs):
        super().__init__(*args, **kwargs)
        self._on_click = on_click

    def _on_notify(self, wparam, lparam):
        if lparam in (WM_LBUTTONUP, WM_RBUTTONUP):
            if self._on_click:
                pt = wintypes.POINT()
                ctypes.windll.user32.GetCursorPos(ctypes.byref(pt))
                self._on_click(pt.x, pt.y)


class Sound2MaxFlyout:
    """Compact dark floating control card anchored near the tray icon."""

    def __init__(self, bridge: Sound2MaxBridge, autostart_getter, autostart_setter):
        self.bridge = bridge
        self._get_autostart = autostart_getter
        self._set_autostart = autostart_setter

        self._ui_queue: queue.SimpleQueue[tuple] = queue.SimpleQueue()
        self._hidden_at = 0.0
        self._visible = False
        self._muted = bridge.volume_pct == 0
        self._vol_pct = bridge.volume_pct
        self._last_nonzero_pct = max(20, bridge.volume_pct) if bridge.volume_pct > 0 else 75
        self._last_send_t = 0.0
        self._pending_vol_timer: str | None = None
        self._dragging = False
        self._drag_moved = False
        self._press_x = 0

        enable_dpi_awareness()
        self.root = tk.Tk()
        self.root.withdraw()
        self.root.overrideredirect(True)
        self.root.configure(bg=BG)
        self.root.attributes("-topmost", True)
        self.root.attributes("-alpha", 0.97)
        self.root.update_idletasks()

        self._hwnd = self.root.winfo_id()
        # On Windows, Tk's overrideredirect top-level HWND is GetParent(winfo_id()) or winfo_id()
        parent_hwnd = ctypes.windll.user32.GetParent(self._hwnd)
        if parent_hwnd:
            self._hwnd = parent_hwnd
        self._scale = _get_dpi_scale(self._hwnd)
        _apply_win11_rounded_dark(self._hwnd)

        self._s = lambda px: max(1, int(round(px * self._scale)))
        self._card_w = self._s(292)
        self._card_h = self._s(138)
        self._slider_w = self._s(222)
        self._slider_h = self._s(28)

        self._slider_photo: ImageTk.PhotoImage | None = None
        self._dot_photo: ImageTk.PhotoImage | None = None

        self._build_ui()

        self.root.bind("<FocusOut>", self._on_focus_out)
        self.root.bind("<Escape>", lambda e: self.hide())
        self.root.bind("<MouseWheel>", self._on_wheel)

        self.tray: _FlyoutTrayIcon | None = None

    def _build_ui(self) -> None:
        s = self._s
        outer = tk.Frame(
            self.root,
            bg=BG,
            highlightbackground=BORDER,
            highlightthickness=1,
            padx=s(14),
            pady=s(12),
        )
        outer.pack(fill="both", expand=True)

        # Row 1: Status dot + speaker name + live status pill
        top = tk.Frame(outer, bg=BG)
        top.pack(fill="x", pady=(0, s(12)))

        self._dot_label = tk.Label(top, bg=BG, bd=0)
        self._dot_label.pack(side="left", padx=(0, s(7)))

        self._title_label = tk.Label(
            top,
            text="Xiaomi Sound 2 Max",
            bg=BG,
            fg=TEXT_PRIMARY,
            font=("Microsoft YaHei UI", 10, "bold"),
        )
        self._title_label.pack(side="left")

        self._status_label = tk.Label(
            top,
            text="待机中",
            bg=BG,
            fg=TEXT_SECONDARY,
            font=("Microsoft YaHei UI", 9),
        )
        self._status_label.pack(side="right")

        # Row 2: Capsule volume slider + percentage
        mid = tk.Frame(outer, bg=BG)
        mid.pack(fill="x", pady=(0, s(12)))

        self._slider_canvas = tk.Canvas(
            mid,
            width=self._slider_w,
            height=self._slider_h,
            bg=BG,
            highlightthickness=0,
            bd=0,
            cursor="hand2",
        )
        self._slider_canvas.pack(side="left")
        self._slider_img_id = self._slider_canvas.create_image(0, 0, anchor="nw")
        self._slider_canvas.bind("<ButtonPress-1>", self._on_slider_press)
        self._slider_canvas.bind("<B1-Motion>", self._on_slider_drag)
        self._slider_canvas.bind("<ButtonRelease-1>", self._on_slider_release)

        self._pct_label = tk.Label(
            mid,
            text=f"{self._vol_pct}%",
            bg=BG,
            fg=TEXT_PRIMARY,
            width=4,
            anchor="e",
            font=("Segoe UI", 10, "bold"),
        )
        self._pct_label.pack(side="right")

        # Row 3: Minimal action pills + subtle exit button
        bot = tk.Frame(outer, bg=BG)
        bot.pack(fill="x")

        self._btn_chime = self._make_pill(bot, "测试音", self._on_chime, width_px=56)
        self._btn_chime.pack(side="left", padx=(0, s(6)))

        self._btn_disc = self._make_pill(bot, "断开", self._on_disconnect, width_px=48)
        self._btn_disc.pack(side="left", padx=(0, s(6)))

        self._btn_auto = self._make_pill(bot, "自启", self._on_toggle_autostart, width_px=58)
        self._btn_auto.pack(side="left")

        self._btn_quit = self._make_pill(bot, "退出", self._on_quit, width_px=48, danger=True)
        self._btn_quit.pack(side="right")

        self._refresh_slider()
        self._refresh_status(self.bridge.state)
        self._refresh_autostart_btn()

    def _make_pill(self, parent, text: str, command, width_px: int = 56, danger: bool = False) -> tk.Canvas:
        w, h = self._s(width_px), self._s(26)
        cv = tk.Canvas(parent, width=w, height=h, bg=BG, highlightthickness=0, bd=0, cursor="hand2")
        cv._photos = {  # type: ignore[attr-defined]
            "normal": ImageTk.PhotoImage(render_pill_bg(w, h, BTN_BG, BG)),
            "hover": ImageTk.PhotoImage(render_pill_bg(w, h, DANGER_HOVER if danger else BTN_HOVER, BG)),
            "active": ImageTk.PhotoImage(render_pill_bg(w, h, BTN_ACTIVE_BG, BG)),
            "active_hover": ImageTk.PhotoImage(render_pill_bg(w, h, "#224B75", BG)),
        }
        cv._danger = danger  # type: ignore[attr-defined]
        cv._active = False  # type: ignore[attr-defined]
        cv._hovered = False  # type: ignore[attr-defined]
        cv._bg_id = cv.create_image(0, 0, anchor="nw", image=cv._photos["normal"])  # type: ignore[attr-defined]
        cv._txt_id = cv.create_text(  # type: ignore[attr-defined]
            w // 2,
            h // 2,
            text=text,
            fill=TEXT_SECONDARY if danger else TEXT_PRIMARY,
            font=("Microsoft YaHei UI", 8),
        )

        def redraw():
            if cv._danger:  # type: ignore[attr-defined]
                key = "hover" if cv._hovered else "normal"  # type: ignore[attr-defined]
                fg = DANGER_FG if cv._hovered else TEXT_SECONDARY  # type: ignore[attr-defined]
            elif cv._active:  # type: ignore[attr-defined]
                key = "active_hover" if cv._hovered else "active"  # type: ignore[attr-defined]
                fg = BTN_ACTIVE_FG
            else:
                key = "hover" if cv._hovered else "normal"  # type: ignore[attr-defined]
                fg = TEXT_PRIMARY
            cv.itemconfigure(cv._bg_id, image=cv._photos[key])  # type: ignore[attr-defined]
            cv.itemconfigure(cv._txt_id, fill=fg)  # type: ignore[attr-defined]

        cv._redraw = redraw  # type: ignore[attr-defined]

        def on_enter(_):
            cv._hovered = True  # type: ignore[attr-defined]
            redraw()

        def on_leave(_):
            cv._hovered = False  # type: ignore[attr-defined]
            redraw()

        cv.bind("<Enter>", on_enter)
        cv.bind("<Leave>", on_leave)
        cv.bind("<ButtonRelease-1>", lambda _: command())
        return cv

    def _refresh_autostart_btn(self) -> None:
        enabled = self._get_autostart()
        self._btn_auto._active = enabled  # type: ignore[attr-defined]
        self._btn_auto.itemconfigure(  # type: ignore[attr-defined]
            self._btn_auto._txt_id,  # type: ignore[attr-defined]
            text="✓ 自启" if enabled else "自启",
        )
        self._btn_auto._redraw()  # type: ignore[attr-defined]

    def _refresh_status(self, state: str) -> None:
        col = STATE_COLORS.get(state, "#64748B")
        self._dot_photo = ImageTk.PhotoImage(render_dot(self._s(9), col, BG))
        self._dot_label.configure(image=self._dot_photo)
        label = STATE_LABELS.get(state, state)
        self._status_label.configure(text=label, fg=col if state == "streaming" else TEXT_SECONDARY)

    def _refresh_slider(self) -> None:
        img = render_capsule_slider(self._slider_w, self._slider_h, self._vol_pct, self._muted, BG)
        self._slider_photo = ImageTk.PhotoImage(img)
        self._slider_canvas.itemconfigure(self._slider_img_id, image=self._slider_photo)
        self._pct_label.configure(
            text="静音" if (self._muted or self._vol_pct == 0) else f"{self._vol_pct}%",
            fg=TEXT_SECONDARY if (self._muted or self._vol_pct == 0) else TEXT_PRIMARY,
        )

    def _x_to_pct(self, x: int) -> int:
        # Map center of knob cleanly across [h/2 .. w - h/2]
        half = self._slider_h / 2.0
        usable = max(1.0, self._slider_w - self._slider_h)
        ratio = (x - half) / usable
        return int(round(max(0.0, min(1.0, ratio)) * 100))

    def _apply_volume(self, pct: int, muted: bool, immediate: bool = False) -> None:
        self._vol_pct = max(0, min(100, pct))
        self._muted = muted or (self._vol_pct == 0)
        if not self._muted and self._vol_pct > 0:
            self._last_nonzero_pct = self._vol_pct
        self._refresh_slider()

        eff_pct = 0 if self._muted else self._vol_pct
        now = time.monotonic()
        if immediate or (now - self._last_send_t >= 0.07):
            self._last_send_t = now
            if self._pending_vol_timer is not None:
                self.root.after_cancel(self._pending_vol_timer)
                self._pending_vol_timer = None
            threading.Thread(
                target=self.bridge.set_volume_pct,
                args=(eff_pct, immediate),
                daemon=True,
            ).start()
        elif self._pending_vol_timer is None:
            self._pending_vol_timer = self.root.after(
                80, lambda: self._flush_volume(eff_pct)
            )

    def _flush_volume(self, eff_pct: int) -> None:
        self._pending_vol_timer = None
        self._last_send_t = time.monotonic()
        threading.Thread(
            target=self.bridge.set_volume_pct,
            args=(eff_pct, True),
            daemon=True,
        ).start()

    def _on_slider_press(self, event) -> None:
        self._dragging = True
        self._drag_moved = False
        self._press_x = event.x
        # Clicking left speaker icon area toggles mute unless user drags
        if event.x > self._slider_h:
            self._apply_volume(self._x_to_pct(event.x), muted=False, immediate=False)

    def _on_slider_drag(self, event) -> None:
        if not self._dragging:
            return
        if abs(event.x - self._press_x) >= 4:
            self._drag_moved = True
        if self._drag_moved or event.x > self._slider_h:
            self._apply_volume(self._x_to_pct(event.x), muted=False, immediate=False)

    def _on_slider_release(self, event) -> None:
        if not self._dragging:
            return
        self._dragging = False
        if not self._drag_moved and self._press_x <= self._slider_h:
            # Toggle mute/unmute
            if self._muted or self._vol_pct == 0:
                self._apply_volume(self._last_nonzero_pct, muted=False, immediate=True)
            else:
                self._apply_volume(self._vol_pct, muted=True, immediate=True)
        else:
            self._apply_volume(self._x_to_pct(event.x), muted=False, immediate=True)

    def _on_wheel(self, event) -> None:
        step = 4 if event.delta > 0 else -4
        base = 0 if self._muted else self._vol_pct
        new_pct = max(0, min(100, base + step))
        self._apply_volume(new_pct, muted=(new_pct == 0), immediate=True)

    def _on_chime(self) -> None:
        self.bridge.trigger_test_chime()

    def _on_disconnect(self) -> None:
        self.bridge.disconnect_now()

    def _on_toggle_autostart(self) -> None:
        try:
            self._set_autostart(not self._get_autostart())
        except Exception as exc:
            log.error("Autostart toggle failed: %s", exc)
        self._refresh_autostart_btn()

    def _on_quit(self) -> None:
        self.hide()
        if self.tray is not None:
            try:
                self.tray.stop()
            except Exception:
                pass
        threading.Thread(target=self.bridge.stop, daemon=True).start()
        self.root.after(150, self.root.quit)

    def _on_focus_out(self, _event) -> None:
        # Delay slightly so internal widget clicks don't spuriously hide
        self.root.after(30, self._check_hide_on_blur)

    def _check_hide_on_blur(self) -> None:
        if not self._visible:
            return
        try:
            if self.root.focus_get() is None:
                self.hide()
        except Exception:
            self.hide()

    def show_at(self, cursor_x: int, cursor_y: int) -> None:
        self.root.update_idletasks()
        w = max(self._card_w, self.root.winfo_reqwidth())
        h = max(self._card_h, self.root.winfo_reqheight())
        wl, wt, wr, wb = _get_work_area_for_point(cursor_x, cursor_y)
        margin = self._s(10)

        x = cursor_x - w // 2
        x = max(wl + margin, min(wr - w - margin, x))

        mid_y = (wt + wb) // 2
        if cursor_y < mid_y:
            # Top bar (e.g. MyDockFinder) -> open cleanly below cursor
            y = max(wt + margin, cursor_y + self._s(12))
        else:
            # Bottom taskbar -> open cleanly above cursor
            y = min(wb - h - margin, cursor_y - h - self._s(12))

        self.root.geometry(f"{w}x{h}+{x}+{y}")
        self._refresh_autostart_btn()
        self._refresh_status(self.bridge.state)
        self._refresh_slider()
        self.root.deiconify()
        self.root.lift()
        try:
            ctypes.windll.user32.SetForegroundWindow(self._hwnd)
        except Exception:
            pass
        self.root.focus_force()
        self._visible = True

    def hide(self) -> None:
        if self._visible:
            self._visible = False
            self._hidden_at = time.monotonic()
            self.root.withdraw()

    def toggle_at(self, x: int, y: int) -> None:
        if self._visible:
            self.hide()
        elif time.monotonic() - self._hidden_at < 0.25:
            # User clicked tray icon to dismiss it
            return
        else:
            self.show_at(x, y)

    def _poll_events(self) -> None:
        while True:
            try:
                ev = self._ui_queue.get_nowait()
            except queue.Empty:
                break
            kind = ev[0]
            if kind == "toggle":
                self.toggle_at(ev[1], ev[2])
            elif kind == "status":
                state, text = ev[1], ev[2]
                self._refresh_status(state)
                if self.tray is not None:
                    self.tray.icon = make_tray_icon(state)
                    self.tray.title = f"Sound 2 Max · {STATE_LABELS.get(state, state)}"[:127]
        self.root.after(40, self._poll_events)

    def run(self) -> None:
        def on_status(state: str, text: str) -> None:
            self._ui_queue.put(("status", state, text))

        self.bridge.on_status = on_status

        self.tray = _FlyoutTrayIcon(
            "sound2max",
            make_tray_icon("standby"),
            "Xiaomi Sound 2 Max",
            on_click=lambda x, y: self._ui_queue.put(("toggle", x, y)),
        )
        self.tray.run_detached()

        def _start_bridge():
            try:
                self.bridge.start()
            except Exception as exc:
                log.exception("Bridge failed to start")
                on_status("error", f"启动失败: {exc}")

        threading.Thread(target=_start_bridge, daemon=True).start()
        self.root.after(40, self._poll_events)
        try:
            self.root.mainloop()
        finally:
            if self.tray is not None:
                try:
                    self.tray.stop()
                except Exception:
                    pass
            self.bridge.stop()
