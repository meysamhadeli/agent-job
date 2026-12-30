using System.Text;
using AgentJob.Api.Data;
using AgentJob.Api.Features.Common;
using AgentJob.Api.Features.Workspaces;
using Microsoft.EntityFrameworkCore;

namespace AgentJob.Api.Features.Candidate;

public sealed record CandidateProfileDto(
    string FirstName,
    string LastName,
    string Email,
    string Phone,
    string Address,
    string City,
    string PostalCode,
    string Country,
    string LinkedInUrl,
    string Website,
    string GitHubUrl,
    string SalaryExpectation,
    string NoticePeriod,
    string WorkAuthorization,
    string Availability,
    string Languages,
    IReadOnlyList<CandidateAnswerDto> Answers);

public sealed record CandidateAnswerDto(string Key, string Question, string Answer);

public sealed record UpdateCandidateProfileRequest(
    string? FirstName,
    string? LastName,
    string? Email,
    string? Phone,
    string? Address,
    string? City,
    string? PostalCode,
    string? Country,
    string? LinkedInUrl,
    string? Website,
    string? SalaryExpectation,
    string? NoticePeriod,
    string? WorkAuthorization,
    string? Availability,
    string? Languages,
    IReadOnlyList<CandidateAnswerDto>? Answers,
    string? GitHubUrl = null);

public sealed class CandidateService(IDbContextFactory<AgentJobDb> dbFactory, TimeProvider time)
{
    public async Task<CandidateProfileDto> GetAsync(CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var profile = await db.CandidateProfiles.AsNoTracking().FirstOrDefaultAsync(x => x.Id == 1, cancellationToken)
            ?? new CandidateProfile();
        var answers = await db.CandidateAnswers.AsNoTracking()
            .OrderByDescending(a => a.UpdatedAt)
            .ToListAsync(cancellationToken);
        return Map(profile, answers);
    }

    public async Task<CandidateProfileDto> UpdateAsync(UpdateCandidateProfileRequest request, CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var now = time.GetUtcNow();
        var profile = await db.CandidateProfiles.FirstOrDefaultAsync(x => x.Id == 1, cancellationToken);
        if (profile is null)
        {
            profile = new CandidateProfile { Id = 1 };
            db.CandidateProfiles.Add(profile);
        }
        if (request.FirstName is not null) profile.FirstName = Clean(request.FirstName, 200);
        if (request.LastName is not null) profile.LastName = Clean(request.LastName, 200);
        if (request.Email is not null) profile.Email = Clean(request.Email, 300);
        if (request.Phone is not null) profile.Phone = Clean(request.Phone, 100);
        if (request.Address is not null) profile.Address = Clean(request.Address, 300);
        if (request.City is not null) profile.City = Clean(request.City, 200);
        if (request.PostalCode is not null) profile.PostalCode = Clean(request.PostalCode, 50);
        if (request.Country is not null) profile.Country = Clean(request.Country, 200);
        if (request.LinkedInUrl is not null) profile.LinkedInUrl = Clean(request.LinkedInUrl, 500);
        if (request.Website is not null) profile.Website = Clean(request.Website, 500);
        if (request.GitHubUrl is not null) profile.GitHubUrl = Clean(request.GitHubUrl, 500);
        if (request.SalaryExpectation is not null) profile.SalaryExpectation = NormalizeSalary(request.SalaryExpectation);
        if (request.NoticePeriod is not null) profile.NoticePeriod = Clean(request.NoticePeriod, 200);
        if (request.WorkAuthorization is not null) profile.WorkAuthorization = Clean(request.WorkAuthorization, 300);
        if (request.Availability is not null) profile.Availability = Clean(request.Availability, 200);
        if (request.Languages is not null) profile.Languages = Clean(request.Languages, 300);
        profile.UpdatedAt = now;

        if (request.Answers is not null)
        {
            var existing = await db.CandidateAnswers.ToListAsync(cancellationToken);
            var byKey = existing.ToDictionary(a => a.Key, StringComparer.OrdinalIgnoreCase);
            var keep = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var incoming in request.Answers)
            {
                var key = NormalizeKey(incoming.Key.Length > 0 ? incoming.Key : incoming.Question);
                if (key.Length == 0) continue;
                keep.Add(key);
                var question = Clean(incoming.Question, 500);
                var answer = Clean(incoming.Answer, 4000);
                if (byKey.TryGetValue(key, out var row))
                {
                    row.Question = question.Length > 0 ? question : row.Question;
                    row.Answer = answer;
                    row.UpdatedAt = now;
                }
                else
                {
                    var created = new CandidateAnswer
                    {
                        Id = Guid.NewGuid(),
                        Key = key,
                        Question = question,
                        Answer = answer,
                        UpdatedAt = now,
                    };
                    db.CandidateAnswers.Add(created);
                    byKey[key] = created;
                }
            }
            foreach (var row in existing.Where(row => !keep.Contains(row.Key)))
                db.CandidateAnswers.Remove(row);
        }

        await db.SaveChangesAsync(cancellationToken);
        return await GetAsync(cancellationToken);
    }

    public static async Task SaveAnswerAsync(
        AgentJobDb db,
        string label,
        string answer,
        DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        var key = NormalizeKey(label);
        if (key.Length == 0) return;
        var row = await db.CandidateAnswers.FirstOrDefaultAsync(a => a.Key == key, cancellationToken);
        if (row is null)
        {
            row = new CandidateAnswer { Id = Guid.NewGuid(), Key = key, Question = Clean(label, 500) };
            db.CandidateAnswers.Add(row);
        }
        row.Answer = Clean(answer, 4000);
        row.UpdatedAt = now;
    }

    public static string NormalizeKey(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return "";
        var builder = new StringBuilder(value.Length);
        var pendingSpace = false;
        foreach (var ch in value.Trim().ToLowerInvariant())
        {
            if (char.IsLetterOrDigit(ch))
            {
                if (pendingSpace && builder.Length > 0) builder.Append(' ');
                builder.Append(ch);
                pendingSpace = false;
            }
            else
            {
                pendingSpace = true;
            }
        }
        var text = builder.ToString();
        return text.Length > 200 ? text[..200] : text;
    }

    private static string Clean(string? value, int max)
    {
        var text = (value ?? "").Trim();
        return text.Length <= max ? text : text[..max];
    }

    /// <summary>Salary expectation is numeric only; currency and separators are removed.</summary>
    public static string NormalizeSalary(string? value)
    {
        var digits = new string((value ?? "").Where(char.IsDigit).ToArray());
        return digits.Length <= 20 ? digits : digits[..20];
    }

    private static CandidateProfileDto Map(CandidateProfile profile, IReadOnlyList<CandidateAnswer> answers) => new(
        profile.FirstName, profile.LastName, profile.Email, profile.Phone, profile.Address, profile.City,
        profile.PostalCode, profile.Country, profile.LinkedInUrl, profile.Website, profile.GitHubUrl,
        NormalizeSalary(profile.SalaryExpectation), profile.NoticePeriod, profile.WorkAuthorization,
        profile.Availability, profile.Languages,
        answers.Select(a => new CandidateAnswerDto(a.Key, a.Question, a.Answer)).ToList());

    public static string FullName(CandidateProfile profile)
    {
        var name = $"{profile.FirstName} {profile.LastName}".Trim();
        return name.Length > 0 ? name : profile.Email;
    }
}
