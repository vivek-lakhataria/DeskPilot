using System.Text.RegularExpressions;

namespace DeskPilot.Core;

public sealed record AgentResult(bool Success, string Message, IReadOnlyList<string> ExecutedCommands);

public sealed class DesktopAgent
{
    private const int MaxTotalCommands = 60;
    private const int MaxEmptyReplies = 3;
    private const int MaxRepeatStreak = 2;

    private readonly IBrainProvider _brain;
    private readonly IInputExecutor _executor;
    private readonly IScreenCapture _screen;
    private readonly SafetyGate _safety;
    private readonly int _maxSteps;
    private readonly TimeSpan _postActionDelay;
    private readonly TimeSpan _settleTimeout;
    private readonly InstantCommandMatcher _instantMatcher;

    public DesktopAgent(
        IBrainProvider brain,
        IInputExecutor executor,
        IScreenCapture screen,
        SafetyGate? safety = null,
        int maxSteps = 12,
        TimeSpan? postActionDelay = null,
        TimeSpan? settleTimeout = null,
        InstantCommandMatcher? instantMatcher = null)
    {
        _brain = brain;
        _executor = executor;
        _screen = screen;
        _safety = safety ?? new SafetyGate();
        _maxSteps = Math.Max(1, maxSteps);
        _postActionDelay = postActionDelay ?? TimeSpan.FromMilliseconds(350);
        _settleTimeout = settleTimeout ?? TimeSpan.FromMilliseconds(1800);
        _instantMatcher = instantMatcher ?? new InstantCommandMatcher();
    }

    public async Task<AgentResult> RunAsync(
        string goal,
        Action<string>? onStatus = null,
        CancellationToken ct = default)
    {
        var history = new List<string>();
        var executed = new List<string>();
        var feedback = new List<string>();

        ct.ThrowIfCancellationRequested();

        // One frame gives instant commands the screen geometry and serves as the
        // first planner view when the request needs the vision loop.
        var frame = _screen.Capture();

        if (_instantMatcher.TryMatch(goal, BuildInstantContext(frame)) is { Count: > 0 } instant)
            return await RunInstantAsync(instant, onStatus, executed, ct);

        bool mutatedLastTurn = false;
        string lastMutatingRaw = string.Empty;
        byte[]? lastMutationBaseline = null;
        string? lastTurnSignature = null;
        int repeatStreak = 0;
        int emptyTurns = 0;
        int totalCommands = 0;

        for (int turn = 1; turn <= _maxSteps; turn++)
        {
            ct.ThrowIfCancellationRequested();

            if (turn > 1)
            {
                frame = await CaptureNextFrameAsync(frame, mutatedLastTurn, ct);

                if (mutatedLastTurn &&
                    lastMutationBaseline is { Length: > 0 } &&
                    FrameDiff.CanCompare(lastMutationBaseline, frame.Thumbprint) &&
                    !FrameDiff.HasChanged(lastMutationBaseline, frame.Thumbprint))
                {
                    feedback.Add(
                        $"Your last action '{Shorten(lastMutatingRaw)}' changed nothing on screen. " +
                        "Do not repeat the same action; try a different approach, or reply done if the goal is already complete.");
                }
            }

            // The frame shown to the planner at the start of this turn is the
            // baseline for "done" verification and for the next turn's "nothing
            // changed on screen" warning.
            byte[]? turnStartThumbprint = frame.Thumbprint;

            var turnFeedback = new List<string>(feedback);
            feedback.Clear();

            if (repeatStreak > 0 && lastTurnSignature is not null)
            {
                turnFeedback.Insert(
                    0,
                    $"Warning: you repeated the same actions as the turn before ({Shorten(lastTurnSignature)}). " +
                    "Do not repeat them; choose a different action.");
            }

            onStatus?.Invoke($"Step {turn}: looking at screen...");

            var request = new PlanRequest(
                goal,
                BuildHistory(history),
                frame.ImageBytes,
                frame.Bounds.ImageWidth,
                frame.Bounds.ImageHeight,
                Feedback: string.Join('\n', turnFeedback),
                Turn: turn,
                MaxTurns: _maxSteps);

            var parser = new LineParser();
            var turnSignatures = new List<string>();
            bool mutatedThisTurn = false;
            bool stopTurn = false;
            bool finished = false;
            bool parsedAnyCommand = false;
            string? stopMessage = null;
            string doneSummary = "Done";

            async Task ProcessCommandAsync(AgentCommand command)
            {
                if (stopTurn || finished)
                    return;

                parsedAnyCommand = true;

                switch (command)
                {
                    case SayCommand say:
                    {
                        var spoken = say.Text.Trim();
                        if (spoken.Length > 0)
                            onStatus?.Invoke(spoken);
                        history.Add($"Step {turn}: said \"{Shorten(spoken)}\"");
                        return;
                    }

                    case DoneCommand done:
                    {
                        var summary = string.IsNullOrWhiteSpace(done.Summary) ? "Done" : Shorten(done.Summary, 200);

                        // "done refused": if this turn changed nothing visible after a mutating
                        // action, ask the planner to check the screenshot and fix it instead.
                        if (mutatedThisTurn)
                        {
                            var verification = await PollForChangeAsync(turnStartThumbprint, ct);
                            if (verification.Frame is not null)
                                frame = verification.Frame;

                            if (verification.CanCompare && !verification.Changed)
                            {
                                history.Add(
                                    $"Step {turn}: done refused (nothing changed on screen after '{Shorten(lastMutatingRaw)}')");
                                feedback.Add(
                                    $"done refused: after '{Shorten(lastMutatingRaw)}' the screen did not change. " +
                                    "Look at the screenshot, perform the missing step, or fix the action before replying done.");
                                stopTurn = true;
                                return;
                            }
                        }

                        doneSummary = summary;
                        finished = true;
                        stopTurn = true;
                        return;
                    }

                    case RejectedCommand rejected:
                    {
                        history.Add($"Step {turn}: '{Shorten(command.Raw)}' was rejected ({rejected.Reason}).");
                        feedback.Add($"Rejected '{Shorten(command.Raw)}': {rejected.Reason}. Send a valid command line.");
                        stopTurn = true;
                        return;
                    }

                    case WaitCommand or InspectCommand:
                    {
                        onStatus?.Invoke($"Step {turn}: {command.Raw}");
                        if (command is WaitCommand)
                            await _executor.ExecuteAsync(command, ct);
                        history.Add($"Step {turn}: {command.Raw} -> ok");
                        return;
                    }
                }

                var boundsProblem = ValidateCoordinates(command, frame.Bounds);
                if (boundsProblem is not null)
                {
                    history.Add($"Step {turn}: '{Shorten(command.Raw)}' was rejected ({boundsProblem}).");
                    feedback.Add(
                        $"Rejected '{Shorten(command.Raw)}': {boundsProblem}. Use pixel coordinates inside the " +
                        $"{frame.Bounds.ImageWidth}x{frame.Bounds.ImageHeight} screenshot.");
                    stopTurn = true;
                    return;
                }

                var mapped = MapToScreen(command, frame.Bounds);
                var verdict = _safety.Evaluate(mapped);

                if (verdict.Verdict == SafetyVerdict.Confirm)
                {
                    stopMessage = $"Needs confirmation: {verdict.Reason}";
                    onStatus?.Invoke(stopMessage);
                    stopTurn = true;
                    return;
                }

                if (verdict.Verdict != SafetyVerdict.Allow)
                {
                    onStatus?.Invoke($"Blocked: {verdict.Reason}");
                    history.Add(
                        $"Step {turn}: '{Shorten(command.Raw)}' was blocked ({verdict.Reason}). " +
                        "Choose a different safe action or reply done.");
                    feedback.Add($"Blocked '{Shorten(command.Raw)}': {verdict.Reason}. Choose a different safe action.");
                    stopTurn = true;
                    return;
                }

                if (totalCommands >= MaxTotalCommands)
                {
                    stopMessage = $"Stopped after {MaxTotalCommands} actions without finishing.";
                    onStatus?.Invoke(stopMessage);
                    stopTurn = true;
                    return;
                }
                totalCommands++;

                onStatus?.Invoke($"Step {turn}: {command.Raw}");
                var takeoverBefore = _executor.TakeoverCount;
                try
                {
                    await _executor.ExecuteAsync(mapped, ct);
                }
                catch (UserTakeoverException)
                {
                    stopMessage = "Stopped: you took over the keyboard or mouse.";
                    onStatus?.Invoke(stopMessage);
                    stopTurn = true;
                    return;
                }

                if (_executor.TakeoverCount != takeoverBefore)
                {
                    stopMessage = "Stopped: you took over the keyboard or mouse.";
                    onStatus?.Invoke(stopMessage);
                    stopTurn = true;
                    return;
                }

                executed.Add(command.Raw);
                history.Add($"Step {turn}: {command.Raw} -> ok");

                if (IsMutating(command))
                {
                    mutatedThisTurn = true;
                    lastMutatingRaw = command.Raw;
                    turnSignatures.Add(Signature(command));
                }
            }

            await foreach (var chunk in _brain.StreamPlanAsync(request, ct))
            {
                ct.ThrowIfCancellationRequested();

                foreach (var command in parser.Feed(chunk, ignoreProse: true))
                {
                    await ProcessCommandAsync(command);
                    if (stopTurn)
                        break;
                }

                if (stopTurn)
                    break;
            }

            if (!stopTurn)
            {
                foreach (var command in parser.Flush(ignoreProse: true))
                {
                    await ProcessCommandAsync(command);
                    if (stopTurn)
                        break;
                }
            }

            if (stopMessage is not null)
                return new AgentResult(false, stopMessage, executed);

            if (finished)
            {
                onStatus?.Invoke(doneSummary);
                return new AgentResult(true, doneSummary, executed);
            }

            if (stopTurn)
            {
                // Rejected, blocked, or refused-done: the next turn receives the feedback.
                mutatedLastTurn = false;
                emptyTurns = 0;
                continue;
            }

            if (!parsedAnyCommand)
            {
                emptyTurns++;
                history.Add($"Step {turn}: your previous reply had no command.");
                feedback.Add("Your previous reply had no command. Reply with one command per line from the list, or done with a short summary.");
                if (emptyTurns >= MaxEmptyReplies)
                {
                    var noCommands = $"Stopped: the planner returned no commands after {emptyTurns} tries.";
                    onStatus?.Invoke(noCommands);
                    return new AgentResult(false, noCommands, executed);
                }
                mutatedLastTurn = false;
                continue;
            }

            emptyTurns = 0;

            if (mutatedThisTurn)
            {
                var signature = string.Join(" | ", turnSignatures);
                if (signature == lastTurnSignature)
                {
                    repeatStreak++;
                    if (repeatStreak >= MaxRepeatStreak)
                    {
                        var stuck = $"Stopped: the planner repeated the same actions {repeatStreak + 1} times without progress.";
                        onStatus?.Invoke(stuck);
                        return new AgentResult(false, stuck, executed);
                    }
                }
                else
                {
                    repeatStreak = 0;
                    lastTurnSignature = signature;
                }
            }
            else
            {
                repeatStreak = 0;
            }

            mutatedLastTurn = mutatedThisTurn;
            lastMutationBaseline = mutatedThisTurn ? turnStartThumbprint : null;
        }

        var stopped = $"Stopped after {_maxSteps} steps without finishing.";
        onStatus?.Invoke(stopped);
        return new AgentResult(false, stopped, executed);
    }

    private async Task<AgentResult> RunInstantAsync(
        IReadOnlyList<AgentCommand> commands,
        Action<string>? onStatus,
        List<string> executed,
        CancellationToken ct)
    {
        foreach (var command in commands)
        {
            ct.ThrowIfCancellationRequested();

            switch (command)
            {
                case DoneCommand done:
                {
                    var summary = string.IsNullOrWhiteSpace(done.Summary) ? "Done" : done.Summary;
                    onStatus?.Invoke(summary);
                    return new AgentResult(true, summary, executed);
                }
                case SayCommand say:
                    if (!string.IsNullOrWhiteSpace(say.Text))
                        onStatus?.Invoke(say.Text);
                    continue;
                case InspectCommand:
                    continue;
            }

            var verdict = _safety.Evaluate(command);

            if (verdict.Verdict == SafetyVerdict.Confirm)
            {
                var message = $"Needs confirmation: {verdict.Reason}";
                onStatus?.Invoke(message);
                return new AgentResult(false, message, executed);
            }

            if (verdict.Verdict != SafetyVerdict.Allow)
            {
                onStatus?.Invoke($"Blocked: {verdict.Reason}");
                return new AgentResult(false, $"Blocked: {verdict.Reason}", executed);
            }

            onStatus?.Invoke(command.Raw);
            try
            {
                await _executor.ExecuteAsync(command, ct);
            }
            catch (UserTakeoverException)
            {
                var message = "Stopped: you took over the keyboard or mouse.";
                onStatus?.Invoke(message);
                return new AgentResult(false, message, executed);
            }

            executed.Add(command.Raw);
        }

        var summaryText = DescribeInstant(commands);
        onStatus?.Invoke(summaryText);
        return new AgentResult(true, summaryText, executed);
    }

    private InstantContext BuildInstantContext(ScreenFrame frame)
    {
        ScreenPoint? pointer = null;
        string? foreground = null;
        try
        {
            pointer = _executor.GetPointerPosition();
            foreground = _executor.GetForegroundAppName();
        }
        catch
        {
            // Pointer or foreground app is optional information for instant commands.
        }

        return new InstantContext(pointer, frame.Bounds, foreground);
    }

    /// <summary>
    /// Waits for the screen to show the effect of the previous turn's actions
    /// (polling at about 5 fps, like Freefall's settle gate) before showing the
    /// planner a fresh frame. Returns as soon as the frame differs.
    /// </summary>
    private async Task<ScreenFrame> CaptureNextFrameAsync(
        ScreenFrame previous,
        bool mutatedLastTurn,
        CancellationToken ct)
    {
        if (!mutatedLastTurn || previous.Thumbprint is not { Length: > 0 })
        {
            if (mutatedLastTurn && _postActionDelay > TimeSpan.Zero)
                await Task.Delay(_postActionDelay, ct);
            return _screen.Capture();
        }

        var deadline = DateTime.UtcNow + _settleTimeout;
        var frame = _screen.Capture();

        while (_settleTimeout > TimeSpan.Zero &&
               !FrameDiff.HasChanged(previous.Thumbprint, frame.Thumbprint) &&
               DateTime.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();
            await Task.Delay(180, ct);
            frame = _screen.Capture();
        }

        return frame;
    }

    /// <summary>
    /// Polls for a visible change against <paramref name="baseline"/> (the frame
    /// shown to the planner at the start of the turn). Used to verify "done".
    /// </summary>
    private async Task<(bool CanCompare, bool Changed, ScreenFrame? Frame)> PollForChangeAsync(
        byte[]? baseline,
        CancellationToken ct)
    {
        if (baseline is not { Length: > 0 } || _settleTimeout <= TimeSpan.Zero)
        {
            if (baseline is not { Length: > 0 } && _postActionDelay > TimeSpan.Zero)
                await Task.Delay(_postActionDelay, ct);
            return (false, true, null);
        }

        var deadline = DateTime.UtcNow + _settleTimeout;
        var frame = _screen.Capture();

        while (FrameDiff.CanCompare(baseline, frame.Thumbprint) &&
               !FrameDiff.HasChanged(baseline, frame.Thumbprint) &&
               DateTime.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();
            await Task.Delay(180, ct);
            frame = _screen.Capture();
        }

        bool canCompare = FrameDiff.CanCompare(baseline, frame.Thumbprint);
        bool changed = canCompare && FrameDiff.HasChanged(baseline, frame.Thumbprint);
        return (canCompare, changed, frame);
    }

    private static string DescribeInstant(IReadOnlyList<AgentCommand> commands)
    {
        var launch = commands.OfType<LaunchCommand>().FirstOrDefault();
        var type = commands.OfType<TypeCommand>().FirstOrDefault();
        if (launch is not null && type is not null)
            return $"Opened {launch.Application} and typed the text";
        if (type is not null)
            return "Typed the text";
        if (launch is not null)
            return $"Opened {launch.Application}";

        var scroll = commands.OfType<ScrollCommand>().FirstOrDefault();
        if (scroll is not null)
            return scroll.DeltaY < 0 ? "Scrolled down" : scroll.DeltaY > 0 ? "Scrolled up" : "Scrolled";

        var press = commands.OfType<PressCommand>().FirstOrDefault();
        if (press is not null)
            return $"Pressed {string.Join('+', press.Keys)}";

        if (commands.OfType<ClickCommand>().Any())
            return "Clicked";

        return "Done";
    }

    private static string? ValidateCoordinates(AgentCommand command, FrameBounds b)
    {
        string? Check(int x, int y) =>
            x >= 0 && y >= 0 && x <= b.ImageWidth && y <= b.ImageHeight
                ? null
                : $"coordinates ({x},{y}) are outside the screenshot";

        return command switch
        {
            ClickCommand c => Check(c.X, c.Y),
            MoveCommand m => Check(m.X, m.Y),
            DragCommand d => Check(d.X1, d.Y1) ?? Check(d.X2, d.Y2),
            ScrollCommand s when s.X is int sx && s.Y is int sy => Check(sx, sy),
            InspectCommand i => Check(i.X, i.Y) ?? Check(i.X + i.Width, i.Y + i.Height),
            _ => null
        };
    }

    private static bool IsMutating(AgentCommand command) => command is
        ClickCommand or DragCommand or TypeCommand or PressCommand or LaunchCommand or ScrollCommand;

    private static string Signature(AgentCommand command) =>
        Regex.Replace(command.Raw.Trim().ToLowerInvariant(), @"\s+", " ");

    private static string BuildHistory(IReadOnlyList<string> history)
    {
        if (history.Count == 0)
            return "(no actions yet)";

        return string.Join('\n', history.TakeLast(24).Select(line => Shorten(line)));
    }

    private static string Shorten(string line, int max = 240) =>
        line.Length <= max ? line : line[..(max - 3)] + "...";

    private static AgentCommand MapToScreen(AgentCommand command, FrameBounds bounds) => command switch
    {
        ClickCommand c => RemapClick(c, bounds),
        MoveCommand m => RemapMove(m, bounds),
        DragCommand d => RemapDrag(d, bounds),
        ScrollCommand s when s.X is int x && s.Y is int y => RemapScroll(s, x, y, bounds),
        _ => command
    };

    private static AgentCommand RemapClick(ClickCommand c, FrameBounds bounds)
    {
        var pt = CoordinateMapper.MapFromImage(c.X, c.Y, bounds);
        return new ClickCommand(pt.X, pt.Y, c.Raw, c.Button, c.Count);
    }

    private static AgentCommand RemapMove(MoveCommand m, FrameBounds bounds)
    {
        var pt = CoordinateMapper.MapFromImage(m.X, m.Y, bounds);
        return new MoveCommand(pt.X, pt.Y, m.Raw);
    }

    private static AgentCommand RemapDrag(DragCommand d, FrameBounds bounds)
    {
        var start = CoordinateMapper.MapFromImage(d.X1, d.Y1, bounds);
        var end = CoordinateMapper.MapFromImage(d.X2, d.Y2, bounds);
        return new DragCommand(start.X, start.Y, end.X, end.Y, d.Raw, d.Button);
    }

    private static AgentCommand RemapScroll(ScrollCommand s, int x, int y, FrameBounds bounds)
    {
        var pt = CoordinateMapper.MapFromImage(x, y, bounds);
        return new ScrollCommand(s.DeltaY, s.Raw, pt.X, pt.Y, s.DeltaX);
    }
}
