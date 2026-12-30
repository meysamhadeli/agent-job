using AgentJob.Api.Features.Crawler;

namespace AgentJob.Tests;

public class CrawlerOptionsTests
{
    [Fact]
    public void Paced_never_goes_below_the_minimum_gap()
    {
        Assert.Equal(0, CrawlerOptions.Paced(0));
        for (var i = 0; i < 200; i++)
        {
            var paced = CrawlerOptions.Paced(3000);
            Assert.InRange(paced, 3000, 3000 + 3000 * 35 / 100 - 1);
        }
    }

    [Fact]
    public void Defaults_match_the_linkedin_guest_pace()
    {
        var options = new CrawlerOptions();

        Assert.Equal(50, options.LinkedInResultsPerRequest);
        Assert.Equal(7000, options.LinkedInSearchPageDelayMilliseconds);
        Assert.Equal(2, options.RateLimitRetryCount);
        Assert.Equal(3, options.RateLimitCooldownMinutes);
        Assert.Contains("Chrome/", options.UserAgent);
    }
}
