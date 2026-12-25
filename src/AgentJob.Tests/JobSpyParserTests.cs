using System.Text.Json;
using AgentJob.Api.JobSpy;

namespace AgentJob.Tests;

public class JobSpyParserTests
{
    [Fact]
    public void ParseSearch_reads_jobs_counts_errors_and_warnings()
    {
        const string json = """
        {
          "search_id": "abc123",
          "counts": { "linkedin": 2 },
          "jobs": [
            {
              "id": "li-1",
              "site": "LinkedIn",
              "job_url": "https://www.linkedin.com/jobs/view/1",
              "title": "C# Developer",
              "company": "ACME",
              "location": "Berlin, Germany",
              "date_posted": "2026-12-20",
              "is_remote": true,
              "job_type": "fulltime",
              "min_amount": 60000,
              "max_amount": 80000,
              "currency": "EUR",
              "interval": "yearly",
              "emails": ["jobs@acme.test"],
              "skills": "C#, .NET"
            },
            {
              "id": "li-2",
              "site": "linkedin",
              "title": "Backend Engineer",
              "company": "Beta",
              "date_posted": "2 days ago"
            }
          ],
          "errors": { "indeed": "blocked" },
          "warnings": { "linkedin": ["job 9: rate limited", ""] }
        }
        """;

        var result = JobSpyParser.ParseSearch(json);

        Assert.Equal("abc123", result.SearchId);
        Assert.Equal(2, result.Counts["linkedin"]);
        Assert.Equal(2, result.Jobs.Count);

        var first = result.Jobs[0];
        Assert.Equal("li-1", first.Id);
        Assert.Equal("linkedin", first.Site);
        Assert.Equal("C# Developer", first.Title);
        Assert.Equal("ACME", first.Company);
        Assert.Equal("Berlin, Germany", first.Location);
        Assert.Equal(new DateOnly(2026, 12, 20), first.DatePosted);
        Assert.True(first.IsRemote);
        Assert.Equal("fulltime", first.JobType);
        Assert.Equal(60000m, first.SalaryMin);
        Assert.Equal(80000m, first.SalaryMax);
        Assert.Equal("EUR", first.SalaryCurrency);
        Assert.Equal("yearly", first.SalaryInterval);
        Assert.Equal("jobs@acme.test", first.Emails);
        Assert.Equal("C#, .NET", first.Skills);
        Assert.Contains("\"li-1\"", first.RawJson);

        var second = result.Jobs[1];
        Assert.Equal("linkedin", second.Site);
        Assert.Null(second.Location);
        Assert.NotNull(second.DatePosted);

        Assert.Equal("blocked", result.Errors["indeed"]);
        Assert.Equal(["job 9: rate limited"], result.Warnings["linkedin"]);
    }

    [Fact]
    public void ParseSearch_tolerates_missing_sections()
    {
        var result = JobSpyParser.ParseSearch("""{ "jobs": [] }""");

        Assert.Equal("", result.SearchId);
        Assert.Empty(result.Jobs);
        Assert.Empty(result.Counts);
        Assert.Empty(result.Errors);
        Assert.Empty(result.Warnings);
    }

    [Fact]
    public void ParseSearch_rejects_non_object_payload()
    {
        Assert.Throws<JobSpyMcpException>(() => JobSpyParser.ParseSearch("[]"));
    }

    [Fact]
    public void ParseDetails_reads_jobs_and_not_found()
    {
        const string json = """
        {
          "jobs": [
            { "id": "li-1", "description": "Long text", "job_level": "Senior", "work_from_home_type": "Remote" }
          ],
          "not_found": ["li-2"]
        }
        """;

        var result = JobSpyParser.ParseDetails(json);

        var job = Assert.Single(result.Jobs);
        Assert.Equal("li-1", job.Id);
        Assert.Equal("Long text", job.Description);
        Assert.Equal("Senior", job.JobLevel);
        Assert.Equal("Remote", job.WorkFromHomeType);
        Assert.Equal(["li-2"], result.NotFound);
    }

    [Theory]
    [InlineData("2026-01-15", 2026, 1, 15)]
    [InlineData("1 day ago", null, null, null)]
    [InlineData("", null, null, null)]
    [InlineData("not a date", null, null, null)]
    public void ParseDate_handles_known_formats(string input, int? year, int? month, int? day)
    {
        var parsed = JobSpyParser.ParseDate(input);
        if (year is null)
        {
            Assert.True(parsed is null || parsed!.Value.Year >= 2000);
        }
        else
        {
            Assert.Equal(new DateOnly(year.Value, month!.Value, day!.Value), parsed);
        }
    }

    [Fact]
    public void ParseJob_handles_mistyped_values()
    {
        var element = JsonDocument.Parse("""
        {
          "title": 123,
          "is_remote": "true",
          "min_amount": "45000.50",
          "date_posted": "2026-12-01T10:00:00Z"
        }
        """).RootElement;

        var job = JobSpyParser.ParseJob(element);

        Assert.Equal("123", job.Title);
        Assert.True(job.IsRemote);
        Assert.Equal(45000.50m, job.SalaryMin);
        Assert.Equal(new DateOnly(2026, 12, 1), job.DatePosted);
    }
}
