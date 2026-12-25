using AgentJob.Api.Data;
using AgentJob.Api.Features.Listings;

namespace AgentJob.Tests;

public class LinkedInJobPageTests
{
    private const string SamplePage = """
        <html><body>
        <img class="artdeco-entity-image sub-nav-cta__image"
             data-delayed-url="https://media.licdn.com/dms/image/v2/C4E0BAQ/company-logo_100_100/0/atlas_copco_logo?e=2147483647&amp;v=beta&amp;t=abc" alt="Atlas Copco">
        <button class="show-more-less-html__button"><icon class="show-more-less-html__button-icon"></icon></button>
        <div class="description__text description__text--rich">
          <section class="show-more-less-html" data-max-lines="20">
            <div class="show-more-less-html__markup show-more-less-html__markup--clamp-after-20 relative overflow-hidden">
              <strong>Your role<br><br></strong>
              <p>As a Senior .NET Engineer you build &amp; ship services.</p>
              <ul><li>C# / .NET</li><li>Azure</li></ul>
              <div class="nested"><span>Nested detail</span></div>
            </div>
          </section>
        </div>
        <ul class="description__job-criteria-list">
          <li class="description__job-criteria-item">
            <h3 class="description__job-criteria-subheader">
              Seniority level
            </h3>
            <span class="description__job-criteria-text description__job-criteria-text--criteria">
              Mid-Senior level
            </span>
          </li>
          <li class="description__job-criteria-item">
            <h3 class="description__job-criteria-subheader">
              Employment type
            </h3>
            <span class="description__job-criteria-text description__job-criteria-text--criteria">
              Full-time
            </span>
          </li>
          <li class="description__job-criteria-item">
            <h3 class="description__job-criteria-subheader">Job function</h3>
            <span class="description__job-criteria-text">Engineering</span>
          </li>
          <li class="description__job-criteria-item">
            <h3 class="description__job-criteria-subheader">Industries</h3>
            <span class="description__job-criteria-text">Software Development</span>
          </li>
        </ul>
        </body></html>
        """;

    [Fact]
    public void Parse_reads_the_company_logo_and_decodes_it()
    {
        var data = LinkedInJobPageClient.Parse(SamplePage);
        Assert.NotNull(data);
        Assert.Equal(
            "https://media.licdn.com/dms/image/v2/C4E0BAQ/company-logo_100_100/0/atlas_copco_logo?e=2147483647&v=beta&t=abc",
            data!.CompanyLogo);
    }

    [Fact]
    public void Parse_reads_the_description_as_plain_text()
    {
        var data = LinkedInJobPageClient.Parse(SamplePage);
        Assert.NotNull(data);
        Assert.Contains("Your role", data!.Description);
        Assert.Contains("As a Senior .NET Engineer you build & ship services.", data.Description);
        Assert.Contains("• C# / .NET", data.Description);
        Assert.Contains("Nested detail", data.Description);
        Assert.DoesNotContain("<", data.Description);
        Assert.DoesNotContain("data-max-lines", data.Description);
        Assert.DoesNotContain("description__job-criteria", data.Description);
    }

    [Fact]
    public void Parse_reads_the_job_criteria()
    {
        var data = LinkedInJobPageClient.Parse(SamplePage);
        Assert.NotNull(data);
        Assert.Equal("mid-senior level", data!.JobLevel);
        Assert.Equal("fulltime", data.JobType);
        Assert.Equal("engineering", data.JobFunction);
        Assert.Equal("Software Development", data.CompanyIndustry);
    }

    [Fact]
    public void Parse_returns_null_for_a_page_without_job_details()
        => Assert.Null(LinkedInJobPageClient.Parse("<html><body>Sign in</body></html>"));

    [Fact]
    public void JobIdFrom_reads_the_id_from_the_url_or_the_jobspy_external_id()
    {
        var fromUrl = new Listing { Source = "linkedin", JobUrl = "https://www.linkedin.com/jobs/view/4497907030?refId=abc", ExternalId = "li-1" };
        var fromExternal = new Listing { Source = "linkedin", JobUrl = "", ExternalId = "li-4497907030" };
        Assert.Equal("4497907030", LinkedInJobPageClient.JobIdFrom(fromUrl));
        Assert.Equal("4497907030", LinkedInJobPageClient.JobIdFrom(fromExternal));
        Assert.Null(LinkedInJobPageClient.JobIdFrom(new Listing { Source = "linkedin", JobUrl = "https://example.com/job", ExternalId = "abc" }));
    }

    [Fact]
    public void Apply_copies_logo_description_and_criteria_onto_the_listing()
    {
        var data = LinkedInJobPageClient.Parse(SamplePage)!;
        var listing = new Listing { Source = "linkedin", RawJson = """{"site":"linkedin","company_url":"https://www.linkedin.com/company/atlas-copco"}""" };

        LinkedInPageMapping.Apply(listing, data, includeDescription: true);

        Assert.Equal(data.CompanyLogo, listing.CompanyLogo);
        Assert.Contains("As a Senior .NET Engineer", listing.Description);
        Assert.Equal("mid-senior level", listing.JobLevel);
        Assert.Equal("fulltime", listing.JobType);
        Assert.Equal("Software Development", listing.CompanyIndustry);
        Assert.Contains("\"company_url\":\"https://www.linkedin.com/company/atlas-copco\"", listing.RawJson);
        Assert.Contains("engineering", listing.RawJson);
    }

    [Fact]
    public void Apply_keeps_the_existing_description_when_descriptions_are_switched_off()
    {
        var data = LinkedInJobPageClient.Parse(SamplePage)!;
        var listing = new Listing { Source = "linkedin", Description = "Existing text" };

        LinkedInPageMapping.Apply(listing, data, includeDescription: false);

        Assert.Equal(data.CompanyLogo, listing.CompanyLogo);
        Assert.Equal("Existing text", listing.Description);
    }
}
