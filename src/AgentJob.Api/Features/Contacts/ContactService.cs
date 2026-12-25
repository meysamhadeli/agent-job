using System.Text.Json;
using System.Text.RegularExpressions;
using AgentJob.Api.Data;
using AgentJob.Api.Features.Applications;
using AgentJob.Api.Features.Candidate;
using AgentJob.Api.Features.Common;
using AgentJob.Api.Features.Profiles;
using AgentJob.Api.Features.Settings;
using Microsoft.EntityFrameworkCore;
using Microsoft.Playwright;

namespace AgentJob.Api.Features.Contacts;

public sealed record ContactDto(
    Guid Id,
    Guid ListingId,
    Guid WorkspaceId,
    string Name,
    string Role,
    string ProfileUrl,
    string Source,
    string Note,
    string Status,
    DateTimeOffset CreatedAt,
    DateTimeOffset? SentAt);

public sealed record FindContactsResponseDto(IReadOnlyList<ContactDto> Contacts, string Message);

public sealed record UpdateContactRequest(string? Note, string? Status);

public sealed record PageContact(string Name, string Role, string ProfileUrl, string Source, string Image);

public sealed class ContactService(
    IDbContextFactory<AgentJobDb> dbFactory,
    TimeProvider time,
    BrowserAutomation browser,
    SettingsService settings,
    ILogger<ContactService> logger)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { PropertyNameCaseInsensitive = true };
    private static readonly Regex EmailRegex = new(@"[A-Z0-9._%+\-]+@[A-Z0-9.\-]+\.[A-Z]{2,}", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex ContactActionRegex = new(
        @"(?<![a-z0-9])(connect|message|send message|contact|vernetzen|nachricht|inviter|contacter|contactar)(?![a-z0-9])",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex ContactActionExclude = new(
        @"(?<![a-z0-9])(remove|ignore|report|save|follow|more|close|dismiss|skip|cancel|delete|block)(?![a-z0-9])",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex AddNoteRegex = new(
        @"(?<![a-z0-9])(add a note|add note|note hinzufügen|personnaliser|añadir nota)(?![a-z0-9])",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex SendRegex = new(
        @"(?<![a-z0-9])(send now|send invitation|send message|send|connect|senden|envoyer|enviar)(?![a-z0-9])",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex SendExclude = new(
        @"(?<![a-z0-9])(cancel|close|back|skip|not now|add a note|add note|remove|edit)(?![a-z0-9])",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex SentConfirmation = new(
        @"(?<![a-z0-9])(request sent|invitation sent|message sent|sent|pending|gesendet|envoyé|enviado)(?![a-z0-9])",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public async Task<IReadOnlyList<ContactDto>> ListAsync(
        Guid? listingId = null,
        Guid? workspaceId = null,
        CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var query = db.Contacts.AsNoTracking().AsQueryable();
        if (listingId is not null) query = query.Where(c => c.ListingId == listingId.Value);
        if (workspaceId is not null) query = query.Where(c => c.WorkspaceId == workspaceId.Value);
        var rows = await query.OrderByDescending(c => c.CreatedAt).Take(300).ToListAsync(cancellationToken);
        return rows.Select(Map).ToList();
    }

    public async Task<FindContactsResponseDto> FindAsync(Guid listingId, CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var listing = await db.Listings.FirstOrDefaultAsync(l => l.Id == listingId, cancellationToken)
            ?? throw new NotFoundException("Listing not found.");
        var workspace = await db.Workspaces.AsNoTracking().FirstOrDefaultAsync(w => w.Id == listing.WorkspaceId, cancellationToken)
            ?? throw new NotFoundException("Workspace not found.");
        var candidate = await db.CandidateProfiles.AsNoTracking().FirstOrDefaultAsync(x => x.Id == 1, cancellationToken)
            ?? new CandidateProfile();
        var profile = WorkspaceJson.ReadProfile(workspace.ProfileJson);
        var existing = await db.Contacts.Where(c => c.ListingId == listingId).ToListAsync(cancellationToken);
        var existingKeys = existing.Select(ContactKey).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var messages = new List<string>();
        var added = 0;

        var found = new List<PageContact>();
        var emailBlock = listing.Emails ?? "";
        foreach (Match match in EmailRegex.Matches(emailBlock + " " + listing.Description))
        {
            var email = match.Value.Trim('.', ',', ';');
            if (email.Length > 200) continue;
            found.Add(new PageContact(email, "Posting contact", "mailto:" + email, "email", ""));
            if (found.Count >= 15) break;
        }

        var url = !string.IsNullOrWhiteSpace(listing.DirectUrl) ? listing.DirectUrl! : listing.JobUrl;
        if (!string.IsNullOrWhiteSpace(url) && !url.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase))
        {
            IPage? page = null;
            try
            {
                page = await browser.OpenPageAsync(cancellationToken);
                await page.GotoAsync(url, new PageGotoOptions { WaitUntil = WaitUntilState.DOMContentLoaded, Timeout = 30000 });
                try
                {
                    await page.WaitForLoadStateAsync(LoadState.NetworkIdle, new PageWaitForLoadStateOptions { Timeout = 3000 });
                }
                catch (PlaywrightException) { /* long-polling pages */ }
                var snapshot = await browser.ReadPageAsync(page, cancellationToken);
                if (snapshot.HasPassword && (snapshot.LoginSuspected || snapshot.Fields.Count == 0))
                {
                    messages.Add("Sign in to the site in the automation browser window, then run Find contacts again to read more people from the page.");
                }
                if (snapshot.CaptchaSuspected)
                    messages.Add("The page showed a CAPTCHA; sign-in page contacts could not be read.");
                var json = await page.EvaluateAsync<string>(BrowserScripts.ReadContactLinks);
                var fromPage = JsonSerializer.Deserialize<List<PageContact>>(json, JsonOptions) ?? [];
                foreach (var person in fromPage)
                {
                    if (string.IsNullOrWhiteSpace(person.ProfileUrl) || !person.ProfileUrl.StartsWith("http", StringComparison.OrdinalIgnoreCase))
                        continue;
                    found.Add(person);
                    if (found.Count >= 40) break;
                }
            }
            catch (Exception error) when (error is PlaywrightException or TimeoutException or InvalidOperationException)
            {
                logger.LogInformation(error, "Could not read contacts from the posting page for {ListingId}", listingId);
                messages.Add("The posting page could not be opened in the automation browser; only contacts from the posting text were used.");
            }
            catch (Exception error)
            {
                logger.LogWarning(error, "Contact discovery failed for {ListingId}", listingId);
                messages.Add("The posting page could not be read.");
            }
            finally
            {
                await browser.ClosePageAsync(page);
            }
        }

        var now = time.GetUtcNow();
        foreach (var person in found)
        {
            var contact = new Contact
            {
                Id = Guid.NewGuid(),
                WorkspaceId = listing.WorkspaceId,
                ListingId = listing.Id,
                Name = Clean(person.Name, 200),
                Role = Clean(person.Role, 120),
                ProfileUrl = Clean(person.ProfileUrl, 600),
                Source = Clean(person.Source, 40),
                Status = "found",
                CreatedAt = now,
            };
            if (contact.Name.Length == 0 || contact.ProfileUrl.Length == 0) continue;
            var key = ContactKey(contact);
            if (!existingKeys.Add(key)) continue;
            contact.Note = ContactNoteGenerator.Generate(contact, listing, workspace, candidate, profile);
            contact.Status = string.IsNullOrWhiteSpace(contact.Note) ? "found" : "drafted";
            db.Contacts.Add(contact);
            existing.Add(contact);
            added++;
        }
        await db.SaveChangesAsync(cancellationToken);
        var all = existing.OrderByDescending(c => c.CreatedAt).Select(Map).ToList();
        var message = added > 0
            ? $"Found {added} new contact{(added == 1 ? "" : "s")}."
            : found.Count > 0
                ? "Contacts from this posting are already saved."
                : "No contacts were found on the posting page. Open the posting and add contacts manually if you meet someone.";
        if (messages.Count > 0) message += " " + string.Join(" ", messages);
        return new FindContactsResponseDto(all, message);
    }

    public async Task<ContactDto> UpdateAsync(Guid id, UpdateContactRequest request, CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var contact = await db.Contacts.FirstOrDefaultAsync(c => c.Id == id, cancellationToken)
            ?? throw new NotFoundException("Contact not found.");
        if (request.Note is not null)
        {
            var note = request.Note.Trim();
            if (note.Length > 1000) throw new ValidationProblemException("An outreach note can be at most 1000 characters.");
            contact.Note = note;
            if (contact.Status == "found" && note.Length > 0) contact.Status = "drafted";
        }
        if (request.Status is not null)
        {
            var status = request.Status.Trim().ToLowerInvariant();
            if (status is not ("found" or "drafted" or "approved" or "sent" or "skipped" or "failed"))
                throw new ValidationProblemException("Contact status must be found, drafted, approved, sent, skipped or failed.");
            contact.Status = status;
        }
        await db.SaveChangesAsync(cancellationToken);
        return Map(contact);
    }

    public async Task<ContactDto> SendAsync(Guid id, CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var contact = await db.Contacts.FirstOrDefaultAsync(c => c.Id == id, cancellationToken)
            ?? throw new NotFoundException("Contact not found.");
        if (contact.Status == "sent") throw new ConflictException("This outreach note was already sent.");
        if (string.IsNullOrWhiteSpace(contact.Note)) throw new ValidationProblemException("Write an outreach note first.");
        if (contact.ProfileUrl.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase))
            throw new ConflictException("This contact is an email address. Use your email app to send the note.");
        if (!contact.ProfileUrl.StartsWith("http", StringComparison.OrdinalIgnoreCase))
            throw new ValidationProblemException("This contact has no profile link to open.");

        var currentSettings = await settings.GetAsync(cancellationToken);
        if (currentSettings.OutreachDailyLimit <= 0)
            throw new ConflictException("Outreach is paused because the daily limit is 0. Raise it in Settings to send messages.");
        var today = time.GetLocalNow().Date;
        var sentToday = await db.Contacts.AsNoTracking()
            .Where(c => c.Status == "sent" && c.SentAt != null)
            .Select(c => new { c.SentAt })
            .ToListAsync(cancellationToken);
        if (sentToday.Count(item => item.SentAt is not null && item.SentAt.Value.ToLocalTime().Date == today) >= currentSettings.OutreachDailyLimit)
            throw new ConflictException($"The daily outreach limit of {currentSettings.OutreachDailyLimit} is reached.");

        IPage? page = null;
        var sent = false;
        try
        {
            page = await browser.OpenPageAsync(cancellationToken);
            await page.GotoAsync(contact.ProfileUrl, new PageGotoOptions
            {
                WaitUntil = WaitUntilState.DOMContentLoaded,
                Timeout = 30000,
            });
            var snapshot = await browser.ReadPageAsync(page, cancellationToken);
            if (snapshot.CaptchaSuspected || (snapshot.HasPassword && snapshot.LoginSuspected))
            {
                contact.Status = "failed";
                await db.SaveChangesAsync(cancellationToken);
                return Map(contact);
            }
            var action = FindControl(snapshot, ContactActionRegex, ContactActionExclude);
            if (action is null)
            {
                contact.Status = "failed";
                await db.SaveChangesAsync(cancellationToken);
                return Map(contact);
            }
            await browser.ClickControlAsync(page, action.Key, cancellationToken);
            await Task.Delay(900, cancellationToken);
            snapshot = await browser.ReadPageAsync(page, cancellationToken);

            var noteField = snapshot.Fields.FirstOrDefault(field =>
                field.Type is "textarea" or "contenteditable" || Regex.IsMatch(field.Label, @"(note|message|nachricht|comment|text)", RegexOptions.IgnoreCase));
            if (noteField is null)
            {
                var addNote = snapshot.Controls.FirstOrDefault(control =>
                    !control.Disabled && control.Kind == "button" && AddNoteRegex.IsMatch(control.Text) && !ContactActionExclude.IsMatch(control.Text));
                if (addNote is not null)
                {
                    await browser.ClickControlAsync(page, addNote.Key, cancellationToken);
                    await Task.Delay(700, cancellationToken);
                    snapshot = await browser.ReadPageAsync(page, cancellationToken);
                    noteField = snapshot.Fields.FirstOrDefault(field => field.Type is "textarea" or "contenteditable");
                }
            }
            if (noteField is not null)
            {
                try
                {
                    await page.Locator($"[data-autojob-field='{noteField.Key}']").First
                        .FillAsync(contact.Note, new LocatorFillOptions { Timeout = 5000 });
                }
                catch (PlaywrightException)
                {
                    contact.Status = "failed";
                    await db.SaveChangesAsync(cancellationToken);
                    return Map(contact);
                }
            }

            var send = FindControl(snapshot, SendRegex, SendExclude);
            if (send is null || send.Key == action.Key)
            {
                contact.Status = "failed";
                await db.SaveChangesAsync(cancellationToken);
                return Map(contact);
            }
            await browser.ClickControlAsync(page, send.Key, cancellationToken);
            await Task.Delay(1500, cancellationToken);
            snapshot = await browser.ReadPageAsync(page, cancellationToken);
            sent = SentConfirmation.IsMatch(snapshot.BodyText) &&
                   (snapshot.Fields.Count == 0 || !snapshot.Fields.Any(field => field.Type is "textarea" or "contenteditable"));
        }
        catch (Exception error) when (error is PlaywrightException or TimeoutException)
        {
            logger.LogInformation(error, "Could not send outreach for contact {ContactId}", id);
        }
        finally
        {
            await browser.ClosePageAsync(page);
        }

        if (sent)
        {
            contact.Status = "sent";
            contact.SentAt = time.GetUtcNow();
        }
        else
        {
            contact.Status = "failed";
        }
        await db.SaveChangesAsync(cancellationToken);
        return Map(contact);
    }

    private static PageControl? FindControl(PageSnapshot snapshot, Regex include, Regex exclude) =>
        snapshot.Controls
            .Where(control => !control.Disabled && control.Kind == "button" && control.Text.Length <= 80)
            .Where(control => include.IsMatch(control.Text) && !exclude.IsMatch(control.Text))
            .OrderByDescending(control => control.Text.Length)
            .FirstOrDefault();

    private static string ContactKey(Contact contact) =>
        (!string.IsNullOrWhiteSpace(contact.ProfileUrl) ? contact.ProfileUrl : contact.Name).Trim().ToLowerInvariant();

    private static string Clean(string? value, int max)
    {
        var text = (value ?? "").Replace('\r', ' ').Replace('\n', ' ').Trim();
        return text.Length <= max ? text : text[..max];
    }

    private static ContactDto Map(Contact contact) => new(
        contact.Id, contact.ListingId, contact.WorkspaceId, contact.Name, contact.Role, contact.ProfileUrl,
        contact.Source, contact.Note, contact.Status, contact.CreatedAt, contact.SentAt);
}

public static class ContactNoteGenerator
{
    public static string Generate(
        Contact contact,
        Listing listing,
        Workspace workspace,
        CandidateProfile candidate,
        SearchProfile profile)
    {
        var candidateName = $"{candidate.FirstName} {candidate.LastName}".Trim();
        var fullName = candidateName.Length > 0 ? candidateName : candidate.Email;
        var firstName = contact.Name.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "";
        var greeting = firstName.Length > 0 && !firstName.Contains('@') ? $"Hi {firstName}," : "Hi,";
        var role = string.IsNullOrWhiteSpace(listing.Title) ? "role" : listing.Title.Trim();
        var company = string.IsNullOrWhiteSpace(listing.Company) ? "your team" : listing.Company.Trim();
        var skills = profile.Skills.Count > 0
            ? string.Join(", ", profile.Skills.Take(3))
            : workspace.CvText.Length > 0
                ? ""
                : "";
        var skillLine = skills.Length > 0 ? $" My work covers {skills}." : "";
        var note = $"{greeting} I saw the {role} opening at {company} and I'm interested.{skillLine} I'd love to connect and share how I could help.";
        if (fullName.Length > 0) note += $" — {fullName}";
        note = Regex.Replace(note, @"\s+", " ").Trim();
        return note.Length <= 280 ? note : note[..279].TrimEnd() + "…";
    }
}
