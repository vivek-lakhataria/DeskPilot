namespace DeskPilot.Core;

/// <summary>
/// A captured screen frame. <paramref name="Thumbprint"/> is an optional small
/// grayscale fingerprint used to detect whether the screen changed.
/// </summary>
public sealed record ScreenFrame(byte[] ImageBytes, FrameBounds Bounds, byte[]? Thumbprint = null);

public sealed record PlanRequest(
    string UserGoal,
    string History,
    byte[]? ScreenshotJpeg,
    int ImageWidth,
    int ImageHeight,
    string Feedback = "",
    int Turn = 1,
    int MaxTurns = 12);

public interface IBrainProvider
{
    string Name { get; }

    IAsyncEnumerable<string> StreamPlanAsync(
        PlanRequest request,
        CancellationToken ct = default);
}

public interface IScreenCapture
{
    ScreenFrame Capture();
}

public interface IInputExecutor
{
    Task ExecuteAsync(AgentCommand command, CancellationToken ct = default);

    /// <summary>Number of times the user took over since this executor started.</summary>
    long TakeoverCount => 0;

    /// <summary>Current pointer position in virtual-screen pixels, when known.</summary>
    ScreenPoint? GetPointerPosition() => null;

    /// <summary>Executable/process name of the foreground app, when known.</summary>
    string? GetForegroundAppName() => null;
}

/// <summary>Thrown by an executor when the user interrupts an in-progress action.</summary>
public sealed class UserTakeoverException : Exception
{
    public UserTakeoverException() : base("The user interrupted the agent.") { }
}
