using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Security;
using System.Text.Json;
using AirTether.Models;
using Windows.Data.Xml.Dom;
using Windows.Foundation;
using Windows.UI.Notifications;

namespace AirTether.Services;

public sealed class IncomingCallNotifier
{
    private const string AppId = "AirTether.App";
    private const string ToastTag = "incoming_call";
    private const string ToastGroup = "calls";

    private readonly BleHotspotClient _client;
    private readonly string _avatarPath;
    private ToastNotifier? _toastNotifier;
    private Action? _detachActiveCallToast;
    private bool _toastRegistered;
    private readonly Dictionary<ulong, string> _lastRingingByDevice = new();
    private ulong? _activeCallAddress;

    public IncomingCallNotifier(BleHotspotClient client)
    {
        _client = client;
        var dir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "AirTether");
        Directory.CreateDirectory(dir);
        _avatarPath = Path.Combine(dir, "default_avatar.png");

        EnsureDefaultAvatar(_avatarPath);
        _toastRegistered = EnsureStartMenuShortcut();
    }

    public void HandleCallState(CallInfo call, string deviceName, ulong? sourceAddress = null)
    {
        ulong key = sourceAddress ?? 0;
        if (call.State == CallState.Ringing)
        {
            string number = string.IsNullOrWhiteSpace(call.PhoneNumber) ? "未知号码" : call.PhoneNumber;
            if (_lastRingingByDevice.TryGetValue(key, out var prev) && prev == number)
            {
                return;
            }
            _lastRingingByDevice[key] = number;
            _activeCallAddress = sourceAddress;
            ShowIncomingCallToast(number, call.ContactName, deviceName, sourceAddress);
        }
        else
        {
            _lastRingingByDevice.Remove(key);
            if (_activeCallAddress == sourceAddress || _lastRingingByDevice.Count == 0)
            {
                _activeCallAddress = null;
                DismissCallToast();
            }
        }
    }

    private void ShowIncomingCallToast(string phoneNumber, string contactName, string deviceName, ulong? sourceAddress)
    {
        if (!_toastRegistered)
        {
            _toastRegistered = EnsureStartMenuShortcut();
        }

        try
        {
            string title = string.IsNullOrWhiteSpace(contactName) ? "手机来电" : EscapeXmlSafe(contactName);
            string escapedNumber = EscapeXmlSafe(phoneNumber);
            string escapedDevice = EscapeXmlSafe(string.IsNullOrWhiteSpace(deviceName) ? "手机" : deviceName);
            string avatarUri = new Uri(_avatarPath).AbsoluteUri;

            string xmlString = $"""
                <toast scenario="incomingCall">
                    <visual>
                        <binding template="ToastGeneric">
                            <text>{title}</text>
                            <text>{escapedNumber}</text>
                            <text placement="attribution">来自 {escapedDevice}</text>
                            <image placement="appLogoOverride" hint-crop="circle" src="{avatarUri}"/>
                        </binding>
                    </visual>
                    <audio src="ms-winsoundevent:Notification.Looping.Call" loop="true"/>
                    <actions>
                        <action content="拒接" arguments="action=reject" activationType="foreground"/>
                        <action content="静音" arguments="action=silence" activationType="foreground"/>
                    </actions>
                </toast>
                """;

            var xmlDoc = new XmlDocument();
            xmlDoc.LoadXml(xmlString);

            var toast = new ToastNotification(xmlDoc)
            {
                Tag = ToastTag,
                Group = ToastGroup
            };

            Interlocked.Exchange(ref _detachActiveCallToast, null)?.Invoke();
            _detachActiveCallToast = AttachToastHandlers(toast, async (_, args) =>
            {
                if (args is ToastActivatedEventArgs activatedArgs)
                {
                    if (activatedArgs.Arguments.Contains("action=reject", StringComparison.Ordinal))
                    {
                        await _client.SendCommandAsync(BleCommand.CallReject, sourceAddress);
                        DismissCallToast();
                    }
                    else if (activatedArgs.Arguments.Contains("action=silence", StringComparison.Ordinal))
                    {
                        await _client.SendCommandAsync(BleCommand.CallSilence, sourceAddress);
                    }
                }
            }, detachOnActivate: false);

            GetToastNotifier().Show(toast);
        }
        catch
        {
            // Ignore toast errors if notifications are disabled by OS policy
        }
    }

    public void DismissCallToast()
    {
        Interlocked.Exchange(ref _detachActiveCallToast, null)?.Invoke();
        try
        {
            ToastNotificationManager.History.Remove(ToastTag, ToastGroup, AppId);
        }
        catch
        {
            // Ignore
        }
    }

    public void ShowMirroredNotification(string notifKey, string appName, string title, string body, string deviceName, ulong? sourceAddress = null)
    {
        EnsureRegistered();
        try
        {
            string header = string.IsNullOrWhiteSpace(appName) ? "手机通知" : EscapeXmlSafe(appName);
            string escTitle = EscapeXmlSafe(string.IsNullOrWhiteSpace(title) ? appName : title);
            string escBody = EscapeXmlSafe(body);
            string escDevice = EscapeXmlSafe(string.IsNullOrWhiteSpace(deviceName) ? "手机" : deviceName);

            string xmlString = $"""
                <toast>
                    <visual>
                        <binding template="ToastGeneric">
                            <text>{escTitle}</text>
                            <text>{escBody}</text>
                            <text placement="attribution">{header} · 来自 {escDevice}</text>
                        </binding>
                    </visual>
                    <actions>
                        <action content="忽略并清除手机通知" arguments="action=dismiss_notif" activationType="foreground"/>
                    </actions>
                </toast>
                """;

            var xmlDoc = new XmlDocument();
            xmlDoc.LoadXml(xmlString);
            var toast = new ToastNotification(xmlDoc);
            AttachToastHandlers(toast, async (_, args) =>
            {
                if (args is ToastActivatedEventArgs act &&
                    act.Arguments.Contains("action=dismiss_notif", StringComparison.Ordinal) &&
                    !string.IsNullOrWhiteSpace(notifKey))
                {
                    string json = JsonSerializer.Serialize(new { t = "notif_dismiss", key = notifKey });
                    await _client.SendEventJsonAsync(json, sourceAddress);
                }
            }, detachOnActivate: true);

            GetToastNotifier().Show(toast);
        }
        catch
        {
            // Ignore
        }
    }

    public void ShowBatteryAlert(string title, string body, string deviceName)
    {
        EnsureRegistered();
        try
        {
            string escTitle = EscapeXmlSafe(title);
            string escBody = EscapeXmlSafe(body);
            string escDevice = EscapeXmlSafe(string.IsNullOrWhiteSpace(deviceName) ? "手机" : deviceName);

            string xmlString = $"""
                <toast>
                    <visual>
                        <binding template="ToastGeneric">
                            <text>{escTitle}</text>
                            <text>{escBody}</text>
                            <text placement="attribution">电量提醒 · 来自 {escDevice}</text>
                        </binding>
                    </visual>
                </toast>
                """;

            var xmlDoc = new XmlDocument();
            xmlDoc.LoadXml(xmlString);
            GetToastNotifier().Show(new ToastNotification(xmlDoc));
        }
        catch
        {
            // Ignore
        }
    }

    public void ShowClipboardToast(string text, bool isUrl, string deviceName)
    {
        EnsureRegistered();
        try
        {
            string escTitle = isUrl ? "收到手机网页链接（已复制）" : "已同步手机剪贴板";
            string preview = text.Length > 140 ? text[..140] + "..." : text;
            string escBody = EscapeXmlSafe(preview);
            string escDevice = EscapeXmlSafe(string.IsNullOrWhiteSpace(deviceName) ? "手机" : deviceName);

            string actionsXml = isUrl
                ? """<actions><action content="在浏览器中打开" arguments="action=open_url" activationType="foreground"/></actions>"""
                : "";

            string xmlString = $"""
                <toast>
                    <visual>
                        <binding template="ToastGeneric">
                            <text>{escTitle}</text>
                            <text>{escBody}</text>
                            <text placement="attribution">接力 · 来自 {escDevice}</text>
                        </binding>
                    </visual>
                    {actionsXml}
                </toast>
                """;

            var xmlDoc = new XmlDocument();
            xmlDoc.LoadXml(xmlString);
            var toast = new ToastNotification(xmlDoc);
            if (isUrl)
            {
                AttachToastHandlers(toast, (_, _) =>
                {
                    try
                    {
                        Process.Start(new ProcessStartInfo(text) { UseShellExecute = true });
                    }
                    catch
                    {
                        // Ignore
                    }
                }, detachOnActivate: true);
            }
            GetToastNotifier().Show(toast);
        }
        catch
        {
            // Ignore
        }
    }

    public void ShowOtpToast(string code, string appName, string preview, string deviceName, Action<string> onRecopy)
    {
        EnsureRegistered();
        try
        {
            string escCode = EscapeXmlSafe(code);
            string escApp = EscapeXmlSafe(string.IsNullOrWhiteSpace(appName) ? "短信" : appName);
            string escDevice = EscapeXmlSafe(string.IsNullOrWhiteSpace(deviceName) ? "手机" : deviceName);
            string bodyText = string.IsNullOrWhiteSpace(preview)
                ? "可直接按 Ctrl+V 粘贴使用"
                : (preview.Length > 120 ? preview[..120] + "..." : preview);
            string escBody = EscapeXmlSafe(bodyText);

            string xmlString = $"""
                <toast>
                    <visual>
                        <binding template="ToastGeneric">
                            <text>已复制验证码：{escCode}</text>
                            <text>{escBody}</text>
                            <text placement="attribution">验证码秒传 · {escApp} · 来自 {escDevice}</text>
                        </binding>
                    </visual>
                    <actions>
                        <action content="再次复制 ({escCode})" arguments="action=recopy_otp" activationType="foreground"/>
                    </actions>
                </toast>
                """;

            var xmlDoc = new XmlDocument();
            xmlDoc.LoadXml(xmlString);
            var toast = new ToastNotification(xmlDoc);
            toast.Activated += (_, _) => onRecopy(code);
            ToastNotificationManager.CreateToastNotifier(AppId).Show(toast);
        }
        catch
        {
            // Ignore
        }
    }

    public void ShowFileTransferToast(string title, string body, string? folderToOpen = null)
    {
        EnsureRegistered();
        try
        {
            string escTitle = EscapeXmlSafe(title);
            string escBody = EscapeXmlSafe(body);
            string actionsXml = !string.IsNullOrWhiteSpace(folderToOpen)
                ? """<actions><action content="打开保存文件夹" arguments="action=open_folder" activationType="foreground"/></actions>"""
                : "";

            string xmlString = $"""
                <toast>
                    <visual>
                        <binding template="ToastGeneric">
                            <text>{escTitle}</text>
                            <text>{escBody}</text>
                            <text placement="attribution">AirTether 无网快传</text>
                        </binding>
                    </visual>
                    {actionsXml}
                </toast>
                """;

            var xmlDoc = new XmlDocument();
            xmlDoc.LoadXml(xmlString);
            var toast = new ToastNotification(xmlDoc);
            if (!string.IsNullOrWhiteSpace(folderToOpen))
            {
                AttachToastHandlers(toast, (_, _) =>
                {
                    try
                    {
                        Process.Start(new ProcessStartInfo("explorer.exe", folderToOpen) { UseShellExecute = true });
                    }
                    catch
                    {
                        // Ignore
                    }
                }, detachOnActivate: true);
            }
            GetToastNotifier().Show(toast);
        }
        catch
        {
            // Ignore
        }
    }

    private ToastNotifier GetToastNotifier()
    {
        return _toastNotifier ??= ToastNotificationManager.CreateToastNotifier(AppId);
    }

    private static Action AttachToastHandlers(
        ToastNotification toast,
        TypedEventHandler<ToastNotification, object> onActivated,
        bool detachOnActivate)
    {
        int detached = 0;
        TypedEventHandler<ToastNotification, object>? activatedWrapper = null;
        TypedEventHandler<ToastNotification, ToastDismissedEventArgs>? onDismissed = null;
        TypedEventHandler<ToastNotification, ToastFailedEventArgs>? onFailed = null;

        void Detach()
        {
            if (Interlocked.Exchange(ref detached, 1) != 0) return;
            try
            {
                if (activatedWrapper is not null) toast.Activated -= activatedWrapper;
                if (onDismissed is not null) toast.Dismissed -= onDismissed;
                if (onFailed is not null) toast.Failed -= onFailed;
            }
            catch
            {
                // Ignore if WinRT object is already torn down
            }
        }

        activatedWrapper = (sender, args) =>
        {
            if (detachOnActivate)
            {
                Detach();
            }
            onActivated(sender, args);
        };
        onDismissed = (_, _) => Detach();
        onFailed = (_, _) => Detach();

        toast.Activated += activatedWrapper;
        toast.Dismissed += onDismissed;
        toast.Failed += onFailed;
        return Detach;
    }

    private void EnsureRegistered()
    {
        if (!_toastRegistered)
        {
            _toastRegistered = EnsureStartMenuShortcut();
        }
    }

    private static string EscapeXmlSafe(string? input)
    {
        if (string.IsNullOrEmpty(input)) return "";
        var sb = new System.Text.StringBuilder(input.Length);
        foreach (char c in input)
        {
            if (c == '\t' || c == '\n' || c == '\r' || c >= 0x20)
            {
                sb.Append(c);
            }
        }
        return SecurityElement.Escape(sb.ToString()) ?? "";
    }

    private static void EnsureDefaultAvatar(string path)
    {
        if (File.Exists(path)) return;

        const int size = 128;
        using var bmp = new Bitmap(size, size, PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(Color.Transparent);

        // Windows Fluent / Win10 default slate-blue circular contact avatar
        using var bgBrush = new SolidBrush(Color.FromArgb(255, 0x2B, 0x6C, 0xB0));
        g.FillEllipse(bgBrush, 2, 2, size - 4, size - 4);

        using var fgBrush = new SolidBrush(Color.FromArgb(245, 255, 255, 255));
        // Head
        g.FillEllipse(fgBrush, 44, 28, 40, 40);
        // Shoulders (clipped inside circle)
        using var clipPath = new GraphicsPath();
        clipPath.AddEllipse(2, 2, size - 4, size - 4);
        g.SetClip(clipPath);
        g.FillEllipse(fgBrush, 24, 76, 80, 64);
        g.ResetClip();

        bmp.Save(path, ImageFormat.Png);
    }

    private static bool EnsureStartMenuShortcut()
    {
        try
        {
            SetCurrentProcessExplicitAppUserModelID(AppId);

            string? exePath = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(exePath)) return false;

            string shortcutPath = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "Microsoft", "Windows", "Start Menu", "Programs", "AirTether.lnk");

            if (File.Exists(shortcutPath) && IsShortcutUpToDate(shortcutPath, exePath))
            {
                return true;
            }

            object? shellLinkObj = null;
            try
            {
                shellLinkObj = new CShellLink();
                var shellLink = (IShellLinkW)shellLinkObj;
                shellLink.SetPath(exePath);
                shellLink.SetWorkingDirectory(Path.GetDirectoryName(exePath) ?? "");
                shellLink.SetIconLocation(exePath, 0);

                var propStore = (IPropertyStore)shellLinkObj;
                var key = new PropertyKey(new Guid("9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3"), 5); // System.AppUserModel.ID
                var propVar = new PropVariant(AppId);
                try
                {
                    propStore.SetValue(ref key, ref propVar);
                    propStore.Commit();
                }
                finally
                {
                    propVar.Dispose();
                }

                var persistFile = (IPersistFile)shellLinkObj;
                persistFile.Save(shortcutPath, true);
                return true;
            }
            finally
            {
                if (shellLinkObj is not null)
                {
                    Marshal.FinalReleaseComObject(shellLinkObj);
                }
            }
        }
        catch
        {
            return false;
        }
    }

    private static bool IsShortcutUpToDate(string shortcutPath, string expectedExePath)
    {
        object? shellLinkObj = null;
        try
        {
            shellLinkObj = new CShellLink();
            var persistFile = (IPersistFile)shellLinkObj;
            persistFile.Load(shortcutPath, 0); // STGM_READ

            var shellLink = (IShellLinkW)shellLinkObj;
            var pathBuf = new System.Text.StringBuilder(260);
            shellLink.GetPath(pathBuf, pathBuf.Capacity, IntPtr.Zero, 0);
            string existingTarget = pathBuf.ToString();
            if (string.IsNullOrWhiteSpace(existingTarget)) return false;

            string normalizedExisting = Path.GetFullPath(existingTarget);
            string normalizedExpected = Path.GetFullPath(expectedExePath);
            if (!string.Equals(normalizedExisting, normalizedExpected, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            var propStore = (IPropertyStore)shellLinkObj;
            var key = new PropertyKey(new Guid("9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3"), 5); // System.AppUserModel.ID
            propStore.GetValue(ref key, out var existingProp);
            try
            {
                string? existingAppId = existingProp.GetString();
                return string.Equals(existingAppId, AppId, StringComparison.Ordinal);
            }
            finally
            {
                existingProp.Dispose();
            }
        }
        catch
        {
            return false;
        }
        finally
        {
            if (shellLinkObj is not null)
            {
                Marshal.FinalReleaseComObject(shellLinkObj);
            }
        }
    }

    [DllImport("shell32.dll", SetLastError = true)]
    private static extern int SetCurrentProcessExplicitAppUserModelID([MarshalAs(UnmanagedType.LPWStr)] string appId);

    [DllImport("ole32.dll")]
    private static extern int PropVariantClear(ref PropVariant pvar);

    [ComImport, Guid("00021401-0000-0000-C000-000000000046")]
    private class CShellLink { }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("000214F9-0000-0000-C000-000000000046")]
    private interface IShellLinkW
    {
        void GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] System.Text.StringBuilder pszFile, int cchMaxPath, IntPtr pfd, uint fFlags);
        void GetIDList(out IntPtr ppidl);
        void SetIDList(IntPtr pidl);
        void GetDescription([Out, MarshalAs(UnmanagedType.LPWStr)] System.Text.StringBuilder pszName, int cchMaxName);
        void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string pszName);
        void GetWorkingDirectory([Out, MarshalAs(UnmanagedType.LPWStr)] System.Text.StringBuilder pszDir, int cchMaxPath);
        void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string pszDir);
        void GetArguments([Out, MarshalAs(UnmanagedType.LPWStr)] System.Text.StringBuilder pszArgs, int cchMaxPath);
        void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string pszArgs);
        void GetHotkey(out short pwHotkey);
        void SetHotkey(short wHotkey);
        void GetShowCmd(out int piShowCmd);
        void SetShowCmd(int iShowCmd);
        void GetIconLocation([Out, MarshalAs(UnmanagedType.LPWStr)] System.Text.StringBuilder pszIconPath, int cchIconPath, out int piIcon);
        void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string pszIconPath, int iIcon);
        void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string pszPathRel, uint dwReserved);
        void Resolve(IntPtr hwnd, uint fFlags);
        void SetPath([MarshalAs(UnmanagedType.LPWStr)] string pszFile);
    }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99")]
    private interface IPropertyStore
    {
        void GetCount(out uint cProps);
        void GetAt(uint iProp, out PropertyKey pkey);
        void GetValue(ref PropertyKey key, out PropVariant pv);
        void SetValue(ref PropertyKey key, ref PropVariant pv);
        void Commit();
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct PropertyKey
    {
        public Guid fmtid;
        public uint pid;

        public PropertyKey(Guid fmtid, uint pid)
        {
            this.fmtid = fmtid;
            this.pid = pid;
        }
    }

    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private struct PropVariant : IDisposable
    {
        private const ushort VtLpWstr = 31;

        [FieldOffset(0)] private ushort vt;
        [FieldOffset(8)] private IntPtr pwszVal;

        public PropVariant(string value)
        {
            vt = VtLpWstr;
            pwszVal = Marshal.StringToCoTaskMemUni(value);
        }

        public readonly string? GetString()
        {
            return vt == VtLpWstr && pwszVal != IntPtr.Zero
                ? Marshal.PtrToStringUni(pwszVal)
                : null;
        }

        public void Dispose()
        {
            if (vt != 0 || pwszVal != IntPtr.Zero)
            {
                _ = PropVariantClear(ref this);
                vt = 0;
                pwszVal = IntPtr.Zero;
            }
        }
    }
}
