namespace DeskPilot.Core;

public static class LaunchTarget
{
    public static string Normalize(string target)
    {
        var trimmed = target.Trim();
        if (IsHttpUrl(trimmed))
            return trimmed;

        // Preserve non-http schemes as-is so SafetyGate can reject them.
        if (trimmed.Contains("://", StringComparison.Ordinal))
            return trimmed;

        if (!trimmed.Contains(' ') && trimmed.Contains('.') && !trimmed.StartsWith('.') && !trimmed.EndsWith('.'))
            return "https://" + trimmed;

        return trimmed.ToLowerInvariant();
    }

    public static bool IsWebUrl(string target) =>
        IsHttpUrl(target) &&
        Uri.TryCreate(target, UriKind.Absolute, out var uri) &&
        (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps) &&
        !string.IsNullOrWhiteSpace(uri.Host);

    public static bool HasUnsupportedScheme(string target) =>
        !IsHttpUrl(target) &&
        !target.Contains(' ') &&
        target.Contains("://") &&
        !target.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
        !target.StartsWith("https://", StringComparison.OrdinalIgnoreCase);

    private static bool IsHttpUrl(string target) =>
        target.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
        target.StartsWith("https://", StringComparison.OrdinalIgnoreCase);
}
