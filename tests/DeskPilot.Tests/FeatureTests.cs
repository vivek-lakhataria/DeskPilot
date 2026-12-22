using DeskPilot.Core;
using Xunit;

namespace DeskPilot.Tests;

public class InstantCommandMatcherTests
{
    private static readonly FrameBounds Bounds = new(1280, 720, 0, 0, 1280, 720);

    [Fact]
    public void Compound_OpenNotepadAndType_ProducesLaunchWaitType()
    {
        var matcher = new InstantCommandMatcher();
        var plan = matcher.TryMatch("open notepad and type Hello world");

        Assert.NotNull(plan);
        Assert.Collection(
            plan!,
            c => Assert.Equal("notepad", Assert.IsType<LaunchCommand>(c).Application),
            c => Assert.Equal(900, Assert.IsType<WaitCommand>(c).Milliseconds),
            c => Assert.Equal("Hello world", Assert.IsType<TypeCommand>(c).Text));
    }

    [Fact]
    public void Compound_WithQuotesAndEnter_AppendsPressEnter()
    {
        var matcher = new InstantCommandMatcher();
        var plan = matcher.TryMatch("Please open notepad and write \"Hello, world!\" and press enter");

        Assert.NotNull(plan);
        Assert.Contains(plan!, c => c is LaunchCommand l && l.Application == "notepad");
        Assert.Contains(plan!, c => c is TypeCommand t && t.Text == "Hello, world!");
        var enter = Assert.IsType<PressCommand>(plan![^1]);
        Assert.Equal(["enter"], enter.Keys);
    }

    [Fact]
    public void IndianEnglishFillers_AreToleratedAroundCommands()
    {
        var matcher = new InstantCommandMatcher();

        var opened = Assert.IsType<LaunchCommand>(matcher.TryMatch("arre open notepad bro yaar")!.Single());
        Assert.Equal("notepad", opened.Application);

        var scrolled = Assert.IsType<ScrollCommand>(matcher.TryMatch("please scroll down na")?.Single() ?? null!);
        Assert.Equal(-360, scrolled.DeltaY);

        // Literal typed text keeps its last word.
        var typed = Assert.IsType<TypeCommand>(matcher.TryMatch("type hello bro")!.Single());
        Assert.Equal("hello bro", typed.Text);
    }

    [Fact]
    public void TaskLikeRequests_AreNotInstant()
    {
        var matcher = new InstantCommandMatcher();
        Assert.Null(matcher.TryMatch("open the settings and turn on dark mode"));
        Assert.Null(matcher.TryMatch("open notepad and type a reply to Anna"));
        Assert.Null(matcher.TryMatch("type a reply to Anna"));
        Assert.Null(matcher.TryMatch("open the browser"));
        Assert.Null(matcher.TryMatch("open tab"));
    }

    [Fact]
    public void Open_NormalizesAppsAndUrls()
    {
        var matcher = new InstantCommandMatcher();

        var app = Assert.IsType<LaunchCommand>(matcher.TryMatch("open the calculator app")!.Single());
        Assert.Equal("calculator", app.Application);

        var url = Assert.IsType<LaunchCommand>(matcher.TryMatch("open web.whatsapp.com")!.Single());
        Assert.Equal("https://web.whatsapp.com", url.Application);

        var full = Assert.IsType<LaunchCommand>(matcher.TryMatch("go to https://example.com/path")!.Single());
        Assert.Equal("https://example.com/path", full.Application);

        Assert.Null(matcher.TryMatch("go to notepad"));
    }

    [Fact]
    public void Type_QuotedAndUnquoted()
    {
        var matcher = new InstantCommandMatcher();

        var quoted = Assert.IsType<TypeCommand>(matcher.TryMatch("type \"hello world\"")!.Single());
        Assert.Equal("hello world", quoted.Text);

        var plain = Assert.IsType<TypeCommand>(matcher.TryMatch("type hello world")!.Single());
        Assert.Equal("hello world", plain.Text);

        Assert.Null(matcher.TryMatch("type the message to Anna"));
    }

    [Fact]
    public void Scroll_NotchesAndPages()
    {
        var matcher = new InstantCommandMatcher();
        var context = new InstantContext(Bounds: Bounds);

        var down = Assert.IsType<ScrollCommand>(matcher.TryMatch("scroll down", context)!.Single());
        Assert.Equal(-360, down.DeltaY);

        var up = Assert.IsType<ScrollCommand>(matcher.TryMatch("scroll up 5", context)!.Single());
        Assert.Equal(600, up.DeltaY);

        var twoPages = Assert.IsType<ScrollCommand>(matcher.TryMatch("scroll down 2 pages", context)!.Single());
        Assert.Equal(-1200, twoPages.DeltaY);

        var half = Assert.IsType<ScrollCommand>(matcher.TryMatch("scroll up half a page", context)!.Single());
        Assert.Equal(360, half.DeltaY);

        var pageKey = Assert.IsType<ScrollCommand>(matcher.TryMatch("page down", context)!.Single());
        Assert.Equal(-600, pageKey.DeltaY);
    }

    [Fact]
    public void ScrollRepeat_AgainAndLittleMoreAndExpiry()
    {
        var now = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var matcher = new InstantCommandMatcher(() => now);
        var context = new InstantContext(Bounds: Bounds);

        var first = Assert.IsType<ScrollCommand>(matcher.TryMatch("scroll down 2", context)!.Single());
        Assert.Equal(-240, first.DeltaY);

        now = now.AddSeconds(5);
        var again = Assert.IsType<ScrollCommand>(matcher.TryMatch("again", context)!.Single());
        Assert.Equal(-240, again.DeltaY);

        now = now.AddSeconds(1);
        var little = Assert.IsType<ScrollCommand>(matcher.TryMatch("a little more", context)!.Single());
        Assert.Equal(-120, little.DeltaY);

        now = now.AddSeconds(20);
        Assert.Null(matcher.TryMatch("again", context));
    }

    [Fact]
    public void AnotherPage_RepeatsRecentScroll_OtherwiseScrollsOnePageDown()
    {
        var now = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var context = new InstantContext(Bounds: Bounds);

        var fresh = new InstantCommandMatcher(() => now);
        var pageDown = Assert.IsType<ScrollCommand>(fresh.TryMatch("another page", context)!.Single());
        Assert.Equal(-600, pageDown.DeltaY);

        var matcher = new InstantCommandMatcher(() => now);
        var first = Assert.IsType<ScrollCommand>(matcher.TryMatch("scroll down 2", context)!.Single());
        Assert.Equal(-240, first.DeltaY);
        var repeated = Assert.IsType<ScrollCommand>(matcher.TryMatch("another page", context)!.Single());
        Assert.Equal(-240, repeated.DeltaY);
    }

    [Fact]
    public void Shortcuts_RespectBrowserOnlyRules()
    {
        var matcher = new InstantCommandMatcher();

        Assert.Equal(["ctrl", "tab"], Assert.IsType<PressCommand>(matcher.TryMatch("next tab")!.Single()).Keys);
        Assert.Equal(["ctrl", "shift", "tab"], Assert.IsType<PressCommand>(matcher.TryMatch("previous tab")!.Single()).Keys);
        Assert.Equal(["ctrl", "="], Assert.IsType<PressCommand>(matcher.TryMatch("zoom in")!.Single()).Keys);
        Assert.Equal(["ctrl", "-"], Assert.IsType<PressCommand>(matcher.TryMatch("zoom out")!.Single()).Keys);
        Assert.Equal(["ctrl", "z"], Assert.IsType<PressCommand>(matcher.TryMatch("undo")!.Single()).Keys);

        Assert.Null(matcher.TryMatch("find"));
        Assert.Null(matcher.TryMatch("find", new InstantContext(ForegroundApp: "notepad")));
        Assert.Null(matcher.TryMatch("reload", new InstantContext(ForegroundApp: "notepad")));
        Assert.Null(matcher.TryMatch("new tab"));

        var chrome = new InstantContext(ForegroundApp: "chrome");
        Assert.Equal(["ctrl", "f"], Assert.IsType<PressCommand>(matcher.TryMatch("find", chrome)!.Single()).Keys);
        Assert.Equal(["alt", "left"], Assert.IsType<PressCommand>(matcher.TryMatch("go back", chrome)!.Single()).Keys);
        Assert.Equal(["alt", "right"], Assert.IsType<PressCommand>(matcher.TryMatch("go forward", chrome)!.Single()).Keys);
        Assert.Equal(["ctrl", "r"], Assert.IsType<PressCommand>(matcher.TryMatch("refresh", chrome)!.Single()).Keys);
        Assert.Equal(["ctrl", "t"], Assert.IsType<PressCommand>(matcher.TryMatch("new tab", chrome)!.Single()).Keys);
    }

    [Fact]
    public void Press_SpokenChordsAndAliases()
    {
        var matcher = new InstantCommandMatcher();

        Assert.Equal(["ctrl", "l"], Assert.IsType<PressCommand>(matcher.TryMatch("press ctrl+l")!.Single()).Keys);
        Assert.Equal(["ctrl", "shift", "esc"], Assert.IsType<PressCommand>(matcher.TryMatch("press control shift escape")!.Single()).Keys);
        Assert.Equal(["pagedown"], Assert.IsType<PressCommand>(matcher.TryMatch("press page down")!.Single()).Keys);
        Assert.Equal(["win"], Assert.IsType<PressCommand>(matcher.TryMatch("press super")!.Single()).Keys);
        Assert.Equal(["alt", "space"], Assert.IsType<PressCommand>(matcher.TryMatch("press option space")!.Single()).Keys);
        Assert.Null(matcher.TryMatch("press ctrl+bogus"));
    }

    [Fact]
    public void Click_AtPointer_Variants()
    {
        var matcher = new InstantCommandMatcher();
        var context = new InstantContext(Pointer: new ScreenPoint(100, 200), Bounds: Bounds);

        var click = Assert.IsType<ClickCommand>(matcher.TryMatch("click here", context)!.Single());
        Assert.Equal((100, 200, "left", 1), (click.X, click.Y, click.Button, click.Count));

        var dbl = Assert.IsType<ClickCommand>(matcher.TryMatch("double click", context)!.Single());
        Assert.Equal(2, dbl.Count);

        var right = Assert.IsType<ClickCommand>(matcher.TryMatch("right-click", context)!.Single());
        Assert.Equal("right", right.Button);
        Assert.Equal(1, right.Count);

        var middle = Assert.IsType<ClickCommand>(matcher.TryMatch("middle click", context)!.Single());
        Assert.Equal("middle", middle.Button);

        Assert.Null(matcher.TryMatch("click", new InstantContext()));
        Assert.Null(matcher.TryMatch("click", new InstantContext(Pointer: new ScreenPoint(5000, 10), Bounds: Bounds)));
    }

    [Fact]
    public void Scroll_UsesPointerOrCentreOfBounds()
    {
        var matcher = new InstantCommandMatcher();
        var pointer = new InstantContext(Pointer: new ScreenPoint(50, 60), Bounds: Bounds);
        var atPointer = Assert.IsType<ScrollCommand>(matcher.TryMatch("scroll down", pointer)!.Single());
        Assert.Equal((50, 60), (atPointer.X, atPointer.Y));

        var centred = Assert.IsType<ScrollCommand>(matcher.TryMatch("scroll up", new InstantContext(Bounds: Bounds))!.Single());
        Assert.Equal((640, 360), (centred.X, centred.Y));
    }
}

public class LineParserFeatureTests
{
    [Fact]
    public void LenientForms_AreParsed()
    {
        var click = Assert.IsType<ClickCommand>(LineParser.ParseLine("1. `click 10, 20`"));
        Assert.Equal((10, 20), (click.X, click.Y));

        var fn = Assert.IsType<ClickCommand>(LineParser.ParseLine("click(10, 20)"));
        Assert.Equal((10, 20), (fn.X, fn.Y));

        var fnScroll = Assert.IsType<ScrollCommand>(LineParser.ParseLine("scroll(640, 360, down, 2)"));
        Assert.Equal((-240, 640, 360), (fnScroll.DeltaY, fnScroll.X, fnScroll.Y));

        var bullet = Assert.IsType<MoveCommand>(LineParser.ParseLine("- hover 5 6"));
        Assert.Equal((5, 6), (bullet.X, bullet.Y));

        var smart = Assert.IsType<TypeCommand>(LineParser.ParseLine("type \u201chello\u201d"));
        Assert.Equal("hello", smart.Text);

        Assert.Equal(2, Assert.IsType<ClickCommand>(LineParser.ParseLine("doubleclick 30 40")).Count);
        Assert.Equal("right", Assert.IsType<ClickCommand>(LineParser.ParseLine("rightclick 3 4")).Button);
        Assert.Equal("middle", Assert.IsType<ClickCommand>(LineParser.ParseLine("middleclick 3 4")).Button);
        Assert.Equal(500, Assert.IsType<WaitCommand>(LineParser.ParseLine("sleep 0.5s")).Milliseconds);
        Assert.Equal(2000, Assert.IsType<WaitCommand>(LineParser.ParseLine("wait 2s")).Milliseconds);
        Assert.Equal(500, Assert.IsType<WaitCommand>(LineParser.ParseLine("wait 500ms")).Milliseconds);

        var write = Assert.IsType<TypeCommand>(LineParser.ParseLine("write hello world"));
        Assert.Equal("hello world", write.Text);

        var hotkey = Assert.IsType<PressCommand>(LineParser.ParseLine("hotkey ctrl+s"));
        Assert.Equal(["ctrl", "s"], hotkey.Keys);

        var plus = Assert.IsType<PressCommand>(LineParser.ParseLine("press ctrl++"));
        Assert.Equal(["ctrl", "+"], plus.Keys);

        var finish = Assert.IsType<DoneCommand>(LineParser.ParseLine("finish \"all done\""));
        Assert.Equal("all done", finish.Summary);

        Assert.Equal("Done", Assert.IsType<DoneCommand>(LineParser.ParseLine("finish()")).Summary);

        var spacedDouble = Assert.IsType<ClickCommand>(LineParser.ParseLine("double click 10 20"));
        Assert.Equal(2, spacedDouble.Count);

        var rightClick = Assert.IsType<ClickCommand>(LineParser.ParseLine("1. right-click 10 20"));
        Assert.Equal("right", rightClick.Button);

        var middleClick = Assert.IsType<ClickCommand>(LineParser.ParseLine("middle click 1 2"));
        Assert.Equal("middle", middleClick.Button);
    }

    [Fact]
    public void MultiClickPhrasesInsideTypedText_AreNotRewritten()
    {
        var typed = Assert.IsType<TypeCommand>(LineParser.ParseLine("type \"double click the icon and right-click it\""));
        Assert.Equal("double click the icon and right-click it", typed.Text);

        var say = Assert.IsType<SayCommand>(LineParser.ParseLine("say \"please double click it\""));
        Assert.Equal("please double click it", say.Text);

        var done = Assert.IsType<DoneCommand>(LineParser.ParseLine("done \"I had to double click it\""));
        Assert.Equal("I had to double click it", done.Summary);
    }

    [Fact]
    public void EscapesAndScrollVariants_AreDecoded()
    {
        var multiline = Assert.IsType<TypeCommand>(LineParser.ParseLine("type \"line1\\nline2\\tend\""));
        Assert.Equal("line1\nline2\tend", multiline.Text);

        var path = Assert.IsType<TypeCommand>(LineParser.ParseLine("type \"C:\\\\Users\\\\Vivek\""));
        Assert.Equal("C:\\Users\\Vivek", path.Text);

        var up = Assert.IsType<ScrollCommand>(LineParser.ParseLine("scroll 100 200 up 2"));
        Assert.Equal((240, 100, 200), (up.DeltaY, up.X, up.Y));

        var pixels = Assert.IsType<ScrollCommand>(LineParser.ParseLine("scroll 100 200 0 -240"));
        Assert.Equal((-240, 0, 100, 200), (pixels.DeltaY, pixels.DeltaX, pixels.X, pixels.Y));

        var inspect = Assert.IsType<InspectCommand>(LineParser.ParseLine("inspect 10 20 30 40"));
        Assert.Equal((10, 20, 30, 40), (inspect.X, inspect.Y, inspect.Width, inspect.Height));
    }

    [Fact]
    public void InvalidCommands_AreRejected()
    {
        Assert.IsType<RejectedCommand>(LineParser.ParseLine("press ctrl+bogus"));
        Assert.IsType<RejectedCommand>(LineParser.ParseLine("press a+b+c+d+e+f"));
        Assert.IsType<RejectedCommand>(LineParser.ParseLine("wait 60000"));
        Assert.IsType<RejectedCommand>(LineParser.ParseLine("click 10"));
        Assert.IsType<RejectedCommand>(LineParser.ParseLine("click 10 20 sideways"));
        Assert.IsType<RejectedCommand>(LineParser.ParseLine("type"));
        Assert.IsType<RejectedCommand>(LineParser.ParseLine("open"));
        Assert.IsType<RejectedCommand>(LineParser.ParseLine("frobnicate 1 2"));
        Assert.IsType<RejectedCommand>(LineParser.ParseLine("```"));
    }

    [Fact]
    public void Streaming_SkipsProseAndCodeFences_AndFlushesTrailingCommand()
    {
        var parser = new LineParser();
        var commands = new List<AgentCommand>();

        commands.AddRange(parser.Feed(
            "Sure! Here is the plan:\n```\nclick 10 10\n```\nmove 5 5",
            ignoreProse: true));

        Assert.Single(commands);
        Assert.IsType<ClickCommand>(commands[0]);

        var tail = parser.Flush(ignoreProse: true);
        var move = Assert.IsType<MoveCommand>(Assert.Single(tail));
        Assert.Equal((5, 5), (move.X, move.Y));
    }
}

public class SafetyGateFeatureTests
{
    [Theory]
    [InlineData("alt+f4")]
    [InlineData("shift+ctrl+w")]
    [InlineData("shift+ctrl+W")]
    [InlineData("ctrl+q")]
    [InlineData("control+shift+del")]
    [InlineData("win+r")]
    [InlineData("win+x")]
    [InlineData("shift+delete")]
    [InlineData("ctrl+alt+delete")]
    public void DangerousChords_RequireConfirmation_RegardlessOfOrderOrAliases(string chord)
    {
        var gate = new SafetyGate();
        var keys = chord.Split('+');
        var result = gate.Evaluate(new PressCommand(keys, "press " + chord));
        Assert.Equal(SafetyVerdict.Confirm, result.Verdict);
    }

    [Fact]
    public void SafeChords_AreAllowed_AndUnknownKeysBlocked()
    {
        var gate = new SafetyGate();
        Assert.Equal(SafetyVerdict.Allow, gate.Evaluate(new PressCommand(["ctrl", "c"], "press ctrl+c")).Verdict);
        Assert.Equal(SafetyVerdict.Allow, gate.Evaluate(new PressCommand(["ctrl", "shift", "tab"], "press ctrl+shift+tab")).Verdict);
        Assert.Equal(SafetyVerdict.Block, gate.Evaluate(new PressCommand(["ctrl", "bogus"], "press ctrl+bogus")).Verdict);
        Assert.Equal(SafetyVerdict.Block, gate.Evaluate(new PressCommand([], "press")).Verdict);
    }

    [Fact]
    public void Type_IsCappedAt1000Chars_AndOrdinaryChatMessagesAreAllowed()
    {
        var gate = new SafetyGate();
        Assert.Equal(SafetyVerdict.Block, gate.Evaluate(new TypeCommand(new string('a', 1001), "type")).Verdict);
        Assert.Equal(SafetyVerdict.Allow, gate.Evaluate(new TypeCommand(new string('a', 1000), "type")).Verdict);
        Assert.Equal(SafetyVerdict.Allow, gate.Evaluate(new TypeCommand("send message to Vivek: Hello", "type")).Verdict);
        Assert.Equal(SafetyVerdict.Block, gate.Evaluate(new TypeCommand("format c:", "type")).Verdict);
        Assert.Equal(SafetyVerdict.Block, gate.Evaluate(new TypeCommand("Del /F something", "type")).Verdict);
    }

    [Fact]
    public void Launch_BlocksUnsupportedSchemesAndUnlistedApps()
    {
        var gate = new SafetyGate();
        Assert.Equal(SafetyVerdict.Block, gate.Evaluate(new LaunchCommand("file:///C:/Windows/System32/calc.exe", "open")).Verdict);
        Assert.Equal(SafetyVerdict.Block, gate.Evaluate(new LaunchCommand("javascript:alert(1)", "open")).Verdict);
        Assert.Equal(SafetyVerdict.Block, gate.Evaluate(new LaunchCommand("cmd", "open")).Verdict);
        Assert.Equal(SafetyVerdict.Allow, gate.Evaluate(new LaunchCommand("https://web.whatsapp.com", "open")).Verdict);
        Assert.Equal(SafetyVerdict.Block, gate.Evaluate(new RejectedCommand("bad", "bad")).Verdict);
    }
}

public class VoiceTextTests
{
    [Theory]
    [InlineData("[BLANK_AUDIO]", "")]
    [InlineData("(coughing)", "")]
    [InlineData("[Music] hello there", "hello there")]
    [InlineData("\u266a hello \u266a", "hello")]
    [InlineData("  Hello   world ", "Hello world")]
    [InlineData("...", "")]
    [InlineData("", "")]
    public void CleanTranscript_DropsNoiseTagsAndCollapsesSpace(string raw, string expected)
    {
        Assert.Equal(expected, VoiceText.CleanTranscript(raw));
    }

    [Theory]
    [InlineData("stop", true)]
    [InlineData("Stop!", true)]
    [InlineData("please stop", true)]
    [InlineData("stop stop", true)]
    [InlineData("cancel that", true)]
    [InlineData("never mind", true)]
    [InlineData("stop bro", true)]
    [InlineData("arre stop yaar", true)]
    [InlineData("stop na", true)]
    [InlineData("bas karo", true)]
    [InlineData("band karo", true)]
    [InlineData("ruk jao", true)]
    [InlineData("stop the timer", false)]
    [InlineData("stop scrolling", false)]
    [InlineData("open notepad", false)]
    [InlineData("open notepad bro", false)]
    public void IsStop_OnlyWholeUtteranceStopWords(string text, bool expected)
    {
        Assert.Equal(expected, VoiceText.IsStop(text));
    }
}

public class FrameDiffTests
{
    [Fact]
    public void IdenticalOrNegligibleChanges_AreNotDetected_VisibleChangesAre()
    {
        var a = new byte[64 * 36];
        var same = new byte[64 * 36];
        Assert.False(FrameDiff.HasChanged(a, same));
        Assert.Equal(0, FrameDiff.MeanAbsolute(a, same));

        var tiny = new byte[64 * 36];
        tiny[0] = 10;
        Assert.False(FrameDiff.HasChanged(a, tiny));

        var visible = new byte[64 * 36];
        for (int i = 0; i < 100; i++)
            visible[i] = 10;
        Assert.True(FrameDiff.HasChanged(a, visible));
    }

    [Fact]
    public void MissingOrMismatchedThumbprints_CannotBeCompared()
    {
        var a = new byte[10];
        Assert.False(FrameDiff.CanCompare(null, a));
        Assert.False(FrameDiff.CanCompare(a, new byte[11]));
        Assert.False(FrameDiff.HasChanged(null, a));
        Assert.True(double.IsNaN(FrameDiff.MeanAbsolute(null, a)));
    }
}

public class KeyNamesTests
{
    [Theory]
    [InlineData("Control", "ctrl")]
    [InlineData("Return", "enter")]
    [InlineData("Escape", "esc")]
    [InlineData("DEL", "delete")]
    [InlineData("Option", "alt")]
    [InlineData("Windows", "win")]
    [InlineData("A", "a")]
    [InlineData("5", "5")]
    [InlineData("+", "+")]
    [InlineData("page_up", "pageup")]
    public void Canonicalize_MapsAliasesAndSingleKeys(string raw, string expected)
    {
        Assert.Equal(expected, KeyNames.Canonicalize(raw));
    }

    [Theory]
    [InlineData("bogus")]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(null)]
    public void Canonicalize_ReturnsNullForUnknown(string? raw)
    {
        Assert.Null(KeyNames.Canonicalize(raw));
    }

    [Fact]
    public void VirtualKeys_Resolve()
    {
        Assert.True(KeyNames.TryGetVirtualKey("a", out ushort a));
        Assert.Equal(0x41, a);
        Assert.True(KeyNames.TryGetVirtualKey("enter", out ushort enter));
        Assert.Equal(0x0D, enter);
        Assert.True(KeyNames.TryGetVirtualKey("win", out ushort win));
        Assert.Equal(0x5B, win);
        Assert.False(KeyNames.TryGetVirtualKey("bogus", out _));
        Assert.True(KeyNames.IsExtendedKey(0x26));
        Assert.False(KeyNames.IsExtendedKey(0x41));
    }
}
