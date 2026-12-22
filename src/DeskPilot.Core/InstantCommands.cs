using System.Text.RegularExpressions;

namespace DeskPilot.Core;

/// <summary>What the instant-command matcher knows about the desktop right now.</summary>
public sealed record InstantContext(
    ScreenPoint? Pointer = null,
    FrameBounds? Bounds = null,
    string? ForegroundApp = null);

/// <summary>
/// Recognises simple spoken requests that need no model call and turns them into
/// the same command objects the vision planner emits. Anything task-like
/// ("open the settings and turn on dark mode", "type a reply to Anna") returns
/// null and goes to the planner.
/// </summary>
public sealed class InstantCommandMatcher
{
    public const double RepeatWindowSeconds = 15;
    public const int NotchPx = 120;
    public const int DefaultNotches = 3;
    public const int MaxNotches = 30;
    public const int MaxTypeChars = 1000;
    private const double PageFraction = 0.85;

    private static readonly Regex Polite = new(
        @"^(?:(?:please|kindly|hey|ok|okay|arre|arey|accha|achha|bro|yaar|boss|bhai|dost)[,\s]+|(?:desk\s*pilot|deskpilot)[,\s]+|(?:can|could|would|will)\s+you(?:\s+please)?[,\s]+|i(?:'d|\s+would)\s+like\s+you\s+to\s+|i\s+want\s+you\s+to\s+|go\s+ahead\s+and\s+)+",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex TrailingPlease = new(@"(?:[\s,]+(?:please|bro|yaar|boss|bhai|dost|na|naa)[.!?]*)+$", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex MultiClick = new(@"\b(double|right|middle|left)[\s-]+click\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex CompoundOpenType = new(
        @"^(?:open|launch|start)\s+(?<app>.+?)\s+and\s+(?:then\s+)?(?:type|write)\s+(?<text>.+)$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex TrailingEnter = new(
        @"^(?<text>.+?)\s+and\s+(?:press|hit)\s+(?:the\s+)?enter(?:\s+key)?$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex OpenVerb = new(
        @"^(?<verb>open|launch|start|go\s+to|goto|visit)\s+(?<rest>.+)$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex TypeVerb = new(
        @"^type\s+(?<rest>.+)$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex ScrollPhrase = new(
        @"^scroll\s+(?<dir>up|down)(?:\s+(?:by\s+)?(?<count>\d{1,3})(?:\s+(?:times|notches|steps|lines))?|\s+(?<amount>a\s+(?:little\s+)?bit|a\s+little|a\s+lot|more))?$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex PageScrollPhrase = new(
        @"^(?:scroll|go|move)\s+(?<dir>up|down)\s+(?:by\s+)?(?:(?<half>half)\s+(?:a\s+|of\s+a\s+)?|(?<num>a|one|two|three|four|five|\d{1,2})\s+(?:full\s+|whole\s+|entire\s+)?)(?:page|screen)s?$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex PageKeyPhrase = new(
        @"^page\s+(?<dir>up|down)$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex AnotherPagePhrase = new(
        @"^(?:(?:another|one\s+more|next)\s+(?:full\s+)?(?:page|screen)|another(?:\s+one)?)$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex RepeatPhrase = new(
        @"^(?:(?<full>again|once\s+more|one\s+more\s+time|keep\s+going|keep\s+scrolling|scroll\s+more|more)|(?<little>(?:a\s+)?(?:little|tiny|bit|wee)(?:\s+bit)?\s+more))$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex ClickPhrase = new(
        @"^(?:(?<mod>left|double|right|middle)[\s-]+)?click(?:\s+(?:here|there|it|that|on\s+it|on\s+that))?$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex Tasky = new(
        @"\b(and|then|in|into|on|onto|to|with|for|from|at|about|after|before|until|so|that|which|if)\b|[,;:!?]",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex Article = new(
        @"^(a|an|the|my|some|this|that|new)\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex OpenNamePattern = new(
        @"^[\w .'&+~/-]+$",
        RegexOptions.Compiled);

    private static readonly Regex OpenNameSpace = new(
        @"^(?:the|my)\s+",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex OpenNameSuffix = new(
        @"\s+(?:app|application|folder)$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly HashSet<string> InvalidOpenNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "tab", "window", "it", "this", "that", "up", "new tab", "a new tab", "file", "folder", "browser"
    };

    private static readonly Dictionary<string, string> ExactShortcutPhrases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["find"] = "find",
        ["find on page"] = "find",
        ["find in page"] = "find",
        ["find on this page"] = "find",
        ["find in the page"] = "find",
        ["open find"] = "find",
        ["open the find bar"] = "find",
        ["show find"] = "find",
        ["show the find bar"] = "find",
        ["search on page"] = "find",
        ["search this page"] = "find",
        ["search the page"] = "find",
        ["back"] = "back",
        ["go back"] = "back",
        ["go back a page"] = "back",
        ["go forward"] = "forward",
        ["reload"] = "reload",
        ["reload page"] = "reload",
        ["reload the page"] = "reload",
        ["reload this page"] = "reload",
        ["refresh"] = "reload",
        ["refresh page"] = "reload",
        ["refresh the page"] = "reload",
        ["refresh this page"] = "reload",
        ["new tab"] = "new_tab",
        ["open new tab"] = "new_tab",
        ["open a new tab"] = "new_tab",
        ["a new tab"] = "new_tab",
        ["undo"] = "undo",
        ["undo that"] = "undo",
        ["undo it"] = "undo",
        ["undo this"] = "undo",
        ["next tab"] = "next_tab",
        ["go to next tab"] = "next_tab",
        ["switch to next tab"] = "next_tab",
        ["the next tab"] = "next_tab",
        ["previous tab"] = "prev_tab",
        ["prev tab"] = "prev_tab",
        ["go to previous tab"] = "prev_tab",
        ["go to prev tab"] = "prev_tab",
        ["switch to previous tab"] = "prev_tab",
        ["switch to prev tab"] = "prev_tab",
        ["the previous tab"] = "prev_tab",
        ["the prev tab"] = "prev_tab",
        ["zoom in"] = "zoom_in",
        ["zoom out"] = "zoom_out",
        ["reset zoom"] = "reset_zoom",
        ["actual size"] = "reset_zoom"
    };

    private static readonly Dictionary<string, int> NumberWords = new(StringComparer.OrdinalIgnoreCase)
    {
        ["a"] = 1, ["one"] = 1, ["two"] = 2, ["three"] = 3, ["four"] = 4, ["five"] = 5
    };

    private readonly Func<DateTimeOffset> _clock;
    private (DateTimeOffset At, int DeltaX, int DeltaY)? _lastScroll;

    public InstantCommandMatcher(Func<DateTimeOffset>? clock = null)
    {
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
    }

    public IReadOnlyList<AgentCommand>? TryMatch(string utterance, InstantContext? context = null)
    {
        context ??= new InstantContext();
        if (string.IsNullOrWhiteSpace(utterance))
            return null;

        var raw = utterance.Trim();
        if (raw.Contains('\n') || raw.Contains('\r') || raw.Length > MaxTypeChars + 120)
            return null;

        var s = StripPolite(raw);
        if (s.Length == 0)
            return null;

        // 1. "open notepad and type Hello world" (optionally followed by "and press enter").
        var compound = CompoundOpenType.Match(s);
        if (compound.Success)
            return BuildCompound(compound);

        var low = MultiClick.Replace(s.ToLowerInvariant(), m => m.Groups[1].Value.ToLowerInvariant() + " click");
        var verbMatch = Regex.Match(s, @"^(?<verb>\S+)(?:\s+(?<rest>.*))?$");
        var verb = verbMatch.Groups["verb"].Value.ToLowerInvariant();
        var rest = verbMatch.Groups["rest"].Value.Trim();

        // 2. Exact shortcut phrases ("find", "next tab", "zoom in", "undo", ...).
        if (ExactShortcutPhrases.TryGetValue(low, out var shortcutId))
        {
            var shortcut = ResolveShortcut(shortcutId);
            if (shortcut is null)
                return null;
            var (keys, browserOnly) = shortcut.Value;
            if (browserOnly && !IsBrowser(context.ForegroundApp))
                return null;
            return [new PressCommand(keys, "press " + string.Join('+', keys))];
        }

        // 3. Open an app or URL.
        var open = OpenVerb.Match(s);
        if (open.Success)
            return BuildOpen(open.Groups["verb"].Value, open.Groups["rest"].Value);

        // 4. Type literal text.
        var type = TypeVerb.Match(s);
        if (type.Success)
        {
            var typed = ParseTypeBody(type.Groups["rest"].Value.Trim());
            if (typed is null)
                return null;
            return [new TypeCommand(typed, TypeRaw(typed))];
        }

        // 5. Scrolling.
        var pageScroll = PageScrollPhrase.Match(low);
        if (pageScroll.Success)
        {
            bool down = pageScroll.Groups["dir"].Value.Equals("down", StringComparison.OrdinalIgnoreCase);
            double pages = pageScroll.Groups["half"].Success
                ? 0.5
                : ParsePageCount(pageScroll.Groups["num"].Value, out double n) ? n : -1;
            if (pages <= 0)
                return null;
            return [CreateScroll(context, 0, PageDelta(down, pages, context.Bounds), s, remember: true)];
        }

        var pageKey = PageKeyPhrase.Match(low);
        if (pageKey.Success)
        {
            bool down = pageKey.Groups["dir"].Value.Equals("down", StringComparison.OrdinalIgnoreCase);
            return [CreateScroll(context, 0, PageDelta(down, 1, context.Bounds), s, remember: true)];
        }

        var scroll = ScrollPhrase.Match(low);
        if (scroll.Success)
        {
            bool down = scroll.Groups["dir"].Value.Equals("down", StringComparison.OrdinalIgnoreCase);
            int upSign = down ? -1 : 1;
            int notches = DefaultNotches;
            if (scroll.Groups["count"].Success)
            {
                notches = int.Parse(scroll.Groups["count"].Value);
                if (notches is < 1 or > MaxNotches)
                    return null;
            }
            else if (scroll.Groups["amount"].Success)
            {
                var amount = scroll.Groups["amount"].Value.ToLowerInvariant();
                notches = amount.Contains("lot", StringComparison.Ordinal) ? 8
                    : amount == "more" ? DefaultNotches
                    : 1;
            }

            return [CreateScroll(context, 0, upSign * notches * NotchPx, s, remember: true)];
        }

        // 6. "another page" / "one more page": repeat the last scroll when recent, else one page down.
        if (AnotherPagePhrase.IsMatch(low))
        {
            if (TryRepeatScroll(context, 1.0) is { } repeatedPage)
                return repeatedPage;
            if (low.Contains("page", StringComparison.Ordinal) || low.Contains("screen", StringComparison.Ordinal))
                return [CreateScroll(context, 0, PageDelta(down: true, 1, context.Bounds), s, remember: true)];
            return null;
        }

        // 7. "again" / "a little more".
        var repeat = RepeatPhrase.Match(low);
        if (repeat.Success)
        {
            double scale = repeat.Groups["little"].Success ? 0.5 : 1.0;
            return TryRepeatScroll(context, scale);
        }

        // 8. "press <chord>".
        if (verb == "press" && rest.Length > 0)
            return BuildPress(rest);

        // 9. Click at the pointer.
        var click = ClickPhrase.Match(low);
        if (click.Success)
            return BuildClick(click, context);

        return null;
    }

    public static bool IsBrowser(string? app)
    {
        if (string.IsNullOrWhiteSpace(app))
            return false;

        var name = Regex.Replace(app.Trim().ToLowerInvariant(), @"\.exe$", string.Empty).Trim();
        return name is "chrome" or "msedge" or "edge" or "firefox" or "brave" or "brave browser" or "opera"
            or "vivaldi" or "chromium" or "arc" or "waterfox" or "librewolf" or "zen" or "zen browser"
            or "tor browser" or "yandex"
            || Regex.IsMatch(name, @"^(?:google\s+chrome|chromium|microsoft\s+edge|mozilla\s+firefox|firefox|brave(?:\s+browser)?|opera)(?:\s.*)?$");
    }

    private static string StripPolite(string text)
    {
        var s = NormalizeQuotes(text.Trim());
        s = Polite.Replace(s, string.Empty).Trim();
        // Don't eat words from literal typed text ("type hello bro").
        if (!s.StartsWith("type ", StringComparison.OrdinalIgnoreCase))
            s = TrailingPlease.Replace(s, string.Empty).Trim();
        s = s.TrimEnd('.', '!', '?', ',', ';', ' ');
        return s;
    }

    private static string NormalizeQuotes(string s) =>
        s.Replace('“', '"').Replace('”', '"').Replace('„', '"').Replace('‟', '"')
         .Replace('‘', '\'').Replace('’', '\'').Replace('‚', '\'').Replace('‛', '\'');

    private IReadOnlyList<AgentCommand>? BuildCompound(Match compound)
    {
        var appRaw = compound.Groups["app"].Value.Trim();
        var textRaw = compound.Groups["text"].Value.Trim();
        bool pressEnter = false;

        var enter = TrailingEnter.Match(textRaw);
        if (enter.Success)
        {
            textRaw = enter.Groups["text"].Value.Trim();
            pressEnter = true;
        }

        var body = ParseTypeBody(textRaw, quotedOnlyControls: true);
        if (body is null)
            return null;

        if (!TryNormalizeOpenName(appRaw, out var app))
            return null;

        var launch = LaunchTarget.Normalize(app);
        var commands = new List<AgentCommand>
        {
            new LaunchCommand(launch, $"open \"{launch}\""),
            new WaitCommand(900, "wait 900"),
            new TypeCommand(body, TypeRaw(body))
        };
        if (pressEnter)
            commands.Add(new PressCommand(["enter"], "press enter"));
        return commands;
    }

    private IReadOnlyList<AgentCommand>? BuildOpen(string verb, string rest)
    {
        rest = rest.Trim();
        var quoted = TryUnquote(rest);
        var candidate = (quoted ?? rest).Trim();
        if (candidate.Length == 0)
            return null;

        bool isGoto = verb.ToLowerInvariant() is "go to" or "goto" or "visit";
        bool looksLikeLink =
            LaunchTarget.IsWebUrl(candidate) ||
            candidate.Contains("://", StringComparison.Ordinal) ||
            (quoted is null && !candidate.Any(char.IsWhiteSpace) && candidate.Contains('.') &&
             !candidate.StartsWith('.') && !candidate.EndsWith('.'));

        if (looksLikeLink || isGoto)
        {
            var linkTarget = LaunchTarget.Normalize(candidate);
            if (LaunchTarget.IsWebUrl(linkTarget) || LaunchTarget.HasUnsupportedScheme(linkTarget))
                return [new LaunchCommand(linkTarget, $"open \"{linkTarget}\"")];
            if (isGoto)
                return null;
        }

        if (!TryNormalizeOpenName(candidate, out var name))
            return null;

        var launch = LaunchTarget.Normalize(name);
        return [new LaunchCommand(launch, $"open \"{launch}\"")];
    }

    private static bool TryNormalizeOpenName(string raw, out string name)
    {
        name = string.Empty;
        var s = OpenNameSpace.Replace(raw.Trim(), string.Empty).Trim();
        s = OpenNameSuffix.Replace(s, string.Empty).Trim();

        if (s.Length == 0 || s.Length > 60)
            return false;

        var words = s.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (words.Length is 0 or > 4)
            return false;
        if (!OpenNamePattern.IsMatch(s))
            return false;
        if (Article.IsMatch(s) || Tasky.IsMatch(s))
            return false;
        if (InvalidOpenNames.Contains(s))
            return false;

        name = s;
        return true;
    }

    private static string? ParseTypeBody(string raw, bool quotedOnlyControls = false)
    {
        var quoted = TryUnquote(raw);
        if (quoted is not null)
        {
            if (quoted.Length == 0 || quoted.Length > MaxTypeChars || quoted.Contains('\n') || quoted.Contains('\r'))
                return null;
            return quoted.All(c => !char.IsControl(c) || c == '\t') ? quoted : null;
        }

        if (quotedOnlyControls)
        {
            if (raw.Length == 0 || raw.Length > MaxTypeChars || raw.Contains('\n') || raw.Contains('\r'))
                return null;
            if (!raw.All(c => !char.IsControl(c) || c == '\t'))
                return null;
            return Article.IsMatch(raw) || Tasky.IsMatch(raw) ? null : raw;
        }

        return IsLiteralUnquotedText(raw) ? raw : null;
    }

    private static bool IsLiteralUnquotedText(string body) =>
        body.Length is > 0 and <= MaxTypeChars &&
        !body.Contains('\n') && !body.Contains('\r') &&
        body.All(c => !char.IsControl(c) || c == '\t') &&
        !Article.IsMatch(body) &&
        !Tasky.IsMatch(body);

    private static string? TryUnquote(string s)
    {
        s = s.Trim();
        if (s.Length >= 2 && ((s[0] == '"' && s[^1] == '"') || (s[0] == '\'' && s[^1] == '\'')))
            return LineParser.DecodeText(s);
        return null;
    }

    private static string TypeRaw(string text) =>
        $"type \"{text.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\n", "\\n").Replace("\t", "\\t")}\"";

    private IReadOnlyList<AgentCommand>? BuildPress(string rest)
    {
        var chord = Regex.Replace(rest, @"^the\s+", string.Empty, RegexOptions.IgnoreCase);
        chord = Regex.Replace(chord, @"\s+(?:key|keys)$", string.Empty, RegexOptions.IgnoreCase).Trim();
        chord = Regex.Replace(chord, @"\bpage\s+up\b", "pageup", RegexOptions.IgnoreCase);
        chord = Regex.Replace(chord, @"\bpage\s+down\b", "pagedown", RegexOptions.IgnoreCase);
        chord = Regex.Replace(chord, @"\b(up|down|left|right)\s+arrow\b", "$1", RegexOptions.IgnoreCase);
        chord = Regex.Replace(chord, @"\bspace\s*bar\b", "space", RegexOptions.IgnoreCase);
        chord = Regex.Replace(chord, @"\bback\s+space\b", "backspace", RegexOptions.IgnoreCase);
        chord = Regex.Replace(chord, @"\bprint\s*screen\b", "printscreen", RegexOptions.IgnoreCase);

        var words = chord.Replace("+", " ").Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
        if (words.Length is 0 or > 5)
            return null;

        var keys = new List<string>(words.Length);
        foreach (var word in words)
        {
            var key = KeyNames.Canonicalize(word);
            if (key is null)
                return null;
            keys.Add(key);
        }

        return [new PressCommand(keys, "press " + string.Join('+', keys))];
    }

    private static IReadOnlyList<AgentCommand>? BuildClick(Match click, InstantContext context)
    {
        var pointer = ResolveClickPointer(context);
        if (pointer is null)
            return null;

        var modifier = click.Groups["mod"].Value.ToLowerInvariant();
        string button = modifier switch { "right" => "right", "middle" => "middle", _ => "left" };
        int count = modifier == "double" ? 2 : 1;

        string raw = count == 2
            ? $"double {pointer.Value.X} {pointer.Value.Y}"
            : button == "right"
                ? $"rightclick {pointer.Value.X} {pointer.Value.Y}"
                : button == "middle"
                    ? $"click {pointer.Value.X} {pointer.Value.Y} middle"
                    : $"click {pointer.Value.X} {pointer.Value.Y}";

        return [new ClickCommand(pointer.Value.X, pointer.Value.Y, raw, button, count)];
    }

    private static ScreenPoint? ResolveClickPointer(InstantContext context)
    {
        if (context.Pointer is not { } p)
            return null;

        if (context.Bounds is { } b &&
            (p.X < b.VirtualLeft || p.X >= b.VirtualLeft + b.VirtualWidth ||
             p.Y < b.VirtualTop || p.Y >= b.VirtualTop + b.VirtualHeight))
        {
            return null;
        }

        return p;
    }

    private ScrollCommand CreateScroll(InstantContext context, int dx, int dy, string raw, bool remember)
    {
        var (x, y) = ResolveScrollPoint(context);
        if (remember)
            _lastScroll = (_clock(), dx, dy);
        return new ScrollCommand(dy, raw, x, y, dx);
    }

    private IReadOnlyList<AgentCommand>? TryRepeatScroll(InstantContext context, double scale)
    {
        if (_lastScroll is not { } last)
            return null;

        double age = (_clock() - last.At).TotalSeconds;
        if (age < 0 || age > RepeatWindowSeconds)
            return null;

        int dx = ScaleDelta(last.DeltaX, scale);
        int dy = ScaleDelta(last.DeltaY, scale);
        if (dx == 0 && dy == 0)
            return null;

        string raw = scale >= 1.0 ? "scroll again" : "scroll a little more";
        return [CreateScroll(context, dx, dy, raw, remember: false)];
    }

    private static int ScaleDelta(int value, double scale)
    {
        if (value == 0)
            return 0;
        int magnitude = (int)Math.Round(Math.Abs(value) * scale / NotchPx) * NotchPx;
        return Math.Sign(value) * Math.Max(NotchPx, magnitude);
    }

    private static (int? X, int? Y) ResolveScrollPoint(InstantContext context)
    {
        if (context.Bounds is { } b)
        {
            if (context.Pointer is { } p &&
                p.X >= b.VirtualLeft && p.X < b.VirtualLeft + b.VirtualWidth &&
                p.Y >= b.VirtualTop && p.Y < b.VirtualTop + b.VirtualHeight)
            {
                return (p.X, p.Y);
            }

            return (b.VirtualLeft + b.VirtualWidth / 2, b.VirtualTop + b.VirtualHeight / 2);
        }

        if (context.Pointer is { } p2)
            return (p2.X, p2.Y);

        return (null, null);
    }

    private static int PageDelta(bool down, double pageCount, FrameBounds? bounds)
    {
        double height = bounds is { VirtualHeight: > 0 } b ? b.VirtualHeight : 720;
        double pixels = pageCount * height * PageFraction;
        int notches = Math.Max(1, (int)Math.Round(pixels / NotchPx));
        return (down ? -1 : 1) * notches * NotchPx;
    }

    private static bool ParsePageCount(string token, out double count)
    {
        if (NumberWords.TryGetValue(token, out int word))
        {
            count = word;
            return true;
        }

        if (int.TryParse(token, out int parsed) && parsed is >= 1 and <= 10)
        {
            count = parsed;
            return true;
        }

        count = 0;
        return false;
    }

    private static (string[] Keys, bool BrowserOnly)? ResolveShortcut(string id) => id switch
    {
        "find" => (["ctrl", "f"], true),
        "back" => (["alt", "left"], true),
        "forward" => (["alt", "right"], true),
        "reload" => (["ctrl", "r"], true),
        "new_tab" => (["ctrl", "t"], true),
        "undo" => (["ctrl", "z"], false),
        "next_tab" => (["ctrl", "tab"], false),
        "prev_tab" => (["ctrl", "shift", "tab"], false),
        "zoom_in" => (["ctrl", "="], false),
        "zoom_out" => (["ctrl", "-"], false),
        "reset_zoom" => (["ctrl", "0"], false),
        _ => null
    };
}
