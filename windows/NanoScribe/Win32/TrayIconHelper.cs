using System.Drawing;
using System.Drawing.Drawing2D;

namespace NanoScribe.Win32;

/// <summary>
/// Generates a crisp 32x32 NanoScribe cyan/blue circular emblem icon for the Windows system tray.
/// </summary>
public static class TrayIconHelper
{
    public static Icon CreateNanoScribeIcon()
    {
        try
        {
            string? exe = Environment.ProcessPath;
            if (!string.IsNullOrEmpty(exe))
            {
                var associated = Icon.ExtractAssociatedIcon(exe);
                if (associated != null) return associated;
            }
        }
        catch { }

        using var bmp = new Bitmap(32, 32);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(Color.Transparent);

        // Dark circular background
        using (var bg = new SolidBrush(Color.FromArgb(240, 17, 24, 34)))
        {
            g.FillEllipse(bg, 1, 1, 29, 29);
        }

        // Cyan outer ring
        using (var ring = new Pen(Color.FromArgb(255, 30, 227, 255), 2.2f))
        {
            g.DrawArc(ring, 2.5f, 2.5f, 27, 27, 155, 130);
            g.DrawArc(ring, 2.5f, 2.5f, 27, 27, -25, 130);
        }

        // Deep blue inner arc accents
        using (var darkArc = new Pen(Color.FromArgb(255, 13, 110, 158), 1.6f))
        {
            g.DrawArc(darkArc, 2.5f, 2.5f, 27, 27, 300, 45);
            g.DrawArc(darkArc, 2.5f, 2.5f, 27, 27, 120, 45);
        }

        // Center waveform bars
        using var waveBrush = new SolidBrush(Color.FromArgb(255, 30, 227, 255));
        float[] heights = { 6f, 12f, 17f, 10f, 14f };
        float startX = 8.5f;
        for (int i = 0; i < heights.Length; i++)
        {
            float h = heights[i];
            g.FillRectangle(waveBrush, startX + i * 3.2f, 16f - h / 2f, 2.0f, h);
        }

        IntPtr hIcon = bmp.GetHicon();
        return Icon.FromHandle(hIcon);
    }
}
