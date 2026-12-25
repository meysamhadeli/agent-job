using AgentJob.Api.Data;
using AgentJob.Api.Features.Listings;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace AgentJob.Tests;

public class ListingDedupeTests : IAsyncLifetime
{
    private readonly string _databasePath = Path.Combine(Path.GetTempPath(), $"autojob-dedupe-{Guid.NewGuid():N}.db");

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
    public void Role_key_ignores_location_gender_markers_and_punctuation()
    {
        var first = new Listing { Title = "Senior Backend Developer (m/w/d) – C# / .NET", Company = "h-track GmbH", Location = "Ulm, Germany" };
        var second = new Listing { Title = "Senior Backend Developer (m/w/d) – C# / .NET", Company = "h-track GmbH", Location = "München, Germany" };
        var third = new Listing { Title = "Senior Software Engineer .NET (all genders)", Company = "adesso SE", Location = "Karlsruhe" };
        var fourth = new Listing { Title = "Senior Software Engineer .NET (all genders)", Company = "adesso SE", Location = "München" };

        Assert.Equal(ListingMapping.RoleKey(first), ListingMapping.RoleKey(second));
        Assert.Equal(ListingMapping.RoleKey(third), ListingMapping.RoleKey(fourth));
        Assert.NotEqual(ListingMapping.RoleKey(first), ListingMapping.RoleKey(third));
        Assert.Equal("", ListingMapping.RoleKey("", "Contoso"));
    }

    [Fact]
    public void Role_key_ignores_word_order_in_the_title()
    {
        var first = new Listing { Title = "Softwareentwickler (m/w/d) SPS (Reflow)", Company = "Kurtz ERSA" };
        var second = new Listing { Title = "SPS Softwareentwickler (m/w/d)", Company = "Kurtz ERSA" };

        Assert.Equal(ListingMapping.SortedRoleKey(first), ListingMapping.SortedRoleKey(second));
    }

    [Fact]
    public async Task Duplicate_roles_keep_the_best_match_and_merge_user_state()
    {
        var workspaceId = Guid.NewGuid();
        var better = Guid.NewGuid();
        var worse = Guid.NewGuid();
        var other = Guid.NewGuid();
        await using (var db = await Factory().CreateDbContextAsync())
        {
            db.Workspaces.Add(new Workspace { Id = workspaceId, Title = "C#", CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow });
            db.Listings.AddRange(
                new Listing { Id = better, WorkspaceId = workspaceId, Source = "linkedin", ExternalId = "li-1", Title = "Senior Backend Developer (m/w/d) – C# / .NET", Company = "h-track GmbH", Location = "Ulm, Germany", Score = 89, PostedDate = new DateOnly(2026, 12, 10), FirstSeenAt = DateTimeOffset.UtcNow, LastSeenAt = DateTimeOffset.UtcNow },
                new Listing { Id = worse, WorkspaceId = workspaceId, Source = "indeed", ExternalId = "in-1", Title = "Senior Backend Developer (m/w/d) – C# / .NET", Company = "h-track GmbH", Location = "München, Germany", Score = 74, Starred = true, Notes = "Recruiter replied", FirstSeenAt = DateTimeOffset.UtcNow, LastSeenAt = DateTimeOffset.UtcNow },
                new Listing { Id = other, WorkspaceId = workspaceId, Source = "linkedin", ExternalId = "li-2", Title = "Softwareentwickler C#/.NET", Company = "adesso SE", Location = "Karlsruhe", Score = 80, FirstSeenAt = DateTimeOffset.UtcNow, LastSeenAt = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync();
        }

        await using (var db = await Factory().CreateDbContextAsync())
        {
            var removed = await ListingMapping.DeduplicateAsync(db, workspaceId);
            await db.SaveChangesAsync();
            Assert.Single(removed);
            Assert.Equal(worse, removed[0].Id);
        }

        await using (var db = await Factory().CreateDbContextAsync())
        {
            var listings = await db.Listings.Where(l => l.WorkspaceId == workspaceId).ToListAsync();
            Assert.Equal(2, listings.Count);
            var kept = listings.Single(l => l.Id == better);
            Assert.True(kept.Starred);
            Assert.Equal("Recruiter replied", kept.Notes);
            Assert.Contains(listings, l => l.Id == other);
        }
    }

    [Fact]
    public async Task Listings_with_application_history_are_never_removed()
    {
        var workspaceId = Guid.NewGuid();
        var keeper = Guid.NewGuid();
        var applied = Guid.NewGuid();
        await using (var db = await Factory().CreateDbContextAsync())
        {
            db.Workspaces.Add(new Workspace { Id = workspaceId, Title = "C#", CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow });
            db.Listings.AddRange(
                new Listing { Id = keeper, WorkspaceId = workspaceId, Source = "linkedin", ExternalId = "li-1", Title = "Senior .NET Developer", Company = "Contoso", Location = "Berlin", Score = 90, Status = "new", FirstSeenAt = DateTimeOffset.UtcNow, LastSeenAt = DateTimeOffset.UtcNow },
                new Listing { Id = applied, WorkspaceId = workspaceId, Source = "indeed", ExternalId = "in-1", Title = "Senior .NET Developer", Company = "Contoso", Location = "Hamburg", Score = 70, Status = "applied", FirstSeenAt = DateTimeOffset.UtcNow, LastSeenAt = DateTimeOffset.UtcNow });
            db.ApplicationAttempts.Add(new ApplicationAttempt
            {
                ListingId = applied,
                WorkspaceId = workspaceId,
                Mode = "review",
                Status = "submitted",
                CreatedAt = DateTimeOffset.UtcNow,
            });
            await db.SaveChangesAsync();
        }

        await using (var db = await Factory().CreateDbContextAsync())
        {
            var removed = await ListingMapping.DeduplicateAsync(db, workspaceId);
            await db.SaveChangesAsync();
            // The applied listing is the keeper; the untouched higher-score copy is the duplicate.
            var duplicate = Assert.Single(removed);
            Assert.Equal(keeper, duplicate.Id);
        }

        await using (var db = await Factory().CreateDbContextAsync())
        {
            var listing = await db.Listings.SingleAsync(l => l.WorkspaceId == workspaceId);
            Assert.Equal(applied, listing.Id);
            Assert.Equal("applied", listing.Status);
        }
    }

    [Fact]
    public async Task Application_history_is_repointed_to_the_keeper()
    {
        var workspaceId = Guid.NewGuid();
        var applied = Guid.NewGuid();
        var shortlisted = Guid.NewGuid();
        await using (var db = await Factory().CreateDbContextAsync())
        {
            db.Workspaces.Add(new Workspace { Id = workspaceId, Title = "C#", CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow });
            db.Listings.AddRange(
                new Listing { Id = applied, WorkspaceId = workspaceId, Source = "linkedin", ExternalId = "li-1", Title = "Senior .NET Developer", Company = "Contoso", Location = "Berlin", Score = 80, Status = "applied", FirstSeenAt = DateTimeOffset.UtcNow, LastSeenAt = DateTimeOffset.UtcNow },
                new Listing { Id = shortlisted, WorkspaceId = workspaceId, Source = "indeed", ExternalId = "in-1", Title = "Senior .NET Developer", Company = "Contoso", Location = "Hamburg", Score = 75, Status = "shortlisted", FirstSeenAt = DateTimeOffset.UtcNow, LastSeenAt = DateTimeOffset.UtcNow });
            db.ApplicationAttempts.Add(new ApplicationAttempt
            {
                ListingId = shortlisted,
                WorkspaceId = workspaceId,
                Mode = "review",
                Status = "failed",
                CreatedAt = DateTimeOffset.UtcNow,
            });
            db.Contacts.Add(new Contact
            {
                WorkspaceId = workspaceId,
                ListingId = shortlisted,
                Name = "Recruiter",
                ProfileUrl = "https://example.test/in/recruiter",
                CreatedAt = DateTimeOffset.UtcNow,
            });
            await db.SaveChangesAsync();
        }

        await using (var db = await Factory().CreateDbContextAsync())
        {
            var removed = await ListingMapping.DeduplicateAsync(db, workspaceId);
            await db.SaveChangesAsync();
            Assert.Equal(shortlisted, Assert.Single(removed).Id);
        }

        await using (var db = await Factory().CreateDbContextAsync())
        {
            Assert.Equal(applied, await db.Listings.Where(l => l.WorkspaceId == workspaceId).Select(l => l.Id).SingleAsync());
            Assert.Equal(applied, await db.ApplicationAttempts.Select(a => a.ListingId).SingleAsync());
            Assert.Equal(applied, await db.Contacts.Select(c => c.ListingId).SingleAsync());
        }
    }

    [Fact]
    public async Task Retitled_copy_with_the_same_posting_text_is_merged()
    {
        const string body = "Dein Einsatzbereich Werde Teil unseres Teams und entwickle gemeinsam mit uns unsere Softwarelösungen bei namhaften Unternehmen. Bringe Dich zudem aktiv bei der Konzeption und Realisierung innovativer Produkt- und Feature-Ideen sowie abwechslungsreicher Kundenaufträge ein. Wir bieten Dir abwechslungsreiche Projekte, moderne Technologien, flexible Arbeitszeiten, Homeoffice und eine intensive Einarbeitung in einem kollegialen Team.";
        var workspaceId = Guid.NewGuid();
        var fullstack = Guid.NewGuid();
        var backend = Guid.NewGuid();
        await using (var db = await Factory().CreateDbContextAsync())
        {
            db.Workspaces.Add(new Workspace { Id = workspaceId, Title = "C#", CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow });
            db.Listings.AddRange(
                new Listing { Id = fullstack, WorkspaceId = workspaceId, Source = "indeed", ExternalId = "in-1", Title = "Senior Full-Stack Entwickler ASP.NET Core (C#) (m/w/d)", Company = "ibi systems GmbH", Location = "Regensburg, BY, Germany", Score = 77, Description = body, FirstSeenAt = DateTimeOffset.UtcNow, LastSeenAt = DateTimeOffset.UtcNow },
                new Listing { Id = backend, WorkspaceId = workspaceId, Source = "indeed", ExternalId = "in-2", Title = "Senior Backend Entwickler ASP.NET Core (C#) (m/w/d)", Company = "ibi systems GmbH", Location = "Regensburg, BY, Germany", Score = 76, Description = body, FirstSeenAt = DateTimeOffset.UtcNow, LastSeenAt = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync();
        }

        await using (var db = await Factory().CreateDbContextAsync())
        {
            var removed = await ListingMapping.DeduplicateAsync(db, workspaceId);
            await db.SaveChangesAsync();
            Assert.Equal(backend, Assert.Single(removed).Id);
        }

        await using (var db = await Factory().CreateDbContextAsync())
        {
            var listing = await db.Listings.SingleAsync(l => l.WorkspaceId == workspaceId);
            Assert.Equal(fullstack, listing.Id);
            Assert.Equal(77, listing.Score);
        }
    }

    [Fact]
    public async Task Different_roles_at_the_same_company_stay_separate_even_with_shared_boilerplate()
    {
        const string body = "Modernste Technologien, innovative Lösungen und flache Hierarchien Als Marktführer für Fertigungsleittechnik in der Möbelindustrie bieten wir unseren über 80 Mitarbeitern hervorragende Karriereperspektiven mitten in Herford. Du arbeitest in einem engagierten Team, gestaltest spannende Projekte und profitierst von flexiblen Arbeitszeiten sowie einer strukturierten Einarbeitung.";
        var workspaceId = Guid.NewGuid();
        var developer = Guid.NewGuid();
        var manager = Guid.NewGuid();
        await using (var db = await Factory().CreateDbContextAsync())
        {
            db.Workspaces.Add(new Workspace { Id = workspaceId, Title = "C#", CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow });
            db.Listings.AddRange(
                new Listing { Id = developer, WorkspaceId = workspaceId, Source = "indeed", ExternalId = "in-1", Title = "Junior Software Developer (m/w/d)", Company = "3Tec automation GmbH", Location = "Herford, NW, Germany", Score = 27, Description = body, FirstSeenAt = DateTimeOffset.UtcNow, LastSeenAt = DateTimeOffset.UtcNow },
                new Listing { Id = manager, WorkspaceId = workspaceId, Source = "indeed", ExternalId = "in-2", Title = "Software Project Manager (m/w/d)", Company = "3Tec automation GmbH", Location = "Herford, NW, Germany", Score = 25, Description = body, FirstSeenAt = DateTimeOffset.UtcNow, LastSeenAt = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync();
        }

        await using (var db = await Factory().CreateDbContextAsync())
        {
            var removed = await ListingMapping.DeduplicateAsync(db, workspaceId);
            await db.SaveChangesAsync();
            Assert.Empty(removed);
        }

        await using (var db = await Factory().CreateDbContextAsync())
        {
            Assert.Equal(2, await db.Listings.CountAsync(l => l.WorkspaceId == workspaceId));
        }
    }
}
