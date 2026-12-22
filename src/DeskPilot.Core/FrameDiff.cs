namespace DeskPilot.Core;

/// <summary>Compares small grayscale frame thumbnails (0..255 per cell).</summary>
public static class FrameDiff
{
    /// <summary>
    /// Mean absolute difference (0..255 per thumbnail cell) that counts as a
    /// visible change. Thumbnails are computed from the raw screen bitmap, not
    /// from the JPEG, so a low threshold still ignores compression noise while
    /// catching a short line of newly typed text.
    /// </summary>
    public const double ChangeThreshold = 0.03;

    public static bool CanCompare(byte[]? a, byte[]? b) =>
        a is { Length: > 0 } && b is { Length: > 0 } && a.Length == b.Length;

    public static double MeanAbsolute(byte[]? a, byte[]? b)
    {
        if (!CanCompare(a, b))
            return double.NaN;

        var first = a!;
        var second = b!;
        long sum = 0;
        for (int i = 0; i < first.Length; i++)
            sum += Math.Abs(first[i] - second[i]);

        return sum / (double)first.Length;
    }

    /// <summary>True when both thumbnails exist and differ visibly.</summary>
    public static bool HasChanged(byte[]? before, byte[]? after, double threshold = ChangeThreshold)
    {
        double diff = MeanAbsolute(before, after);
        return !double.IsNaN(diff) && diff >= threshold;
    }
}
