using DeskPilot.Core;
using Xunit;

namespace DeskPilot.Tests;

public class CoreTests
{
    [Fact]
    public void LineParser_HandlesPartialChunksAndEscapedQuotes()
    {
        var parser = new LineParser();
        var commands = new List<AgentCommand>();

        commands.AddRange(parser.Feed("press ctrl+"));
        Assert.Empty(commands);

        commands.AddRange(parser.Feed("l\ntype \"hello \\\"world\\\"\"\n"));
        Assert.Equal(2, commands.Count);

        var press = Assert.IsType<PressCommand>(commands[0]);
        Assert.Equal(["ctrl", "l"], press.Keys);

        var type = Assert.IsType<TypeCommand>(commands[1]);
        Assert.Equal("hello \"world\"", type.Text);
    }

    [Fact]
    public void SafetyGate_BlocksDangerousShellText_AndConfirmsAltF4()
    {
        var gate = new SafetyGate();

        var block = gate.Evaluate(new TypeCommand("sudo rm -rf /", "type \"sudo rm -rf /\""));
        Assert.Equal(SafetyVerdict.Block, block.Verdict);

        var confirm = gate.Evaluate(new PressCommand(["alt", "f4"], "press alt+f4"));
        Assert.Equal(SafetyVerdict.Confirm, confirm.Verdict);
    }

    [Fact]
    public void LaunchCommand_AllowsNotepadAndBlocksUnlistedApplications()
    {
        var parser = new LineParser();
        var gate = new SafetyGate();

        var notepad = parser.Feed("launch notepad\n").Single();
        var unknown = parser.Feed("launch powershell\n").Single();

        Assert.Equal(SafetyVerdict.Allow, gate.Evaluate(notepad).Verdict);
        Assert.Equal(SafetyVerdict.Block, gate.Evaluate(unknown).Verdict);
    }

    [Fact]
    public void CoordinateMapper_MapsSecondaryMonitorWithNegativeOffset()
    {
        var bounds = new FrameBounds(
            ImageWidth: 1280,
            ImageHeight: 360,
            VirtualLeft: -1920,
            VirtualTop: 0,
            VirtualWidth: 3840,
            VirtualHeight: 1080);

        var pt = CoordinateMapper.MapFromImage(0, 180, bounds);
        Assert.Equal(-1920, pt.X);
        Assert.Equal(540, pt.Y);
    }
}
