using System.Runtime.CompilerServices;
using DeskPilot.Core;
using Xunit;

namespace DeskPilot.Tests;

public class AgentLoopTests
{
    private static readonly FrameBounds Bounds = new(100, 50, 0, 0, 100, 50);

    [Fact]
    public async Task StreamedLines_ExecuteAsSoonAsEachLineCompletes()
    {
        var screen = new SequenceScreen(new ScreenFrame([1], Bounds));
        var executor = new RecordingExecutor();
        var provider = new StreamingProvider(executor);
        var agent = new DesktopAgent(provider, executor, screen, maxSteps: 5, postActionDelay: TimeSpan.Zero);

        var result = await agent.RunAsync("click the thing and move the pointer");

        Assert.True(result.Success);
        Assert.Equal("ok", result.Message);
        Assert.Equal(1, provider.RequestsCount);
        // Provider observed: nothing executed before a full line arrived, then both
        // commands from the second chunk were already executed before it resumed.
        Assert.Equal([0, 2], provider.SeenCounts);
        Assert.Collection(
            executor.Commands,
            c => Assert.Equal((10, 10), (Assert.IsType<ClickCommand>(c).X, Assert.IsType<ClickCommand>(c).Y)),
            c => Assert.IsType<MoveCommand>(c));
    }

    [Fact]
    public async Task RejectedLine_StopsRestOfTurn_AndFeedsBackToNextTurn()
    {
        var screen = new SequenceScreen(new ScreenFrame([1], Bounds));
        var executor = new RecordingExecutor();
        var provider = new ScriptedProvider(
            "click abc\nclick 20 20\ndone \"no\"\n",
            "done \"fixed\"\n");
        var agent = new DesktopAgent(provider, executor, screen, maxSteps: 5, postActionDelay: TimeSpan.Zero);

        var result = await agent.RunAsync("do the thing");

        Assert.True(result.Success);
        Assert.Equal("fixed", result.Message);
        Assert.Empty(executor.Commands);
        Assert.Equal(2, provider.Requests.Count);
        Assert.Contains("Rejected 'click abc'", provider.Requests[1].Feedback);
        Assert.Contains("rejected", provider.Requests[1].History, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task BlockedLine_StopsRestOfTurn_AndFeedsBack()
    {
        var screen = new SequenceScreen(new ScreenFrame([1], Bounds));
        var executor = new RecordingExecutor();
        var provider = new ScriptedProvider(
            "open powershell\nclick 10 10\ndone \"x\"\n",
            "done \"ok\"\n");
        var agent = new DesktopAgent(provider, executor, screen, maxSteps: 5, postActionDelay: TimeSpan.Zero);

        var result = await agent.RunAsync("do the thing");

        Assert.True(result.Success);
        Assert.Empty(executor.Commands);
        Assert.Equal(2, provider.Requests.Count);
        Assert.Contains("Blocked 'open powershell'", provider.Requests[1].Feedback);
    }

    [Fact]
    public async Task Confirmation_StopsRunImmediately()
    {
        var screen = new SequenceScreen(new ScreenFrame([1], Bounds));
        var executor = new RecordingExecutor();
        var provider = new ScriptedProvider("press alt+f4\nclick 10 10\ndone \"x\"\n");
        var agent = new DesktopAgent(provider, executor, screen, maxSteps: 5, postActionDelay: TimeSpan.Zero);

        var result = await agent.RunAsync("close the window");

        Assert.False(result.Success);
        Assert.Contains("Needs confirmation", result.Message);
        Assert.Empty(executor.Commands);
        Assert.Single(provider.Requests);
    }

    [Fact]
    public async Task OutOfBoundsCoordinates_AreRejectedWithFeedback()
    {
        var screen = new SequenceScreen(new ScreenFrame([1], Bounds));
        var executor = new RecordingExecutor();
        var provider = new ScriptedProvider(
            "click 150 20\nclick 10 10\ndone \"x\"\n",
            "done \"ok\"\n");
        var agent = new DesktopAgent(provider, executor, screen, maxSteps: 5, postActionDelay: TimeSpan.Zero);

        var result = await agent.RunAsync("do the thing");

        Assert.True(result.Success);
        Assert.Empty(executor.Commands);
        Assert.Equal(2, provider.Requests.Count);
        Assert.Contains("outside the screenshot", provider.Requests[1].Feedback);
    }

    [Fact]
    public async Task RepeatedActions_WarnThenStopAsStuck()
    {
        var thumb = new byte[64 * 36];
        var screen = new SequenceScreen(new ScreenFrame([1], Bounds, thumb));
        var executor = new RecordingExecutor();
        var provider = new ScriptedProvider("click 10 10\n");
        var agent = new DesktopAgent(
            provider,
            executor,
            screen,
            maxSteps: 6,
            postActionDelay: TimeSpan.Zero,
            settleTimeout: TimeSpan.Zero);

        var result = await agent.RunAsync("do the thing");

        Assert.False(result.Success);
        Assert.Contains("repeated the same actions", result.Message);
        Assert.Equal(3, provider.Requests.Count);
        Assert.Equal(3, executor.Commands.Count);
        Assert.Contains("changed nothing on screen", provider.Requests[1].Feedback);
        Assert.Contains("repeated the same actions", provider.Requests[2].Feedback);
    }

    [Fact]
    public async Task Done_IsRefused_WhenMutatingActionChangedNothingOnScreen()
    {
        var thumb = new byte[64 * 36];
        var screen = new SequenceScreen(new ScreenFrame([1], Bounds, thumb));
        var executor = new RecordingExecutor();
        var provider = new ScriptedProvider(
            "click 10 10\ndone \"finished\"\n",
            "done \"really done\"\n");
        var agent = new DesktopAgent(
            provider,
            executor,
            screen,
            maxSteps: 5,
            postActionDelay: TimeSpan.Zero,
            settleTimeout: TimeSpan.FromMilliseconds(40));

        var result = await agent.RunAsync("do the thing");

        Assert.True(result.Success);
        Assert.Equal("really done", result.Message);
        Assert.Equal(2, provider.Requests.Count);
        Assert.Contains("done refused", provider.Requests[1].Feedback);
        Assert.Contains("done refused", provider.Requests[1].History);
        Assert.Single(executor.Commands);
    }

    [Fact]
    public async Task Done_IsAccepted_WhenScreenChangedAfterMutatingAction()
    {
        var before = new byte[64 * 36];
        var after = new byte[64 * 36];
        Array.Fill(after, (byte)255);
        var screen = new SequenceScreen(
            new ScreenFrame([1], Bounds, before),
            new ScreenFrame([2], Bounds, after));
        var executor = new RecordingExecutor();
        var provider = new ScriptedProvider("click 10 10\ndone \"finished\"\n");
        var agent = new DesktopAgent(
            provider,
            executor,
            screen,
            maxSteps: 5,
            postActionDelay: TimeSpan.Zero,
            settleTimeout: TimeSpan.FromMilliseconds(500));

        var result = await agent.RunAsync("do the thing");

        Assert.True(result.Success);
        Assert.Equal("finished", result.Message);
        Assert.Single(provider.Requests);
        Assert.Single(executor.Commands);
    }

    [Fact]
    public async Task EmptyReplies_AreRetriedThenStop()
    {
        var screen = new SequenceScreen(new ScreenFrame([1], Bounds));
        var executor = new RecordingExecutor();
        var provider = new ScriptedProvider("", "\n", "Sorry, I cannot help with that.\n");
        var agent = new DesktopAgent(provider, executor, screen, maxSteps: 10, postActionDelay: TimeSpan.Zero);

        var result = await agent.RunAsync("do the thing");

        Assert.False(result.Success);
        Assert.Contains("no commands", result.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(3, provider.Requests.Count);
        Assert.Contains("had no command", provider.Requests[1].Feedback);
    }

    [Fact]
    public async Task SayIsStatusOnly_AndInspectIsNotExecuted()
    {
        var screen = new SequenceScreen(new ScreenFrame([1], Bounds));
        var executor = new RecordingExecutor();
        var provider = new ScriptedProvider("say \"working\"\ninspect 1 2 3 4\nclick 10 10\ndone \"done\"\n");
        var agent = new DesktopAgent(provider, executor, screen, maxSteps: 5, postActionDelay: TimeSpan.Zero);
        var statuses = new List<string>();

        var result = await agent.RunAsync("do the thing", statuses.Add);

        Assert.True(result.Success);
        Assert.Single(executor.Commands);
        Assert.IsType<ClickCommand>(executor.Commands[0]);
        Assert.Contains("working", statuses);
        Assert.Contains("done", statuses);
    }

    [Fact]
    public async Task UserTakeover_StopsRun()
    {
        var screen = new SequenceScreen(new ScreenFrame([1], Bounds));
        var executor = new TakeoverExecutor();
        var provider = new ScriptedProvider("click 10 10\nclick 20 20\n");
        var agent = new DesktopAgent(provider, executor, screen, maxSteps: 5, postActionDelay: TimeSpan.Zero);

        var result = await agent.RunAsync("do the thing");

        Assert.False(result.Success);
        Assert.Contains("took over", result.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1, executor.Attempts);
    }

    [Fact]
    public async Task InstantPlan_ExecutesWithoutCallingPlanner()
    {
        var screen = new SequenceScreen(new ScreenFrame([1], Bounds));
        var executor = new RecordingExecutor();
        var provider = new ScriptedProvider("click 10 10\n");
        var agent = new DesktopAgent(provider, executor, screen, maxSteps: 5, postActionDelay: TimeSpan.Zero);

        var result = await agent.RunAsync("open notepad and type Hello world");

        Assert.True(result.Success);
        Assert.Equal("Opened notepad and typed the text", result.Message);
        Assert.Empty(provider.Requests);
        Assert.Collection(
            executor.Commands,
            c => Assert.Equal("notepad", Assert.IsType<LaunchCommand>(c).Application),
            c => Assert.IsType<WaitCommand>(c),
            c => Assert.Equal("Hello world", Assert.IsType<TypeCommand>(c).Text));
    }

    [Fact]
    public async Task InstantPlan_StillGoesThroughSafetyGate()
    {
        var screen = new SequenceScreen(new ScreenFrame([1], Bounds));
        var executor = new RecordingExecutor();
        var provider = new ScriptedProvider("done \"nope\"\n");
        var agent = new DesktopAgent(provider, executor, screen, maxSteps: 5, postActionDelay: TimeSpan.Zero);

        var blockedApp = await agent.RunAsync("open cmd");
        Assert.False(blockedApp.Success);
        Assert.Contains("Blocked", blockedApp.Message);

        var blockedText = await agent.RunAsync("type \"rm -rf /\"");
        Assert.False(blockedText.Success);
        Assert.Contains("Blocked", blockedText.Message);

        Assert.Empty(executor.Commands);
        Assert.Empty(provider.Requests);
    }

    private sealed class SequenceScreen(params ScreenFrame[] frames) : IScreenCapture
    {
        private int _index;
        public ScreenFrame Capture() => frames[Math.Min(_index++, frames.Length - 1)];
    }

    private sealed class ScriptedProvider(params string[] responses) : IBrainProvider
    {
        private int _index;
        public List<PlanRequest> Requests { get; } = [];
        public string Name => "scripted";

        public async IAsyncEnumerable<string> StreamPlanAsync(
            PlanRequest request,
            [EnumeratorCancellation] CancellationToken ct = default)
        {
            Requests.Add(request);
            var response = responses[Math.Min(_index++, responses.Length - 1)];
            await Task.Yield();
            yield return response;
        }
    }

    private sealed class StreamingProvider(RecordingExecutor executor) : IBrainProvider
    {
        public int RequestsCount { get; private set; }
        public List<int> SeenCounts { get; } = [];
        public string Name => "streaming";

        public async IAsyncEnumerable<string> StreamPlanAsync(
            PlanRequest request,
            [EnumeratorCancellation] CancellationToken ct = default)
        {
            RequestsCount++;
            yield return "click 10 1";
            SeenCounts.Add(executor.Commands.Count);
            yield return "0\nmove 20 20\n";
            SeenCounts.Add(executor.Commands.Count);
            yield return "done \"ok\"\n";
            await Task.CompletedTask;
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

    private sealed class TakeoverExecutor : IInputExecutor
    {
        public int Attempts { get; private set; }

        public Task ExecuteAsync(AgentCommand command, CancellationToken ct = default)
        {
            Attempts++;
            throw new UserTakeoverException();
        }
    }
}
