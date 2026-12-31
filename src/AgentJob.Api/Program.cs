using System.Text.Json.Serialization;
using AgentJob.Api.Data;
using AgentJob.Api.Endpoints;
using AgentJob.Api.Features.Applications;
using AgentJob.Api.Features.Assistant;
using AgentJob.Api.Features.Autofill;
using AgentJob.Api.Features.Candidate;
using AgentJob.Api.Features.Common;
using AgentJob.Api.Features.Contacts;
using AgentJob.Api.Features.Listings;
using AgentJob.Api.Features.Scans;
using AgentJob.Api.Features.Scoring;
using AgentJob.Api.Features.Settings;
using AgentJob.Api.Features.System;
using AgentJob.Api.Features.Workspaces;
using AgentJob.Api.Features.Crawler;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

var builder = WebApplication.CreateBuilder(args);

// Crawler limits are editable in the desk's settings dialog: the store starts on the appsettings.json
// values and the CrawlerSettings row (applied just after the app is built) overrides them. Proxies
// come from the general settings' Proxy tab, never from appsettings.
var crawlerDefaults = new CrawlerOptions();
builder.Configuration.GetSection(CrawlerOptions.SectionName).Bind(crawlerDefaults);
builder.Services.AddSingleton(new CrawlerSettingsStore(crawlerDefaults));
builder.Services.AddSingleton<IOptions<CrawlerOptions>>(services =>
    new LiveCrawlerOptions(services.GetRequiredService<CrawlerSettingsStore>()));

var configuredDatabasePath = builder.Configuration["Storage:DatabasePath"];
string databasePath;
var usingSharedDataDirectory = string.IsNullOrWhiteSpace(configuredDatabasePath);
if (usingSharedDataDirectory)
{
    databasePath = Path.Combine(SharedDataDirectory(), "autojob.db");
}
else
{
    databasePath = configuredDatabasePath!;
    if (!Path.IsPathRooted(databasePath)) databasePath = Path.Combine(builder.Environment.ContentRootPath, databasePath);
}
var databaseDirectory = Path.GetDirectoryName(databasePath) ?? builder.Environment.ContentRootPath;
if (usingSharedDataDirectory)
{
    try
    {
        MigrateLegacyDataIfNeeded(builder.Environment.ContentRootPath, databaseDirectory);
    }
    catch (Exception error)
    {
        Console.Error.WriteLine($"Legacy App_Data migration skipped: {error.Message}");
    }
}
Directory.CreateDirectory(databaseDirectory);
var connectionString = new SqliteConnectionStringBuilder { DataSource = databasePath, ForeignKeys = true }.ToString();

builder.Services.AddDbContextFactory<AgentJobDb>(options => options.UseSqlite(connectionString));
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton(new StoragePaths(databaseDirectory ?? builder.Environment.ContentRootPath));
// Point the ATS skill library at App_Data/ats-playbooks and seed the built-in skill files on startup.
AtsSkills.Configure(databaseDirectory ?? builder.Environment.ContentRootPath);
// Point the job-search skill library at App_Data/search-skills and seed its base skills.
SearchSkills.Configure(databaseDirectory ?? builder.Environment.ContentRootPath);
builder.Services.AddSingleton<ScoreEngine>();
builder.Services.AddSingleton<ProxyPool>();
// One LinkedIn pacer for the whole process: the guest search (scraper) and the listing page reads
// (scan + background polish) share the same learned gap per exit address instead of each
// pacing on its own and burning the other's share of the board quota.
builder.Services.AddSingleton<LinkedInPagePacer>();
// Scans scrape LinkedIn, Indeed and Xing directly inside the API.
builder.Services.AddSingleton<ICrawlerSearchProvider>(services =>
    new BoardsCrawlerSearchProvider(
        services.GetRequiredService<IOptions<CrawlerOptions>>(),
        services.GetRequiredService<ProxyPool>(),
        services.GetRequiredService<ILogger<BoardsCrawlerSearchProvider>>(),
        services.GetRequiredService<TimeProvider>(),
        linkedInPacer: services.GetRequiredService<LinkedInPagePacer>()));
builder.Services.AddSingleton<HeadlessBrowser>();
builder.Services.AddSingleton<LinkedInPageBrowser>();
builder.Services.AddSingleton<LinkedInJobPageClient>();
builder.Services.AddSingleton<CompanyWebsiteLogoClient>();
builder.Services.AddSingleton<JobPostingPageClient>();
builder.Services.AddSingleton<DescriptionHealService>();
builder.Services.AddSingleton<CompanyLogoService>();
builder.Services.AddSingleton<ApplyUrlResolver>();
builder.Services.AddSingleton<LivenessService>();
builder.Services.AddSingleton<SettingsService>();
builder.Services.AddSingleton<BrowserAutomation>();
builder.Services.AddSingleton<CandidateService>();
builder.Services.AddSingleton<ContactService>();
builder.Services.AddSingleton<AiAssistantService>();
builder.Services.AddSingleton<AutofillService>();
builder.Services.AddSingleton<DiagnosticsService>();
builder.Services.AddSingleton<ScanService>();
builder.Services.AddSingleton<WorkspaceService>();
builder.Services.AddSingleton<ListingService>();
builder.Services.AddHostedService<ScanScheduler>();
builder.Services.AddOpenApi();
builder.Services.ConfigureHttpJsonOptions(options =>
    options.SerializerOptions.Converters.Add(new JsonStringEnumConverter()));

var corsOrigins = (builder.Configuration.GetSection("Cors:Origins").Get<string[]>()
    ?? ["http://localhost:5173", "http://127.0.0.1:5173"])
    .Append("app://agentjob")
    .Distinct(StringComparer.OrdinalIgnoreCase)
    .ToArray();
builder.Services.AddCors(options => options.AddDefaultPolicy(policy =>
    policy.SetIsOriginAllowed(origin => corsOrigins.Contains(origin, StringComparer.OrdinalIgnoreCase))
        .AllowAnyHeader()
        .AllowAnyMethod()));

var app = builder.Build();

await using (var db = await app.Services.GetRequiredService<IDbContextFactory<AgentJobDb>>().CreateDbContextAsync())
{
    await SchemaUpgrade.EnsureAsync(db);
    var workspaceIds = await db.Workspaces.AsNoTracking().Select(w => w.Id).ToListAsync();
    foreach (var workspaceId in workspaceIds)
    {
        var merged = await ListingMapping.DeduplicateAsync(db, workspaceId);
        if (merged.Count == 0) continue;
        await db.SaveChangesAsync();
        app.Logger.LogInformation("Merged {Count} duplicate listing(s) in workspace {WorkspaceId}", merged.Count, workspaceId);
    }
    // Crawler overrides and proxies saved in the settings dialog apply before the first scan.
    var crawlerStore = app.Services.GetRequiredService<CrawlerSettingsStore>();
    crawlerStore.Apply(await SettingsService.ReadCrawlerSettingsAsync(db));
    var proxySettings = await SettingsService.ReadProxySettingsAsync(db);
    crawlerStore.ApplyProxies(proxySettings.Enabled, proxySettings.Proxies);
}
var browserAutomation = app.Services.GetRequiredService<BrowserAutomation>();
app.Lifetime.ApplicationStopping.Register(() =>
{
    try
    {
        browserAutomation.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }
    catch
    {
        // Shutting down.
    }
});

var errorLogger = app.Services.GetRequiredService<ILogger<Program>>();
app.Use(async (context, next) =>
{
    try
    {
        await next(context);
    }
    catch (NotFoundException error)
    {
        await WriteProblemAsync(context, StatusCodes.Status404NotFound, "Not found", error.Message);
    }
    catch (ConflictException error)
    {
        await WriteProblemAsync(context, StatusCodes.Status409Conflict, "Conflict", error.Message);
    }
    catch (ValidationProblemException error)
    {
        await WriteValidationProblemAsync(context, error.Message, error.Errors);
    }
    catch (AssistantException error)
    {
        await WriteProblemAsync(context, StatusCodes.Status400BadRequest, "Assistant error", error.Message);
    }
    catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
    {
        // The browser closed the request; nothing to send.
    }
    catch (Exception error)
    {
        errorLogger.LogError(error, "Unhandled error for {Method} {Path}", context.Request.Method, context.Request.Path);
        await WriteProblemAsync(context, StatusCodes.Status500InternalServerError, "Server error", "The request could not be completed.");
    }
});

app.UseCors();
app.MapOpenApi();
app.MapApiEndpoints();

app.Run();

static async Task WriteProblemAsync(HttpContext context, int status, string title, string detail)
{
    if (context.Response.HasStarted) return;
    context.Response.StatusCode = status;
    context.Response.ContentType = "application/problem+json";
    await context.Response.WriteAsJsonAsync(new
    {
        type = $"https://httpstatuses.io/{status}",
        title,
        status,
        detail,
    });
}

static async Task WriteValidationProblemAsync(HttpContext context, string message, IDictionary<string, string[]> errors)
{
    if (context.Response.HasStarted) return;
    context.Response.StatusCode = StatusCodes.Status400BadRequest;
    context.Response.ContentType = "application/problem+json";
    await context.Response.WriteAsJsonAsync(new
    {
        type = "https://httpstatuses.io/400",
        title = "Invalid request",
        status = 400,
        detail = message,
        errors,
    });
}

// Shared location for both the web API (dotnet run) and the Electron desktop app so both read the same SQLite data.
static string SharedDataDirectory()
{
    string appData;
    if (OperatingSystem.IsMacOS())
        appData = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "Application Support");
    else
        appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
    if (string.IsNullOrWhiteSpace(appData)) return Path.Combine(AppContext.BaseDirectory, "App_Data");
    return Path.Combine(appData, "AgentJob", "App_Data");
}

static void MigrateLegacyDataIfNeeded(string contentRoot, string sharedDataDirectory)
{
    var legacyDirectory = Path.Combine(contentRoot, "App_Data");
    if (string.Equals(Path.GetFullPath(legacyDirectory), Path.GetFullPath(sharedDataDirectory), StringComparison.OrdinalIgnoreCase)) return;
    var legacyDatabase = Path.Combine(legacyDirectory, "autojob.db");
    if (!File.Exists(legacyDatabase)) return;
    var sharedDatabase = Path.Combine(sharedDataDirectory, "autojob.db");
    var legacyScore = DatabaseContentScore(legacyDatabase);
    var sharedScore = DatabaseContentScore(sharedDatabase);
    if (legacyScore <= sharedScore || sharedScore > 2) return;

    Directory.CreateDirectory(sharedDataDirectory);
    foreach (var suffix in new[] { "", "-wal", "-shm" })
    {
        var path = sharedDatabase + suffix;
        if (File.Exists(path)) File.Delete(path);
    }
    using (var source = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = legacyDatabase, Pooling = false }.ToString()))
    using (var target = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = sharedDatabase, Pooling = false }.ToString()))
    {
        source.Open();
        target.Open();
        source.BackupDatabase(target);
    }
    foreach (var folder in new[] { "cv", "ats-playbooks", "search-skills", "chrome-profile" })
    {
        var from = Path.Combine(legacyDirectory, folder);
        if (Directory.Exists(from)) CopyDirectory(from, Path.Combine(sharedDataDirectory, folder));
    }
    Console.WriteLine($"Migrated legacy App_Data from {legacyDirectory} to {sharedDataDirectory}.");
}

static long DatabaseContentScore(string databasePath)
{
    if (!File.Exists(databasePath)) return -1;
    try
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = databasePath, Pooling = false }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT COALESCE((SELECT COUNT(*) FROM Workspaces), 0)
                 + COALESCE((SELECT COUNT(*) FROM Listings), 0) * 10
                 + COALESCE((SELECT COUNT(*) FROM CandidateProfiles), 0) * 10
                 + COALESCE((SELECT COUNT(*) FROM AppSettings), 0) * 10;
            """;
        return Convert.ToInt64(command.ExecuteScalar());
    }
    catch
    {
        return -1;
    }
}

static void CopyDirectory(string source, string target)
{
    Directory.CreateDirectory(target);
    foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
    {
        var destination = Path.Combine(target, Path.GetRelativePath(source, file));
        var parent = Path.GetDirectoryName(destination);
        if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
        File.Copy(file, destination, overwrite: true);
    }
}

public partial class Program;
