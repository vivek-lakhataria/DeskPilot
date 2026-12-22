using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace DeskPilot.Core;

/// <summary>
/// Post-processing for speech-to-text output: drops non-speech tags the model
/// emits for silence or noise and detects whole-utterance stop words.
/// </summary>
public static class VoiceText
{
    private static readonly Regex NoiseTags = new(
        @"\[[^\]]*\]|\([^)]*\)|\*[^*]*\*|[♪♫♬♩]+",
        RegexOptions.Compiled);

    private static readonly Regex Polite = new(
        @"^(?:(?:hey|ok|okay|please|arre|arey|accha|achha|bro|yaar|boss|bhai|dost|desk\s*pilot|deskpilot)\s+)+" +
        @"|(?:\s+(?:please|arre|arey|accha|achha|bro|yaar|boss|bhai|dost|na|naa|desk\s*pilot|deskpilot))+$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly HashSet<string> StopWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "stop", "stop it", "stop now", "stop that", "stop stop",
        "cancel", "cancel that", "cancel it", "abort", "halt",
        "never mind", "nevermind", "freeze",
        // Common Indian English / Hinglish ways to interrupt.
        "bas", "bas karo", "bas kar", "band karo", "band kar",
        "ruk", "ruko", "ruk jao", "chhodo", "chodo",
        "cancel karo", "cancel kar", "stop karo", "stop kar"
    };

    /// <summary>The spoken words only; empty when the transcript holds nothing but noise.</summary>
    public static string CleanTranscript(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return string.Empty;

        var words = NoiseTags.Replace(raw, " ");
        bool hasWord = false;
        foreach (char ch in words)
        {
            if (char.IsLetterOrDigit(ch))
            {
                hasWord = true;
                break;
            }
        }

        if (!hasWord)
            return string.Empty;

        return Regex.Replace(words, @"\s+", " ").Trim();
    }

    /// <summary>
    /// True when the whole utterance is a stop request ("stop", "stop, stop",
    /// "please cancel"). "stop the timer" is a task, not a stop request.
    /// </summary>
    public static bool IsStop(string? text)
    {
        var s = Normalize(CleanTranscript(text));
        s = Polite.Replace(s, " ");
        s = Regex.Replace(s, @"\s+", " ").Trim();

        if (StopWords.Contains(s))
            return true;

        var parts = s.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length is 2 or 3 &&
               parts.Distinct(StringComparer.OrdinalIgnoreCase).Count() == 1 &&
               StopWords.Contains(parts[0]);
    }

    private static string Normalize(string text)
    {
        var sb = new StringBuilder(text.Length);
        foreach (char ch in text.ToLowerInvariant())
        {
            var category = char.GetUnicodeCategory(ch);
            if (category == UnicodeCategory.NonSpacingMark)
                continue;
            if (char.IsPunctuation(ch) && ch is not ('\'' or '-'))
                sb.Append(' ');
            else
                sb.Append(ch);
        }

        return Regex.Replace(sb.ToString(), @"\s+", " ").Trim();
    }
}
