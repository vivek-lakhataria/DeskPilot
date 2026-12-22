using System.Drawing;
using System.IO;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using DeskPilot.Core;

namespace DeskPilot.Windows;

public sealed class GdiScreenCapturer : IScreenCapture
{
    private const int MaxWidth = 1280;
    private const long JpegQuality = 70L;
    private const int ThumbWidth = 64;
    private const int ThumbHeight = 36;

    public ScreenFrame Capture()
    {
        var (left, top, width, height) = Win32InputExecutor.GetVirtualScreenBounds();
        if (width <= 0 || height <= 0)
            throw new InvalidOperationException("No screen bounds are available.");

        using var full = new Bitmap(width, height, PixelFormat.Format24bppRgb);
        using (var g = Graphics.FromImage(full))
        {
            IntPtr destDc = g.GetHdc();
            IntPtr screenDc = GetDC(IntPtr.Zero);
            try
            {
                bool ok = BitBlt(
                    destDc, 0, 0, width, height,
                    screenDc, left, top,
                    CopyPixelOperation.SourceCopy | CopyPixelOperation.CaptureBlt);
                if (!ok)
                    throw new InvalidOperationException("Windows screen capture failed.");
            }
            finally
            {
                ReleaseDC(IntPtr.Zero, screenDc);
                g.ReleaseHdc(destDc);
            }
        }

        double scale = Math.Min(1.0, MaxWidth / (double)width);
        int outWidth = Math.Max(1, (int)Math.Round(width * scale));
        int outHeight = Math.Max(1, (int)Math.Round(height * scale));

        using var scaled = new Bitmap(outWidth, outHeight, PixelFormat.Format24bppRgb);
        using (var g = Graphics.FromImage(scaled))
        {
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.SmoothingMode = SmoothingMode.HighQuality;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.DrawImage(full, 0, 0, outWidth, outHeight);
        }

        using var ms = new MemoryStream();
        SaveJpeg(scaled, ms, JpegQuality);
        var thumbprint = BuildThumbprint(scaled);

        var bounds = new FrameBounds(
            ImageWidth: outWidth,
            ImageHeight: outHeight,
            VirtualLeft: left,
            VirtualTop: top,
            VirtualWidth: width,
            VirtualHeight: height);

        return new ScreenFrame(ms.ToArray(), bounds, thumbprint);
    }

    /// <summary>
    /// Grayscale fingerprint (64x36 cell averages) used for change-gated
    /// settling and "done refused" verification. Built from the raw bitmap so
    /// JPEG noise never causes false changes.
    /// </summary>
    private static byte[] BuildThumbprint(Bitmap bitmap)
    {
        var rect = new Rectangle(0, 0, bitmap.Width, bitmap.Height);
        var data = bitmap.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
        try
        {
            int stride = data.Stride;
            var buffer = new byte[stride * bitmap.Height];
            Marshal.Copy(data.Scan0, buffer, 0, buffer.Length);

            var thumb = new byte[ThumbWidth * ThumbHeight];
            for (int ty = 0; ty < ThumbHeight; ty++)
            {
                int y0 = ty * bitmap.Height / ThumbHeight;
                int y1 = Math.Max(y0 + 1, (ty + 1) * bitmap.Height / ThumbHeight);
                int stepY = Math.Max(1, (y1 - y0) / 8);

                for (int tx = 0; tx < ThumbWidth; tx++)
                {
                    int x0 = tx * bitmap.Width / ThumbWidth;
                    int x1 = Math.Max(x0 + 1, (tx + 1) * bitmap.Width / ThumbWidth);
                    int stepX = Math.Max(1, (x1 - x0) / 8);

                    long sum = 0;
                    int count = 0;
                    for (int y = y0; y < y1; y += stepY)
                    {
                        int row = y * stride;
                        for (int x = x0; x < x1; x += stepX)
                        {
                            int i = row + x * 3;
                            int b = buffer[i];
                            int g = buffer[i + 1];
                            int r = buffer[i + 2];
                            sum += (r * 299 + g * 587 + b * 114) / 1000;
                            count++;
                        }
                    }

                    thumb[ty * ThumbWidth + tx] = (byte)(count > 0 ? sum / count : 0);
                }
            }

            return thumb;
        }
        finally
        {
            bitmap.UnlockBits(data);
        }
    }

    private static void SaveJpeg(Bitmap bitmap, Stream stream, long quality)
    {
        var encoder = Array.Find(ImageCodecInfo.GetImageEncoders(), e => e.FormatID == ImageFormat.Jpeg.Guid);
        if (encoder is null)
        {
            bitmap.Save(stream, ImageFormat.Jpeg);
            return;
        }

        var parameters = new EncoderParameters(1);
        parameters.Param[0] = new EncoderParameter(Encoder.Quality, quality);
        bitmap.Save(stream, encoder, parameters);
    }

    [DllImport("user32.dll")]
    private static extern IntPtr GetDC(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern bool BitBlt(
        IntPtr hdcDest, int xDest, int yDest, int width, int height,
        IntPtr hdcSrc, int xSrc, int ySrc, CopyPixelOperation rop);
}
