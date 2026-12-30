using AgentJob.Api.Data;
using AgentJob.Api.Features;
using AgentJob.Api.Features.Applications;
using AgentJob.Api.Features.Backups;
using AgentJob.Api.Features.Candidate;
using AgentJob.Api.Features.Contacts;
using AgentJob.Api.Features.Profiles;
using AgentJob.Api.Features.Settings;
using AgentJob.Api.Features.Common;
using AgentJob.Api.Crawler;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace AgentJob.Tests;

public class NewFeatureTests : IAsyncLifetime
{
    private readonly string _databasePath = Path.Combine(Path.GetTempPath(), $"autojob-new-{Guid.NewGuid():N}.db");
    private readonly FixedTimeProvider _time = new(new DateTimeOffset(2026, 12, 23, 9, 0, 0, TimeSpan.Zero));

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
    }

    private sealed class TestDbContextFactory(string connectionString) : IDbContextFactory<AgentJobDb>
    {
        public AgentJobDb CreateDbContext()
        {
            var options = new DbContextOptionsBuilder<AgentJobDb>().UseSqlite(connectionString).Options;
            return new AgentJobDb(options);
        }

        public Task<AgentJobDb> CreateDbContextAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(CreateDbContext());
    }

    private string ConnectionString => new SqliteConnectionStringBuilder { DataSource = _databasePath, ForeignKeys = true }.ToString();
    private TestDbContextFactory Factory() => new(ConnectionString);

    public async Task InitializeAsync()
    {
        await using var db = Factory().CreateDbContext();
        await SchemaUpgrade.EnsureAsync(db);
    }

    public Task DisposeAsync()
    {
        SqliteConnection.ClearAllPools();
        try { File.Delete(_databasePath); } catch { /* best effort */ }
        return Task.CompletedTask;
    }

    [Fact]
    public async Task Candidate_facts_and_answers_round_trip_and_replace_removed_answers()
    {
        var service = new CandidateService(Factory(), _time);
        var saved = await service.UpdateAsync(new UpdateCandidateProfileRequest(
            "Jane", "Example", "jane@example.test", "+49 30 123", "Street 1", "Berlin", "10115", "Germany",
            "https://linkedin.example/jane", "https://jane.example", "80000 EUR", "3 months", "EU citizen", "Immediate", "English, German",
            [new CandidateAnswerDto("notice_period", "Notice period", "3 months"), new CandidateAnswerDto("", "Are you authorized to work in Germany?", "Yes")]));

        Assert.Equal("Jane Example", CandidateService.FullName(new CandidateProfile { FirstName = saved.FirstName, LastName = saved.LastName }));
        Assert.Equal(2, saved.Answers.Count);
        Assert.Contains(saved.Answers, answer => answer.Key == "are you authorized to work in germany" && answer.Answer == "Yes");

        var updated = await service.UpdateAsync(new UpdateCandidateProfileRequest(
            null, null, null, null, null, null, null, null, null, null, null, null, null, null, null,
            [new CandidateAnswerDto("notice_period", "Notice period", "1 month")]));

        Assert.Equal("Jane", updated.FirstName);
        var only = Assert.Single(updated.Answers);
        Assert.Equal("notice period", only.Key);
        Assert.Equal("1 month", only.Answer);
    }

    [Fact]
    public void Form_mapper_fills_facts_cv_consent_and_asks_for_unknown_required_fields()
    {
        var candidate = new CandidateProfile
        {
            FirstName = "Jane",
            LastName = "Example",
            Email = "jane@example.test",
            Phone = "+49 30 123",
            City = "Berlin",
            Country = "Germany",
            Languages = "English, German",
        };
        var snapshot = new PageSnapshot
        {
            Url = "https://example.test/apply",
            Title = "Apply",
            Fields =
            [
                new FormField { Key = "f0", Label = "First name", Type = "text", Required = true },
                new FormField { Key = "f1", Label = "Email address", Type = "email", Required = true },
                new FormField { Key = "f2", Label = "Phone number", Type = "tel", Required = true },
                new FormField
                {
                    Key = "f3",
                    Label = "Country",
                    Type = "select",
                    Required = true,
                    Options =
                    [
                        new FieldOption { Value = "de", Label = "Germany", Index = 1 },
                        new FieldOption { Value = "fr", Label = "France", Index = 2 },
                    ],
                },
                new FormField { Key = "f4", Label = "Upload CV", Type = "file", Required = true },
                new FormField { Key = "f5", Label = "I agree to the privacy policy", Type = "checkbox", Required = true },
                new FormField { Key = "f6", Label = "What is your favourite colour?", Type = "text", Required = true },
            ],
        };

        var mapping = ApplicationFormMapper.Map(snapshot, candidate, [new CandidateAnswer { Key = "phone number", Question = "Phone number", Answer = "+49 99 999" }], "Dear team,");

        Assert.Contains(mapping.Fills, fill => fill.Key == "f0" && fill.Value == "Jane");
        Assert.Contains(mapping.Fills, fill => fill.Key == "f1" && fill.Value == "jane@example.test");
        Assert.Contains(mapping.Fills, fill => fill.Key == "f2" && fill.Value == "+49 30 123");
        Assert.Contains(mapping.Fills, fill => fill.Key == "f3" && fill.Kind == "select" && fill.OptionIndex == 1);
        Assert.Contains(mapping.Fills, fill => fill.Key == "f4" && fill.Kind == "file");
        Assert.Contains(mapping.Fills, fill => fill.Key == "f5" && fill.Kind == "checkbox" && fill.Check);
        var question = Assert.Single(mapping.Questions);
        Assert.Equal("f6", question.FieldKey);
        Assert.Equal("What is your favourite colour?", question.Label);
    }

    [Fact]
    public void Form_mapper_matches_english_german_and_dutch_label_variants()
    {
        var candidate = new CandidateProfile
        {
            FirstName = "Jane",
            LastName = "Example",
            Email = "jane@example.test",
            Phone = "+49 30 123",
            City = "Berlin",
            Country = "Germany",
            Address = "Street 1",
            PostalCode = "10115",
            LinkedInUrl = "https://linkedin.example/jane",
            GitHubUrl = "https://github.com/jane",
            Website = "https://jane.example",
            SalaryExpectation = "65000",
            NoticePeriod = "3 months",
            Availability = "2026-03-01",
            WorkAuthorization = "EU citizen",
            Languages = "English, German",
        };
        var labels = new Dictionary<string, string>
        {
            ["f0"] = "Salary expectation",
            ["f1"] = "Expected annual gross salary (EUR)",
            ["f2"] = "Wat is je salarisverwachting?",
            ["f3"] = "Gehaltsvorstellung p.a. (brutto)",
            ["f4"] = "Gewenste startdatum",
            ["f5"] = "Frühester Eintritt",
            ["f6"] = "Voornaam",
            ["f7"] = "Achternaam",
            ["f8"] = "E-mailadres",
            ["f9"] = "Telefoonnummer",
            ["f10"] = "GitHub URL",
            ["f11"] = "Opzegtermijn",
            ["f12"] = "Werkvergunning",
            ["f13"] = "Salarisindicatie",
        };
        var snapshot = new PageSnapshot
        {
            Url = "https://acme.test/job/1",
            Fields = labels.Select(pair => new FormField { Key = pair.Key, Label = pair.Value, Type = "text" }).ToList(),
        };

        var mapping = ApplicationFormMapper.Map(snapshot, candidate, [], "");

        Assert.Equal("65000", mapping.Fills.Single(fill => fill.Key == "f0").Value);
        Assert.Equal("65000", mapping.Fills.Single(fill => fill.Key == "f1").Value);
        Assert.Equal("65000", mapping.Fills.Single(fill => fill.Key == "f2").Value);
        Assert.Equal("65000", mapping.Fills.Single(fill => fill.Key == "f3").Value);
        Assert.Equal("2026-03-01", mapping.Fills.Single(fill => fill.Key == "f4").Value);
        Assert.Equal("2026-03-01", mapping.Fills.Single(fill => fill.Key == "f5").Value);
        Assert.Equal("Jane", mapping.Fills.Single(fill => fill.Key == "f6").Value);
        Assert.Equal("Example", mapping.Fills.Single(fill => fill.Key == "f7").Value);
        Assert.Equal("jane@example.test", mapping.Fills.Single(fill => fill.Key == "f8").Value);
        Assert.Equal("+49 30 123", mapping.Fills.Single(fill => fill.Key == "f9").Value);
        Assert.Equal("https://github.com/jane", mapping.Fills.Single(fill => fill.Key == "f10").Value);
        Assert.Equal("3 months", mapping.Fills.Single(fill => fill.Key == "f11").Value);
        Assert.Equal("EU citizen", mapping.Fills.Single(fill => fill.Key == "f12").Value);
        Assert.Equal("65000", mapping.Fills.Single(fill => fill.Key == "f13").Value);
    }

    [Fact]
    public async Task Backup_version_two_round_trips_candidate_and_answers()
    {
        var candidate = new CandidateService(Factory(), _time);
        await candidate.UpdateAsync(new UpdateCandidateProfileRequest(
            "Jane", "Example", "jane@example.test", null, null, "Berlin", null, "Germany", null, null, null, null, null, null, null,
            [new CandidateAnswerDto("work_authorization", "Authorized to work?", "Yes")]));

        var backups = new BackupService(Factory(), _time);
        var backup = await backups.ExportAsync();
        Assert.Equal(2, backup.Version);
        Assert.NotNull(backup.Candidate);
        Assert.Equal("Jane", backup.Candidate!.FirstName);
        Assert.Single(backup.Answers!);

        await using (var db = await Factory().CreateDbContextAsync())
        {
            db.CandidateProfiles.RemoveRange(db.CandidateProfiles);
            db.CandidateAnswers.RemoveRange(db.CandidateAnswers);
            await db.SaveChangesAsync();
        }

        var result = await backups.RestoreAsync(backup, "replace");
        var restored = await candidate.GetAsync();
        Assert.Equal("Jane", restored.FirstName);
        Assert.Equal("jane@example.test", restored.Email);
        var answer = Assert.Single(restored.Answers);
        Assert.Equal("work authorization", answer.Key);
        Assert.Equal("Yes", answer.Answer);
        Assert.NotNull(result);
    }

    [Fact]
    public void Contact_note_uses_listing_company_and_skills()
    {
        var listing = new Listing { Title = "Senior .NET Developer", Company = "Contoso" };
        var workspace = new Workspace { CvText = "Jane Example CV" };
        var candidate = new CandidateProfile { FirstName = "Jane", LastName = "Example" };
        var profile = new SearchProfile { Skills = ["C#", ".NET", "SQL", "Azure"] };
        var contact = new Contact { Name = "Alex Recruiter", Role = "Talent Acquisition" };

        var note = ContactNoteGenerator.Generate(contact, listing, workspace, candidate, profile);

        Assert.StartsWith("Hi Alex,", note);
        Assert.Contains("Senior .NET Developer", note);
        Assert.Contains("Contoso", note);
        Assert.Contains("C#, .NET, SQL", note);
        Assert.Contains("Jane Example", note);
        Assert.True(note.Length <= 280);
    }

    [Fact]
    public async Task Settings_store_application_ai_and_browser_options()
    {
        var service = new SettingsService(Factory());
        var defaults = await service.GetAsync();
        Assert.Equal("collect", defaults.ApplicationMode);
        Assert.True(defaults.AutoCoverLetter);

        var updated = await service.UpdateAsync(new UpdateAppSettingsRequest(
            null, null, null, null, null,
            "auto", false, false, 3, 4, true, "profiles/chrome",
            true, "https://api.example/v1", "secret", "gpt-test",
            "{\"firstName\":[\"rufname\"]}", "{\"yes\":[\"ja\"]}"));
        Assert.Equal("auto", updated.ApplicationMode);
        Assert.False(updated.AutoCoverLetter);
        Assert.False(updated.AutoAttachResume);
        Assert.Equal(3, updated.AutoApplyDailyLimit);
        Assert.Equal(4, updated.OutreachDailyLimit);
        Assert.True(updated.BrowserHeadless);
        Assert.Equal("profiles/chrome", updated.ChromeProfilePath);
        Assert.True(updated.AiEnabled);
        Assert.Equal("gpt-test", updated.AiModel);
        Assert.Contains("rufname", updated.AutofillFieldPatternsJson);
        Assert.Contains("ja", updated.AutofillOptionSynonymsJson);

        await Assert.ThrowsAsync<ValidationProblemException>(() => service.UpdateAsync(new UpdateAppSettingsRequest(
            null, null, null, null, null, "bogus", null, null, null, null, null, null, null, null, null, null, null, null)));
        await Assert.ThrowsAsync<ValidationProblemException>(() => service.UpdateAsync(new UpdateAppSettingsRequest(
            null, null, null, null, null, null, null, null, null, null, null, null, null, null, null, null,
            "[1,2,3]", null)));
        await Assert.ThrowsAsync<ValidationProblemException>(() => service.UpdateAsync(new UpdateAppSettingsRequest(
            null, null, null, null, null, null, null, null, null, null, null, null, null, null, null, null,
            "{not json", null)));
    }

    [Fact]
    public async Task Crawler_settings_round_trip_and_drive_the_live_options()
    {
        var store = new CrawlerSettingsStore(new CrawlerOptions());
        var service = new SettingsService(Factory(), store);
        var defaults = await service.GetAsync();
        Assert.Equal(50, defaults.Crawler.LinkedInResultsPerRequest);
        Assert.Equal(7000, defaults.Crawler.LinkedInSearchPageDelayMilliseconds);
        Assert.Equal(2, defaults.Crawler.RateLimitRetryCount);
        Assert.Equal(30, defaults.Crawler.RateLimitRetryDelaySeconds);
        Assert.Equal(2, defaults.CrawlerDefaults.RateLimitRetryCount);

        // Out-of-range numbers are clamped and list entries cleaned before they reach the crawler.
        var wanted = defaults.Crawler with
        {
            LinkedInResultsPerRequest = 5,
            RateLimitRetryCount = 99,
            RateLimitRetryDelaySeconds = 45,
            LinkedInSearchPageDelayMilliseconds = 4000,
        };
        var updated = await service.UpdateAsync(new UpdateAppSettingsRequest(
            null, null, null, null, null, null, null, null, null, null, null, null, null, null, null, null, null, null, wanted));
        Assert.Equal(10, updated.Crawler.LinkedInResultsPerRequest);
        Assert.Equal(10, updated.Crawler.RateLimitRetryCount);
        Assert.Equal(45, updated.Crawler.RateLimitRetryDelaySeconds);
        Assert.Equal(4000, updated.Crawler.LinkedInSearchPageDelayMilliseconds);

        // The scan pipeline reads IOptions<CrawlerOptions>, which follows the saved row.
        Assert.Equal(45, store.Current.RateLimitRetryDelaySeconds);
        Assert.Equal(4000, store.Current.LinkedInSearchPageDelayMilliseconds);
        Assert.Equal(10, store.Current.RateLimitRetryCount);
        Assert.Equal(2, (await service.GetAsync()).CrawlerDefaults.RateLimitRetryCount);

        // Proxies live in the general settings' Proxy tab, cleaned and applied live.
        var proxied = await service.UpdateAsync(new UpdateAppSettingsRequest(
            null, null, null, null, null, null, null, null, null, null, null, null, null, null, null, null, null, null,
            null, true, [" http://proxy.example:8080 ", " "]));
        Assert.True(proxied.ProxyEnabled);
        Assert.Equal(["http://proxy.example:8080"], proxied.Proxies);
        Assert.Equal(["http://proxy.example:8080"], store.Current.Proxies);

        // A second service (a restart) picks the saved rows back up.
        var restarted = new CrawlerSettingsStore(new CrawlerOptions());
        await using var db = await Factory().CreateDbContextAsync();
        restarted.Apply(await SettingsService.ReadCrawlerSettingsAsync(db));
        var proxy = await SettingsService.ReadProxySettingsAsync(db);
        restarted.ApplyProxies(proxy.Enabled, proxy.Proxies);
        Assert.Equal(4000, restarted.Current.LinkedInSearchPageDelayMilliseconds);
        Assert.Equal(45, restarted.Current.RateLimitRetryDelaySeconds);
        Assert.True(proxy.Enabled);
        Assert.Equal(["http://proxy.example:8080"], restarted.Current.Proxies);
    }
}
