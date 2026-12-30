using System.Text;
using AgentJob.Api.Data;
using AgentJob.Api.Features.CoverLetters;
using AgentJob.Api.Features.Workspaces;
using UglyToad.PdfPig;

namespace AgentJob.Tests;

public class CoverLetterTests
{
    private static Listing SampleListing() => new()
    {
        Title = "Senior .NET Developer",
        Company = "Contoso GmbH",
        Location = "Berlin, Germany",
        Description = "We build services with C#, .NET, ASP.NET Core and SQL on Azure.",
    };

    private static Workspace SampleWorkspace() => new()
    {
        Title = "C# .NET Germany",
        Goal = "Find C# roles in Germany",
    };

    private static SearchProfile SampleProfile() => new SearchProfile
    {
        Roles = ["C# Developer", ".NET Developer"],
        Skills = ["C#", ".NET", "ASP.NET Core", "SQL", "Azure"],
        Locations = ["Germany"],
        WorkModes = ["remote", "hybrid"],
        MinScore = 70,
    }.Normalized();

    [Fact]
    public void Generator_uses_profile_listing_and_cv_name()
    {
        var letter = CoverLetterGenerator.Generate(
            SampleListing(),
            SampleWorkspace(),
            SampleProfile(),
            "Jane Example\njane@example.com\nSenior .NET developer with C# and Azure experience.",
            new DateOnly(2026, 12, 23));

        Assert.Contains("Contoso GmbH", letter);
        Assert.Contains("Senior .NET Developer", letter);
        Assert.Contains("Berlin, Germany", letter);
        Assert.Contains("C#", letter);
        Assert.Contains("ASP.NET Core", letter);
        Assert.Contains("Jane Example", letter);
        Assert.Contains("Dear Contoso GmbH Hiring Team,", letter);
        Assert.DoesNotContain("undefined", letter, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Generator_handles_missing_company_and_cv()
    {
        var listing = SampleListing();
        listing.Company = "";
        listing.Description = "";
        var letter = CoverLetterGenerator.Generate(
            listing,
            SampleWorkspace(),
            new SearchProfile { Skills = ["C#"] }.Normalized(),
            "",
            new DateOnly(2026, 12, 23));

        Assert.Contains("Dear Hiring Team,", letter);
        Assert.Contains("Sincerely,", letter);
    }

    [Fact]
    public void Generator_respects_language_and_tone_settings()
    {
        var profile = new SearchProfile
        {
            Roles = ["C# Developer"],
            Skills = ["C#", ".NET"],
            Locations = ["Germany"],
            WorkModes = ["remote", "hybrid"],
            CoverLetterLanguage = "de",
            CoverLetterTone = "concise",
            CoverLetterNotes = "  Emphasise Azure.  ",
        }.Normalized();

        Assert.Equal("de", profile.CoverLetterLanguage);
        Assert.Equal("concise", profile.CoverLetterTone);
        Assert.Equal("Emphasise Azure.", profile.CoverLetterNotes);

        var letter = CoverLetterGenerator.Generate(
            SampleListing(),
            SampleWorkspace(),
            profile,
            "Jane Example\nSenior .NET developer.",
            new DateOnly(2026, 12, 23));

        Assert.Contains("Sehr geehrte", letter);
        Assert.Contains("Mit freundlichen Grüßen", letter);
        Assert.Contains("hiermit bewerbe ich mich", letter);
        // Concise skips the optional role and work-mode paragraphs.
        Assert.DoesNotContain("Ich bin offen für", letter);
        Assert.DoesNotContain("Ich suche eine Position als", letter);
    }

    [Fact]
    public void Invalid_cover_letter_choices_fall_back_to_defaults()
    {
        var profile = new SearchProfile
        {
            CoverLetterLanguage = "fr",
            CoverLetterTone = "dramatic",
        }.Normalized();

        Assert.Equal("", profile.CoverLetterLanguage);
        Assert.Equal("", profile.CoverLetterTone);
    }

    [Fact]
    public void SimplePdfWriter_produces_readable_pdf()
    {
        var letter = CoverLetterGenerator.Generate(
            SampleListing(),
            SampleWorkspace(),
            SampleProfile(),
            "Jane Example\nSenior .NET developer.",
            new DateOnly(2026, 12, 23));

        var bytes = SimplePdfWriter.Render(letter);
        Assert.Equal("%PDF-1.4", Encoding.ASCII.GetString(bytes, 0, 8));

        using var stream = new MemoryStream(bytes);
        using var document = PdfDocument.Open(stream);
        var text = string.Join(" ", document.GetPages().Select(page => page.Text));
        Assert.Contains("Contoso GmbH", text);
        Assert.Contains("Sincerely", text);
    }

    [Fact]
    public void SimplePdfWriter_wraps_long_text_across_pages()
    {
        var paragraph = string.Join(' ', Enumerable.Repeat("This is a long cover letter paragraph for pagination testing.", 220));
        var bytes = SimplePdfWriter.Render(paragraph);

        using var stream = new MemoryStream(bytes);
        using var document = PdfDocument.Open(stream);
        Assert.True(document.NumberOfPages > 1);
        Assert.All(document.GetPages(), page => Assert.False(string.IsNullOrWhiteSpace(page.Text)));
    }
}
