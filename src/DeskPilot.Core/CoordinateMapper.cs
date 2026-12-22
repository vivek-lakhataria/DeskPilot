namespace DeskPilot.Core;

public readonly record struct FrameBounds(
    int ImageWidth,
    int ImageHeight,
    int VirtualLeft,
    int VirtualTop,
    int VirtualWidth,
    int VirtualHeight);

public readonly record struct ScreenPoint(int X, int Y);

public static class CoordinateMapper
{
    public static ScreenPoint MapFromImage(int imageX, int imageY, FrameBounds bounds)
    {
        double scaleX = bounds.VirtualWidth / (double)Math.Max(1, bounds.ImageWidth);
        double scaleY = bounds.VirtualHeight / (double)Math.Max(1, bounds.ImageHeight);

        int rawX = bounds.VirtualLeft + (int)Math.Round(imageX * scaleX);
        int rawY = bounds.VirtualTop + (int)Math.Round(imageY * scaleY);

        int clampedX = Math.Clamp(rawX, bounds.VirtualLeft, bounds.VirtualLeft + bounds.VirtualWidth - 1);
        int clampedY = Math.Clamp(rawY, bounds.VirtualTop, bounds.VirtualTop + bounds.VirtualHeight - 1);

        return new ScreenPoint(clampedX, clampedY);
    }

    public static ScreenPoint MapFromNormalized1000(int normX, int normY, FrameBounds bounds)
    {
        int imgX = (int)Math.Round(Math.Clamp(normX, 0, 1000) / 1000.0 * bounds.ImageWidth);
        int imgY = (int)Math.Round(Math.Clamp(normY, 0, 1000) / 1000.0 * bounds.ImageHeight);
        return MapFromImage(imgX, imgY, bounds);
    }
}
