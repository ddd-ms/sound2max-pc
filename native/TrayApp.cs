using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Shapes;
using System.Windows.Threading;
using Microsoft.Win32;
using WF = System.Windows.Forms;
using SD = System.Drawing;
using SD2D = System.Drawing.Drawing2D;

namespace Sound2Max
{
    internal static class Win32Ui
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct AccentPolicy
        {
            public int AccentState;
            public int AccentFlags;
            public uint GradientColor;
            public int AnimationId;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct WindowCompositionAttributeData
        {
            public int Attribute;
            public IntPtr Data;
            public int SizeOfData;
        }

        [DllImport("user32.dll")]
        public static extern bool SetProcessDpiAwarenessContext(IntPtr value);

        [DllImport("shcore.dll")]
        public static extern int SetProcessDpiAwareness(int value);

        [DllImport("user32.dll")]
        public static extern bool SetForegroundWindow(IntPtr hwnd);

        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

        [DllImport("user32.dll")]
        private static extern int SetWindowCompositionAttribute(IntPtr hwnd, ref WindowCompositionAttributeData data);

        [DllImport("user32.dll")]
        public static extern bool DestroyIcon(IntPtr hIcon);

        public static void EnableDpiAwareness()
        {
            try { SetProcessDpiAwarenessContext(new IntPtr(-4)); }
            catch
            {
                try { SetProcessDpiAwareness(2); } catch { }
            }
        }

        public static bool IsWindowsLightTheme()
        {
            try
            {
                using (var key = Registry.CurrentUser.OpenSubKey(
                    @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", false))
                {
                    if (key != null)
                    {
                        object sysVal = key.GetValue("SystemUsesLightTheme");
                        if (sysVal != null) return Convert.ToInt32(sysVal) != 0;
                        object appVal = key.GetValue("AppsUseLightTheme");
                        if (appVal != null) return Convert.ToInt32(appVal) != 0;
                    }
                }
            }
            catch { }
            return false;
        }

        public static Color GetWindowsAccentColor()
        {
            try
            {
                using (var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\DWM", false))
                {
                    if (key != null)
                    {
                        object val = key.GetValue("AccentColor");
                        if (val != null)
                        {
                            uint abgr = unchecked((uint)Convert.ToInt32(val));
                            byte r = (byte)(abgr & 0xFF);
                            byte g = (byte)((abgr >> 8) & 0xFF);
                            byte b = (byte)((abgr >> 16) & 0xFF);
                            return Color.FromRgb(r, g, b);
                        }
                    }
                }
            }
            catch { }

            try
            {
                Color c = SystemParameters.WindowGlassColor;
                if (c.A > 0) return Color.FromRgb(c.R, c.G, c.B);
            }
            catch { }

            return Color.FromRgb(0, 120, 212);
        }

        public static bool IsLightColor(Color c)
        {
            double luma = 0.299 * c.R + 0.587 * c.G + 0.114 * c.B;
            return luma > 175.0;
        }

        /// <summary>
        /// Apply luminous frosted Acrylic glass matching Windows 10/11 Light or Dark mode.
        /// </summary>
        public static void ApplyWpfAcrylic(IntPtr hwnd, bool isLight)
        {
            try
            {
                int dark = isLight ? 0 : 1;
                DwmSetWindowAttribute(hwnd, 20, ref dark, sizeof(int));
                int roundPref = 2; // DWMWCP_ROUND (8px native rounded corners + shadow)
                DwmSetWindowAttribute(hwnd, 33, ref roundPref, sizeof(int));

                // Luminous translucent Acrylic tint (AABBGGRR):
                //   Light mode: ~30% bright frosted white (0x4CF6F4F4)
                //   Dark mode:  ~7% ultra-clear dark frosted tint (0x121E1A1A) so blur is vividly visible
                uint abgrTint = isLight ? 0x4CF6F4F4U : 0x121E1A1AU;
                var accent = new AccentPolicy
                {
                    AccentState = 4, // ACCENT_ENABLE_ACRYLICBLURBEHIND
                    AccentFlags = 2,
                    GradientColor = abgrTint,
                    AnimationId = 0
                };
                int size = Marshal.SizeOf(accent);
                IntPtr ptr = Marshal.AllocHGlobal(size);
                try
                {
                    Marshal.StructureToPtr(accent, ptr, false);
                    var data = new WindowCompositionAttributeData
                    {
                        Attribute = 19, // WCA_ACCENT_POLICY
                        Data = ptr,
                        SizeOfData = size
                    };
                    SetWindowCompositionAttribute(hwnd, ref data);
                }
                finally
                {
                    Marshal.FreeHGlobal(ptr);
                }
            }
            catch { }
        }

        private static SD2D.GraphicsPath RoundedRect(SD.RectangleF r, float radius)
        {
            float d = Math.Min(radius * 2f, Math.Min(r.Width, r.Height));
            var path = new SD2D.GraphicsPath();
            path.AddArc(r.X, r.Y, d, d, 180, 90);
            path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            path.CloseFigure();
            return path;
        }

        public static SD.Icon CreateSpeakerTrayIcon(string state)
        {
            SD.Color bg;
            SD.Color fg = SD.Color.White;
            if (state == "streaming") bg = SD.Color.FromArgb(34, 197, 94);
            else if (state == "connecting") bg = SD.Color.FromArgb(245, 158, 11);
            else if (state == "error") bg = SD.Color.FromArgb(239, 68, 68);
            else
            {
                Color acc = GetWindowsAccentColor();
                bg = SD.Color.FromArgb(acc.R, acc.G, acc.B);
                if (IsLightColor(acc)) fg = SD.Color.FromArgb(26, 26, 30);
            }

            using (var bmp = new SD.Bitmap(64, 64))
            using (var g = SD.Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SD2D.SmoothingMode.AntiAlias;
                g.Clear(SD.Color.Transparent);
                using (var path = RoundedRect(new SD.RectangleF(4, 4, 56, 56), 15))
                using (var br = new SD.SolidBrush(bg))
                    g.FillPath(br, path);

                SD.PointF[] body = {
                    new SD.PointF(16, 25), new SD.PointF(26, 25),
                    new SD.PointF(37, 16), new SD.PointF(37, 48),
                    new SD.PointF(26, 39), new SD.PointF(16, 39)
                };
                using (var fgBr = new SD.SolidBrush(fg))
                    g.FillPolygon(fgBr, body);

                using (var pen = new SD.Pen(fg, 3.6f)
                    { StartCap = SD2D.LineCap.Round, EndCap = SD2D.LineCap.Round })
                {
                    g.DrawArc(pen, 35, 22, 13, 20, -48, 96);
                    g.DrawArc(pen, 39, 15, 18, 34, -48, 96);
                }

                IntPtr hIcon = bmp.GetHicon();
                try
                {
                    using (var tmp = SD.Icon.FromHandle(hIcon))
                        return (SD.Icon)tmp.Clone();
                }
                finally
                {
                    DestroyIcon(hIcon);
                }
            }
        }
    }

    internal sealed class AcrylicFlyoutWindow : Window
    {
        private const double CardWidth = 308.0;
        private const double SliderHeight = 26.0;

        private static readonly Brush BrIconDark = new SolidColorBrush(Color.FromArgb(255, 26, 26, 30));
        private static readonly Brush BrRedX = new SolidColorBrush(Color.FromArgb(255, 239, 68, 68));
        private static readonly FontFamily UiFont = new FontFamily("Microsoft YaHei UI");
        private static readonly FontFamily NumFont = new FontFamily("Segoe UI");

        private bool _isLight;
        private Color _accentColor;
        private Brush _brAccent;
        private Brush _brBtnActive;
        private Brush _brBtnActiveHover;
        private Brush _brOnAccentFg;
        private Brush _brText;
        private Brush _brTextDim;
        private Brush _brTextMuted;
        private Brush _brTrack;
        private Brush _brMuted;
        private Brush _brSegBg;
        private Brush _brStatusPill;
        private Brush _brDivider;
        private Brush _brBtn;
        private Brush _brBtnHover;
        private Brush _brBtnRim;
        private Brush _brDangerHover;
        private Brush _brDangerFg;
        private Brush _brBorder;
        private Brush _brGlassSheen;
        private bool _themeHooked;

        private readonly Sound2MaxBridge _bridge;
        private readonly WF.NotifyIcon _tray;
        private readonly DispatcherTimer _volDebounce;
        private readonly DispatcherTimer _telemetryTimer;

        private int _volPct;
        private bool _muted;
        private int _lastNonZeroPct = 75;
        private string _state = "standby";
        private bool _autostart;
        private bool _allowExit;

        private bool _dragging;
        private bool _dragMoved;
        private double _pressX;
        private long _hiddenTick;
        private long _lastSendTick;
        private int _pendingVolPct = -1;

        // Smooth VU meter ballistics (updated at 20fps only while card is visible)
        private double _vuL;
        private double _vuR;
        private double _holdL;
        private double _holdR;
        private int _holdTicksL;
        private int _holdTicksR;
        private long _lastDbTextTick;
        private double _dbAccumMax;

        private Border _rootBorder;
        private Border _statusPill;
        private Ellipse _statusDot;
        private TextBlock _titleText;
        private TextBlock _statusText;
        private Grid _sliderHost;
        private Border _sliderTrack;
        private Border _sliderFill;
        private Border _sliderKnob;
        private System.Windows.Shapes.Path _spkBody;
        private System.Windows.Shapes.Path _spkWave1;
        private System.Windows.Shapes.Path _spkWave2;
        private System.Windows.Shapes.Path _spkMuteX;
        private TextBlock _pctText;

        // Live telemetry panel
        private Border _teleCard;
        private Border _teleInnerDiv;
        private TextBlock _vuLblL;
        private TextBlock _vuLblR;
        private Grid _vuHostL;
        private Grid _vuHostR;
        private Border _vuTrackL;
        private Border _vuTrackR;
        private Border _vuBarL;
        private Border _vuBarR;
        private Border _vuFillL;
        private Border _vuFillR;
        private Border _vuPeakL;
        private Border _vuPeakR;
        private TextBlock _vuDbText;
        private TextBlock _vuIpText;
        private readonly List<TextBlock> _teleCaptions = new List<TextBlock>();
        private TextBlock _valRtt;
        private TextBlock _valJitter;
        private TextBlock _valRate;
        private TextBlock _valRetrans;
        private Brush _brVuFill;
        private Brush _brWarn;
        private Brush _brAlert;
        private Brush _brGood;

        private TextBlock _bitrateCaption;
        private TextBlock _bitrateSpec;
        private Border _segContainer;
        private readonly List<Border> _segBtns = new List<Border>();
        private readonly List<TextBlock> _segLabels = new List<TextBlock>();
        private readonly List<bool> _segHovered = new List<bool>();

        private static readonly int[] LatencyPresetsMs = { 150, 250, 500 };
        private static readonly string[] LatencyPresetLabels = { "150ms", "250ms", "500ms" };
        private static readonly string[] LatencyPresetHints =
        {
            "极速低延迟（看视频推荐，配合 16-bit 无损最跟手）",
            "平衡低延迟（日常视频/音乐兼顾）",
            "稳态抗抖动（弱网/纯听歌最稳）"
        };
        private static readonly string[] LatencyPresetSummaries = { "极速模式", "低延迟模式", "稳态模式" };
        private TextBlock _latCaption;
        private TextBlock _latSpec;
        private Border _latSegContainer;
        private readonly List<Border> _latSegBtns = new List<Border>();
        private readonly List<TextBlock> _latSegLabels = new List<TextBlock>();
        private readonly List<bool> _latSegHovered = new List<bool>();
        private Border _divider;

        private Border _btnChime;
        private Border _btnDisc;
        private Border _btnAuto;
        private Border _btnQuit;
        private bool _hoverChime;
        private bool _hoverDisc;
        private bool _hoverAuto;
        private bool _hoverQuit;

        public AcrylicFlyoutWindow(Sound2MaxBridge bridge, bool enableTray)
        {
            _bridge = bridge;
            _volPct = bridge.VolumePct;
            _muted = (_volPct == 0);
            if (_volPct > 0) _lastNonZeroPct = _volPct;
            _autostart = AppConfig.IsAutostartEnabled();

            WindowStyle = WindowStyle.None;
            AllowsTransparency = true;
            Background = Brushes.Transparent;
            Topmost = true;
            ShowInTaskbar = false;
            ResizeMode = ResizeMode.NoResize;
            Width = CardWidth;
            SizeToContent = SizeToContent.Height;
            TextOptions.SetTextFormattingMode(this, TextFormattingMode.Display);

            RefreshThemeBrushes();
            BuildUi();
            ApplyThemeToControls();

            try
            {
                SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;
                _themeHooked = true;
            }
            catch { }

            SourceInitialized += OnSourceInitialized;
            Deactivated += OnWindowDeactivated;
            PreviewKeyDown += OnPreviewKeyDown;
            PreviewMouseWheel += OnPreviewMouseWheel;
            Closing += (s, e) => { if (!_allowExit) { e.Cancel = true; HideFlyout(); } };

            _volDebounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(75) };
            _volDebounce.Tick += OnVolDebounceTick;

            _telemetryTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(50) };
            _telemetryTimer.Tick += OnTelemetryTick;

            if (enableTray)
            {
                _tray = new WF.NotifyIcon();
                _tray.Icon = Win32Ui.CreateSpeakerTrayIcon("standby");
                _tray.Text = "Xiaomi Sound 2 Max · 待机中";
                _tray.Visible = true;
                _tray.MouseUp += OnTrayMouseUp;

                _bridge.OnStatus = OnBridgeStatus;
                ThreadPool.QueueUserWorkItem(_ =>
                {
                    try { _bridge.Start(); }
                    catch (Exception ex) { OnBridgeStatus("error", "启动失败: " + ex.Message); }
                });
            }
        }

        private void RefreshThemeBrushes()
        {
            _isLight = Win32Ui.IsWindowsLightTheme();
            _accentColor = Win32Ui.GetWindowsAccentColor();

            _brAccent = new SolidColorBrush(Color.FromArgb(245, _accentColor.R, _accentColor.G, _accentColor.B));
            _brBtnActive = new SolidColorBrush(Color.FromArgb(_isLight ? (byte)220 : (byte)195, _accentColor.R, _accentColor.G, _accentColor.B));
            _brBtnActiveHover = new SolidColorBrush(Color.FromArgb(245, _accentColor.R, _accentColor.G, _accentColor.B));
            _brOnAccentFg = Win32Ui.IsLightColor(_accentColor) ? BrIconDark : Brushes.White;

            var vuGrad = new LinearGradientBrush { StartPoint = new Point(0, 0.5), EndPoint = new Point(1, 0.5) };
            vuGrad.GradientStops.Add(new GradientStop(_accentColor, 0.0));
            vuGrad.GradientStops.Add(new GradientStop(_accentColor, 0.72));
            vuGrad.GradientStops.Add(new GradientStop(Color.FromRgb(245, 158, 11), 0.90));
            vuGrad.GradientStops.Add(new GradientStop(Color.FromRgb(239, 68, 68), 1.0));
            _brVuFill = vuGrad;

            _brGood = new SolidColorBrush(_isLight ? Color.FromRgb(22, 163, 74) : Color.FromRgb(74, 222, 128));
            _brWarn = new SolidColorBrush(_isLight ? Color.FromRgb(217, 119, 6) : Color.FromRgb(251, 191, 36));
            _brAlert = new SolidColorBrush(_isLight ? Color.FromRgb(220, 38, 38) : Color.FromRgb(248, 113, 113));

            if (_isLight)
            {
                _brText = new SolidColorBrush(Color.FromArgb(255, 24, 24, 28));
                _brTextDim = new SolidColorBrush(Color.FromArgb(215, 76, 82, 92));
                _brTextMuted = new SolidColorBrush(Color.FromArgb(165, 80, 86, 98));
                _brTrack = new SolidColorBrush(Color.FromArgb(34, 0, 0, 0));
                _brMuted = new SolidColorBrush(Color.FromArgb(120, 120, 126, 136));
                _brSegBg = new SolidColorBrush(Color.FromArgb(18, 0, 0, 0));
                _brStatusPill = new SolidColorBrush(Color.FromArgb(16, 0, 0, 0));
                _brDivider = new SolidColorBrush(Color.FromArgb(22, 0, 0, 0));
                _brBtn = new SolidColorBrush(Color.FromArgb(18, 0, 0, 0));
                _brBtnHover = new SolidColorBrush(Color.FromArgb(36, 0, 0, 0));
                _brBtnRim = new SolidColorBrush(Color.FromArgb(22, 0, 0, 0));
                _brDangerHover = new SolidColorBrush(Color.FromArgb(44, 220, 38, 38));
                _brDangerFg = new SolidColorBrush(Color.FromArgb(255, 200, 32, 32));
                _brBorder = new SolidColorBrush(Color.FromArgb(42, 0, 0, 0));
                _brGlassSheen = new LinearGradientBrush(
                    Color.FromArgb(72, 255, 255, 255),
                    Color.FromArgb(24, 255, 255, 255),
                    90.0);
            }
            else
            {
                _brText = new SolidColorBrush(Color.FromArgb(255, 248, 250, 252));
                _brTextDim = new SolidColorBrush(Color.FromArgb(215, 206, 214, 224));
                _brTextMuted = new SolidColorBrush(Color.FromArgb(155, 195, 204, 218));
                _brTrack = new SolidColorBrush(Color.FromArgb(48, 255, 255, 255));
                _brMuted = new SolidColorBrush(Color.FromArgb(145, 140, 142, 154));
                _brSegBg = new SolidColorBrush(Color.FromArgb(24, 255, 255, 255));
                _brStatusPill = new SolidColorBrush(Color.FromArgb(22, 255, 255, 255));
                _brDivider = new SolidColorBrush(Color.FromArgb(24, 255, 255, 255));
                _brBtn = new SolidColorBrush(Color.FromArgb(28, 255, 255, 255));
                _brBtnHover = new SolidColorBrush(Color.FromArgb(56, 255, 255, 255));
                _brBtnRim = new SolidColorBrush(Color.FromArgb(26, 255, 255, 255));
                _brDangerHover = new SolidColorBrush(Color.FromArgb(165, 225, 48, 62));
                _brDangerFg = new SolidColorBrush(Color.FromArgb(255, 255, 215, 218));
                _brBorder = new SolidColorBrush(Color.FromArgb(74, 255, 255, 255));
                _brGlassSheen = new LinearGradientBrush(
                    Color.FromArgb(24, 255, 255, 255),
                    Color.FromArgb(4, 255, 255, 255),
                    90.0);
            }
        }

        private void ApplyThemeToControls()
        {
            if (_rootBorder == null) return;
            _rootBorder.BorderBrush = _brBorder;
            _rootBorder.Background = _brGlassSheen;
            _titleText.Foreground = _brText;
            _sliderTrack.Background = _brTrack;
            _statusPill.Background = _brStatusPill;
            _bitrateCaption.Foreground = _brTextMuted;
            _bitrateSpec.Foreground = _brTextMuted;
            _latCaption.Foreground = _brTextMuted;
            _latSpec.Foreground = _brTextMuted;
            _divider.Background = _brDivider;

            Brush stBr = StateBrush(_state);
            _statusDot.Fill = stBr;
            _statusText.Text = StateLabel(_state);
            _statusText.Foreground = (_state == "streaming") ? stBr : _brTextDim;

            _segContainer.Background = _brSegBg;
            _segContainer.BorderBrush = _brBtnRim;
            _latSegContainer.Background = _brSegBg;
            _latSegContainer.BorderBrush = _brBtnRim;

            if (_teleCard != null)
            {
                _teleCard.Background = _brSegBg;
                _teleCard.BorderBrush = _brBtnRim;
                _teleInnerDiv.Background = _brDivider;
                _vuLblL.Foreground = _brTextMuted;
                _vuLblR.Foreground = _brTextMuted;
                _vuTrackL.Background = _brTrack;
                _vuTrackR.Background = _brTrack;
                _vuFillL.Background = _brVuFill;
                _vuFillR.Background = _brVuFill;
                _vuPeakL.Background = _brText;
                _vuPeakR.Background = _brText;
                _vuDbText.Foreground = _brTextDim;
                _vuIpText.Foreground = _brTextMuted;
                for (int i = 0; i < _teleCaptions.Count; i++)
                    _teleCaptions[i].Foreground = _brTextMuted;
            }

            UpdateSliderVisual();
            UpdateBitrateVisual();
            UpdateLatencyVisual();
            UpdateActionButtonsVisual();
            UpdateTelemetryVisual();

            IntPtr hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd != IntPtr.Zero)
                Win32Ui.ApplyWpfAcrylic(hwnd, _isLight);
        }

        private void OnUserPreferenceChanged(object sender, UserPreferenceChangedEventArgs e)
        {
            if (e.Category != UserPreferenceCategory.Color && e.Category != UserPreferenceCategory.General)
                return;
            try
            {
                Dispatcher.BeginInvoke((Action)(() =>
                {
                    RefreshThemeBrushes();
                    ApplyThemeToControls();
                    if (_tray != null && _state == "standby")
                    {
                        var oldIcon = _tray.Icon;
                        _tray.Icon = Win32Ui.CreateSpeakerTrayIcon(_state);
                        if (oldIcon != null) oldIcon.Dispose();
                    }
                }));
            }
            catch { }
        }

        private void OnSourceInitialized(object sender, EventArgs e)
        {
            IntPtr hwnd = new WindowInteropHelper(this).Handle;
            Win32Ui.ApplyWpfAcrylic(hwnd, _isLight);
        }

        private void BuildUi()
        {
            _rootBorder = new Border
            {
                CornerRadius = new CornerRadius(8),
                BorderThickness = new Thickness(1),
                Padding = new Thickness(16, 14, 16, 14)
            };

            var stack = new StackPanel { Orientation = Orientation.Vertical };

            // Row 1: Clean Title + Frosted Status Pill [● 待机中]
            var row1 = new DockPanel { LastChildFill = false, Margin = new Thickness(0, 0, 0, 12) };
            _titleText = new TextBlock
            {
                Text = "Xiaomi Sound 2 Max",
                FontFamily = NumFont, FontSize = 13.5, FontWeight = FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center
            };
            DockPanel.SetDock(_titleText, Dock.Left);
            row1.Children.Add(_titleText);

            _statusPill = new Border
            {
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(8, 2.5, 8, 2.5),
                VerticalAlignment = VerticalAlignment.Center
            };
            var statusRow = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            _statusDot = new Ellipse
            {
                Width = 6.5, Height = 6.5, Margin = new Thickness(0, 0.5, 5, 0),
                VerticalAlignment = VerticalAlignment.Center
            };
            _statusText = new TextBlock
            {
                Text = "待机中",
                FontFamily = UiFont, FontSize = 10.5,
                VerticalAlignment = VerticalAlignment.Center
            };
            statusRow.Children.Add(_statusDot);
            statusRow.Children.Add(_statusText);
            _statusPill.Child = statusRow;
            DockPanel.SetDock(_statusPill, Dock.Right);
            row1.Children.Add(_statusPill);
            stack.Children.Add(row1);

            // Row 2: Sleek 26px Capsule Volume Slider + Right-Aligned Percentage
            var row2 = new Grid { Height = SliderHeight, Margin = new Thickness(0, 0, 0, 12) };
            row2.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row2.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(40) });

            _sliderHost = new Grid { Height = SliderHeight, Cursor = Cursors.Hand, Background = Brushes.Transparent };
            _sliderTrack = new Border { CornerRadius = new CornerRadius(13) };
            _sliderFill = new Border
            {
                CornerRadius = new CornerRadius(13),
                HorizontalAlignment = HorizontalAlignment.Left, Width = SliderHeight
            };
            _sliderKnob = new Border
            {
                Width = 20, Height = 20, CornerRadius = new CornerRadius(10),
                Background = Brushes.White, HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(3, 0, 0, 0),
                Effect = new DropShadowEffect { BlurRadius = 5, ShadowDepth = 0, Opacity = 0.28, Color = Colors.Black }
            };

            var iconCanvas = new Canvas
            {
                Width = 26, Height = 26, HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false
            };
            _spkBody = new System.Windows.Shapes.Path
            {
                Data = Geometry.Parse("M 7.5,10.8 L 10.4,10.8 L 13.5,8.0 L 13.5,18.0 L 10.4,15.2 L 7.5,15.2 Z")
            };
            _spkWave1 = new System.Windows.Shapes.Path
            {
                Data = Geometry.Parse("M 15.4,10.5 A 3.4,3.4 0 0 1 15.4,15.5"),
                StrokeThickness = 1.45,
                StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round
            };
            _spkWave2 = new System.Windows.Shapes.Path
            {
                Data = Geometry.Parse("M 17.4,8.6 A 5.8,5.8 0 0 1 17.4,17.4"),
                StrokeThickness = 1.45,
                StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round
            };
            _spkMuteX = new System.Windows.Shapes.Path
            {
                Data = Geometry.Parse("M 15.2,10.6 L 19.2,15.4 M 15.2,15.4 L 19.2,10.6"),
                Stroke = BrRedX, StrokeThickness = 1.6,
                StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round,
                Visibility = Visibility.Collapsed
            };
            iconCanvas.Children.Add(_spkBody);
            iconCanvas.Children.Add(_spkWave1);
            iconCanvas.Children.Add(_spkWave2);
            iconCanvas.Children.Add(_spkMuteX);

            _sliderHost.Children.Add(_sliderTrack);
            _sliderHost.Children.Add(_sliderFill);
            _sliderHost.Children.Add(_sliderKnob);
            _sliderHost.Children.Add(iconCanvas);

            _sliderHost.MouseLeftButtonDown += OnSliderMouseDown;
            _sliderHost.MouseMove += OnSliderMouseMove;
            _sliderHost.MouseLeftButtonUp += OnSliderMouseUp;
            _sliderHost.SizeChanged += (s, e) => UpdateSliderVisual();

            Grid.SetColumn(_sliderHost, 0);
            row2.Children.Add(_sliderHost);

            _pctText = new TextBlock
            {
                Text = _volPct + "%",
                FontFamily = NumFont, FontSize = 12.5, FontWeight = FontWeights.SemiBold,
                HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(_pctText, 1);
            row2.Children.Add(_pctText);
            stack.Children.Add(row2);

            // Row 2.5: Live Telemetry Glass Panel (Stereo L/R VU Meter + Real-Time RTT / Jitter / Bitrate / Retrans)
            _teleCard = new Border
            {
                CornerRadius = new CornerRadius(8),
                BorderThickness = new Thickness(1),
                Padding = new Thickness(10, 7, 10, 7),
                Margin = new Thickness(0, 0, 0, 11)
            };
            var teleStack = new StackPanel { Orientation = Orientation.Vertical };

            // Stereo L / R meters + dBFS / Speaker IP
            var vuGrid = new Grid();
            vuGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(13) });
            vuGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            vuGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(82) });
            vuGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(14) });
            vuGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(14) });

            _vuLblL = new TextBlock { Text = "L", FontFamily = NumFont, FontSize = 9.5, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
            _vuLblR = new TextBlock { Text = "R", FontFamily = NumFont, FontSize = 9.5, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
            Grid.SetRow(_vuLblL, 0); Grid.SetColumn(_vuLblL, 0);
            Grid.SetRow(_vuLblR, 1); Grid.SetColumn(_vuLblR, 0);
            vuGrid.Children.Add(_vuLblL);
            vuGrid.Children.Add(_vuLblR);

            _vuHostL = BuildVuBar(out _vuTrackL, out _vuBarL, out _vuFillL, out _vuPeakL);
            _vuHostR = BuildVuBar(out _vuTrackR, out _vuBarR, out _vuFillR, out _vuPeakR);
            Grid.SetRow(_vuHostL, 0); Grid.SetColumn(_vuHostL, 1);
            Grid.SetRow(_vuHostR, 1); Grid.SetColumn(_vuHostR, 1);
            vuGrid.Children.Add(_vuHostL);
            vuGrid.Children.Add(_vuHostR);

            _vuDbText = new TextBlock
            {
                Text = "-∞ dB", FontFamily = NumFont, FontSize = 10, FontWeight = FontWeights.SemiBold,
                HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center
            };
            _vuIpText = new TextBlock
            {
                Text = _bridge.Endpoint != null ? _bridge.Endpoint.Host : "",
                FontFamily = NumFont, FontSize = 9.5,
                HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetRow(_vuDbText, 0); Grid.SetColumn(_vuDbText, 2);
            Grid.SetRow(_vuIpText, 1); Grid.SetColumn(_vuIpText, 2);
            vuGrid.Children.Add(_vuDbText);
            vuGrid.Children.Add(_vuIpText);
            teleStack.Children.Add(vuGrid);

            _teleInnerDiv = new Border { Height = 1, Margin = new Thickness(0, 6, 0, 6) };
            teleStack.Children.Add(_teleInnerDiv);

            // 4-column real-time metrics (链路 | 抖动 | 码率 | 重传)
            var statGrid = new Grid();
            for (int c = 0; c < 4; c++)
                statGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            statGrid.Children.Add(MakeStatCell(0, "链路", "--", out _valRtt));
            statGrid.Children.Add(MakeStatCell(1, "抖动", "--", out _valJitter));
            statGrid.Children.Add(MakeStatCell(2, "码率", "0k", out _valRate));
            statGrid.Children.Add(MakeStatCell(3, "重传", "0", out _valRetrans));
            teleStack.Children.Add(statGrid);

            _teleCard.Child = teleStack;
            stack.Children.Add(_teleCard);

            // Row 3: Audio Quality Section (Micro-header + Crisp 4-Column Segmented Control)
            var specRow = new DockPanel { LastChildFill = false, Margin = new Thickness(1, 0, 1, 5) };
            _bitrateCaption = new TextBlock
            {
                Text = "音频码率",
                FontFamily = UiFont, FontSize = 10.5,
                VerticalAlignment = VerticalAlignment.Center
            };
            DockPanel.SetDock(_bitrateCaption, Dock.Left);
            specRow.Children.Add(_bitrateCaption);

            _bitrateSpec = new TextBlock
            {
                Text = _bridge.Profile.SpecSummary,
                FontFamily = UiFont, FontSize = 10.5,
                VerticalAlignment = VerticalAlignment.Center
            };
            DockPanel.SetDock(_bitrateSpec, Dock.Right);
            specRow.Children.Add(_bitrateSpec);
            stack.Children.Add(specRow);

            _segContainer = new Border
            {
                CornerRadius = new CornerRadius(8),
                BorderThickness = new Thickness(1),
                Padding = new Thickness(2.5),
                Height = 29,
                Margin = new Thickness(0, 0, 0, 9)
            };
            var segGrid = new Grid();
            var profiles = AudioStreamProfile.SelectableProfiles;
            for (int i = 0; i < profiles.Length; i++)
            {
                int idx = i;
                AudioStreamProfile prof = profiles[i];
                segGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

                var lbl = new TextBlock
                {
                    Text = prof.ShortLabel,
                    FontFamily = NumFont, FontSize = 11.5,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                };
                var btn = new Border
                {
                    CornerRadius = new CornerRadius(5.5),
                    Cursor = Cursors.Hand,
                    ToolTip = prof.Tooltip,
                    Child = lbl
                };
                _segBtns.Add(btn);
                _segLabels.Add(lbl);
                _segHovered.Add(false);

                btn.MouseEnter += (s, e) => { _segHovered[idx] = true; UpdateBitrateVisual(); };
                btn.MouseLeave += (s, e) => { _segHovered[idx] = false; UpdateBitrateVisual(); };
                btn.MouseLeftButtonUp += (s, e) =>
                {
                    e.Handled = true;
                    _bridge.SetProfile(prof, true);
                    UpdateBitrateVisual();
                    UpdateLatencyVisual();
                };

                Grid.SetColumn(btn, i);
                segGrid.Children.Add(btn);
            }
            _segContainer.Child = segGrid;
            stack.Children.Add(_segContainer);

            // Row 3.5: Playback Latency Mode (150ms 极速 | 250ms 低延迟 | 500ms 稳态)
            var latHeader = new DockPanel { LastChildFill = false, Margin = new Thickness(1, 0, 1, 5) };
            _latCaption = new TextBlock
            {
                Text = "播放缓冲",
                FontFamily = UiFont, FontSize = 10.5,
                VerticalAlignment = VerticalAlignment.Center
            };
            DockPanel.SetDock(_latCaption, Dock.Left);
            latHeader.Children.Add(_latCaption);

            _latSpec = new TextBlock
            {
                Text = "稳态模式",
                FontFamily = UiFont, FontSize = 10.5,
                VerticalAlignment = VerticalAlignment.Center
            };
            DockPanel.SetDock(_latSpec, Dock.Right);
            latHeader.Children.Add(_latSpec);
            stack.Children.Add(latHeader);

            _latSegContainer = new Border
            {
                CornerRadius = new CornerRadius(8),
                BorderThickness = new Thickness(1),
                Padding = new Thickness(2.5),
                Height = 29,
                Margin = new Thickness(0, 0, 0, 11)
            };
            var latGrid = new Grid();
            for (int i = 0; i < LatencyPresetsMs.Length; i++)
            {
                int idx = i;
                int ms = LatencyPresetsMs[i];
                latGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

                var lbl = new TextBlock
                {
                    Text = LatencyPresetLabels[i],
                    FontFamily = NumFont, FontSize = 11.5,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                };
                var btn = new Border
                {
                    CornerRadius = new CornerRadius(5.5),
                    Cursor = Cursors.Hand,
                    ToolTip = LatencyPresetHints[i],
                    Child = lbl
                };
                _latSegBtns.Add(btn);
                _latSegLabels.Add(lbl);
                _latSegHovered.Add(false);

                btn.MouseEnter += (s, e) => { _latSegHovered[idx] = true; UpdateLatencyVisual(); };
                btn.MouseLeave += (s, e) => { _latSegHovered[idx] = false; UpdateLatencyVisual(); };
                btn.MouseLeftButtonUp += (s, e) =>
                {
                    e.Handled = true;
                    _bridge.SetLatencyMs(ms, true);
                    UpdateLatencyVisual();
                };

                Grid.SetColumn(btn, i);
                latGrid.Children.Add(btn);
            }
            _latSegContainer.Child = latGrid;
            stack.Children.Add(_latSegContainer);

            // Subtle hairline divider
            _divider = new Border { Height = 1, Margin = new Thickness(0, 0, 0, 10) };
            stack.Children.Add(_divider);

            // Row 4: 4 Equal-Width Action Pills Aligned Edge-to-Edge with Bitrate Columns
            var row4 = new Grid { Height = 29 };
            for (int c = 0; c < 4; c++)
                row4.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            _btnChime = MakeActionPill("测试音", new Thickness(0, 0, 3, 0),
                h => { _hoverChime = h; UpdateActionButtonsVisual(); },
                () => _bridge.TriggerTestChime());
            _btnDisc = MakeActionPill("断开", new Thickness(3, 0, 3, 0),
                h => { _hoverDisc = h; UpdateActionButtonsVisual(); },
                () => _bridge.DisconnectNow());
            _btnAuto = MakeActionPill("自启", new Thickness(3, 0, 3, 0),
                h => { _hoverAuto = h; UpdateActionButtonsVisual(); },
                ToggleAutostart);
            _btnQuit = MakeActionPill("退出", new Thickness(3, 0, 0, 0),
                h => { _hoverQuit = h; UpdateActionButtonsVisual(); },
                QuitApp);

            Grid.SetColumn(_btnChime, 0);
            Grid.SetColumn(_btnDisc, 1);
            Grid.SetColumn(_btnAuto, 2);
            Grid.SetColumn(_btnQuit, 3);
            row4.Children.Add(_btnChime);
            row4.Children.Add(_btnDisc);
            row4.Children.Add(_btnAuto);
            row4.Children.Add(_btnQuit);
            stack.Children.Add(row4);

            _rootBorder.Child = stack;
            Content = _rootBorder;
        }

        private static Grid BuildVuBar(out Border track, out Border clipHost, out Border fullGradFill, out Border peakTick)
        {
            var host = new Grid { Height = 4.5, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(2, 0, 6, 0) };
            track = new Border { CornerRadius = new CornerRadius(2.25) };
            fullGradFill = new Border { CornerRadius = new CornerRadius(2.25), Height = 4.5, Width = 170.0, HorizontalAlignment = HorizontalAlignment.Left };
            clipHost = new Border
            {
                CornerRadius = new CornerRadius(2.25),
                HorizontalAlignment = HorizontalAlignment.Left,
                ClipToBounds = true,
                Width = 0,
                Child = fullGradFill
            };
            peakTick = new Border
            {
                Width = 2.2, Height = 4.5, CornerRadius = new CornerRadius(1.1),
                HorizontalAlignment = HorizontalAlignment.Left, Opacity = 0
            };
            host.Children.Add(track);
            host.Children.Add(clipHost);
            host.Children.Add(peakTick);
            return host;
        }

        private StackPanel MakeStatCell(int col, string caption, string initialVal, out TextBlock valueBlock)
        {
            var sp = new StackPanel { Orientation = Orientation.Vertical, HorizontalAlignment = HorizontalAlignment.Center };
            var cap = new TextBlock
            {
                Text = caption, FontFamily = UiFont, FontSize = 9.5,
                HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 0, 0, 1)
            };
            _teleCaptions.Add(cap);
            valueBlock = new TextBlock
            {
                Text = initialVal, FontFamily = NumFont, FontSize = 11.5, FontWeight = FontWeights.SemiBold,
                HorizontalAlignment = HorizontalAlignment.Center
            };
            sp.Children.Add(cap);
            sp.Children.Add(valueBlock);
            Grid.SetColumn(sp, col);
            return sp;
        }

        private static double AmpToMeterRatio(float amp)
        {
            if (amp <= 0.0005f) return 0.0;
            double db = 20.0 * Math.Log10(Math.Min(1.0, (double)amp));
            double norm = (db + 54.0) / 54.0; // -54 dBFS .. 0 dBFS
            return Math.Max(0.0, Math.Min(1.0, norm));
        }

        private void OnTelemetryTick(object sender, EventArgs e)
        {
            if (!IsVisible)
            {
                _telemetryTimer.Stop();
                return;
            }
            _bridge.ProbeRttAsync(1000);
            UpdateTelemetryVisual();
        }

        private void UpdateTelemetryVisual()
        {
            if (_teleCard == null) return;
            TelemetrySnapshot snap = _bridge.GetTelemetry();

            // Calm damped VU ballistics (smooth rise + silky release, zero jitter)
            double rawL = AmpToMeterRatio(snap.PeakL);
            double rawR = AmpToMeterRatio(snap.PeakR);
            _vuL += (rawL - _vuL) * (rawL > _vuL ? 0.30 : 0.14);
            _vuR += (rawR - _vuR) * (rawR > _vuR ? 0.30 : 0.14);
            if (_vuL < 0.005) _vuL = 0.0;
            if (_vuR < 0.005) _vuR = 0.0;

            if (_vuL >= _holdL) { _holdL = _vuL; _holdTicksL = 16; }
            else if (_holdTicksL > 0) _holdTicksL--;
            else _holdL = Math.Max(0.0, _holdL - 0.015);

            if (_vuR >= _holdR) { _holdR = _vuR; _holdTicksR = 16; }
            else if (_holdTicksR > 0) _holdTicksR--;
            else _holdR = Math.Max(0.0, _holdR - 0.015);

            double maxW = _vuHostL.ActualWidth > 10 ? _vuHostL.ActualWidth : 155.0;
            _vuFillL.Width = maxW;
            _vuFillR.Width = maxW;
            _vuBarL.Width = maxW * _vuL;
            _vuBarR.Width = maxW * _vuR;

            if (_holdL > 0.03)
            {
                _vuPeakL.Margin = new Thickness(Math.Max(0, Math.Min(maxW - 2.2, maxW * _holdL - 2.2)), 0, 0, 0);
                _vuPeakL.Opacity = 0.85;
            }
            else _vuPeakL.Opacity = 0;

            if (_holdR > 0.03)
            {
                _vuPeakR.Margin = new Thickness(Math.Max(0, Math.Min(maxW - 2.2, maxW * _holdR - 2.2)), 0, 0, 0);
                _vuPeakR.Opacity = 0.85;
            }
            else _vuPeakR.Opacity = 0;

            // Update dB text calmly (~3 times/sec, integer dB) so numbers never flicker
            double curAmp = Math.Max(snap.PeakL, snap.PeakR);
            if (curAmp > _dbAccumMax) _dbAccumMax = curAmp;
            long nowTick = Environment.TickCount;
            if (unchecked(nowTick - _lastDbTextTick) >= 320)
            {
                _lastDbTextTick = nowTick;
                double dispAmp = _dbAccumMax;
                _dbAccumMax = 0.0;
                if (dispAmp > 0.0008)
                {
                    int dbInt = (int)Math.Round(20.0 * Math.Log10(Math.Min(1.0, dispAmp)));
                    _vuDbText.Text = dbInt + " dB";
                    _vuDbText.Foreground = dbInt >= -2 ? _brAlert : _brText;
                }
                else
                {
                    _vuDbText.Text = "-∞ dB";
                    _vuDbText.Foreground = _brTextMuted;
                }
            }
            _vuIpText.Text = string.IsNullOrEmpty(snap.SpeakerIp) ? "搜索音箱中..." : snap.SpeakerIp;

            // 1. Live RTT
            if (snap.RttMs >= 0)
            {
                _valRtt.Text = snap.RttMs + "ms";
                _valRtt.Foreground = snap.RttMs >= 90 ? _brAlert : (snap.RttMs >= 40 ? _brWarn : _brText);
            }
            else
            {
                _valRtt.Text = "--";
                _valRtt.Foreground = _brTextMuted;
            }

            // 2. Live Jitter
            if (snap.JitterMs >= 0)
            {
                _valJitter.Text = "±" + snap.JitterMs + "ms";
                _valJitter.Foreground = snap.JitterMs >= 30 ? _brAlert : (snap.JitterMs >= 15 ? _brWarn : _brText);
            }
            else
            {
                _valJitter.Text = "--";
                _valJitter.Foreground = _brTextMuted;
            }

            // 3. Live Bitrate
            if (snap.IsStreaming && snap.LiveKbps > 0)
            {
                _valRate.Text = snap.LiveKbps >= 1000
                    ? string.Format(System.Globalization.CultureInfo.InvariantCulture, "{0:F2}M", snap.LiveKbps / 1000.0)
                    : (snap.LiveKbps + "k");
                _valRate.Foreground = _brGood;
            }
            else
            {
                _valRate.Text = "0k";
                _valRate.Foreground = _brTextMuted;
            }

            // 4. Live Retransmits
            _valRetrans.Text = snap.RetransCount.ToString();
            _valRetrans.Foreground = snap.RetransCount > 0 ? _brWarn : _brText;
        }

        private static Border MakeActionPill(string text, Thickness margin, Action<bool> onHover, Action onClick)
        {
            var tb = new TextBlock
            {
                Text = text,
                FontFamily = UiFont, FontSize = 11.5,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            var b = new Border
            {
                Height = 29, CornerRadius = new CornerRadius(7),
                BorderThickness = new Thickness(1),
                Margin = margin,
                Cursor = Cursors.Hand, Child = tb
            };
            b.MouseEnter += (s, e) => onHover(true);
            b.MouseLeave += (s, e) => onHover(false);
            b.MouseLeftButtonUp += (s, e) => { e.Handled = true; onClick(); };
            return b;
        }

        private void UpdateBitrateVisual()
        {
            AudioStreamProfile cur = _bridge.Profile;
            if (_bitrateSpec != null) _bitrateSpec.Text = cur.SpecSummary;
            var profiles = AudioStreamProfile.SelectableProfiles;
            for (int i = 0; i < _segBtns.Count; i++)
            {
                bool active = (profiles[i] == cur);
                bool hov = _segHovered[i];
                if (active)
                {
                    _segBtns[i].Background = hov ? _brBtnActiveHover : _brBtnActive;
                    _segLabels[i].Foreground = _brOnAccentFg;
                    _segLabels[i].FontWeight = FontWeights.SemiBold;
                }
                else
                {
                    _segBtns[i].Background = hov ? _brBtnHover : Brushes.Transparent;
                    _segLabels[i].Foreground = _brTextDim;
                    _segLabels[i].FontWeight = FontWeights.Normal;
                }
            }
        }

        private void UpdateLatencyVisual()
        {
            if (_latSegBtns.Count == 0) return;
            int curMs = _bridge.LatencyMs;
            int matchedIdx = -1;
            for (int i = 0; i < LatencyPresetsMs.Length; i++)
            {
                bool active = (LatencyPresetsMs[i] == curMs);
                if (active) matchedIdx = i;
                bool hov = _latSegHovered[i];
                if (active)
                {
                    _latSegBtns[i].Background = hov ? _brBtnActiveHover : _brBtnActive;
                    _latSegLabels[i].Foreground = _brOnAccentFg;
                    _latSegLabels[i].FontWeight = FontWeights.SemiBold;
                }
                else
                {
                    _latSegBtns[i].Background = hov ? _brBtnHover : Brushes.Transparent;
                    _latSegLabels[i].Foreground = _brTextDim;
                    _latSegLabels[i].FontWeight = FontWeights.Normal;
                }
            }
            if (_latSpec != null)
            {
                string summary = matchedIdx >= 0 ? LatencyPresetSummaries[matchedIdx] : (curMs + "ms 自定义");
                if (curMs <= 250 && _bridge.Profile.IsAac)
                    summary += " · AAC +60ms";
                _latSpec.Text = summary;
            }
        }

        private void UpdateActionButtonsVisual()
        {
            if (_btnChime == null) return;

            _btnChime.Background = _hoverChime ? _brBtnHover : _brBtn;
            _btnChime.BorderBrush = _brBtnRim;
            ((TextBlock)_btnChime.Child).Foreground = _brText;

            _btnDisc.Background = _hoverDisc ? _brBtnHover : _brBtn;
            _btnDisc.BorderBrush = _brBtnRim;
            ((TextBlock)_btnDisc.Child).Foreground = _brText;

            // Autostart pill: text stays "自启" (no checkmark), highlights with Windows accent color when enabled
            if (_autostart)
            {
                _btnAuto.Background = _hoverAuto ? _brBtnActiveHover : _brBtnActive;
                _btnAuto.BorderBrush = Brushes.Transparent;
                ((TextBlock)_btnAuto.Child).Foreground = _brOnAccentFg;
            }
            else
            {
                _btnAuto.Background = _hoverAuto ? _brBtnHover : _brBtn;
                _btnAuto.BorderBrush = _brBtnRim;
                ((TextBlock)_btnAuto.Child).Foreground = _brText;
            }
            _btnAuto.ToolTip = _autostart ? "开机自启：已开启（点击关闭）" : "开机自启：已关闭（点击开启）";

            _btnQuit.Background = _hoverQuit ? _brDangerHover : _brBtn;
            _btnQuit.BorderBrush = _hoverQuit ? Brushes.Transparent : _brBtnRim;
            ((TextBlock)_btnQuit.Child).Foreground = _hoverQuit ? _brDangerFg : _brTextDim;
        }

        private void ToggleAutostart()
        {
            try { AppConfig.SetAutostart(!AppConfig.IsAutostartEnabled()); }
            catch (Exception ex) { Logger.Info("ToggleAutostart failed: " + ex.Message); }
            _autostart = AppConfig.IsAutostartEnabled();
            UpdateActionButtonsVisual();
        }

        private Brush StateBrush(string state)
        {
            if (state == "streaming") return new SolidColorBrush(Color.FromRgb(34, 197, 94));
            if (state == "connecting") return new SolidColorBrush(Color.FromRgb(245, 158, 11));
            if (state == "error") return new SolidColorBrush(Color.FromRgb(239, 68, 68));
            return new SolidColorBrush(_accentColor);
        }

        private static string StateLabel(string state)
        {
            if (state == "streaming") return "播放中";
            if (state == "connecting") return "连接中";
            if (state == "error") return "连接异常";
            return "待机中";
        }

        private void OnBridgeStatus(string state, string text)
        {
            try
            {
                Dispatcher.BeginInvoke((Action)(() =>
                {
                    _state = state;
                    Brush br = StateBrush(state);
                    _statusDot.Fill = br;
                    _statusText.Text = StateLabel(state);
                    _statusText.Foreground = (state == "streaming") ? br : _brTextDim;

                    if (_tray != null)
                    {
                        var oldIcon = _tray.Icon;
                        _tray.Icon = Win32Ui.CreateSpeakerTrayIcon(state);
                        if (oldIcon != null) oldIcon.Dispose();
                        string tip = "Sound 2 Max · " + StateLabel(state);
                        _tray.Text = tip.Length > 63 ? tip.Substring(0, 63) : tip;
                    }
                }));
            }
            catch { }
        }

        private void UpdateSliderVisual()
        {
            double w = _sliderHost.ActualWidth;
            if (w <= SliderHeight) w = CardWidth - 32.0 - 40.0;
            int eff = _muted ? 0 : _volPct;

            double fillW = SliderHeight + (w - SliderHeight) * (eff / 100.0);
            _sliderFill.Width = eff > 0 ? fillW : 0;
            _sliderFill.Background = _muted ? _brMuted : _brAccent;

            double knobLeft = Math.Max(3.0, fillW - 23.0);
            _sliderKnob.Margin = new Thickness(knobLeft, 0, 0, 0);

            bool onKnob = (knobLeft < 19.0);
            Brush ic = onKnob ? BrIconDark : (_muted ? _brText : _brOnAccentFg);
            _spkBody.Fill = ic;
            _spkWave1.Stroke = ic;
            _spkWave2.Stroke = ic;

            if (_muted || eff == 0)
            {
                _spkWave1.Visibility = Visibility.Collapsed;
                _spkWave2.Visibility = Visibility.Collapsed;
                _spkMuteX.Visibility = Visibility.Visible;
            }
            else
            {
                _spkMuteX.Visibility = Visibility.Collapsed;
                _spkWave1.Visibility = Visibility.Visible;
                _spkWave2.Visibility = (eff >= 45) ? Visibility.Visible : Visibility.Collapsed;
            }

            bool silent = (_muted || _volPct == 0);
            _pctText.Text = silent ? "静音" : (_volPct + "%");
            _pctText.Foreground = silent ? _brTextDim : _brText;
        }

        private int XToPct(double x)
        {
            double w = _sliderHost.ActualWidth;
            double usable = Math.Max(1.0, w - SliderHeight);
            double ratio = (x - SliderHeight / 2.0) / usable;
            ratio = Math.Max(0.0, Math.Min(1.0, ratio));
            return (int)Math.Round(ratio * 100.0);
        }

        private void ApplyVolume(int pct, bool muted, bool immediate)
        {
            _volPct = Math.Max(0, Math.Min(100, pct));
            _muted = muted || (_volPct == 0);
            if (!_muted && _volPct > 0) _lastNonZeroPct = _volPct;
            UpdateSliderVisual();

            int eff = _muted ? 0 : _volPct;
            long now = Environment.TickCount;
            if (immediate || unchecked(now - _lastSendTick) >= 70)
            {
                _volDebounce.Stop();
                _pendingVolPct = -1;
                _lastSendTick = now;
                ThreadPool.QueueUserWorkItem(_ => _bridge.SetVolumePct(eff, immediate));
            }
            else
            {
                _pendingVolPct = eff;
                if (!_volDebounce.IsEnabled) _volDebounce.Start();
            }
        }

        private void OnVolDebounceTick(object sender, EventArgs e)
        {
            _volDebounce.Stop();
            if (_pendingVolPct >= 0)
            {
                int eff = _pendingVolPct;
                _pendingVolPct = -1;
                _lastSendTick = Environment.TickCount;
                ThreadPool.QueueUserWorkItem(_ => _bridge.SetVolumePct(eff, true));
            }
        }

        private void OnSliderMouseDown(object sender, MouseButtonEventArgs e)
        {
            Point p = e.GetPosition(_sliderHost);
            _dragging = true;
            _dragMoved = false;
            _pressX = p.X;
            _sliderHost.CaptureMouse();
            if (p.X > SliderHeight)
                ApplyVolume(XToPct(p.X), false, false);
        }

        private void OnSliderMouseMove(object sender, MouseEventArgs e)
        {
            if (!_dragging) return;
            Point p = e.GetPosition(_sliderHost);
            if (Math.Abs(p.X - _pressX) >= 4.0) _dragMoved = true;
            if (_dragMoved || p.X > SliderHeight)
                ApplyVolume(XToPct(p.X), false, false);
        }

        private void OnSliderMouseUp(object sender, MouseButtonEventArgs e)
        {
            if (!_dragging) return;
            _dragging = false;
            _sliderHost.ReleaseMouseCapture();
            Point p = e.GetPosition(_sliderHost);
            if (!_dragMoved && _pressX <= SliderHeight)
            {
                if (_muted || _volPct == 0) ApplyVolume(_lastNonZeroPct, false, true);
                else ApplyVolume(_volPct, true, true);
            }
            else
            {
                ApplyVolume(XToPct(p.X), false, true);
            }
        }

        private void OnPreviewMouseWheel(object sender, MouseWheelEventArgs e)
        {
            int step = e.Delta > 0 ? 4 : -4;
            int basePct = _muted ? 0 : _volPct;
            int next = Math.Max(0, Math.Min(100, basePct + step));
            ApplyVolume(next, next == 0, true);
            e.Handled = true;
        }

        private void OnPreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Escape)
            {
                HideFlyout();
                e.Handled = true;
            }
        }

        private void OnWindowDeactivated(object sender, EventArgs e)
        {
            HideFlyout();
        }

        private void HideFlyout()
        {
            _telemetryTimer.Stop();
            if (IsVisible)
            {
                _hiddenTick = Environment.TickCount;
                Hide();
            }
        }

        private void OnTrayMouseUp(object sender, WF.MouseEventArgs e)
        {
            if (e.Button != WF.MouseButtons.Left && e.Button != WF.MouseButtons.Right) return;
            SD.Point curPx = WF.Cursor.Position;
            Dispatcher.BeginInvoke((Action)(() =>
            {
                if (IsVisible)
                {
                    HideFlyout();
                    return;
                }
                if (unchecked(Environment.TickCount - _hiddenTick) < 250) return;
                ShowAt(curPx);
            }));
        }

        private void ShowAt(SD.Point cursorPx)
        {
            RefreshThemeBrushes();
            _autostart = AppConfig.IsAutostartEnabled();
            _hoverChime = _hoverDisc = _hoverAuto = _hoverQuit = false;
            for (int i = 0; i < _segHovered.Count; i++) _segHovered[i] = false;
            for (int i = 0; i < _latSegHovered.Count; i++) _latSegHovered[i] = false;

            SD.Rectangle waPx = WF.Screen.FromPoint(cursorPx).WorkingArea;

            double scaleX = 1.0, scaleY = 1.0;
            var ps = PresentationSource.FromVisual(this);
            if (ps != null && ps.CompositionTarget != null)
            {
                scaleX = ps.CompositionTarget.TransformToDevice.M11;
                scaleY = ps.CompositionTarget.TransformToDevice.M22;
            }
            else
            {
                using (var g = SD.Graphics.FromHwnd(IntPtr.Zero))
                {
                    scaleX = g.DpiX / 96.0;
                    scaleY = g.DpiY / 96.0;
                }
            }

            double cx = cursorPx.X / scaleX;
            double cy = cursorPx.Y / scaleY;
            double wl = waPx.Left / scaleX;
            double wt = waPx.Top / scaleY;
            double wr = waPx.Right / scaleX;
            double wb = waPx.Bottom / scaleY;

            const double margin = 10.0;
            double cardH = ActualHeight > 40.0 ? ActualHeight : 280.0;
            double left = cx - CardWidth / 2.0;
            left = Math.Max(wl + margin, Math.Min(wr - CardWidth - margin, left));

            double midY = (wt + wb) / 2.0;
            double top;
            if (cy < midY)
                top = Math.Max(wt + margin, cy + 12.0);
            else
                top = Math.Min(wb - cardH - margin, cy - cardH - 12.0);

            Left = left;
            Top = top;
            Show();
            UpdateLayout();
            // Re-anchor once exact auto-measured height is known on first show
            if (ActualHeight > 40.0 && Math.Abs(ActualHeight - cardH) > 1.0)
            {
                cardH = ActualHeight;
                if (cy >= midY)
                    Top = Math.Min(wb - cardH - margin, cy - cardH - 12.0);
            }
            _lastDbTextTick = 0;
            _dbAccumMax = 0.0;
            ApplyThemeToControls();
            _bridge.ProbeRttAsync(0);
            _telemetryTimer.Start();

            IntPtr hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd != IntPtr.Zero)
                Win32Ui.SetForegroundWindow(hwnd);
            Activate();
        }

        private void QuitApp()
        {
            _allowExit = true;
            Hide();
            DisposeTray();
            ThreadPool.QueueUserWorkItem(_ => _bridge.Dispose());
            Application.Current.Shutdown();
        }

        public void DisposeTray()
        {
            if (_telemetryTimer != null) _telemetryTimer.Stop();
            if (_themeHooked)
            {
                _themeHooked = false;
                try { SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged; } catch { }
            }
            if (_tray != null)
            {
                _tray.Visible = false;
                _tray.Dispose();
            }
        }
    }

    internal static class SelfTest
    {
        public static int Run()
        {
            // 1. Verify RFC 8439 ChaCha20-Poly1305
            byte[] key = ByteUtil.HexToBytes("808182838485868788898a8b8c8d8e8f909192939495969798999a9b9c9d9e9f");
            byte[] nonce = ByteUtil.HexToBytes("070000004041424344454647");
            byte[] aad = ByteUtil.HexToBytes("50515253c0c1c2c3c4c5c6c7");
            byte[] pt = Encoding.ASCII.GetBytes("Ladies and Gentlemen of the class of '99: If I could offer you only one tip for the future, sunscreen would be it.");
            byte[] expCt = ByteUtil.HexToBytes(
                "d31a8d34648e60db7b86afbc53ef7ec2a4aded51296e08fea9e2b5a736ee62d6" +
                "3dbea45e8ca9671282fafb69da92728b1a71de0a9e060b2905d6a5b67ecd3b36" +
                "92ddbd7f2d778b8c9803aee328091b58fab324e4fad675945585808b4831d7bc" +
                "3ff4def08e4b7a9de576d26586cec64b6116");
            byte[] expTag = ByteUtil.HexToBytes("1ae10b594f09e26a7e902ecbd0600691");

            var cipher = new ChaCha20Poly1305Cipher(key);
            byte[] outEnc = cipher.Encrypt(nonce, pt, aad);
            byte[] expected = ByteUtil.Concat(expCt, expTag);
            if (outEnc.Length != expected.Length) throw new Exception("ChaCha20 length mismatch");
            for (int i = 0; i < expected.Length; i++)
                if (outEnc[i] != expected[i]) throw new Exception("RFC 8439 mismatch at " + i);
            cipher.Decrypt(nonce, outEnc, aad);
            Logger.Info("[PASS] RFC 8439 ChaCha20-Poly1305 vector verified");

            // 2. Verify BPlist roundtrip
            var sample = new Dictionary<string, object>();
            sample["name"] = "测试PC";
            sample["port"] = 7000L;
            sample["flag"] = true;
            sample["raw"] = new byte[] { 1, 2, 3, 255 };
            byte[] bp = BPlist.Encode(sample);
            var back = (Dictionary<string, object>)BPlist.Decode(bp);
            if ((string)back["name"] != "测试PC" || (long)back["port"] != 7000L || !(bool)back["flag"])
                throw new Exception("BPlist roundtrip mismatch");
            Logger.Info("[PASS] BPlist encode/decode verified");

            // 3. Verify ALAC 16/24 & Windows MF AAC-LC 192k/320k encoders
            byte[] dummy16 = new byte[AudioStreamProfile.Alac48k16.FrameBytes];
            if (AirPlay2Util.EncodeAlac(AudioStreamProfile.Alac48k16, dummy16).Length != 1412)
                throw new Exception("ALAC 16b len mismatch");
            byte[] dummy24 = new byte[AudioStreamProfile.Alac48k24.FrameBytes];
            if (AirPlay2Util.EncodeAlac(AudioStreamProfile.Alac48k24, dummy24).Length != 1352)
                throw new Exception("ALAC 24b len mismatch");
            using (var enc192 = new MfAacEncoder(48000, 192))
            using (var enc320 = new MfAacEncoder(48000, 320))
            {
                byte[] pcm = new byte[4096];
                byte[] a1 = enc192.Encode(pcm);
                byte[] a2 = enc320.Encode(pcm);
                if (a1 == null || a1.Length < 10 || a2 == null || a2.Length < 10)
                    throw new Exception("MF AAC encoder returned empty frame");
                Logger.Info("[PASS] ALAC 16/24 & Windows MF AAC-LC verified (192k=" + a1.Length + "B, 320k=" + a2.Length + "B)");
            }

            // 4. Verify live AirPlay 2 discovery (and live connect if a speaker is on the LAN)
            Srp6a.PrecomputeEphemeralAsync();
            var ep = AirPlay2Util.DiscoverSpeaker("", "Sound 2 Max", "", 7000, 1500);
            if (!string.IsNullOrEmpty(ep.Host))
            {
                Logger.Info("[PASS] Multi-NIC mDNS discovery: " + ep.Name + " @ " + ep.Host + ":" + ep.Port);
                foreach (var p in new[] { AudioStreamProfile.Aac48k320, AudioStreamProfile.Alac48k16 })
                {
                    int testLat = p == AudioStreamProfile.Alac48k16 ? (int)(p.SampleRate * 0.15) : (p.SampleRate / 2);
                    using (var sender = new AirPlay2Sender(ep.Host, ep.Port, -15.0, testLat, p))
                    {
                        sender.Connect();
                        Logger.Info("[PASS] Live AirPlay 2 (" + p.Key + ", " + (testLat * 1000 / p.SampleRate) + "ms) connected");
                    }
                }
            }
            else
            {
                Logger.Info("[SKIP] No AirPlay 2 speaker discovered on local LAN; skipping live handshake test");
            }

            Logger.Info("[PASS] Theme detection: Light=" + Win32Ui.IsWindowsLightTheme() + ", Accent=" + Win32Ui.GetWindowsAccentColor());
            return 0;
        }
    }

    internal static class Program
    {
        private const string MutexName = "Local\\Sound2MaxAirPlayBridgeMutex";

        [STAThread]
        public static int Main(string[] args)
        {
            string host = "";
            int port = 7000;
            string mac = "";
            string nameHint = "Sound 2 Max";
            string formatArg = null;
            int? volPctArg = null;
            double idleSec = 12.0;
            int? latencyArg = null;
            bool selfTest = false;
            bool testChime = false;
            bool listDevices = false;

            for (int i = 0; i < args.Length; i++)
            {
                string a = args[i];
                if (a == "--selftest") selfTest = true;
                else if (a == "--test-chime") testChime = true;
                else if (a == "--list-devices") listDevices = true;
                else if (a == "--host" && i + 1 < args.Length) host = args[++i];
                else if (a == "--port" && i + 1 < args.Length) int.TryParse(args[++i], out port);
                else if (a == "--mac" && i + 1 < args.Length) mac = args[++i];
                else if (a == "--name" && i + 1 < args.Length) nameHint = args[++i];
                else if (a == "--format" && i + 1 < args.Length) formatArg = args[++i];
                else if (a == "--volume" && i + 1 < args.Length) { int v; if (int.TryParse(args[++i], out v)) volPctArg = v; }
                else if (a == "--idle" && i + 1 < args.Length) double.TryParse(args[++i], out idleSec);
                else if (a == "--latency" && i + 1 < args.Length) { int lm; if (int.TryParse(args[++i], out lm)) latencyArg = lm; }
            }

            string formatKey = !string.IsNullOrEmpty(formatArg) ? formatArg : AppConfig.LoadFormatKey("48k16");
            int latencyMs = latencyArg.HasValue ? latencyArg.Value : AppConfig.LoadLatencyMs(500);
            AudioStreamProfile profile = AudioStreamProfile.Parse(formatKey);
            Logger.LogPath = System.IO.Path.Combine(AppConfig.DataDir, "sound2max.log");
            Logger.ConsoleOutput = selfTest || listDevices || testChime;

            if (listDevices)
            {
                foreach (string line in WasapiNative.ListEndpoints()) Console.WriteLine(line);
                return 0;
            }

            if (selfTest)
            {
                try { return SelfTest.Run(); }
                catch (Exception ex)
                {
                    Logger.Info("[FAIL] " + ex);
                    return 1;
                }
            }

            int volPct = volPctArg.HasValue ? volPctArg.Value : AppConfig.LoadVolumePct(80);

            if (testChime)
            {
                var ep = AirPlay2Util.DiscoverSpeaker(mac, nameHint, host, port, 1500);
                if (string.IsNullOrEmpty(ep.Host))
                {
                    Console.WriteLine("No AirPlay 2 speaker found on LAN (use --host <ip> to specify).");
                    return 1;
                }
                AirPlay2Sender.PlayTestChime(ep.Host, ep.Port, Math.Min(AppConfig.PctToDb(volPct), -12.0), profile);
                return 0;
            }

            bool createdNew;
            using (var mutex = new Mutex(true, MutexName, out createdNew))
            {
                if (!createdNew) return 0;

                Win32Ui.EnableDpiAwareness();
                var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                using (var bridge = new Sound2MaxBridge(host, port, mac, volPct, idleSec, latencyMs, profile, nameHint))
                {
                    var flyout = new AcrylicFlyoutWindow(bridge, true);
                    app.Run();
                    flyout.DisposeTray();
                }
            }
            return 0;
        }
    }
}
