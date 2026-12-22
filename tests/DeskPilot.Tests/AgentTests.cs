using DeskPilot.Core;
using Xunit;

namespace DeskPilot.Tests;

public class AgentTests
{
    [Fact]
    public void LineParser_ParsesClickDoubleScrollAndOpen()
    {
        var click = Assert.IsType<ClickCommand>(LineParser.ParseLine("click 100 200 right x2"));
        Assert.Equal(100, click.X);
        Assert.Equal(200, click.Y);
        Assert.Equal("right", click.Button);
        Assert.Equal(2, click.Count);

        var dbl = Assert.IsType<ClickCommand>(LineParser.ParseLine("double 30 40"));
        Assert.Equal(2, dbl.Count);

        var scroll = Assert.IsType<ScrollCommand>(LineParser.ParseLine("scroll 640 360 down"));
        Assert.Equal(-360, scroll.DeltaY);
        Assert.Equal(640, scroll.X);
        Assert.Equal(360, scroll.Y);

        var move = Assert.IsType<MoveCommand>(LineParser.ParseLine("move 12 34"));
        Assert.Equal(12, move.X);
        Assert.Equal(34, move.Y);
    }

    [Fact]
    public void SafetyGate_AllowsWebUrls_AndBlocksOtherSchemesAndApps()
    {
        var gate = new SafetyGate();

        var web = Assert.IsType<LaunchCommand>(LineParser.ParseLine("open \"web.whatsapp.com\""));
        Assert.Equal("https://web.whatsapp.com", web.Application);
        Assert.Equal(SafetyVerdict.Allow, gate.Evaluate(web).Verdict);

        var unsupported = Assert.IsType<LaunchCommand>(LineParser.ParseLine("open \"file:///C:/Windows/System32/calc.exe\""));
        Assert.Equal(SafetyVerdict.Block, gate.Evaluate(unsupported).Verdict);

        var powershell = Assert.IsType<LaunchCommand>(LineParser.ParseLine("open powershell"));
        Assert.Equal(SafetyVerdict.Block, gate.Evaluate(powershell).Verdict);
    }

    [Fact]
    public async Task DesktopAgent_MapsImageCoordinates_AndExecutesUntilDone()
    {
        var bounds = new FrameBounds(
            ImageWidth: 100,
            ImageHeight: 50,
            VirtualLeft: 0,
            VirtualTop: 0,
            VirtualWidth: 200,
            VirtualHeight: 100);
        var screen = new FakeScreen(new ScreenFrame([1, 2, 3], bounds));
        var provider = new ScriptedProvider(
            "click 50 25\n",
            "type \"hello\"\n",
            "done \"typed hello\"\n");
        var executor = new RecordingExecutor();
        var agent = new DesktopAgent(provider, executor, screen, maxSteps: 5, postActionDelay: TimeSpan.Zero);

        var result = await agent.RunAsync("click the box and put hello in it");

        Assert.True(result.Success);
        Assert.Equal("typed hello", result.Message);
        Assert.Equal(3, provider.Requests.Count);
        Assert.All(provider.Requests, r =>
        {
            Assert.Equal(100, r.ImageWidth);
            Assert.Equal(50, r.ImageHeight);
            Assert.Equal([1, 2, 3], r.ScreenshotJpeg);
        });

        var click = Assert.IsType<ClickCommand>(executor.Commands[0]);
        Assert.Equal(100, click.X);
        Assert.Equal(50, click.Y);

        var type = Assert.IsType<TypeCommand>(executor.Commands[1]);
        Assert.Equal("hello", type.Text);
    }

    [Fact]
    public async Task DesktopAgent_SkipsBlockedCommand_AndStopsOnConfirmation()
    {
        var bounds = new FrameBounds(100, 50, 0, 0, 100, 50);
        var screen = new FakeScreen(new ScreenFrame([1], bounds));
        var provider = new ScriptedProvider(
            "open powershell\n",
            "press alt+f4\n",
            "done \"should not reach\"\n");
        var executor = new RecordingExecutor();
        var agent = new DesktopAgent(provider, executor, screen, maxSteps: 5, postActionDelay: TimeSpan.Zero);

        var result = await agent.RunAsync("do something risky");

        Assert.False(result.Success);
        Assert.Contains("confirmation", result.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(executor.Commands);
        Assert.Equal(2, provider.Requests.Count);
        Assert.Contains("blocked", provider.Requests[1].History, StringComparison.OrdinalIgnoreCase);
    }

    private sealed class FakeScreen(ScreenFrame frame) : IScreenCapture
    {
        public ScreenFrame Capture() => frame;
    }

    private sealed class ScriptedProvider(params string[] responses) : IBrainProvider
    {
        private int _index;
        public List<PlanRequest> Requests { get; } = [];
        public string Name => "scripted";

        public async IAsyncEnumerable<string> StreamPlanAsync(
            PlanRequest request,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
        {
            Requests.Add(request);
            var response = responses[Math.Min(_index++, responses.Length - 1)];
            await Task.Yield();
            yield return response;
        }
    }

    private sealed class RecordingExecutor : IInputExecutor
    {
        public List<AgentCommand> Commands { get; } = [];

        public Task ExecuteAsync(AgentCommand command, CancellationToken ct = default)
        {
            Commands.Add(command);
            return Task.CompletedTask;
        }
    }
}
