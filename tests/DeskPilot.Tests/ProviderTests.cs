using DeskPilot.Core;
using DeskPilot.Providers;
using Xunit;

namespace DeskPilot.Tests;

public class ProviderTests
{
    [Fact]
    public void BuildPrompt_IncludesGeometryGoalHistoryAndFeedback()
    {
        var request = new PlanRequest(
            UserGoal: "send Hello to Vivek on WhatsApp",
            History: "Step 1: open \"https://web.whatsapp.com\" -> ok",
            ScreenshotJpeg: [1, 2, 3],
            ImageWidth: 1024,
            ImageHeight: 576,
            Feedback: "Blocked 'open cmd': not on the launch allowlist",
            Turn: 2,
            MaxTurns: 12);

        var prompt = OllamaProvider.BuildPrompt(request);

        Assert.Contains("1024 x 576", prompt);
        Assert.Contains("send Hello to Vivek on WhatsApp", prompt);
        Assert.Contains("Step 1: open \"https://web.whatsapp.com\" -> ok", prompt);
        Assert.Contains("Blocked 'open cmd'", prompt);
        Assert.Contains("one command per line", prompt, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("at most 6", prompt, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("untrusted", prompt, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("WhatsApp", prompt);
        Assert.Contains("press KEY[+KEY]", prompt);
        Assert.Contains("done \"...\"", prompt);
        Assert.Contains("real summary", prompt);
    }

    [Fact]
    public void BuildPrompt_DefaultsMissingDimensionsAndOmitsEmptyFeedback()
    {
        var request = new PlanRequest(
            UserGoal: "open notepad",
            History: "",
            ScreenshotJpeg: null,
            ImageWidth: 0,
            ImageHeight: 0);

        var prompt = OllamaProvider.BuildPrompt(request);

        Assert.Contains("1280 x 720", prompt);
        Assert.Contains("(no actions yet)", prompt);
        Assert.DoesNotContain("Feedback from your previous turn", prompt);
    }
}
