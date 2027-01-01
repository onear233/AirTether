using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using AirTether.Models;
using AirTether.Services;
using AirTether.Tray;
using Wpf.Ui.Appearance;
using Wpf.Ui.Controls;
using Wpf.Ui.Markup;

namespace AirTether.Views;

public partial class FlyoutWindow : FluentWindow
{
    private const int DwmwaUseImmersiveDarkModeBefore20H1 = 19;
    private const int DwmwaUseImmersiveDarkMode = 20;
    private const int DwmwaWindowCornerPreference = 33;
    private const int DwmwaSystemBackdropType = 38;
    private const int DwmwcpRound = 2;
    private const int DwmsbtMainWindow = 2;
    private const uint MonitorDefaultToNearest = 2;
    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoZOrder = 0x0004;
    private const uint SwpNoActivate = 0x0010;

    private enum TaskbarEdge
    {
        Bottom,
        Top,
        Left,
        Right
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public int cbSize;
        public NativeRect rcMonitor;
        public NativeRect rcWork;
        public uint dwFlags;
    }

    private static readonly SolidColorBrush FallbackDarkCardBgBrush = CreateFrozenBrush(System.Windows.Media.Color.FromRgb(0x2D, 0x2D, 0x2D));
    private static readonly SolidColorBrush FallbackDarkCardStrokeBrush = CreateFrozenBrush(System.Windows.Media.Color.FromArgb(40, 255, 255, 255));
    private static readonly SolidColorBrush FallbackDarkSubtleSecondaryBrush = CreateFrozenBrush(System.Windows.Media.Color.FromArgb(30, 255, 255, 255));
    private static readonly SolidColorBrush FallbackDarkDimBarBrush = CreateFrozenBrush(System.Windows.Media.Color.FromArgb(68, 255, 255, 255));
    private static readonly SolidColorBrush FallbackLightCardBgBrush = CreateFrozenBrush(System.Windows.Media.Color.FromRgb(0xF9, 0xF9, 0xF9));
    private static readonly SolidColorBrush FallbackLightCardStrokeBrush = CreateFrozenBrush(System.Windows.Media.Color.FromArgb(26, 0, 0, 0));
    private static readonly SolidColorBrush FallbackLightSubtleSecondaryBrush = CreateFrozenBrush(System.Windows.Media.Color.FromArgb(18, 0, 0, 0));
    private static readonly SolidColorBrush FallbackLightDimBarBrush = CreateFrozenBrush(System.Windows.Media.Color.FromArgb(56, 0, 0, 0));
    private static readonly SolidColorBrush FallbackAccentPrimaryBrush = CreateFrozenBrush(System.Windows.Media.Color.FromRgb(0x00, 0x78, 0xD4));
    private static readonly SolidColorBrush FallbackAccentSecondaryBrush = CreateFrozenBrush(System.Windows.Media.Color.FromRgb(0x00, 0x5A, 0x9E));
    private static readonly SolidColorBrush OnAccentSubtleBrush = CreateFrozenBrush(System.Windows.Media.Color.FromArgb(48, 255, 255, 255));
    private static readonly SolidColorBrush FindPhoneActiveBrush = CreateFrozenBrush(System.Windows.Media.Color.FromRgb(0xD9, 0x77, 0x06));
    private static readonly SolidColorBrush FallbackSuccessBrush = CreateFrozenBrush(System.Windows.Media.Color.FromRgb(0x34, 0xD3, 0x99));
    private static readonly SolidColorBrush FallbackCriticalBrush = CreateFrozenBrush(System.Windows.Media.Color.FromRgb(0xF8, 0x71, 0x71));

    private readonly BleHotspotClient _client;
    private readonly AppSettings _settings;
    private readonly Func<Task> _toggleHotspotAsync;
    private readonly Func<Task> _sendClipboardAsync;
    private readonly Func<Task> _sendFileAsync;
    private readonly Func<string, Task> _sendDroppedFileAsync;
    private readonly Action _cancelTransferAction;
    private readonly Func<Task> _toggleFindPhoneAsync;
    private readonly Action _openSettingsAction;
    private readonly Action _exitAction;
    private readonly DispatcherTimer _statusClearTimer;
    private DateTime _lastShownUtc = DateTime.MinValue;
    private System.Drawing.Point? _lastAnchorScreenPx;
    private TaskbarEdge _currentTaskbarEdge = TaskbarEdge.Bottom;
    private volatile bool _isWindowVisible;
    private bool _isLightTheme;
    private bool _hasAppliedTaskbarTheme;
    private bool _repositionQueued;
    private bool _isFindingPhone;
    private bool _isDevicePanelExpanded = true;
    private BleConnectionState _lastObservedConnState = BleConnectionState.Disconnected;
    private int _uiRefreshQueued;
    private int _deviceRefreshQueued;
    private string _latestWifiStatusMessage = "";
    private FileTransferProgress _latestTransferProgress = new();

    public DateTime LastHiddenUtc { get; private set; } = DateTime.MinValue;

    private static SolidColorBrush CreateFrozenBrush(System.Windows.Media.Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out NativePoint lpPoint);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromPoint(NativePoint pt, uint dwFlags);

    [DllImport("user32.dll")]
    private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MonitorInfo lpmi);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out NativeRect lpRect);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(
        IntPtr hwnd,
        int dwAttribute,
        ref int pvAttribute,
        int cbAttribute);

    public FlyoutWindow(
        BleHotspotClient client,
        AppSettings settings,
        Func<Task> toggleHotspotAsync,
        Func<Task> sendClipboardAsync,
        Func<Task> sendFileAsync,
        Func<string, Task> sendDroppedFileAsync,
        Action cancelTransferAction,
        Func<Task> toggleFindPhoneAsync,
        Action openSettingsAction,
        Action exitAction)
    {
        InitializeComponent();
        SourceInitialized += (_, _) => ApplyWindowBackdropAndDarkMode();

        _client = client;
        _lastObservedConnState = _client.ConnectionState;
        _isDevicePanelExpanded = _client.ConnectionState != BleConnectionState.Connected;
        _settings = settings;
        _toggleHotspotAsync = toggleHotspotAsync;
        _sendClipboardAsync = sendClipboardAsync;
        _sendFileAsync = sendFileAsync;
        _sendDroppedFileAsync = sendDroppedFileAsync;
        _cancelTransferAction = cancelTransferAction;
        _toggleFindPhoneAsync = toggleFindPhoneAsync;
        _openSettingsAction = openSettingsAction;
        _exitAction = exitAction;

        _statusClearTimer = new DispatcherTimer();
        _statusClearTimer.Tick += (_, _) =>
        {
            _statusClearTimer.Stop();
            _latestWifiStatusMessage = "";
            ApplyWifiStatusMessage("");
        };

        IsVisibleChanged += (_, _) =>
        {
            _isWindowVisible = IsVisible;
            if (IsVisible)
            {
                SyncProgressRings();
            }
            else
            {
                StopAllProgressRings();
            }
        };

        Deactivated += (_, _) =>
        {
            if ((DateTime.UtcNow - _lastShownUtc).TotalMilliseconds < 280)
            {
                Dispatcher.BeginInvoke(BringToForeground, DispatcherPriority.Input);
                return;
            }
            HideFlyout();
        };

        SizeChanged += (_, e) =>
        {
            if (IsVisible)
            {
                PositionAboveTaskbar(e.NewSize);
                SchedulePostLayoutReposition();
            }
        };

        Closed += (_, _) =>
        {
            _isWindowVisible = false;
            _statusClearTimer.Stop();
            StopAllProgressRings();
            _client.StateChanged -= OnClientStateChanged;
            _client.DevicesUpdated -= OnClientDevicesUpdated;
        };

        _client.StateChanged += OnClientStateChanged;
        _client.DevicesUpdated += OnClientDevicesUpdated;

        StopAllProgressRings();
    }

    private void OnClientStateChanged()
    {
        if (!_isWindowVisible) return;
        if (Interlocked.Exchange(ref _uiRefreshQueued, 1) != 0) return;

        Dispatcher.BeginInvoke(() =>
        {
            Interlocked.Exchange(ref _uiRefreshQueued, 0);
            if (IsVisible)
            {
                RefreshUi();
            }
        });
    }

    private void OnClientDevicesUpdated()
    {
        if (!_isWindowVisible) return;
        if (Interlocked.Exchange(ref _deviceRefreshQueued, 1) != 0) return;

        Dispatcher.BeginInvoke(() =>
        {
            Interlocked.Exchange(ref _deviceRefreshQueued, 0);
            if (IsVisible)
            {
                RefreshDeviceList();
            }
        });
    }

    public void HideFlyout()
    {
        _isWindowVisible = false;
        LastHiddenUtc = DateTime.UtcNow;
        StopAllProgressRings();
        if (IsVisible)
        {
            Hide();
        }
    }

    private void SetProgressRingActive(ProgressRing ring, bool active)
    {
        bool shouldAnimate = IsVisible && active;
        if (shouldAnimate)
        {
            ring.Visibility = Visibility.Visible;
            ring.IsIndeterminate = true;
        }
        else
        {
            ring.IsIndeterminate = false;
            ring.Visibility = Visibility.Collapsed;
        }
    }

    private void StopAllProgressRings()
    {
        SetProgressRingActive(ProgressHotspot, false);
        SetProgressRingActive(RingScan, false);
        SetProgressRingActive(RingEmptyScan, false);
    }

    private void SyncProgressRings()
    {
        if (!IsVisible)
        {
            StopAllProgressRings();
            return;
        }

        bool connected = _client.ConnectionState == BleConnectionState.Connected;
        bool hotspotTransitioning = connected && _client.CurrentStatus.IsTransitioning;
        bool scanning = _client.IsScanning;
        bool emptyDevices = LvDevices.Items.Count == 0;

        SetProgressRingActive(ProgressHotspot, hotspotTransitioning);
        SetProgressRingActive(RingScan, scanning);
        SetProgressRingActive(RingEmptyScan, _isDevicePanelExpanded && emptyDevices && scanning);
    }

    public void ApplyTaskbarTheme(bool isLightTaskbar)
    {
        bool themeChanged = !_hasAppliedTaskbarTheme || _isLightTheme != isLightTaskbar;
        _isLightTheme = isLightTaskbar;
        _hasAppliedTaskbarTheme = true;

        if (themeChanged)
        {
            var merged = Resources.MergedDictionaries;
            for (int i = merged.Count - 1; i >= 0; i--)
            {
                if (merged[i] is ThemesDictionary)
                {
                    merged.RemoveAt(i);
                }
            }
            merged.Insert(0, new ThemesDictionary
            {
                Theme = isLightTaskbar ? ApplicationTheme.Light : ApplicationTheme.Dark
            });
        }

        SetResourceReference(ForegroundProperty, "TextFillColorPrimaryBrush");
        ApplyWindowBackdropAndDarkMode();

        if (IsVisible)
        {
            RefreshUi(force: true);
        }
    }

    private void ApplyWindowBackdropAndDarkMode()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;

        int useDark = _isLightTheme ? 0 : 1;
        if (DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkMode, ref useDark, sizeof(int)) != 0)
        {
            _ = DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkModeBefore20H1, ref useDark, sizeof(int));
        }

        int backdrop = DwmsbtMainWindow;
        if (DwmSetWindowAttribute(hwnd, DwmwaSystemBackdropType, ref backdrop, sizeof(int)) == 0)
        {
            Background = System.Windows.Media.Brushes.Transparent;
        }
        else
        {
            SetResourceReference(BackgroundProperty, "ApplicationBackgroundBrush");
        }

        int preference = DwmwcpRound;
        _ = DwmSetWindowAttribute(hwnd, DwmwaWindowCornerPreference, ref preference, sizeof(int));
    }

    public void SetWifiStatusMessage(string message)
    {
        _latestWifiStatusMessage = message ?? "";
        if (!_isWindowVisible) return;

        Dispatcher.BeginInvoke(() =>
        {
            if (!IsVisible) return;
            ApplyWifiStatusMessage(_latestWifiStatusMessage);
        });
    }

    public void SetFindPhoneState(bool ringing)
    {
        _isFindingPhone = ringing;
        if (!_isWindowVisible) return;

        Dispatcher.BeginInvoke(() =>
        {
            if (!IsVisible) return;
            UpdateFindPhoneButtonVisual();
        });
    }

    public void SetTransferProgress(FileTransferProgress progress)
    {
        _latestTransferProgress = progress;
        if (!_isWindowVisible) return;

        Dispatcher.BeginInvoke(() =>
        {
            if (!IsVisible) return;
            ApplyTransferProgress(_latestTransferProgress);
        });
    }

    private void ApplyTransferProgress(FileTransferProgress progress)
    {
        if (!progress.IsActive)
        {
            BdTransferProgress.Visibility = Visibility.Collapsed;
            PbTransfer.IsIndeterminate = false;
            return;
        }

        BdTransferProgress.Visibility = Visibility.Visible;
        TbTransferTitle.Text = progress.Title;
        TbTransferDetail.Text = progress.Detail;
        PbTransfer.IsIndeterminate = progress.IsIndeterminate;
        if (!progress.IsIndeterminate)
        {
            PbTransfer.Value = Math.Clamp(progress.Percent, 0, 100);
        }
    }

    private void UpdateFindPhoneButtonVisual()
    {
        bool connected = _client.ConnectionState == BleConnectionState.Connected;
        BtnFindPhone.IsEnabled = connected;
        bool active = _isFindingPhone && connected;
        if (active)
        {
            var onAccent = ResolveBrush("TextOnAccentFillColorPrimaryBrush", static () => System.Windows.Media.Brushes.White);
            BtnFindPhone.Background = FindPhoneActiveBrush;
            BtnFindPhone.BorderBrush = FindPhoneActiveBrush;
            IconFindPhone.Foreground = onAccent;
            TbFindPhoneLabel.Foreground = onAccent;
            TbFindPhoneLabel.Text = "停止响铃";
        }
        else
        {
            BtnFindPhone.SetResourceReference(BackgroundProperty, "CardBackgroundFillColorDefaultBrush");
            BtnFindPhone.SetResourceReference(BorderBrushProperty, "ControlStrokeColorDefaultBrush");
            IconFindPhone.ClearValue(ForegroundProperty);
            TbFindPhoneLabel.ClearValue(System.Windows.Controls.TextBlock.ForegroundProperty);
            TbFindPhoneLabel.Text = "找手机";
        }
    }

    private void ApplyWifiStatusMessage(string message)
    {
        _statusClearTimer.Stop();

        if (string.IsNullOrWhiteSpace(message))
        {
            IconFooterStatus.Visibility = Visibility.Collapsed;
            TbWifiStatus.Text = "";
            TbWifiStatus.ToolTip = null;
            return;
        }

        var primaryTextBrush = ResolveBrush("TextFillColorPrimaryBrush", static () => System.Windows.Media.Brushes.White);
        var secondaryTextBrush = ResolveBrush("TextFillColorSecondaryBrush", static () => System.Windows.Media.Brushes.LightGray);

        bool isOngoing = message.Contains("正在", StringComparison.Ordinal) ||
                         message.Contains("寻机", StringComparison.Ordinal) ||
                         message.Contains("响铃", StringComparison.Ordinal) ||
                         message.Contains("等待", StringComparison.Ordinal);
        bool isError = message.Contains("失败", StringComparison.Ordinal) ||
                       message.Contains("为空", StringComparison.Ordinal) ||
                       message.Contains("错误", StringComparison.Ordinal) ||
                       message.Contains("无法", StringComparison.Ordinal);

        IconFooterStatus.Visibility = Visibility.Visible;
        if (isOngoing)
        {
            IconFooterStatus.Symbol = SymbolRegular.ArrowSync20;
            IconFooterStatus.Foreground = secondaryTextBrush;
            TbWifiStatus.Foreground = secondaryTextBrush;
        }
        else if (isError)
        {
            var errBrush = ResolveBrush("SystemFillColorCriticalBrush", static () => FallbackCriticalBrush);
            IconFooterStatus.Symbol = SymbolRegular.ErrorCircle20;
            IconFooterStatus.Foreground = errBrush;
            TbWifiStatus.Foreground = errBrush;
            _statusClearTimer.Interval = TimeSpan.FromSeconds(7);
            _statusClearTimer.Start();
        }
        else
        {
            var okBrush = ResolveBrush("SystemFillColorSuccessBrush", static () => FallbackSuccessBrush);
            IconFooterStatus.Symbol = SymbolRegular.CheckmarkCircle20;
            IconFooterStatus.Foreground = okBrush;
            TbWifiStatus.Foreground = primaryTextBrush;
            _statusClearTimer.Interval = TimeSpan.FromSeconds(5);
            _statusClearTimer.Start();
        }

        TbWifiStatus.Text = message;
        TbWifiStatus.ToolTip = message;
    }

    public void ShowFlyout(System.Drawing.Point? anchorScreenPx = null)
    {
        if (anchorScreenPx.HasValue)
        {
            _lastAnchorScreenPx = anchorScreenPx;
        }
        else if (GetCursorPos(out var pt))
        {
            _lastAnchorScreenPx = new System.Drawing.Point(pt.X, pt.Y);
        }

        _lastShownUtc = DateTime.UtcNow;
        ApplyTaskbarTheme(TrayIconRenderer.IsTaskbarLightTheme());
        if (!IsVisible)
        {
            _lastObservedConnState = _client.ConnectionState;
            _isDevicePanelExpanded = _client.ConnectionState != BleConnectionState.Connected || _client.IsScanning;
            RefreshUi(force: true);
            PositionAboveTaskbar();
            Show();
            _isWindowVisible = IsVisible;
            ApplyWindowBackdropAndDarkMode();
            SyncProgressRings();
            UpdateLayout();
            PositionAboveTaskbar();
            SchedulePostLayoutReposition();
            PlayEntranceAnimation();
        }
        else
        {
            RefreshUi();
            PositionAboveTaskbar();
            SchedulePostLayoutReposition();
        }
        BringToForeground();
    }

    private void PlayEntranceAnimation()
    {
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        var duration = TimeSpan.FromMilliseconds(175);

        RootGrid.BeginAnimation(OpacityProperty, null);
        SlideTransform.BeginAnimation(TranslateTransform.XProperty, null);
        SlideTransform.BeginAnimation(TranslateTransform.YProperty, null);

        RootGrid.Opacity = 0.0;
        double startX = _currentTaskbarEdge switch
        {
            TaskbarEdge.Left => -14,
            TaskbarEdge.Right => 14,
            _ => 0
        };
        double startY = _currentTaskbarEdge switch
        {
            TaskbarEdge.Top => -14,
            TaskbarEdge.Bottom => 14,
            _ => 0
        };

        SlideTransform.X = startX;
        SlideTransform.Y = startY;

        RootGrid.BeginAnimation(OpacityProperty, new DoubleAnimation(0.0, 1.0, duration) { EasingFunction = ease });
        if (Math.Abs(startX) > 0.1)
        {
            SlideTransform.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(startX, 0.0, duration) { EasingFunction = ease });
        }
        if (Math.Abs(startY) > 0.1)
        {
            SlideTransform.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(startY, 0.0, duration) { EasingFunction = ease });
        }
    }

    private void BringToForeground()
    {
        if (!IsVisible) return;
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero)
        {
            SetForegroundWindow(hwnd);
        }
        Activate();
    }

    private void SchedulePostLayoutReposition()
    {
        if (_repositionQueued) return;
        _repositionQueued = true;
        Dispatcher.BeginInvoke(() =>
        {
            _repositionQueued = false;
            if (IsVisible)
            {
                PositionAboveTaskbar();
            }
        }, DispatcherPriority.Render);
    }

    public void PositionAboveTaskbar(System.Windows.Size? explicitSizeDip = null)
    {
        NativePoint anchor;
        if (_lastAnchorScreenPx.HasValue)
        {
            anchor = new NativePoint { X = _lastAnchorScreenPx.Value.X, Y = _lastAnchorScreenPx.Value.Y };
        }
        else if (!GetCursorPos(out anchor))
        {
            anchor = new NativePoint { X = 0, Y = 0 };
        }

        var hMonitor = MonitorFromPoint(anchor, MonitorDefaultToNearest);
        var mi = new MonitorInfo { cbSize = Marshal.SizeOf<MonitorInfo>() };
        if (hMonitor != IntPtr.Zero && GetMonitorInfo(hMonitor, ref mi))
        {
            var dpi = VisualTreeHelper.GetDpi(this);
            double scaleX = dpi.DpiScaleX > 0 ? dpi.DpiScaleX : 1.0;
            double scaleY = dpi.DpiScaleY > 0 ? dpi.DpiScaleY : 1.0;

            double widthDip = explicitSizeDip?.Width ?? (ActualWidth > 0 ? ActualWidth : Width);
            double heightDip = explicitSizeDip?.Height ?? (ActualHeight > 0 ? ActualHeight : (DesiredSize.Height > 0 ? DesiredSize.Height : 340));
            if (MaxHeight > 0 && heightDip > MaxHeight)
            {
                heightDip = MaxHeight;
            }

            int physW = (int)Math.Round(widthDip * scaleX);
            int physH = (int)Math.Round(heightDip * scaleY);

            var hwnd = new WindowInteropHelper(this).Handle;
            // Only refine with GetWindowRect when Win32 window size is already synced with WPF layout
            // (during SizeChanged, GetWindowRect can still report the previous pre-resize height).
            if (!explicitSizeDip.HasValue &&
                hwnd != IntPtr.Zero &&
                GetWindowRect(hwnd, out var wr) &&
                (wr.Right - wr.Left) > 50 &&
                Math.Abs((wr.Right - wr.Left) - physW) <= 16 &&
                Math.Abs((wr.Bottom - wr.Top) - physH) <= 16)
            {
                physW = wr.Right - wr.Left;
                physH = wr.Bottom - wr.Top;
            }

            int topGap = mi.rcWork.Top - mi.rcMonitor.Top;
            int bottomGap = mi.rcMonitor.Bottom - mi.rcWork.Bottom;
            int leftGap = mi.rcWork.Left - mi.rcMonitor.Left;
            int rightGap = mi.rcMonitor.Right - mi.rcWork.Right;

            if (topGap > bottomGap && topGap > leftGap && topGap > rightGap)
                _currentTaskbarEdge = TaskbarEdge.Top;
            else if (leftGap > bottomGap && leftGap > topGap && leftGap > rightGap)
                _currentTaskbarEdge = TaskbarEdge.Left;
            else if (rightGap > bottomGap && rightGap > topGap && rightGap > leftGap)
                _currentTaskbarEdge = TaskbarEdge.Right;
            else
                _currentTaskbarEdge = TaskbarEdge.Bottom;

            int marginX = (int)Math.Round(12 * scaleX);
            int marginY = (int)Math.Round(12 * scaleY);

            int targetX = _currentTaskbarEdge switch
            {
                TaskbarEdge.Left => mi.rcWork.Left + marginX,
                _ => mi.rcWork.Right - physW - marginX
            };
            int targetY = _currentTaskbarEdge switch
            {
                TaskbarEdge.Top => mi.rcWork.Top + marginY,
                _ => mi.rcWork.Bottom - physH - marginY
            };

            int maxX = Math.Max(mi.rcWork.Left + marginX, mi.rcWork.Right - physW - marginX);
            int maxY = Math.Max(mi.rcWork.Top + marginY, mi.rcWork.Bottom - physH - marginY);
            targetX = Math.Clamp(targetX, mi.rcWork.Left + marginX, maxX);
            targetY = Math.Clamp(targetY, mi.rcWork.Top + marginY, maxY);

            if (hwnd != IntPtr.Zero)
            {
                SetWindowPos(hwnd, IntPtr.Zero, targetX, targetY, 0, 0, SwpNoSize | SwpNoZOrder | SwpNoActivate);
            }
            else
            {
                Left = targetX / scaleX;
                Top = targetY / scaleY;
            }
            return;
        }

        _currentTaskbarEdge = TaskbarEdge.Bottom;
        var workArea = SystemParameters.WorkArea;
        double w = ActualWidth > 0 ? ActualWidth : Width;
        double h = ActualHeight > 0 ? ActualHeight : 340;
        Left = workArea.Right - w - 12;
        Top = workArea.Bottom - h - 12;
    }

    public void RefreshUi(bool force = false)
    {
        if (!IsVisible && !force)
        {
            StopAllProgressRings();
            return;
        }

        ApplyWifiStatusMessage(_latestWifiStatusMessage);
        ApplyTransferProgress(_latestTransferProgress);

        var conn = _client.ConnectionState;
        var st = _client.CurrentStatus;
        bool connected = conn == BleConnectionState.Connected;
        bool isLight = _isLightTheme;

        var primaryTextBrush = ResolveBrush("TextFillColorPrimaryBrush", () => isLight ? System.Windows.Media.Brushes.Black : System.Windows.Media.Brushes.White);
        var secondaryTextBrush = ResolveBrush("TextFillColorSecondaryBrush", () => isLight ? System.Windows.Media.Brushes.DimGray : System.Windows.Media.Brushes.LightGray);
        var cardBgBrush = ResolveBrush("CardBackgroundFillColorDefaultBrush", () => isLight ? FallbackLightCardBgBrush : FallbackDarkCardBgBrush);
        var cardStrokeBrush = ResolveBrush("ControlStrokeColorDefaultBrush", () => isLight ? FallbackLightCardStrokeBrush : FallbackDarkCardStrokeBrush);
        var subtleSecondaryBrush = ResolveBrush("SubtleFillColorSecondaryBrush", () => isLight ? FallbackLightSubtleSecondaryBrush : FallbackDarkSubtleSecondaryBrush);
        var accentPrimaryBrush = ResolveBrush("SystemAccentColorPrimaryBrush", static () => FallbackAccentPrimaryBrush);
        var accentSecondaryBrush = ResolveBrush("SystemAccentColorSecondaryBrush", static () => FallbackAccentSecondaryBrush);
        var textOnAccentBrush = ResolveBrush("TextOnAccentFillColorPrimaryBrush", static () => System.Windows.Media.Brushes.White);
        var dimBarBrush = ResolveBrush("ControlStrongFillColorDisabledBrush", () => isLight ? FallbackLightDimBarBrush : FallbackDarkDimBarBrush);
        var onAccentSubtleBrush = OnAccentSubtleBrush;

        // Top-left status badge: centered phone icon when disconnected; network tag + 4 signal bars when connected
        IconDisconnectedBadge.Visibility = connected ? Visibility.Collapsed : Visibility.Visible;
        GridSignalBadge.Visibility = connected ? Visibility.Visible : Visibility.Collapsed;

        int activeBars = connected ? Math.Clamp(st.SignalBars, 0, 4) : 0;
        Border[] bars = [Bar1, Bar2, Bar3, Bar4];
        for (int i = 0; i < bars.Length; i++)
        {
            bars[i].Background = i < activeBars ? primaryTextBrush : dimBarBrush;
        }
        TbNetTag.Text = connected ? st.MicroNetworkTag : "";

        // Header text
        TbDeviceName.Text = conn switch
        {
            BleConnectionState.Connected => string.IsNullOrWhiteSpace(_client.ConnectedDeviceName) ? "已连接手机" : _client.ConnectedDeviceName,
            BleConnectionState.Connecting => $"正在连接 {_client.ConnectedDeviceName}...",
            _ => "未连接手机"
        };

        TbSubStatus.Text = conn switch
        {
            BleConnectionState.Connected => _client.ConnectedDeviceCount > 1
                ? $"网络: {st.NetworkLabel}  ·  信号: {st.SignalBars}/4  ·  已连 {_client.ConnectedDeviceCount} 台"
                : $"网络: {st.NetworkLabel}  ·  信号: {st.SignalBars}/4",
            BleConnectionState.Connecting => "正在建立 BLE GATT 连接...",
            _ => _client.IsScanning
                ? "正在扫描附近的手机 BLE 服务..."
                : (_client.IsBackgroundScanning ? "正在扫描设备" : "点击“扫描设备”以连接手机")
        };

        if (connected && st.BatteryPercent >= 0)
        {
            IconBattery.Symbol = ResolveBatteryIcon(st.BatteryPercent, st.IsCharging);
            TbBattery.Text = st.IsCharging ? $"充电 {st.BatteryPercent}%" : $"{st.BatteryPercent}%";
            BdBattery.Visibility = Visibility.Visible;
        }
        else
        {
            BdBattery.Visibility = Visibility.Collapsed;
        }

        string displaySsid = !string.IsNullOrWhiteSpace(st.Ssid)
            ? st.Ssid
            : _settings.FallbackHotspotSsid;

        // Hotspot Tile & Quick Actions
        bool hotspotControllable = connected && !st.IsBasicMode;
        BtnHotspotTile.IsEnabled = hotspotControllable;
        BtnSendClipboard.IsEnabled = connected;
        BtnSendFile.IsEnabled = connected;
        BtnFindPhone.IsEnabled = connected;
        if (!connected && _isFindingPhone)
        {
            _isFindingPhone = false;
        }
        UpdateFindPhoneButtonVisual();

        if (!connected)
        {
            ApplyHotspotTileStyle(cardBgBrush, cardStrokeBrush, subtleSecondaryBrush, primaryTextBrush, secondaryTextBrush, subtleSecondaryBrush, secondaryTextBrush);
            SetProgressRingActive(ProgressHotspot, false);
            TbHotspotSubtitle.Text = "连接手机后可远程开关热点";
            TbHotspotStatePill.Text = "未连接";
        }
        else if (st.IsBasicMode)
        {
            ApplyHotspotTileStyle(cardBgBrush, cardStrokeBrush, subtleSecondaryBrush, primaryTextBrush, secondaryTextBrush, subtleSecondaryBrush, secondaryTextBrush);
            SetProgressRingActive(ProgressHotspot, false);
            TbHotspotSubtitle.Text = "手机端运行于基础模式下";
            TbHotspotStatePill.Text = "基础模式";
        }
        else if (st.IsTransitioning)
        {
            ApplyHotspotTileStyle(accentSecondaryBrush, accentSecondaryBrush, onAccentSubtleBrush, textOnAccentBrush, textOnAccentBrush, onAccentSubtleBrush, textOnAccentBrush);
            SetProgressRingActive(ProgressHotspot, true);
            ProgressHotspot.Foreground = textOnAccentBrush;
            TbHotspotSubtitle.Text = "正在同步热点状态...";
            TbHotspotStatePill.Text = "切换中";
        }
        else if (st.HotspotEnabled)
        {
            ApplyHotspotTileStyle(accentPrimaryBrush, accentPrimaryBrush, onAccentSubtleBrush, textOnAccentBrush, textOnAccentBrush, onAccentSubtleBrush, textOnAccentBrush);
            SetProgressRingActive(ProgressHotspot, false);
            TbHotspotSubtitle.Text = string.IsNullOrWhiteSpace(displaySsid) ? "便携式 Wi-Fi 热点共享中" : $"SSID: {displaySsid}";
            TbHotspotStatePill.Text = "已开启";
        }
        else
        {
            ApplyHotspotTileStyle(cardBgBrush, cardStrokeBrush, subtleSecondaryBrush, primaryTextBrush, secondaryTextBrush, subtleSecondaryBrush, secondaryTextBrush);
            SetProgressRingActive(ProgressHotspot, false);
            TbHotspotSubtitle.Text = string.IsNullOrWhiteSpace(displaySsid) ? "点击开启手机热点" : $"{displaySsid} · 点击开启";
            TbHotspotStatePill.Text = "已关闭";
        }

        if (conn == BleConnectionState.Connected &&
            _lastObservedConnState != BleConnectionState.Connected &&
            !_client.IsScanning)
        {
            _isDevicePanelExpanded = false;
        }
        else if (conn == BleConnectionState.Disconnected &&
                 _lastObservedConnState != BleConnectionState.Disconnected)
        {
            _isDevicePanelExpanded = true;
        }
        _lastObservedConnState = conn;

        // Scan / Disconnect buttons & empty-state consistency
        bool scanning = _client.IsScanning;
        IconScan.Visibility = scanning ? Visibility.Collapsed : Visibility.Visible;
        SetProgressRingActive(RingScan, scanning);
        TbScanLabel.Text = scanning ? "停止扫描" : "扫描设备";
        BtnDisconnect.Visibility = conn != BleConnectionState.Disconnected ? Visibility.Visible : Visibility.Collapsed;

        ApplyDevicePanelExpansionVisual(conn);
        RefreshDeviceList(force);

        // Footer note
        if (!string.IsNullOrWhiteSpace(_client.LastError))
        {
            TbFooterNote.Text = _client.LastError;
            BdFooterNote.Visibility = Visibility.Visible;
        }
        else
        {
            BdFooterNote.Visibility = Visibility.Collapsed;
        }
    }

    private static SymbolRegular ResolveBatteryIcon(int percent, bool isCharging)
    {
        if (isCharging) return SymbolRegular.BatteryCharge20;
        int level = (int)Math.Round(Math.Clamp(percent, 0, 100) / 10.0);
        return level switch
        {
            <= 0 => SymbolRegular.Battery020,
            1 => SymbolRegular.Battery120,
            2 => SymbolRegular.Battery220,
            3 => SymbolRegular.Battery320,
            4 => SymbolRegular.Battery420,
            5 => SymbolRegular.Battery520,
            6 => SymbolRegular.Battery620,
            7 => SymbolRegular.Battery720,
            8 => SymbolRegular.Battery820,
            9 => SymbolRegular.Battery920,
            _ => SymbolRegular.Battery1020
        };
    }

    private void ApplyHotspotTileStyle(
        System.Windows.Media.Brush background,
        System.Windows.Media.Brush border,
        System.Windows.Media.Brush iconBadgeBackground,
        System.Windows.Media.Brush titleForeground,
        System.Windows.Media.Brush subtitleForeground,
        System.Windows.Media.Brush pillBackground,
        System.Windows.Media.Brush pillForeground)
    {
        BtnHotspotTile.Background = background;
        BtnHotspotTile.BorderBrush = border;
        BdHotspotIcon.Background = iconBadgeBackground;
        IconHotspotTile.Foreground = titleForeground;
        TbHotspotTitle.Foreground = titleForeground;
        TbHotspotSubtitle.Foreground = subtitleForeground;
        BdHotspotPill.Background = pillBackground;
        TbHotspotStatePill.Foreground = pillForeground;
    }

    private System.Windows.Media.Brush ResolveBrush(string resourceKey, Func<System.Windows.Media.Brush> fallbackFactory)
    {
        return TryFindResource(resourceKey) as System.Windows.Media.Brush ?? fallbackFactory();
    }

    public void RefreshDeviceList(bool force = false)
    {
        if (!IsVisible && !force)
        {
            StopAllProgressRings();
            return;
        }

        var devices = _client.GetTargetDevices();
        LvDevices.ItemsSource = devices;
        UpdateEmptyDevicesState(devices.Count);
    }

    private void ApplyDevicePanelExpansionVisual(BleConnectionState conn)
    {
        BdDevicesContainer.Visibility = _isDevicePanelExpanded ? Visibility.Visible : Visibility.Collapsed;
        IconDevicesChevron.Symbol = _isDevicePanelExpanded
            ? SymbolRegular.ChevronUp20
            : SymbolRegular.ChevronDown20;
        TbDevicesSummary.Text = !_isDevicePanelExpanded && conn == BleConnectionState.Connected
            ? "已折叠 · 切换"
            : "";
    }

    private void UpdateEmptyDevicesState(int deviceCount)
    {
        bool empty = deviceCount == 0;
        SpEmptyDevices.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
        if (!empty)
        {
            SetProgressRingActive(RingEmptyScan, false);
            return;
        }

        bool scanning = _client.IsScanning;
        SetProgressRingActive(RingEmptyScan, _isDevicePanelExpanded && scanning);
        TbEmptyDevices.Text = scanning
            ? "正在搜索附近的手机 BLE 服务..."
            : (_client.IsBackgroundScanning
                ? "正在后台低功耗等待上次连接的手机，或点击“扫描设备”立即搜索"
                : "暂无发现设备，请点击“扫描设备”并确保手机端已开启 BLE 服务");
    }

    private async void BtnHotspotTile_Click(object sender, RoutedEventArgs e)
    {
        if (_client.ConnectionState != BleConnectionState.Connected || _client.CurrentStatus.IsBasicMode) return;
        BtnHotspotTile.IsEnabled = false;
        await _toggleHotspotAsync();
        BtnHotspotTile.IsEnabled = _client.ConnectionState == BleConnectionState.Connected && !_client.CurrentStatus.IsBasicMode;
    }

    private async void BtnSendClipboard_Click(object sender, RoutedEventArgs e)
    {
        if (_client.ConnectionState != BleConnectionState.Connected) return;
        await _sendClipboardAsync();
    }

    private async void BtnSendFile_Click(object sender, RoutedEventArgs e)
    {
        if (_client.ConnectionState != BleConnectionState.Connected) return;
        HideFlyout();
        await _sendFileAsync();
    }

    private async void BtnFindPhone_Click(object sender, RoutedEventArgs e)
    {
        if (_client.ConnectionState != BleConnectionState.Connected) return;
        await _toggleFindPhoneAsync();
    }

    private void BtnToggleDevices_Click(object sender, RoutedEventArgs e)
    {
        _isDevicePanelExpanded = !_isDevicePanelExpanded;
        ApplyDevicePanelExpansionVisual(_client.ConnectionState);
        if (_isDevicePanelExpanded)
        {
            RefreshDeviceList(force: true);
        }
        SyncProgressRings();
        UpdateLayout();
        PositionAboveTaskbar();
        SchedulePostLayoutReposition();
    }

    private void BtnScan_Click(object sender, RoutedEventArgs e)
    {
        if (_client.IsScanning)
        {
            _client.StopScan();
        }
        else
        {
            if (!_isDevicePanelExpanded)
            {
                _isDevicePanelExpanded = true;
                ApplyDevicePanelExpansionVisual(_client.ConnectionState);
            }
            _client.StartScan();
        }
    }

    private async void BtnDisconnect_Click(object sender, RoutedEventArgs e)
    {
        await _client.DisconnectAsync();
    }

    private async void BtnConnectItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button { Tag: DiscoveredBleDevice dev } && dev.CanConnect)
        {
            await _client.ConnectAsync(dev.Address, dev.DisplayTitle);
        }
    }

    private async void LvDevices_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (LvDevices.SelectedItem is DiscoveredBleDevice dev && dev.CanConnect)
        {
            await _client.ConnectAsync(dev.Address, dev.DisplayTitle);
        }
    }

    private void BtnSettings_Click(object sender, RoutedEventArgs e)
    {
        _openSettingsAction();
    }

    private void FlyoutWindow_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            HideFlyout();
        }
    }

    private void FlyoutWindow_DragOver(object sender, System.Windows.DragEventArgs e)
    {
        if (_client.ConnectionState == BleConnectionState.Connected &&
            e.Data.GetDataPresent(System.Windows.DataFormats.FileDrop) &&
            e.Data.GetData(System.Windows.DataFormats.FileDrop) is string[] files &&
            files.Any(File.Exists))
        {
            e.Effects = System.Windows.DragDropEffects.Copy;
        }
        else
        {
            e.Effects = System.Windows.DragDropEffects.None;
        }
        e.Handled = true;
    }

    private async void FlyoutWindow_Drop(object sender, System.Windows.DragEventArgs e)
    {
        if (_client.ConnectionState != BleConnectionState.Connected)
            return;

        if (e.Data.GetDataPresent(System.Windows.DataFormats.FileDrop) &&
            e.Data.GetData(System.Windows.DataFormats.FileDrop) is string[] files)
        {
            string? firstFile = files.FirstOrDefault(File.Exists);
            if (!string.IsNullOrWhiteSpace(firstFile))
            {
                await _sendDroppedFileAsync(firstFile);
            }
        }
    }

    private void BtnCancelTransfer_Click(object sender, RoutedEventArgs e)
    {
        _cancelTransferAction();
    }

    private void BtnExit_Click(object sender, RoutedEventArgs e)
    {
        _exitAction();
    }
}
