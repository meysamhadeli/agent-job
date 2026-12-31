using AgentJob.Api.Features.Applications;

namespace AgentJob.Tests;

public class HeadlessBrowserTests
{
    [Fact]
    public void Browser_cache_check_looks_for_a_chromium_build()
    {
        var root = Path.Combine(Path.GetTempPath(), "agentjob-browser-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            Assert.False(HeadlessBrowser.HasChromiumIn(root));

            // Playwright names its builds chromium-<n> and chromium_headless_shell-<n>: either
            // one is a browser the headless lookup can start.
            Directory.CreateDirectory(Path.Combine(root, "chromium_headless_shell-1140"));
            Assert.True(HeadlessBrowser.HasChromiumIn(root));

            Directory.Delete(Path.Combine(root, "chromium_headless_shell-1140"), recursive: true);
            Directory.CreateDirectory(Path.Combine(root, "chromium-1140"));
            Assert.True(HeadlessBrowser.HasChromiumIn(root));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
