using AgentJob.Api.Data;
using AgentJob.Api.Features.Dtos;
using AgentJob.Api.Features.Applications;
using AgentJob.Api.Features.Assistant;
using AgentJob.Api.Features.Listings;
using AgentJob.Api.Features.Workspaces;

namespace AgentJob.Tests;

public class AdditionalFeatureTests
{
    [Theory]
    [InlineData(200, "<html><body><h1>Senior .NET Developer</h1><p>Apply now</p></body></html>", "active")]
    [InlineData(200, "<html><body>This job is no longer accepting applications.</body></html>", "expired")]
    [InlineData(200, "<html><body>This job has expired.</body></html>", "expired")]
    [InlineData(200, "<html><body>Applications are closed.</body></html>", "expired")]
    [InlineData(404, "", "expired")]
    [InlineData(410, "", "expired")]
    [InlineData(403, "", "uncertain")]
    [InlineData(429, "", "uncertain")]
    [InlineData(503, "", "uncertain")]
    public void Liveness_classifies_http_and_page_markers(int status, string body, string expected)
    {
        var verdict = LivenessService.Classify(status, body);
        Assert.Equal(expected, verdict.Status);
        Assert.False(string.IsNullOrWhiteSpace(verdict.Reason));
    }

    [Theory]
    [InlineData("https://boards.greenhouse.io/acme/jobs/123", "greenhouse")]
    [InlineData("https://job-boards.greenhouse.io/acme/jobs/123", "greenhouse")]
    [InlineData("https://jobs.ashbyhq.com/acme/123", "ashby")]
    [InlineData("https://jobs.lever.co/acme/123", "lever")]
    [InlineData("https://apply.workable.com/acme/j/123", "workable")]
    [InlineData("https://acme.jobs.personio.de/job/123", "personio")]
    [InlineData("https://acme.jobs.personio.com/job/123", "personio")]
    [InlineData("https://boards.example.com/job/123", "")]
    public void Ats_detector_recognizes_common_boards(string url, string expected)
    {
        Assert.Equal(expected, AtsDetector.Detect(url));
    }

    [Fact]
    public void Ats_detector_prefers_direct_url_and_labels_vendor()
    {
        Assert.Equal("lever", AtsDetector.DetectForListing("https://jobs.lever.co/acme/123", "https://www.linkedin.com/jobs/view/1"));
        Assert.Equal("greenhouse", AtsDetector.DetectForListing(null, "https://boards.greenhouse.io/acme/jobs/1"));
        Assert.Equal("Ashby", AtsDetector.Label("ashby"));
    }

    [Fact]
    public void Lever_quirk_skips_checkboxes_and_radios_but_fills_text_and_combobox()
    {
        var candidate = new CandidateProfile
        {
            FirstName = "Jane",
            LastName = "Example",
            Email = "jane@example.test",
            Country = "Germany",
        };
        var snapshot = new PageSnapshot
        {
            Url = "https://jobs.lever.co/acme/123",
            Fields =
            [
                new FormField { Key = "f0", Label = "Full name", Type = "text", Required = true },
                new FormField { Key = "f1", Label = "Country", Type = "combobox", Required = true },
                new FormField { Key = "f2", Label = "I agree to the privacy policy", Type = "checkbox", Required = true },
                new FormField { Key = "f3", Label = "Are you authorized to work?", Type = "radio", Required = true, Options = [new FieldOption { Value = "yes", Label = "Yes", Index = 0 }] },
            ],
        };

        var mapperPlaybook = AtsPlaybookCatalog.Defaults().First(p => p.Name == "lever");
        var mapping = ApplicationFormMapper.Map(snapshot, candidate, [], "Dear team,", "Germany", playbook: mapperPlaybook);

        Assert.Contains(mapping.Fills, fill => fill.Key == "f0" && fill.Kind == "text");
        Assert.Contains(mapping.Fills, fill => fill.Key == "f1" && fill.Kind == "combobox");
        Assert.DoesNotContain(mapping.Fills, fill => fill.Key == "f2" || fill.Key == "f3");
        Assert.Empty(mapping.Questions);
        Assert.Contains(mapping.Notes, note => note.Contains("Skipped checkbox") && note.Contains("lever skill"));
        Assert.Contains(mapping.Notes, note => note.Contains("Skipped radio"));
    }

    [Fact]
    public void Listing_detail_maps_liveness_ai_evaluation_and_ats()
    {
        var listing = new Listing
        {
            Id = Guid.NewGuid(),
            WorkspaceId = Guid.NewGuid(),
            Source = "greenhouse",
            Title = "Senior .NET Developer",
            Company = "Acme",
            JobUrl = "https://boards.greenhouse.io/acme/jobs/1",
            DirectUrl = "https://boards.greenhouse.io/acme/jobs/1",
            Liveness = "active",
            LivenessReason = "Posting page is live.",
            LivenessCheckedAt = new DateTimeOffset(2026, 12, 23, 9, 0, 0, TimeSpan.Zero),
            AiEvaluationJson = WorkspaceJson.Write(new ListingAiEvaluation(
                "strong", 86, "Strong fit.", ["On-site five days"], ["No Azure"], ["Salary range?"], "apply")),
            AiEvaluatedAt = new DateTimeOffset(2026, 12, 23, 9, 5, 0, TimeSpan.Zero),
        };

        var detail = DtoMapper.MapDetail(listing);

        Assert.Equal("greenhouse", detail.Ats);
        Assert.Equal("active", detail.Liveness);
        Assert.Equal("Posting page is live.", detail.LivenessReason);
        Assert.NotNull(detail.AiEvaluation);
        Assert.Equal("strong", detail.AiEvaluation!.Verdict);
        Assert.Equal(86, detail.AiEvaluation.Score);
        Assert.Equal("apply", detail.AiEvaluation.Recommendation);
        Assert.Single(detail.AiEvaluation.RedFlags);
        Assert.Equal(listing.AiEvaluatedAt, detail.AiEvaluation.EvaluatedAt);
    }

    [Theory]
    [InlineData("Target page, context or browser has been closed", true)]
    [InlineData("Target closed", true)]
    [InlineData("Browser closed", true)]
    [InlineData("Timeout 30000ms exceeded", false)]
    public void Closed_browser_errors_are_recognized(string message, bool expected)
    {
        var error = new Microsoft.Playwright.PlaywrightException(message);
        Assert.Equal(expected, BrowserAutomation.IsTargetClosedError(error));
        Assert.False(BrowserAutomation.IsTargetClosedError(new InvalidOperationException("unrelated")));
    }
}
