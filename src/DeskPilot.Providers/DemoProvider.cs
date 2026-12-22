using System.Runtime.CompilerServices;
using DeskPilot.Core;

namespace DeskPilot.Providers;

public sealed class DemoProvider : IBrainProvider
{
    public string Name => "demo";

    public async IAsyncEnumerable<string> StreamPlanAsync(
        PlanRequest request,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        string[] chunks =
        [
            "cli",
            "ck 640 360\npre",
            "ss ctrl+l\nty",
            $"pe \"{request.UserGoal.Replace("\"", "\\\"")}\"\n",
            "press enter\n",
            "scroll 640 360 down\n",
            "done \"Demo complete\"\n"
        ];

        foreach (var chunk in chunks)
        {
            ct.ThrowIfCancellationRequested();
            await Task.Delay(80, ct);
            yield return chunk;
        }
    }
}
