using DeskPilot.Core;
using DeskPilot.Providers;

if (args.Length == 0 || args[0] is "help" or "-h" or "--help" or "/?")
{
    PrintUsage();
    return 0;
}

if (args[0].Equals("plan", StringComparison.OrdinalIgnoreCase) && args.Length >= 2)
{
    // Preview only: streams what the vision planner would say for the current
    // screen without executing anything.
    var goal = string.Join(' ', args.Skip(1));
    var provider = new OllamaProvider();
    var screen = new DeskPilot.Windows.GdiScreenCapturer();
    var frame = screen.Capture();
    var previewRequest = new PlanRequest(
        UserGoal: goal,
        History: "(no actions yet)",
        ScreenshotJpeg: frame.ImageBytes,
        ImageWidth: frame.Bounds.ImageWidth,
        ImageHeight: frame.Bounds.ImageHeight);
    var previewParser = new LineParser();
    var previewSafety = new SafetyGate();

    using var cts = new CancellationTokenSource();
    Console.CancelKeyPress += (_, e) =>
    {
        e.Cancel = true;
        cts.Cancel();
    };

    Console.WriteLine($"Goal: {goal}");
    Console.WriteLine($"Provider: {provider.Name}  screenshot {frame.Bounds.ImageWidth}x{frame.Bounds.ImageHeight}");
    Console.WriteLine("Streaming plan (preview only; nothing is executed)...");

    void PrintPreview(AgentCommand cmd)
    {
        var verdict = previewSafety.Evaluate(cmd);
        Console.WriteLine();
        Console.WriteLine($"  => [{verdict.Verdict}] {cmd.Raw} ({verdict.Reason})");
    }

    try
    {
        await foreach (var chunk in provider.StreamPlanAsync(previewRequest, cts.Token))
        {
            Console.Write(chunk);
            foreach (var cmd in previewParser.Feed(chunk, ignoreProse: true))
                PrintPreview(cmd);
        }

        foreach (var cmd in previewParser.Flush(ignoreProse: true))
            PrintPreview(cmd);

        Console.WriteLine();
        return 0;
    }
    catch (OperationCanceledException)
    {
        Console.WriteLine("\nCancelled.");
        return 130;
    }
    catch (Exception ex)
    {
        Console.WriteLine($"\nERROR: {ex.Message}");
        return 1;
    }
}

if (args[0].Equals("demo", StringComparison.OrdinalIgnoreCase))
{
    var demoProvider = new DemoProvider();
    var parser = new LineParser();
    var safety = new SafetyGate();

    Console.WriteLine($"Running {demoProvider.Name} dry-run (no desktop actions are performed)...");

    var request = new PlanRequest(
        UserGoal: "open-source windows agent",
        History: string.Empty,
        ScreenshotJpeg: null,
        ImageWidth: 1280,
        ImageHeight: 720);

    await foreach (var chunk in demoProvider.StreamPlanAsync(request))
    {
        foreach (var cmd in parser.Feed(chunk))
            Print(cmd);
    }

    foreach (var cmd in parser.Flush())
        Print(cmd);

    void Print(AgentCommand cmd)
    {
        var result = safety.Evaluate(cmd);
        Console.WriteLine($"[{result.Verdict.ToString().ToUpperInvariant()}] {cmd.GetType().Name}: {cmd.Raw} ({result.Reason})");
    }

    return 0;
}

if (args[0].Equals("app", StringComparison.OrdinalIgnoreCase) || args[0].Equals("voice", StringComparison.OrdinalIgnoreCase))
{
    var appProject = FindAppProject();
    if (appProject is null)
    {
        Console.WriteLine("Could not find src/DeskPilot.App/DeskPilot.App.csproj from the current directory.");
        Console.WriteLine("Run this from the repository root, or run: dotnet run --project src/DeskPilot.App");
        return 1;
    }

    var startInfo = new System.Diagnostics.ProcessStartInfo("dotnet")
    {
        UseShellExecute = false,
        WorkingDirectory = Path.GetDirectoryName(appProject)!
    };
    startInfo.ArgumentList.Add("run");
    startInfo.ArgumentList.Add("--project");
    startInfo.ArgumentList.Add(appProject);
    System.Diagnostics.Process.Start(startInfo);
    Console.WriteLine($"Starting DeskPilot voice app: {appProject}");
    Console.WriteLine("Say a request (for example, \"open Notepad\"). Press Esc twice to stop.");
    return 0;
}

// "run <goal>" or just "<goal>". Anything that is not a known subcommand is
// treated as the goal so `dotnet run --project src/DeskPilot.Cli -- "open ..."`
// works directly.
var runGoal = args[0].Equals("run", StringComparison.OrdinalIgnoreCase) && args.Length >= 2
    ? string.Join(' ', args.Skip(1))
    : string.Join(' ', args);

if (string.IsNullOrWhiteSpace(runGoal))
{
    PrintUsage();
    return 1;
}

{
    var provider = new OllamaProvider();
    var screen = new DeskPilot.Windows.GdiScreenCapturer();
    var executor = new DeskPilot.Windows.Win32InputExecutor();
    var agent = new DesktopAgent(provider, executor, screen, maxSteps: 12);

    using var cts = new CancellationTokenSource();
    Console.CancelKeyPress += (_, e) =>
    {
        e.Cancel = true;
        cts.Cancel();
    };

    Console.WriteLine($"Goal: {runGoal}");
    Console.WriteLine($"Provider: {provider.Name}");
    try
    {
        var result = await agent.RunAsync(
            runGoal,
            status => Console.WriteLine($"[agent] {status}"),
            cts.Token);
        Console.WriteLine(result.Success ? $"DONE: {result.Message}" : $"STOPPED: {result.Message}");
        return result.Success ? 0 : 1;
    }
    catch (OperationCanceledException)
    {
        Console.WriteLine("Cancelled.");
        return 130;
    }
    catch (Exception ex)
    {
        Console.WriteLine($"ERROR: {ex.Message}");
        return 1;
    }
}

static void PrintUsage()
{
    Console.WriteLine("""
        DeskPilot CLI

        Usage:
          dotnet run --project src/DeskPilot.Cli -- run "<goal>"   Run a goal on the desktop (instant commands need no model)
          dotnet run --project src/DeskPilot.Cli -- "<goal>"       Same as run "<goal>"
          dotnet run --project src/DeskPilot.Cli -- plan "<goal>"  Preview the vision planner's streamed commands (executes nothing)
          dotnet run --project src/DeskPilot.Cli -- demo           Dry-run the DemoProvider through the safety gate
          dotnet run --project src/DeskPilot.Cli -- app            Launch the WPF voice overlay (listens to your microphone)

        Examples:
          dotnet run --project src/DeskPilot.Cli -- "open calculator"
          dotnet run --project src/DeskPilot.Cli -- run "open notepad and type Hello world"
          dotnet run --project src/DeskPilot.Cli -- plan "click the Start button"

        Or launch the voice app directly:
          dotnet run --project src/DeskPilot.App
        """);
}

static string? FindAppProject()
{
    var dir = new DirectoryInfo(Directory.GetCurrentDirectory());
    while (dir is not null)
    {
        var candidate = Path.Combine(dir.FullName, "src", "DeskPilot.App", "DeskPilot.App.csproj");
        if (File.Exists(candidate))
            return candidate;
        dir = dir.Parent;
    }

    dir = new DirectoryInfo(AppContext.BaseDirectory);
    while (dir is not null)
    {
        var candidate = Path.Combine(dir.FullName, "src", "DeskPilot.App", "DeskPilot.App.csproj");
        if (File.Exists(candidate))
            return candidate;
        dir = dir.Parent;
    }

    return null;
}
