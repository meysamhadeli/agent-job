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
    public void Parse_reads_the_guest_posting_fragment()
    {
        // The public guest posting endpoint (jobs-guest/jobs/api/jobPosting) answers with this
        // shape instead of a full job page; it carries the same logo, description and criteria.
        const string guest = """
            <div class="base-card">
              <img class="artdeco-entity-image artdeco-entity-image--square-5" data-delayed-url="https://media.licdn.com/dms/image/v2/D4D0BAQ/company-logo_100_100/0/logo?e=2147&amp;t=abc">
              <a class="topcard__link" href="https://www.linkedin.com/company/acme?trk=x">ACME</a>
              <span class="topcard__flavor topcard__flavor--bullet">Berlin, Germany</span>
              <span class="posted-time-ago__text topcard__flavor--metadata">
                1 week ago
              </span>
              <span class="num-applicants__caption">
                55 applicants
              </span>
              <div class="description__text description__text--rich">
                <section class="show-more-less-html" data-max-lines="5">
                  <div class="show-more-less-html__markup show-more-less-html__markup--clamp-after-5
                              relative overflow-hidden">
                    Worum es bei uns geht<br><br><strong>Du baust C# Services.</strong>
                  </div>
                </section>
              </div>
              <ul class="description__job-criteria-list">
                <li class="description__job-criteria-item">
                  <h3 class="description__job-criteria-subheader">
                    Seniority level
                  </h3>
                  <span class="description__job-criteria-text description__job-criteria-text--criteria">
                    Not Applicable
                  </span>
                </li>
              </ul>
            </div>
            """;

        var data = LinkedInJobPageClient.Parse(guest);

        Assert.NotNull(data);
        Assert.Equal(
            "https://media.licdn.com/dms/image/v2/D4D0BAQ/company-logo_100_100/0/logo?e=2147&t=abc",
            data!.CompanyLogo);
        Assert.Contains("Du baust C# Services.", data.Description);
        Assert.Equal("not applicable", data.JobLevel);
        Assert.Equal("1 week ago", data.PostedText);
        Assert.Equal("55 applicants", data.ApplicantsText);
        Assert.Equal(55, data.ApplicantsCount);
        Assert.Contains("acme", data.CompanyUrl);
    }

    [Fact]
    public void Parse_returns_null_for_a_page_without_job_details()
        => Assert.Null(LinkedInJobPageClient.Parse("<html><body>Sign in</body></html>"));

    [Fact]
    public void HtmlToText_keeps_headings_bullets_and_inline_bold()
    {
        const string html =
            "<strong>Deine Aufgaben<br><br></strong>" +
            "<ul><li>Entwicklung von <strong>C#</strong>-Services</li><li>Azure-Betrieb</li></ul>" +
            "<p>Wir freuen uns auf <strong>deine Bewerbung</strong>.</p>";

        var text = LinkedInJobPageClient.HtmlToText(html);

        var lines = text.Split('\n');
        Assert.Equal("## Deine Aufgaben", lines[0]);
        Assert.Equal("", lines[1]);
        Assert.Equal("• Entwicklung von **C#**-Services", lines[2]);
        Assert.Equal("• Azure-Betrieb", lines[3]);
        Assert.Equal("", lines[4]);
        Assert.Equal("Wir freuen uns auf **deine Bewerbung**.", lines[5]);
        Assert.Equal(-1, text.IndexOf('\u0001'));
        Assert.Equal(-1, text.IndexOf('\u0002'));
        Assert.DoesNotContain("<strong>", text);
    }

    [Fact]
    public void HtmlToText_reads_real_headings_and_paragraph_breaks()
    {
        const string html =
            "<h2>Was dich erwartet</h2><p>Erster Absatz.</p><p>Zweiter Absatz.<br><br>Nach dem Doppelumbruch.</p><ol><li>Eins</li><li>Zwei</li></ol>";

        var text = LinkedInJobPageClient.HtmlToText(html);

        var lines = text.Split('\n');
        Assert.Equal("## Was dich erwartet", lines[0]);
        Assert.Contains("Erster Absatz.", lines);
        Assert.Contains("Zweiter Absatz.", lines);
        Assert.Contains("Nach dem Doppelumbruch.", lines);
        Assert.Contains("• Eins", lines);
        Assert.Contains("• Zwei", lines);
        Assert.Equal(Array.IndexOf(lines, "• Eins") + 1, Array.IndexOf(lines, "• Zwei"));
    }

    [Fact]
    public void HtmlToText_keeps_list_items_together_without_blank_lines_between_them()
    {
        var text = LinkedInJobPageClient.HtmlToText("<ul><li>Eins</li><li>Zwei</li><li>Drei</li></ul>");
        Assert.Equal("• Eins\n• Zwei\n• Drei", text);
    }

    [Fact]
    public void LooksStructured_tells_a_formatted_description_from_a_flattened_one()
    {
        var structured = "## Aufgaben\n\n• Eins\n• Zwei\n\nMehr Text dahinter.";
        var flattened = new string('x', 400);

        Assert.True(LinkedInPageMapping.LooksStructured(structured));
        Assert.True(LinkedInPageMapping.LooksStructured("Zeile eins\nZeile zwei"));
        Assert.False(LinkedInPageMapping.LooksStructured(flattened));
        Assert.False(LinkedInPageMapping.LooksStructured(null));
        Assert.False(LinkedInPageMapping.LooksStructured(""));
    }

    [Fact]
    public void Apply_replaces_a_flattened_description_but_keeps_a_structured_one()
    {
        var data = LinkedInJobPageClient.Parse(SamplePage)!;
        Assert.True(LinkedInPageMapping.LooksStructured(data.Description));

        var flattened = new Listing
        {
            Source = "linkedin",
            Description = new string('x', 400),
        };
        LinkedInPageMapping.Apply(flattened, data, includeDescription: true);
        Assert.Equal(data.Description, flattened.Description);

        var own = "## Eigene Fassung\n\n• Punkt eins\n• Punkt zwei\n\n" + new string('t', 200);
        var structured = new Listing { Source = "linkedin", Description = own };
        LinkedInPageMapping.Apply(structured, data, includeDescription: true);
        Assert.Equal(own, structured.Description);
    }

    private const string ApplicantPage = """
        <html><body>
        <div class="topcard">
          <span class="topcard__flavor topcard__flavor--bullet">Leinfelden-Echterdingen, Baden-W\u00fcrttemberg, Germany</span>
          <span class="posted-time-ago__text topcard__flavor--metadata"> 2 weeks ago </span>
          <span class="num-applicants__caption topcard__flavor--metadata topcard__flavor--bullet"> 136 applicants </span>
        </div>
        <p>Promoted by hirer &middot; Responses managed off LinkedIn</p>
        <div class="description__text">
          <div class="show-more-less-html__markup">
            <p>This role offers a hybrid working model in Baden-W\u00fcrttemberg.</p>
          </div>
        </div>
        </body></html>
        """;

    [Fact]
    public void Parse_reads_posted_age_applicants_and_work_mode()
    {
        var data = LinkedInJobPageClient.Parse(ApplicantPage);

        Assert.NotNull(data);
        Assert.Equal("2 weeks ago", data!.PostedText);
        Assert.Equal("136 applicants", data.ApplicantsText);
        Assert.Equal(136, data.ApplicantsCount);
        Assert.Equal("promoted", data.ListingType);
        Assert.Equal("hybrid", data.WorkFromHomeType);
    }

    [Fact]
    public void Parse_reads_the_applicant_caption_from_a_figure()
    {
        const string page = """
            <html><body>
            <span class="posted-time-ago__text topcard__flavor--metadata">     1 week ago     </span>
            <figure class="num-applicants__figure topcard__flavor--metadata topcard__flavor--bullet">
              <span class="num-applicants__icon num-applicants__icon--notify-pebble lazy-load"></span>
              <figcaption class="num-applicants__caption">
                Over 200 applicants
              </figcaption>
            </figure>
            </body></html>
            """;

        var data = LinkedInJobPageClient.Parse(page);

        Assert.NotNull(data);
        Assert.Equal("1 week ago", data!.PostedText);
        Assert.Equal("Over 200 applicants", data.ApplicantsText);
        Assert.Equal(200, data.ApplicantsCount);
    }

    [Theory]
    [InlineData("136 applicants", 136)]
    [InlineData("Over 100 people clicked apply", 100)]
    [InlineData("1,234 applicants", 1234)]
    [InlineData("Be an early applicant", null)]
    [InlineData("", null)]
    public void ParseApplicantCount_reads_both_linkedin_wordings(string text, int? expected)
        => Assert.Equal(expected, LinkedInJobPageClient.ParseApplicantCount(text));

    [Fact]
    public void Apply_keeps_the_newer_applicant_caption_and_work_mode()
    {
        var data = LinkedInJobPageClient.Parse(ApplicantPage)!;
        var listing = new Listing { Source = "linkedin", ApplicantsText = "90 applicants", ApplicantsCount = 90 };

        LinkedInPageMapping.Apply(listing, data, includeDescription: true);

        Assert.Equal("136 applicants", listing.ApplicantsText);
        Assert.Equal(136, listing.ApplicantsCount);
        Assert.Equal("2 weeks ago", listing.PostedText);
        Assert.Equal("hybrid", listing.WorkFromHomeType);
    }

    [Fact]
    public void JobIdFrom_reads_the_id_from_the_url_or_the_external_id()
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
    [Fact]
    public void ParseEasyApply_reads_onsite_and_offsite_apply_buttons()
    {
        Assert.True(LinkedInJobPageClient.ParseEasyApply("""<button class="jobs-apply-button apply-link-onsite">Easy Apply</button>"""));
        Assert.False(LinkedInJobPageClient.ParseEasyApply("""<button class="jobs-apply-button apply-link-offsite">Apply</button>"""));
        Assert.Null(LinkedInJobPageClient.ParseEasyApply("<html><body>no apply button</body></html>"));
    }

    [Fact]
    public void Apply_stores_the_easy_apply_flag_from_the_page()
    {
        var data = LinkedInJobPageClient.Parse(SamplePage + """<button class="apply-link-onsite">Easy Apply</button>""")!;
        var listing = new Listing { Source = "linkedin" };

        LinkedInPageMapping.Apply(listing, data, includeDescription: true);

        Assert.True(listing.EasyApply);
    }}
