using System.Text.RegularExpressions;

namespace DeskPilot.Core;

public enum SafetyVerdict { Allow, Confirm, Block }

public sealed record SafetyResult(SafetyVerdict Verdict, string Reason);

public sealed class SafetyGate
{
    public const int MaxTypeCharacters = 1000;

    private static readonly HashSet<string> AllowedApplications = new(StringComparer.OrdinalIgnoreCase)
    {
        "notepad", "calculator", "calc", "paint", "explorer",
        "chrome", "msedge", "edge", "firefox", "brave"
    };

    private static readonly string[] BlockedTextPatterns =
    [
        "rm -rf", "rm -fr", "format ", "format c:", "del /f", "del /q", "del /s",
        "rd /s", "rmdir /s", "shutdown", "reg delete", "reg add",
        "powershell -enc", "powershell -e", "invoke-expression", "remove-item -recurse",
        "bcdedit", "vssadmin delete", "diskpart", "cipher /w", ":(){ :|:& };:"
    ];

    private static readonly HashSet<string> ConfirmKeyChords = new(StringComparer.OrdinalIgnoreCase)
    {
        "alt+f4", "ctrl+w", "ctrl+shift+w", "ctrl+q",
        "ctrl+shift+delete", "ctrl+alt+delete",
        "win+r", "win+x", "shift+delete"
    };

    public SafetyResult Evaluate(AgentCommand command) => command switch
    {
        RejectedCommand r => new(SafetyVerdict.Block, r.Reason),
        TypeCommand t => EvaluateText(t.Text),
        PressCommand p => EvaluateKeys(p.Keys),
        LaunchCommand l => EvaluateLaunch(l.Application),
        _ => new(SafetyVerdict.Allow, "Safe action")
    };

    private static SafetyResult EvaluateLaunch(string application)
    {
        if (string.IsNullOrWhiteSpace(application))
            return new(SafetyVerdict.Block, "No application or URL was given");

        if (LaunchTarget.IsWebUrl(application))
            return new(SafetyVerdict.Allow, $"Allowed web URL '{Shorten(application)}'");

        if (LaunchTarget.HasUnsupportedScheme(application))
            return new(SafetyVerdict.Block, $"URL scheme is not allowed: '{Shorten(application)}'");

        return AllowedApplications.Contains(application.Trim())
            ? new(SafetyVerdict.Allow, $"Allowed application '{application.Trim()}'")
            : new(SafetyVerdict.Block, $"Application '{Shorten(application)}' is not on the launch allowlist");
    }

    private static SafetyResult EvaluateText(string text)
    {
        if (text.Length > MaxTypeCharacters)
        {
            return new SafetyResult(
                SafetyVerdict.Block,
                $"Text is too long to type in one command ({text.Length} characters; max {MaxTypeCharacters})");
        }

        // Collapse whitespace and lowercase so "rm   -rf" or "PowerShell  -Enc" cannot slip past.
        var normalized = Regex.Replace(text, @"\s+", " ").ToLowerInvariant();
        foreach (var pattern in BlockedTextPatterns)
        {
            if (normalized.Contains(pattern, StringComparison.Ordinal))
                return new SafetyResult(SafetyVerdict.Block, $"Blocked dangerous text pattern: '{pattern.Trim()}'");
        }

        return new SafetyResult(SafetyVerdict.Allow, "Safe text");
    }

    private static SafetyResult EvaluateKeys(IReadOnlyList<string> keys)
    {
        if (keys.Count == 0)
            return new SafetyResult(SafetyVerdict.Block, "No key was given");

        var canonical = new List<string>(keys.Count);
        foreach (var key in keys)
        {
            if (!KeyNames.TryGetVirtualKey(key, out _))
                return new SafetyResult(SafetyVerdict.Block, $"Unknown key '{Shorten(key)}'");
            canonical.Add(KeyNames.Canonicalize(key)!);
        }

        var chord = NormalizeChord(canonical);
        if (ConfirmKeyChords.Contains(chord))
            return new SafetyResult(SafetyVerdict.Confirm, $"Shortcut '{chord}' needs confirmation because it can quit, close, or run a command");

        return new SafetyResult(SafetyVerdict.Allow, "Safe shortcut");
    }

    /// <summary>Orders modifiers (ctrl, shift, alt, win) before the main key so
    /// "shift+ctrl+w" and "ctrl+shift+w" compare equal.</summary>
    private static string NormalizeChord(IReadOnlyList<string> keys)
    {
        var modifiers = keys.Where(k => KeyNames.Modifiers.Contains(k))
            .OrderBy(k => k switch { "ctrl" => 0, "shift" => 1, "alt" => 2, "win" => 3, _ => 4 });
        var others = keys.Where(k => !KeyNames.Modifiers.Contains(k));
        return string.Join('+', modifiers.Concat(others));
    }

    private static string Shorten(string value) =>
        value.Length <= 80 ? value : value[..77] + "...";
}
