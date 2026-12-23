using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.IO;
using System.Windows.Media.Imaging;
using AirTether.Models;
using Microsoft.Win32;

namespace AirTether.Tray;

public static class TrayIconRenderer
{
    private const string PersonalizeKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";

    public static bool IsTaskbarLightTheme() => ReadPersonalizeBool("SystemUsesLightTheme");

    public static bool IsAppLightTheme() => ReadPersonalizeBool("AppsUseLightTheme");

    private static bool ReadPersonalizeBool(string valueName)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(PersonalizeKeyPath);
            if (key?.GetValue(valueName) is int raw)
            {
                return raw == 1;
            }
        }
        catch
        {
            // Fallback to dark theme when registry is inaccessible
        }
        return false;
    }

    public static BitmapSource RenderSignalIcon(
        BleConnectionState connectionState,
        HotspotStatus status,
        bool isLightTaskbar)
    {
        bool connected = connectionState == BleConnectionState.Connected;
        int activeBars = connected ? Math.Clamp(status.SignalBars, 0, 4) : 0;
        bool showErrorCross = !connected || status.NetworkType == NetworkType.None;
        bool showHotspotActiveDot = !showErrorCross && status.HotspotEnabled;

        const int size = 32;
        using var bmp = new Bitmap(size, size, PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        g.Clear(Color.Transparent);

        Color activeColor = isLightTaskbar ? Color.FromArgb(245, 0x1A, 0x1A, 0x1A) : Color.White;
        Color inactiveColor = isLightTaskbar
            ? Color.FromArgb(72, 0x1A, 0x1A, 0x1A)
            : Color.FromArgb(85, 255, 255, 255);

        using var activeBrush = new SolidBrush(activeColor);
        using var inactiveBrush = new SolidBrush(inactiveColor);

        // 4 Windows 11-style rounded pill bars on a 32x32 canvas
        float barWidth = 4.6f;
        float gap = 2.6f;
        float startX = 2.5f;
        float baselineY = 27.5f;
        float[] heights = [7f, 12f, 17.5f, 23f];

        for (int i = 0; i < 4; i++)
        {
            float x = startX + i * (barWidth + gap);
            float h = heights[i];
            float y = baselineY - h;
            using var path = CreateRoundedRectPath(new RectangleF(x, y, barWidth, h), barWidth / 2f);
            g.FillPath(i < activeBars ? activeBrush : inactiveBrush, path);
        }

        if (showErrorCross)
        {
            float badgeSize = 13.5f;
            float bx = size - badgeSize - 1f;
            float by = size - badgeSize - 1f;

            // Subtle cutout ring around badge for crisp separation on light & dark taskbars
            Color ringColor = isLightTaskbar
                ? Color.FromArgb(220, 243, 243, 243)
                : Color.FromArgb(220, 0x20, 0x20, 0x20);
            using var ringBrush = new SolidBrush(ringColor);
            g.FillEllipse(ringBrush, bx - 1.5f, by - 1.5f, badgeSize + 3f, badgeSize + 3f);

            using var badgeBrush = new SolidBrush(Color.FromArgb(255, 0xE8, 0x11, 0x23));
            g.FillEllipse(badgeBrush, bx, by, badgeSize, badgeSize);

            using var crossPen = new Pen(Color.White, 1.9f)
            {
                StartCap = LineCap.Round,
                EndCap = LineCap.Round
            };
            float inset = 3.8f;
            g.DrawLine(crossPen, bx + inset, by + inset, bx + badgeSize - inset, by + badgeSize - inset);
            g.DrawLine(crossPen, bx + badgeSize - inset, by + inset, bx + inset, by + badgeSize - inset);
        }
        else if (showHotspotActiveDot)
        {
            float dotSize = 10.5f;
            float dx = size - dotSize - 1.5f;
            float dy = size - dotSize - 1.5f;

            Color ringColor = isLightTaskbar
                ? Color.FromArgb(220, 243, 243, 243)
                : Color.FromArgb(220, 0x20, 0x20, 0x20);
            using var ringBrush = new SolidBrush(ringColor);
            g.FillEllipse(ringBrush, dx - 1.5f, dy - 1.5f, dotSize + 3f, dotSize + 3f);

            using var dotBrush = new SolidBrush(Color.FromArgb(255, 0x10, 0xB9, 0x81));
            g.FillEllipse(dotBrush, dx, dy, dotSize, dotSize);
        }

        return ConvertToFrozenBitmapSource(bmp);
    }

    public static BitmapSource RenderNetworkTextIcon(
        BleConnectionState connectionState,
        HotspotStatus status,
        string? customText,
        bool isLightTaskbar)
    {
        const int size = 32;
        using var bmp = new Bitmap(size, size, PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
        g.Clear(Color.Transparent);

        bool hasCustom = !string.IsNullOrWhiteSpace(customText);
        bool connected = connectionState == BleConnectionState.Connected;

        string text;
        Color fgColor;
        if (hasCustom)
        {
            text = customText!.Trim();
            fgColor = isLightTaskbar ? Color.FromArgb(245, 0x1A, 0x1A, 0x1A) : Color.White;
        }
        else if (!connected)
        {
            text = "--";
            fgColor = isLightTaskbar
                ? Color.FromArgb(145, 0x1A, 0x1A, 0x1A)
                : Color.FromArgb(170, 255, 255, 255);
        }
        else if (status.NetworkType == NetworkType.None)
        {
            text = "无";
            fgColor = isLightTaskbar
                ? Color.FromArgb(165, 0x1A, 0x1A, 0x1A)
                : Color.FromArgb(185, 255, 255, 255);
        }
        else
        {
            text = status.MicroNetworkTag;
            fgColor = isLightTaskbar ? Color.FromArgb(245, 0x1A, 0x1A, 0x1A) : Color.White;
        }

        float fontSize = text.Length switch
        {
            <= 1 => 23f,
            2 => 20f,
            3 => 14f,
            _ => 11f
        };

        using var font = CreateFluentUiFont(fontSize, text);
        using var sf = new StringFormat(StringFormat.GenericTypographic)
        {
            Alignment = StringAlignment.Center,
            LineAlignment = StringAlignment.Center,
            FormatFlags = StringFormatFlags.NoWrap
        };
        using var textBrush = new SolidBrush(fgColor);

        g.DrawString(text, font, textBrush, new RectangleF(0, 0, size, size), sf);
        return ConvertToFrozenBitmapSource(bmp);
    }

    private static Font CreateFluentUiFont(float fontSize, string text)
    {
        if (text.Any(c => c > 0x7F))
        {
            return new Font("Microsoft YaHei UI", fontSize, FontStyle.Bold, GraphicsUnit.Pixel);
        }

        try
        {
            using var family = new FontFamily("Segoe UI Variable Display");
            if (family.IsStyleAvailable(FontStyle.Bold))
            {
                return new Font(family, fontSize, FontStyle.Bold, GraphicsUnit.Pixel);
            }
        }
        catch
        {
            // Fallback to Segoe UI when Segoe UI Variable Display is unavailable
        }
        return new Font("Segoe UI", fontSize, FontStyle.Bold, GraphicsUnit.Pixel);
    }

    private static GraphicsPath CreateRoundedRectPath(RectangleF rect, float radius)
    {
        float d = Math.Min(radius * 2f, Math.Min(rect.Width, rect.Height));
        var path = new GraphicsPath();
        path.AddArc(rect.X, rect.Y, d, d, 180, 90);
        path.AddArc(rect.Right - d, rect.Y, d, d, 270, 90);
        path.AddArc(rect.Right - d, rect.Bottom - d, d, d, 0, 90);
        path.AddArc(rect.X, rect.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    private static BitmapSource ConvertToFrozenBitmapSource(Bitmap bmp)
    {
        using var ms = new MemoryStream();
        bmp.Save(ms, ImageFormat.Png);
        ms.Position = 0;

        var frame = BitmapFrame.Create(ms, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
        frame.Freeze();
        return frame;
    }
}
