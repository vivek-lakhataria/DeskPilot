namespace DeskPilot.Core;

public abstract record AgentCommand(string Raw);

public sealed record ClickCommand(
    int X,
    int Y,
    string Raw,
    string Button = "left",
    int Count = 1) : AgentCommand(Raw);

public sealed record MoveCommand(int X, int Y, string Raw) : AgentCommand(Raw);

public sealed record DragCommand(
    int X1,
    int Y1,
    int X2,
    int Y2,
    string Raw,
    string Button = "left") : AgentCommand(Raw);

public sealed record TypeCommand(string Text, string Raw) : AgentCommand(Raw);
public sealed record PressCommand(IReadOnlyList<string> Keys, string Raw) : AgentCommand(Raw);
public sealed record LaunchCommand(string Application, string Raw) : AgentCommand(Raw);

/// <summary>
/// Wheel scroll. DeltaY &gt; 0 scrolls up, DeltaY &lt; 0 scrolls down.
/// DeltaX &gt; 0 scrolls right, DeltaX &lt; 0 scrolls left (in pixels, 120 ≈ one notch).
/// </summary>
public sealed record ScrollCommand(
    int DeltaY,
    string Raw,
    int? X = null,
    int? Y = null,
    int DeltaX = 0) : AgentCommand(Raw);

public sealed record WaitCommand(int Milliseconds, string Raw) : AgentCommand(Raw);
public sealed record InspectCommand(int X, int Y, int Width, int Height, string Raw) : AgentCommand(Raw);
public sealed record SayCommand(string Text, string Raw) : AgentCommand(Raw);
public sealed record DoneCommand(string Summary, string Raw) : AgentCommand(Raw);
public sealed record RejectedCommand(string Reason, string Raw) : AgentCommand(Raw);
