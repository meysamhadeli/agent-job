using AgentJob.Api.Features.Crawler;
using AgentJob.Api.Features.Workspaces;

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

        Assert.Equal(10, CrawlerOptions.DefaultBatchSize);
        Assert.Equal(10, CrawlerOptions.MinBatchSize);
        Assert.Equal(7000, options.LinkedInSearchPageDelayMilliseconds);
        Assert.Equal(3, options.RateLimitRetryCount);
        Assert.Equal(1, options.RateLimitCooldownMinutes);
        Assert.Contains("Chrome/", options.UserAgent);
    }

    [Fact]
    public void Workspace_batch_size_defaults_and_clamps()
    {
        Assert.Equal(CrawlerOptions.DefaultBatchSize, new SourceOptions().Normalized().JobsPerBatch);
        Assert.Equal(CrawlerOptions.MinBatchSize, new SourceOptions { JobsPerBatch = 3 }.Normalized().JobsPerBatch);
        Assert.Equal(CrawlerOptions.MaxBatchSize, new SourceOptions { JobsPerBatch = 5000 }.Normalized().JobsPerBatch);
        Assert.Equal(CrawlerOptions.DefaultBatchSize, new SourceOptions { JobsPerBatch = 0 }.Normalized().JobsPerBatch);
    }
}
