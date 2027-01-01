using Microsoft.EntityFrameworkCore;

namespace AgentJob.Api.Data;

/// <summary>
/// EnsureCreated only creates the schema on a new database, so later columns and tables
/// are added here when an older local database is opened.
/// </summary>
public static class SchemaUpgrade
{
    public static async Task EnsureAsync(AgentJobDb db, CancellationToken cancellationToken = default)
    {
        await db.Database.EnsureCreatedAsync(cancellationToken);

        await db.Database.ExecuteSqlRawAsync(
            """
            CREATE TABLE IF NOT EXISTS "AppSettings" (
                "Key" TEXT NOT NULL CONSTRAINT "PK_AppSettings" PRIMARY KEY,
                "Value" TEXT NOT NULL
            );
            """,
            cancellationToken);

        if (!await HasColumnAsync(db, "Listings", "CoverLetter", cancellationToken))
        {
            await db.Database.ExecuteSqlRawAsync(
                "ALTER TABLE \"Listings\" ADD COLUMN \"CoverLetter\" TEXT NOT NULL DEFAULT '';",
                cancellationToken);
        }
        if (!await HasColumnAsync(db, "Listings", "CoverLetterUpdatedAt", cancellationToken))
        {
            await db.Database.ExecuteSqlRawAsync(
                "ALTER TABLE \"Listings\" ADD COLUMN \"CoverLetterUpdatedAt\" INTEGER NULL;",
                cancellationToken);
        }
        if (!await HasColumnAsync(db, "Listings", "Eligibility", cancellationToken))
        {
            await db.Database.ExecuteSqlRawAsync(
                "ALTER TABLE \"Listings\" ADD COLUMN \"Eligibility\" TEXT NOT NULL DEFAULT '';",
                cancellationToken);
        }
        if (!await HasColumnAsync(db, "Listings", "EligibilityReason", cancellationToken))
        {
            await db.Database.ExecuteSqlRawAsync(
                "ALTER TABLE \"Listings\" ADD COLUMN \"EligibilityReason\" TEXT NULL;",
                cancellationToken);
        }
        if (!await HasColumnAsync(db, "Listings", "RuleResultsJson", cancellationToken))
        {
            await db.Database.ExecuteSqlRawAsync(
                "ALTER TABLE \"Listings\" ADD COLUMN \"RuleResultsJson\" TEXT NOT NULL DEFAULT '[]';",
                cancellationToken);
        }
        if (!await HasColumnAsync(db, "Listings", "Liveness", cancellationToken))
        {
            await db.Database.ExecuteSqlRawAsync(
                "ALTER TABLE \"Listings\" ADD COLUMN \"Liveness\" TEXT NOT NULL DEFAULT '';",
                cancellationToken);
        }
        if (!await HasColumnAsync(db, "Listings", "LivenessReason", cancellationToken))
        {
            await db.Database.ExecuteSqlRawAsync(
                "ALTER TABLE \"Listings\" ADD COLUMN \"LivenessReason\" TEXT NULL;",
                cancellationToken);
        }
        if (!await HasColumnAsync(db, "Listings", "LivenessCheckedAt", cancellationToken))
        {
            await db.Database.ExecuteSqlRawAsync(
                "ALTER TABLE \"Listings\" ADD COLUMN \"LivenessCheckedAt\" INTEGER NULL;",
                cancellationToken);
        }
        if (!await HasColumnAsync(db, "Listings", "AiEvaluationJson", cancellationToken))
        {
            // ExecuteSqlRawAsync runs the SQL through string.Format, so braces must be escaped.
            await db.Database.ExecuteSqlRawAsync(
                "ALTER TABLE \"Listings\" ADD COLUMN \"AiEvaluationJson\" TEXT NOT NULL DEFAULT '{{}}';",
                cancellationToken);
        }
        if (!await HasColumnAsync(db, "Listings", "AiEvaluatedAt", cancellationToken))
        {
            await db.Database.ExecuteSqlRawAsync(
                "ALTER TABLE \"Listings\" ADD COLUMN \"AiEvaluatedAt\" INTEGER NULL;",
                cancellationToken);
        }
        await EnsureColumnAsync(db, "Listings", "CompanyUrlDirect", "TEXT NULL", cancellationToken);
        await EnsureColumnAsync(db, "Listings", "CompanyAddresses", "TEXT NULL", cancellationToken);
        await EnsureColumnAsync(db, "Listings", "CompanyNumEmployees", "TEXT NULL", cancellationToken);
        await EnsureColumnAsync(db, "Listings", "CompanyRevenue", "TEXT NULL", cancellationToken);
        await EnsureColumnAsync(db, "Listings", "CompanyDescription", "TEXT NULL", cancellationToken);
        await EnsureColumnAsync(db, "Listings", "CompanyRating", "TEXT NULL", cancellationToken);
        await EnsureColumnAsync(db, "Listings", "CompanyReviewsCount", "INTEGER NULL", cancellationToken);
        await EnsureColumnAsync(db, "Listings", "JobFunction", "TEXT NULL", cancellationToken);
        await EnsureColumnAsync(db, "Listings", "ExperienceRange", "TEXT NULL", cancellationToken);
        await EnsureColumnAsync(db, "Listings", "ListingType", "TEXT NULL", cancellationToken);
        await EnsureColumnAsync(db, "Listings", "PostedText", "TEXT NULL", cancellationToken);
        await EnsureColumnAsync(db, "Listings", "ApplicantsText", "TEXT NULL", cancellationToken);
        await EnsureColumnAsync(db, "Listings", "ApplicantsCount", "INTEGER NULL", cancellationToken);
        await EnsureColumnAsync(db, "Listings", "VacancyCount", "INTEGER NULL", cancellationToken);
        await EnsureColumnAsync(db, "Listings", "EasyApply", "INTEGER NULL", cancellationToken);
        await EnsureColumnAsync(db, "Listings", "ApplyUrlCheckedAt", "INTEGER NULL", cancellationToken);
        await EnsureColumnAsync(db, "ScanRuns", "DroppedCount", "INTEGER NOT NULL DEFAULT 0", cancellationToken);
        await EnsureColumnAsync(db, "ScanRuns", "MergedCount", "INTEGER NOT NULL DEFAULT 0", cancellationToken);
        await db.Database.ExecuteSqlRawAsync(
            """
            CREATE TABLE IF NOT EXISTS "CompanyLogos" (
                "Key" TEXT NOT NULL CONSTRAINT "PK_CompanyLogos" PRIMARY KEY,
                "Company" TEXT NOT NULL,
                "LogoUrl" TEXT NOT NULL,
                "Source" TEXT NOT NULL,
                "CheckedAt" INTEGER NOT NULL
            );
            """,
            cancellationToken);
        await db.Database.ExecuteSqlRawAsync(
            """
            CREATE TABLE IF NOT EXISTS "ScanTasks" (
                "Id" TEXT NOT NULL CONSTRAINT "PK_ScanTasks" PRIMARY KEY,
                "RunId" TEXT NOT NULL,
                "WorkspaceId" TEXT NOT NULL,
                "Term" TEXT NOT NULL,
                "Board" TEXT NOT NULL,
                "Status" TEXT NOT NULL,
                "NextOffset" INTEGER NOT NULL,
                "Attempts" INTEGER NOT NULL,
                "LastError" TEXT NULL,
                "NextAttemptAt" INTEGER NULL,
                "UpdatedAt" INTEGER NOT NULL
            );
            """,
            cancellationToken);
        await db.Database.ExecuteSqlRawAsync(
            "CREATE UNIQUE INDEX IF NOT EXISTS \"IX_ScanTasks_RunId_Term_Board\" ON \"ScanTasks\" (\"RunId\", \"Term\", \"Board\");",
            cancellationToken);
        if (!await HasColumnAsync(db, "Workspaces", "CvFilePath", cancellationToken))
        {
            await db.Database.ExecuteSqlRawAsync(
                "ALTER TABLE \"Workspaces\" ADD COLUMN \"CvFilePath\" TEXT NULL;",
                cancellationToken);
        }
        await EnsureColumnAsync(db, "Workspaces", "ResumeText", "TEXT NOT NULL DEFAULT ''", cancellationToken);

        await db.Database.ExecuteSqlRawAsync(
            """
            CREATE TABLE IF NOT EXISTS "CandidateProfiles" (
                "Id" INTEGER NOT NULL CONSTRAINT "PK_CandidateProfiles" PRIMARY KEY,
                "FirstName" TEXT NOT NULL,
                "LastName" TEXT NOT NULL,
                "Email" TEXT NOT NULL,
                "Phone" TEXT NOT NULL,
                "Address" TEXT NOT NULL,
                "City" TEXT NOT NULL,
                "PostalCode" TEXT NOT NULL,
                "Country" TEXT NOT NULL,
                "LinkedInUrl" TEXT NOT NULL,
                "Website" TEXT NOT NULL,
                "GitHubUrl" TEXT NOT NULL,
                "SalaryExpectation" TEXT NOT NULL,
                "NoticePeriod" TEXT NOT NULL,
                "WorkAuthorization" TEXT NOT NULL,
                "Availability" TEXT NOT NULL,
                "Languages" TEXT NOT NULL,
                "UpdatedAt" INTEGER NOT NULL
            );
            CREATE TABLE IF NOT EXISTS "CandidateAnswers" (
                "Id" TEXT NOT NULL CONSTRAINT "PK_CandidateAnswers" PRIMARY KEY,
                "Key" TEXT NOT NULL,
                "Question" TEXT NOT NULL,
                "Answer" TEXT NOT NULL,
                "UpdatedAt" INTEGER NOT NULL
            );
            CREATE UNIQUE INDEX IF NOT EXISTS "IX_CandidateAnswers_Key" ON "CandidateAnswers" ("Key");
            CREATE TABLE IF NOT EXISTS "ApplicationAttempts" (
                "Id" TEXT NOT NULL CONSTRAINT "PK_ApplicationAttempts" PRIMARY KEY,
                "ListingId" TEXT NOT NULL,
                "WorkspaceId" TEXT NOT NULL,
                "Mode" TEXT NOT NULL,
                "Status" TEXT NOT NULL,
                "CurrentUrl" TEXT NOT NULL,
                "PageTitle" TEXT NOT NULL,
                "Note" TEXT NOT NULL,
                "Error" TEXT NOT NULL,
                "EvidenceJson" TEXT NOT NULL,
                "CreatedAt" INTEGER NOT NULL,
                "StartedAt" INTEGER NULL,
                "FinishedAt" INTEGER NULL,
                "UpdatedAt" INTEGER NULL
            );
            CREATE INDEX IF NOT EXISTS "IX_ApplicationAttempts_ListingId_CreatedAt" ON "ApplicationAttempts" ("ListingId", "CreatedAt");
            CREATE INDEX IF NOT EXISTS "IX_ApplicationAttempts_WorkspaceId_CreatedAt" ON "ApplicationAttempts" ("WorkspaceId", "CreatedAt");
            CREATE TABLE IF NOT EXISTS "ApplicationQuestions" (
                "Id" TEXT NOT NULL CONSTRAINT "PK_ApplicationQuestions" PRIMARY KEY,
                "AttemptId" TEXT NOT NULL,
                "ListingId" TEXT NOT NULL,
                "FieldKey" TEXT NOT NULL,
                "Label" TEXT NOT NULL,
                "FieldType" TEXT NOT NULL,
                "OptionsJson" TEXT NOT NULL,
                "Answer" TEXT NOT NULL,
                "Answered" INTEGER NOT NULL,
                "CreatedAt" INTEGER NOT NULL,
                "AnsweredAt" INTEGER NULL
            );
            CREATE INDEX IF NOT EXISTS "IX_ApplicationQuestions_AttemptId" ON "ApplicationQuestions" ("AttemptId");
            CREATE TABLE IF NOT EXISTS "Contacts" (
                "Id" TEXT NOT NULL CONSTRAINT "PK_Contacts" PRIMARY KEY,
                "WorkspaceId" TEXT NOT NULL,
                "ListingId" TEXT NOT NULL,
                "Name" TEXT NOT NULL,
                "Role" TEXT NOT NULL,
                "ProfileUrl" TEXT NOT NULL,
                "Source" TEXT NOT NULL,
                "Note" TEXT NOT NULL,
                "Status" TEXT NOT NULL,
                "CreatedAt" INTEGER NOT NULL,
                "SentAt" INTEGER NULL
            );
            CREATE INDEX IF NOT EXISTS "IX_Contacts_ListingId_ProfileUrl" ON "Contacts" ("ListingId", "ProfileUrl");
            CREATE TABLE IF NOT EXISTS "ApplicationBatches" (
                "Id" TEXT NOT NULL CONSTRAINT "PK_ApplicationBatches" PRIMARY KEY,
                "WorkspaceId" TEXT NOT NULL,
                "Mode" TEXT NOT NULL,
                "Scope" TEXT NOT NULL,
                "Status" TEXT NOT NULL,
                "Note" TEXT NOT NULL,
                "Error" TEXT NOT NULL,
                "TotalCount" INTEGER NOT NULL,
                "CurrentListingId" TEXT NULL,
                "CurrentAttemptId" TEXT NULL,
                "CurrentTitle" TEXT NOT NULL,
                "CurrentCompany" TEXT NOT NULL,
                "CreatedAt" INTEGER NOT NULL,
                "StartedAt" INTEGER NULL,
                "FinishedAt" INTEGER NULL,
                "UpdatedAt" INTEGER NULL
            );
            CREATE INDEX IF NOT EXISTS "IX_ApplicationBatches_WorkspaceId_CreatedAt" ON "ApplicationBatches" ("WorkspaceId", "CreatedAt");
            CREATE TABLE IF NOT EXISTS "ApplicationBatchItems" (
                "Id" TEXT NOT NULL CONSTRAINT "PK_ApplicationBatchItems" PRIMARY KEY,
                "BatchId" TEXT NOT NULL,
                "ListingId" TEXT NOT NULL,
                "Position" INTEGER NOT NULL,
                "Status" TEXT NOT NULL,
                "AttemptId" TEXT NULL,
                "Title" TEXT NOT NULL,
                "Company" TEXT NOT NULL,
                "Error" TEXT NOT NULL,
                "CreatedAt" INTEGER NOT NULL,
                "UpdatedAt" INTEGER NULL
            );
            CREATE INDEX IF NOT EXISTS "IX_ApplicationBatchItems_BatchId_Position" ON "ApplicationBatchItems" ("BatchId", "Position");
            CREATE TABLE IF NOT EXISTS "ScanTermStats" (
                "Id" TEXT NOT NULL CONSTRAINT "PK_ScanTermStats" PRIMARY KEY,
                "WorkspaceId" TEXT NOT NULL,
                "Term" TEXT NOT NULL,
                "TermKey" TEXT NOT NULL,
                "Runs" INTEGER NOT NULL,
                "Found" INTEGER NOT NULL,
                "NewCount" INTEGER NOT NULL,
                "Strong" INTEGER NOT NULL,
                "Scored" INTEGER NOT NULL,
                "ScoreSum" INTEGER NOT NULL,
                "LastFound" INTEGER NOT NULL,
                "LastStrong" INTEGER NOT NULL,
                "LastRunAt" INTEGER NULL
            );
            CREATE UNIQUE INDEX IF NOT EXISTS "IX_ScanTermStats_WorkspaceId_TermKey" ON "ScanTermStats" ("WorkspaceId", "TermKey");
            """,
            cancellationToken);
        if (!await HasColumnAsync(db, "CandidateProfiles", "GitHubUrl", cancellationToken))
        {
            await db.Database.ExecuteSqlRawAsync(
                "ALTER TABLE \"CandidateProfiles\" ADD COLUMN \"GitHubUrl\" TEXT NOT NULL DEFAULT '';",
                cancellationToken);
        }

        // Salary expectations are numeric only; older rows may still contain text like "65000 EUR".
        var profiles = await db.CandidateProfiles.ToListAsync(cancellationToken);
        var salaryChanged = false;
        foreach (var profile in profiles)
        {
            var digits = new string(profile.SalaryExpectation.Where(char.IsDigit).ToArray());
            if (digits != profile.SalaryExpectation)
            {
                profile.SalaryExpectation = digits;
                salaryChanged = true;
            }
        }
        if (salaryChanged) await db.SaveChangesAsync(cancellationToken);    }

    private static async Task EnsureColumnAsync(
        AgentJobDb db,
        string table,
        string column,
        string definition,
        CancellationToken cancellationToken)
    {
        if (await HasColumnAsync(db, table, column, cancellationToken)) return;
        var sql = "ALTER TABLE \"" + table + "\" ADD COLUMN \"" + column + "\" " + definition + ";";
        await db.Database.ExecuteSqlRawAsync(sql, cancellationToken);
    }

    private static async Task<bool> HasColumnAsync(
        AgentJobDb db,
        string table,
        string column,
        CancellationToken cancellationToken)
    {
        var count = await db.Database
            .SqlQueryRaw<int>(
                "SELECT COUNT(*) AS \"Value\" FROM pragma_table_info({0}) WHERE name = {1}",
                table,
                column)
            .SingleAsync(cancellationToken);
        return count > 0;
    }
}
