using System.Text;
using System.Text.RegularExpressions;

namespace DeskPilot.Core;

public sealed class LineParser
{
    private static readonly HashSet<string> KnownVerbs = new(StringComparer.OrdinalIgnoreCase)
    {
        "click", "leftclick", "double", "doubleclick", "rightclick", "middleclick",
        "move", "hover", "drag", "type", "write", "press", "key", "hotkey",
        "open", "launch", "start", "scroll", "wait", "sleep", "inspect",
        "say", "done", "finish"
    };

    private static readonly Regex FunctionForm = new(
        @"^(?<verb>[A-Za-z][A-Za-z_-]*)\s*\((?<args>.*)\)$",
        RegexOptions.Compiled);

    // Only the command verb position is rewritten ("double click 10 20" ->
    // "doubleclick 10 20") so typed text like "double click the icon" survives.
    private static readonly Regex MultiClick = new(
        @"^(?<mod>double|right|left|middle)[\s-]+click\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex NumberedList = new(@"^\d{1,3}[.)]\s+", RegexOptions.Compiled);

    private readonly StringBuilder _buffer = new();

    /// <summary>
    /// Feeds a streamed chunk of planner output and returns commands for every
    /// completed line. When <paramref name="ignoreProse"/> is set, lines that do
    /// not begin with a known command verb (prose, headings, code fences) are
    /// skipped instead of becoming rejected commands.
    /// </summary>
    public IReadOnlyList<AgentCommand> Feed(string chunk, bool ignoreProse = false)
    {
        if (string.IsNullOrEmpty(chunk))
            return [];

        _buffer.Append(chunk);
        var results = new List<AgentCommand>();

        while (true)
        {
            var current = _buffer.ToString();
            int newlineIdx = current.IndexOf('\n');
            if (newlineIdx < 0)
                break;

            var line = current[..newlineIdx].TrimEnd('\r');
            _buffer.Remove(0, newlineIdx + 1);

            var cleaned = CleanLine(line);
            if (cleaned.Length == 0)
                continue;
            if (ignoreProse && !LooksLikeCommandLine(cleaned))
                continue;

            results.Add(ParseLine(cleaned));
        }

        return results;
    }

    public IReadOnlyList<AgentCommand> Flush(bool ignoreProse = false)
    {
        var remaining = _buffer.ToString();
        _buffer.Clear();

        var cleaned = CleanLine(remaining);
        if (cleaned.Length == 0 || (ignoreProse && !LooksLikeCommandLine(cleaned)))
            return [];

        return [ParseLine(cleaned)];
    }

    public static bool IsKnownVerb(string? token) =>
        !string.IsNullOrWhiteSpace(token) && KnownVerbs.Contains(NormalizeVerb(token.Trim().TrimEnd(':')));

    /// <summary>True when the line starts with a known command verb or `verb(...)` call.</summary>
    public static bool LooksLikeCommandLine(string line)
    {
        var s = CleanLine(line);
        if (s.Length == 0)
            return false;

        var fn = FunctionForm.Match(s);
        if (fn.Success)
            return KnownVerbs.Contains(NormalizeVerb(fn.Groups["verb"].Value));

        int i = 0;
        while (i < s.Length && !char.IsWhiteSpace(s[i]))
            i++;
        return KnownVerbs.Contains(NormalizeVerb(s[..i].TrimEnd(':')));
    }

    /// <summary>
    /// Strips list markers, wrapping backticks, code fences and smart quotes so
    /// lenient planner output ("1. `click 10, 20`") can be parsed.
    /// </summary>
    public static string CleanLine(string line)
    {
        if (string.IsNullOrEmpty(line))
            return string.Empty;

        var s = line.Trim().Replace('\u00A0', ' ');
        s = s.Replace('“', '"').Replace('”', '"').Replace('„', '"').Replace('‟', '"')
             .Replace('‘', '\'').Replace('’', '\'').Replace('‚', '\'').Replace('‛', '\'');
        s = MultiClick.Replace(s, m => m.Groups["mod"].Value.ToLowerInvariant() + "click");

        while (true)
        {
            var before = s;
            s = s.Trim();
            if (s.StartsWith("```", StringComparison.Ordinal) || s.StartsWith("~~~", StringComparison.Ordinal))
                return string.Empty;
            if (s.StartsWith("> ", StringComparison.Ordinal))
            {
                s = s[1..].TrimStart();
                continue;
            }
            if (s.StartsWith("- ", StringComparison.Ordinal) ||
                s.StartsWith("* ", StringComparison.Ordinal) ||
                s.StartsWith("• ", StringComparison.Ordinal))
            {
                s = s[2..].TrimStart();
                continue;
            }
            var numbered = NumberedList.Match(s);
            if (numbered.Success)
            {
                s = s[numbered.Length..].TrimStart();
                continue;
            }
            if (s.Length >= 2 && s[0] == '`' && s[^1] == '`')
            {
                s = s[1..^1].Trim();
                continue;
            }
            if (s == before)
                break;
        }

        s = MultiClick.Replace(s, m => m.Groups["mod"].Value.ToLowerInvariant() + "click");
        return s.Trim();
    }

    public static AgentCommand ParseLine(string line)
    {
        var cleaned = CleanLine(line);
        if (cleaned.Length == 0)
            return new RejectedCommand("Empty command", line.Trim());

        string verb;
        string args;

        var function = FunctionForm.Match(cleaned);
        if (function.Success)
        {
            verb = NormalizeVerb(function.Groups["verb"].Value);
            args = function.Groups["args"].Value.Trim();
            if (verb is not ("type" or "write" or "say" or "done" or "finish"))
                args = CollapseSpaces(args.Replace(',', ' '));
        }
        else
        {
            int i = 0;
            while (i < cleaned.Length && !char.IsWhiteSpace(cleaned[i]))
                i++;
            var token = cleaned[..i].TrimEnd(':');
            args = i >= cleaned.Length ? string.Empty : cleaned[(i + 1)..].Trim();
            verb = NormalizeVerb(token);
        }

        if (verb is "click" or "leftclick" or "double" or "doubleclick" or "rightclick" or "middleclick"
            or "move" or "hover" or "drag" or "scroll" or "wait" or "sleep" or "inspect")
        {
            args = CollapseSpaces(args.Replace(',', ' '));
        }

        return verb switch
        {
            "click" or "leftclick" => ParseClick(args, cleaned, "left", 1),
            "double" or "doubleclick" => ParseClick(args, cleaned, "left", 2),
            "rightclick" => ParseClick(args, cleaned, "right", 1),
            "middleclick" => ParseClick(args, cleaned, "middle", 1),
            "move" or "hover" => ParseMove(args, cleaned),
            "drag" => ParseDrag(args, cleaned),
            "type" or "write" => ParseType(args, cleaned),
            "press" or "key" or "hotkey" => ParsePress(args, cleaned),
            "open" or "launch" or "start" => ParseLaunch(args, cleaned),
            "scroll" => ParseScroll(args, cleaned),
            "wait" or "sleep" => ParseWait(args, cleaned),
            "inspect" => ParseInspect(args, cleaned),
            "say" => ParseSay(args, cleaned),
            "done" or "finish" => ParseDone(args, cleaned),
            _ => new RejectedCommand($"Unknown command '{verb}'", cleaned)
        };
    }

    /// <summary>
    /// Removes surrounding quotes (straight or backtick) and decodes the escape
    /// sequences the planner prompt asks for: \n, \t, \", \' and \\.
    /// Unquoted text is returned as-is so paths and punctuation survive.
    /// </summary>
    public static string DecodeText(string args)
    {
        var s = args.Trim();
        while (s.Length >= 2 && s[0] == '`' && s[^1] == '`')
            s = s[1..^1].Trim();

        bool quoted = s.Length >= 2 &&
            ((s[0] == '"' && s[^1] == '"') || (s[0] == '\'' && s[^1] == '\''));
        if (!quoted)
            return s;

        var inner = s[1..^1];
        var sb = new StringBuilder(inner.Length);
        for (int i = 0; i < inner.Length; i++)
        {
            char c = inner[i];
            if (c == '\\' && i + 1 < inner.Length)
            {
                char next = inner[i + 1];
                switch (next)
                {
                    case 'n': sb.Append('\n'); i++; break;
                    case 't': sb.Append('\t'); i++; break;
                    case 'r': i++; break;
                    case '"': sb.Append('"'); i++; break;
                    case '\'': sb.Append('\''); i++; break;
                    case '\\': sb.Append('\\'); i++; break;
                    default: sb.Append(c); break;
                }
            }
            else
            {
                sb.Append(c);
            }
        }

        return sb.ToString();
    }

    private static AgentCommand ParseClick(string args, string raw, string defaultButton, int defaultCount)
    {
        var parts = SplitArgs(args);
        if (parts.Length < 2 || !int.TryParse(parts[0], out int x) || !int.TryParse(parts[1], out int y))
            return new RejectedCommand("click requires 'click X Y [left|right|middle] [xN]'", raw);

        string button = defaultButton;
        int count = defaultCount;
        for (int i = 2; i < parts.Length; i++)
        {
            var part = parts[i].ToLowerInvariant();
            if (part is "left" or "right" or "middle")
            {
                if (defaultButton == "left" && defaultCount == 1)
                    button = part;
            }
            else if (part.StartsWith('x') && int.TryParse(part[1..], out int parsedCount) && parsedCount is > 0 and <= 3)
            {
                count = parsedCount;
            }
            else if (int.TryParse(part, out int bareCount) && bareCount is > 0 and <= 3)
            {
                count = bareCount;
            }
            else if (part is "times" or "time" or "clicks")
            {
                // "click X Y 2 times"
            }
            else
            {
                return new RejectedCommand($"Invalid click option '{parts[i]}'", raw);
            }
        }

        return new ClickCommand(x, y, raw, button, count);
    }

    private static AgentCommand ParseMove(string args, string raw)
    {
        var parts = SplitArgs(args);
        if (parts.Length == 2 && int.TryParse(parts[0], out int x) && int.TryParse(parts[1], out int y))
            return new MoveCommand(x, y, raw);
        return new RejectedCommand("move requires 'move X Y'", raw);
    }

    private static AgentCommand ParseDrag(string args, string raw)
    {
        var parts = SplitArgs(args);
        if (parts.Length is 4 or 5
            && int.TryParse(parts[0], out int x1) && int.TryParse(parts[1], out int y1)
            && int.TryParse(parts[2], out int x2) && int.TryParse(parts[3], out int y2))
        {
            string button = parts.Length == 5 ? parts[4].ToLowerInvariant() : "left";
            if (button is "left" or "right" or "middle")
                return new DragCommand(x1, y1, x2, y2, raw, button);
        }
        return new RejectedCommand("drag requires 'drag X1 Y1 X2 Y2 [left|right|middle]'", raw);
    }

    private static AgentCommand ParseType(string args, string raw)
    {
        var text = DecodeText(args);
        if (text.Length == 0)
            return new RejectedCommand("type requires text", raw);
        return new TypeCommand(text, raw);
    }

    private static AgentCommand ParsePress(string args, string raw)
    {
        var s = args.Trim();
        if (s.Length == 0)
            return new RejectedCommand("press requires key(s)", raw);

        // Turn spoken multi-word key names into canonical single tokens.
        s = Regex.Replace(s, @"\bpage\s+up\b", "pageup", RegexOptions.IgnoreCase);
        s = Regex.Replace(s, @"\bpage\s+down\b", "pagedown", RegexOptions.IgnoreCase);
        s = Regex.Replace(s, @"\b(up|down|left|right)\s+arrow\b", "$1", RegexOptions.IgnoreCase);
        s = Regex.Replace(s, @"\bspace\s*bar\b", "space", RegexOptions.IgnoreCase);
        s = Regex.Replace(s, @"\bback\s+space\b", "backspace", RegexOptions.IgnoreCase);
        s = Regex.Replace(s, @"\bprint\s*screen\b", "printscreen", RegexOptions.IgnoreCase);
        s = Regex.Replace(s, @"\bcaps\s+lock\b", "capslock", RegexOptions.IgnoreCase);
        s = Regex.Replace(s, @"\bscroll\s+lock\b", "scrolllock", RegexOptions.IgnoreCase);
        s = Regex.Replace(s, @"\bnum\s+lock\b", "numlock", RegexOptions.IgnoreCase);

        var tokens = new List<string>();
        if (s == "+")
        {
            tokens.Add("+");
        }
        else if (s.EndsWith("++", StringComparison.Ordinal))
        {
            // "ctrl++" means ctrl plus the plus key.
            var basePart = s[..^1];
            tokens.AddRange(basePart.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
            tokens.Add("+");
        }
        else if (s.Contains('+'))
        {
            tokens.AddRange(s.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        }
        else
        {
            tokens.AddRange(s.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        }

        var keys = new List<string>(tokens.Count);
        foreach (var token in tokens)
        {
            var canonical = KeyNames.Canonicalize(token);
            if (canonical is null)
                return new RejectedCommand($"Unknown key '{token}' in press", raw);
            keys.Add(canonical);
        }

        if (keys.Count == 0)
            return new RejectedCommand("press requires valid key(s)", raw);
        if (keys.Count > 5)
            return new RejectedCommand("press supports at most 5 keys in one chord", raw);

        return new PressCommand(keys, raw);
    }

    private static AgentCommand ParseLaunch(string args, string raw)
    {
        var target = DecodeText(args).Trim();
        if (target.Length == 0)
            return new RejectedCommand("open requires an application or URL", raw);
        return new LaunchCommand(LaunchTarget.Normalize(target), raw);
    }

    private static AgentCommand ParseScroll(string args, string raw)
    {
        var parts = SplitArgs(args);
        if (parts.Length == 1)
        {
            if (TryDirection(parts[0], out int dir))
                return new ScrollCommand(dir * 360, raw);
            if (int.TryParse(parts[0], out int delta) && delta != 0)
                return new ScrollCommand(delta, raw);
            return new RejectedCommand("scroll requires 'up', 'down', 'X Y up|down', or a nonzero delta", raw);
        }

        if (parts.Length == 2 && TryDirection(parts[0], out int dir2)
            && int.TryParse(parts[1], out int notches) && notches is > 0 and <= 30)
        {
            return new ScrollCommand(dir2 * notches * 120, raw);
        }

        if (parts.Length is 3 or 4
            && int.TryParse(parts[0], out int x) && int.TryParse(parts[1], out int y))
        {
            if (parts.Length == 3 && TryDirection(parts[2], out int dir3))
                return new ScrollCommand(dir3 * 360, raw, x, y);

            if (parts.Length == 4)
            {
                if (TryDirection(parts[2], out int dir4)
                    && int.TryParse(parts[3], out int count) && count is > 0 and <= 30)
                {
                    return new ScrollCommand(dir4 * count * 120, raw, x, y);
                }

                if (int.TryParse(parts[2], out int dx) && int.TryParse(parts[3], out int dy) && (dx != 0 || dy != 0))
                    return new ScrollCommand(dy, raw, x, y, dx);
            }
        }

        return new RejectedCommand("scroll requires 'up', 'down', 'X Y up|down', or 'X Y DX DY'", raw);
    }

    private static bool TryDirection(string token, out int sign)
    {
        switch (token.ToLowerInvariant())
        {
            case "up":
            case "u":
                sign = 1;
                return true;
            case "down":
            case "d":
                sign = -1;
                return true;
            default:
                sign = 0;
                return false;
        }
    }

    private static AgentCommand ParseWait(string args, string raw)
    {
        var s = args.Trim().ToLowerInvariant();
        double multiplier = 1;
        if (s.EndsWith("ms", StringComparison.Ordinal))
            s = s[..^2].Trim();
        else if (s.EndsWith("s", StringComparison.Ordinal))
        {
            s = s[..^1].Trim();
            multiplier = 1000;
        }

        if (!double.TryParse(s, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double value))
            return new RejectedCommand("wait requires milliseconds, e.g. 'wait 800'", raw);

        int ms = (int)Math.Round(value * multiplier);
        if (ms < 0)
            return new RejectedCommand("wait requires non-negative milliseconds", raw);
        if (ms > 30_000)
            return new RejectedCommand("wait may not exceed 30000 ms", raw);
        return new WaitCommand(ms, raw);
    }

    private static AgentCommand ParseInspect(string args, string raw)
    {
        var parts = SplitArgs(args);
        if (parts.Length == 4
            && int.TryParse(parts[0], out int x) && int.TryParse(parts[1], out int y)
            && int.TryParse(parts[2], out int w) && int.TryParse(parts[3], out int h)
            && w > 0 && h > 0)
        {
            return new InspectCommand(x, y, w, h, raw);
        }
        return new RejectedCommand("inspect requires 'inspect X Y W H'", raw);
    }

    private static AgentCommand ParseSay(string args, string raw)
    {
        var text = DecodeText(args);
        return text.Length == 0
            ? new RejectedCommand("say requires text", raw)
            : new SayCommand(text, raw);
    }

    private static AgentCommand ParseDone(string args, string raw)
    {
        var summary = DecodeText(args);
        return new DoneCommand(summary.Length == 0 ? "Done" : summary, raw);
    }

    private static string NormalizeVerb(string token) =>
        token.Trim().ToLowerInvariant().Replace("-", string.Empty).Replace("_", string.Empty);

    private static string[] SplitArgs(string args) =>
        args.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static string CollapseSpaces(string value) =>
        Regex.Replace(value, @"\s+", " ").Trim();
}
