using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace AgentJob.Api.Data;

public sealed class AgentJobDb(DbContextOptions<AgentJobDb> options) : DbContext(options)
{
    // SQLite cannot compare or order DateTimeOffset columns, so timestamps are stored as UTC ticks.
    private static readonly ValueConverter<DateTimeOffset, long> TimestampConverter =
        new(value => value.UtcTicks, ticks => new DateTimeOffset(ticks, TimeSpan.Zero));

    public DbSet<Workspace> Workspaces => Set<Workspace>();
    public DbSet<ScanRun> ScanRuns => Set<ScanRun>();
    public DbSet<ScanTask> ScanTasks => Set<ScanTask>();
    public DbSet<Listing> Listings => Set<Listing>();
    public DbSet<AppSetting> AppSettings => Set<AppSetting>();
    public DbSet<CandidateProfile> CandidateProfiles => Set<CandidateProfile>();
    public DbSet<CandidateAnswer> CandidateAnswers => Set<CandidateAnswer>();
    public DbSet<ApplicationAttempt> ApplicationAttempts => Set<ApplicationAttempt>();
    public DbSet<ApplicationQuestion> ApplicationQuestions => Set<ApplicationQuestion>();
    public DbSet<ApplicationBatch> ApplicationBatches => Set<ApplicationBatch>();
    public DbSet<ApplicationBatchItem> ApplicationBatchItems => Set<ApplicationBatchItem>();
    public DbSet<Contact> Contacts => Set<Contact>();
    public DbSet<ScanTermStat> ScanTermStats => Set<ScanTermStat>();
    public DbSet<CompanyLogo> CompanyLogos => Set<CompanyLogo>();

    protected override void OnModelCreating(ModelBuilder model)
    {
        model.Entity<Workspace>(entity =>
        {
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Title).HasMaxLength(200);
            entity.Property(x => x.Goal).HasMaxLength(2000);
            entity.Property(x => x.NextScanAt).HasConversion(TimestampConverter);
            entity.Property(x => x.LastScanAt).HasConversion(TimestampConverter);
            entity.Property(x => x.CreatedAt).HasConversion(TimestampConverter);
            entity.Property(x => x.UpdatedAt).HasConversion(TimestampConverter);
            entity.HasMany(x => x.Listings)
                .WithOne(x => x.Workspace)
                .HasForeignKey(x => x.WorkspaceId)
                .OnDelete(DeleteBehavior.Cascade);
            entity.HasMany(x => x.Runs)
                .WithOne(x => x.Workspace)
                .HasForeignKey(x => x.WorkspaceId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        model.Entity<CompanyLogo>(entity =>
        {
            entity.HasKey(x => x.Key);
            entity.Property(x => x.Key).HasMaxLength(300);
            entity.Property(x => x.CheckedAt).HasConversion(TimestampConverter);
        });

        model.Entity<ScanRun>(entity =>
        {
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Status).HasMaxLength(20);
            entity.Property(x => x.Stage).HasMaxLength(200);
            entity.Property(x => x.StartedAt).HasConversion(TimestampConverter);
            entity.Property(x => x.FinishedAt).HasConversion(TimestampConverter);
            entity.HasIndex(x => new { x.WorkspaceId, x.StartedAt });
        });

        model.Entity<ScanTask>(entity =>
        {
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Term).HasMaxLength(300);
            entity.Property(x => x.Board).HasMaxLength(50);
            entity.Property(x => x.Status).HasMaxLength(20);
            entity.Property(x => x.NextAttemptAt).HasConversion(TimestampConverter);
            entity.Property(x => x.UpdatedAt).HasConversion(TimestampConverter);
            entity.HasIndex(x => new { x.RunId, x.Term, x.Board }).IsUnique();
        });

        model.Entity<Listing>(entity =>
        {
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Status).HasMaxLength(20);
            entity.Property(x => x.CoverLetterUpdatedAt).HasConversion(TimestampConverter);
            entity.Property(x => x.FirstSeenAt).HasConversion(TimestampConverter);
            entity.Property(x => x.LastSeenAt).HasConversion(TimestampConverter);
            entity.HasIndex(x => new { x.WorkspaceId, x.Source, x.ExternalId }).IsUnique();
            entity.HasIndex(x => new { x.WorkspaceId, x.Status });
            entity.HasIndex(x => new { x.WorkspaceId, x.Score });
        });

        model.Entity<AppSetting>(entity =>
        {
            entity.HasKey(x => x.Key);
            entity.Property(x => x.Key).HasMaxLength(100);
        });

        model.Entity<CandidateProfile>(entity =>
        {
            entity.HasKey(x => x.Id);
            entity.Property(x => x.UpdatedAt).HasConversion(TimestampConverter);
        });

        model.Entity<CandidateAnswer>(entity =>
        {
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Key).HasMaxLength(300);
            entity.Property(x => x.UpdatedAt).HasConversion(TimestampConverter);
            entity.HasIndex(x => x.Key).IsUnique();
        });

        model.Entity<ApplicationAttempt>(entity =>
        {
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Mode).HasMaxLength(20);
            entity.Property(x => x.Status).HasMaxLength(30);
            entity.Property(x => x.CreatedAt).HasConversion(TimestampConverter);
            entity.Property(x => x.StartedAt).HasConversion(TimestampConverter);
            entity.Property(x => x.FinishedAt).HasConversion(TimestampConverter);
            entity.Property(x => x.UpdatedAt).HasConversion(TimestampConverter);
            entity.HasIndex(x => new { x.ListingId, x.CreatedAt });
            entity.HasIndex(x => new { x.WorkspaceId, x.CreatedAt });
        });

        model.Entity<ApplicationQuestion>(entity =>
        {
            entity.HasKey(x => x.Id);
            entity.Property(x => x.FieldType).HasMaxLength(30);
            entity.Property(x => x.CreatedAt).HasConversion(TimestampConverter);
            entity.Property(x => x.AnsweredAt).HasConversion(TimestampConverter);
            entity.HasIndex(x => x.AttemptId);
        });

        model.Entity<ApplicationBatch>(entity =>
        {
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Mode).HasMaxLength(20);
            entity.Property(x => x.Scope).HasMaxLength(20);
            entity.Property(x => x.Status).HasMaxLength(20);
            entity.Property(x => x.CreatedAt).HasConversion(TimestampConverter);
            entity.Property(x => x.StartedAt).HasConversion(TimestampConverter);
            entity.Property(x => x.FinishedAt).HasConversion(TimestampConverter);
            entity.Property(x => x.UpdatedAt).HasConversion(TimestampConverter);
            entity.HasIndex(x => new { x.WorkspaceId, x.CreatedAt });
        });

        model.Entity<ApplicationBatchItem>(entity =>
        {
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Status).HasMaxLength(20);
            entity.Property(x => x.CreatedAt).HasConversion(TimestampConverter);
            entity.Property(x => x.UpdatedAt).HasConversion(TimestampConverter);
            entity.HasIndex(x => new { x.BatchId, x.Position });
        });

        model.Entity<Contact>(entity =>
        {
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Status).HasMaxLength(20);
            entity.Property(x => x.CreatedAt).HasConversion(TimestampConverter);
            entity.Property(x => x.SentAt).HasConversion(TimestampConverter);
            entity.HasIndex(x => new { x.ListingId, x.ProfileUrl });
        });

        model.Entity<ScanTermStat>(entity =>
        {
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Term).HasMaxLength(120);
            entity.Property(x => x.TermKey).HasMaxLength(120);
            entity.Property(x => x.LastRunAt).HasConversion(TimestampConverter);
            entity.HasIndex(x => new { x.WorkspaceId, x.TermKey }).IsUnique();
            entity.HasOne<Workspace>().WithMany().HasForeignKey(x => x.WorkspaceId).OnDelete(DeleteBehavior.Cascade);
        });
    }
}
