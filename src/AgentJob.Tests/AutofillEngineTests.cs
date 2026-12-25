using AgentJob.Api.Data;
using AgentJob.Api.Features.Applications;

namespace AgentJob.Tests;

public class AutofillEngineTests
{
    [Fact]
    public void Playbook_parses_markdown_front_matter_and_loads_overrides()
    {
        var folder = Path.Combine(Path.GetTempPath(), $"autojob-playbooks-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(folder, "ats-playbooks"));
        try
        {
            File.WriteAllText(Path.Combine(folder, "ats-playbooks", "personio.md"), """
                ---
                name: personio
                label: Personio (custom)
                hosts: jobs.personio.de, personio.de
                apply_path: /bewerben
                needs_account: false
                submit_labels: bewerbung jetzt senden, absenden
                confirmation_url: /application/sent, /danke
                skip_fields: honeypot, nickname_hpcsaf
                ---
                Custom guidance line.
                """);

            var catalog = AtsPlaybookCatalog.Load(folder);
            var playbook = catalog.Resolve("https://acme.jobs.personio.de/job/123", "personio");

            Assert.NotNull(playbook);
            Assert.Equal("personio", playbook!.Name);
            Assert.Equal("Personio (custom)", playbook.Label);
            Assert.Equal("/bewerben", playbook.ApplyPath);
            Assert.True(playbook.MatchesGuidance("https://acme.jobs.personio.de/danke"));
            Assert.True(playbook.IsSkippedField("", "nickname_hpcsaf"));
            Assert.Contains("Custom guidance line.", playbook.Guidance);
            Assert.Contains(catalog.Playbooks, item => item.Name == "greenhouse");
            Assert.Single(catalog.Playbooks, item => item.Name == "personio");
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public void Playbook_catalog_seeds_skill_files_and_edits_take_effect()
    {
        var folder = Path.Combine(Path.GetTempPath(), $"autojob-skills-{Guid.NewGuid():N}");
        try
        {
            // Load on a folder with no ats-playbooks directory seeds every default as a skill file.
            var seeded = AtsPlaybookCatalog.Load(folder);
            var skillDir = Path.Combine(folder, "ats-playbooks");
            Assert.True(Directory.Exists(skillDir));
            foreach (var defaultPlaybook in AtsPlaybookCatalog.Defaults())
            {
                var path = Path.Combine(skillDir, defaultPlaybook.Name + ".md");
                Assert.True(File.Exists(path), $"missing skill file for {defaultPlaybook.Name}");
                var text = File.ReadAllText(path);
                Assert.Contains($"name: {defaultPlaybook.Name}", text);
                Assert.Contains(defaultPlaybook.Guidance.Split('\n')[0].Trim(), text);
            }
            Assert.Equal(AtsPlaybookCatalog.Defaults().Count(), seeded.Playbooks.Count);

            // Editing a seeded skill file changes the knowledge the AI receives.
            var personioPath = Path.Combine(skillDir, "personio.md");
            var personioText = File.ReadAllText(personioPath)
                .Replace(AtsPlaybookCatalog.Defaults().First(p => p.Name == "personio").Guidance, "Edited skill note for tests.");
            File.WriteAllText(personioPath, personioText);

            var reloaded = AtsPlaybookCatalog.Load(folder);
            Assert.Equal("Edited skill note for tests.", reloaded.FindByVendor("personio")!.Guidance.Trim());
            Assert.Single(reloaded.Playbooks, item => item.Name == "personio");
        }
        finally
        {
            if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public void Skills_merge_creates_unknown_vendor_and_unions_known_rules()
    {
        var personio = AtsPlaybookCatalog.Defaults().First(p => p.Name == "personio");
        var learned = new AtsPlaybook("personio", "Personio", [], "/apply", true, ["jetzt bewerben"], ["/sent"], ["honeypot"], "New note.");
        var merged = AtsSkills.Merge(personio, learned, "jobs.personio.de");

        Assert.Equal("personio", merged.Name);
        Assert.Equal("Personio", merged.Label);
        Assert.Contains("bewerbung senden", merged.SubmitLabels);
        Assert.Contains("jetzt bewerben", merged.SubmitLabels);
        Assert.Contains("/application/sent", merged.ConfirmationUrlPatterns);
        Assert.Contains("/sent", merged.ConfirmationUrlPatterns);
        Assert.True(merged.NeedsAccount);
        Assert.Equal("New note.", merged.Guidance);

        // Unknown vendor: name/label/host come from the learned skill, host is added when absent.
        var fresh = AtsSkills.Merge(null, new AtsPlaybook("acme-ats", "Acme ATS", [], "/bewerben", true, ["abschicken"], ["/danke"], [], "Click Online bewerben."), "jobs.acme-ats.de");
        Assert.Equal("acme-ats", fresh.Name);
        Assert.Equal("Acme ATS", fresh.Label);
        Assert.Contains("acme-ats.de", fresh.Hosts);
        Assert.True(fresh.MatchesHost("jobs.acme-ats.de"));
        Assert.Equal("Click Online bewerben.", fresh.Guidance);
    }

    [Fact]
    public void Skills_save_writes_editable_markdown_that_reloads()
    {
        var folder = Path.Combine(Path.GetTempPath(), $"autojob-learn-{Guid.NewGuid():N}");
        AtsSkills.Configure(folder);
        try
        {
            var skill = new AtsPlaybook("mana-hr", "mana-hr", ["mana-hr.de"], "/apply", false, ["bewerbung absenden"], ["/thank"], ["honeypot"], "Form loads in a SPA; wait for fields.");
            var path = AtsSkills.Save(skill);
            Assert.NotNull(path);
            Assert.True(File.Exists(path));
            var text = File.ReadAllText(path!);
            Assert.Contains("name: mana-hr", text);
            Assert.Contains("Form loads in a SPA; wait for fields.", text);

            // Auto-learned vendor is instantly resolvable and detectable.
            Assert.Equal("mana-hr", AtsSkills.Current.Resolve("https://apcoa.mana-hr.de/candidate-onboarding/1")!.Name);
            Assert.Equal("mana-hr", AtsDetector.Detect("https://apcoa.mana-hr.de/candidate-onboarding/1"));
            Assert.Equal("mana-hr", AtsDetector.Label("mana-hr"));
        }
        finally
        {
            AtsSkills.Configure(null);
            if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public void Generic_skill_applies_to_every_site_and_vendor_adds_on_top()
    {
        var catalog = new AtsPlaybookCatalog(AtsPlaybookCatalog.Defaults());
        Assert.NotNull(catalog.Generic);

        var personio = catalog.FindByVendor("personio")!;
        var effective = catalog.Effective(personio);
        Assert.Equal("personio", effective.Name);
        Assert.Contains("Turnstile", effective.Guidance);
        Assert.Contains("Universal job application form knowledge", effective.Guidance);
        Assert.Contains("bewerbung senden", effective.SubmitLabels);
        Assert.Contains("/danke", effective.ConfirmationUrlPatterns);
        Assert.Contains("honeypot", effective.SkipFieldPatterns);

        // Unknown site: generic rails and guidance still apply, and detection stays empty.
        var fallback = catalog.Effective(null);
        Assert.Equal("generic", fallback.Name);
        Assert.Contains("/apply", fallback.Guidance);
        Assert.Contains("never answer protected demographic questions", fallback.Guidance);
        Assert.Contains("submit application", fallback.SubmitLabels, StringComparer.OrdinalIgnoreCase);
        Assert.True(fallback.IsSkippedField("", "nickname_hpcsaf"));
        Assert.False(fallback.IsSkippedField("Portfolio website", "website"));
        Assert.Equal("", AtsDetector.Detect("https://boards.example.com/job/123"));
    }

    [Fact]
    public void Generic_skill_lessons_append_once_and_are_capped()
    {
        var folder = Path.Combine(Path.GetTempPath(), $"autojob-generic-{Guid.NewGuid():N}");
        AtsSkills.Configure(folder);
        try
        {
            var first = AtsSkills.AppendGenericLessons(["Cookie banner covers the submit button on some SAP forms."]);
            Assert.Equal(1, first);
            var second = AtsSkills.AppendGenericLessons(["Cookie banner covers the submit button on some SAP forms.", "cookie banner covers the submit button on some SAP forms."]);
            Assert.Equal(0, second);

            var path = Path.Combine(folder, "ats-playbooks", "generic.md");
            Assert.True(File.Exists(path));
            var text = File.ReadAllText(path);
            Assert.Contains("## Learned lessons", text);
            Assert.Contains("- Cookie banner covers the submit button on some SAP forms.", text);
            Assert.Contains("Universal job application form knowledge", text);

            // The learned lesson reaches the effective skill used for prompts.
            Assert.Contains("Cookie banner covers", AtsSkills.Current.Effective(null).Guidance);
            Assert.Equal(0, AtsSkills.AppendGenericLessons([]));
            Assert.Equal(0, AtsSkills.AppendGenericLessons(null));
        }
        finally
        {
            AtsSkills.Configure(null);
            if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public void Generic_lessons_appended_later_stay_on_their_own_lines()
    {
        var folder = Path.Combine(Path.GetTempPath(), $"autojob-generic-{Guid.NewGuid():N}");
        AtsSkills.Configure(folder);
        try
        {
            Assert.Equal(1, AtsSkills.AppendGenericLessons(["Salary fields reject formatted numbers such as 65000 EUR."]));
            Assert.Equal(1, AtsSkills.AppendGenericLessons(["Phone fields may demand international format without spaces."]));

            var path = Path.Combine(folder, "ats-playbooks", "generic.md");
            var lines = File.ReadAllLines(path);
            Assert.Contains("- Salary fields reject formatted numbers such as 65000 EUR.", lines);
            Assert.Contains("- Phone fields may demand international format without spaces.", lines);
            Assert.DoesNotContain(lines, line => line.Contains("EUR.- Phone", StringComparison.Ordinal));
        }
        finally
        {
            AtsSkills.Configure(null);
            if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public void Playbook_apply_url_appends_path_once_and_keeps_query()
    {
        var catalog = new AtsPlaybookCatalog(AtsPlaybookCatalog.Defaults());
        var personio = catalog.FindByVendor("personio")!;
        Assert.Equal("https://acme.jobs.personio.de/job/123/apply",
            personio.ApplyUrl("https://acme.jobs.personio.de/job/123"));
        Assert.Equal("https://acme.jobs.personio.de/job/123/apply?ref=1",
            personio.ApplyUrl("https://acme.jobs.personio.de/job/123?ref=1"));
        Assert.Null(personio.ApplyUrl("https://acme.jobs.personio.de/job/123/apply"));

        var workday = catalog.FindByVendor("workday")!;
        Assert.True(workday.IsSkippedField("", "beecatcher"));
        Assert.False(workday.IsSkippedField("First name", "firstName"));
        Assert.True(workday.MatchesHost("acme.wd3.myworkdayjobs.com"));
    }

    [Fact]
    public void Playbook_submit_regex_adds_vendor_labels()
    {
        var playbook = new AtsPlaybook("acme", "Acme", ["acme.test"], "", false,
            ["jetzt absenden"], [], [], "");
        var regex = AtsPlaybookRegex.SubmitRegex(playbook);
        Assert.Matches(regex, "Jetzt absenden");
        Assert.Matches(regex, "Submit application");
        Assert.Matches(regex, "Bewerbung senden");
        Assert.DoesNotMatch(regex, "Cancel");
    }

    [Fact]
    public void Autofill_dictionary_reads_json_and_ignores_invalid_input()
    {
        var dictionary = FormAutofillDictionary.FromJson(
            """{"firstName": ["rufname"], "phone": "telefonnummer"}""",
            """{"yes": ["ja"], "no": ["nein", "nicht"]}""");

        Assert.Equal(["rufname"], dictionary.PhrasesFor("firstName"));
        Assert.Equal(["telefonnummer"], dictionary.PhrasesFor("phone"));
        Assert.Equal(["ja"], dictionary.SynonymsFor("yes"));
        Assert.Empty(dictionary.PhrasesFor("unknown"));

        Assert.Same(FormAutofillDictionary.Empty, FormAutofillDictionary.FromJson("{not json", "[1,2]"));
        Assert.Same(FormAutofillDictionary.Empty, FormAutofillDictionary.FromJson(null, "  "));
    }

    [Fact]
    public void Mapper_uses_dictionary_phrases_and_option_synonyms()
    {
        var candidate = new CandidateProfile
        {
            FirstName = "Jane",
            LastName = "Example",
            Email = "jane@example.test",
        };
        var snapshot = new PageSnapshot
        {
            Url = "https://acme.test/job/1",
            Fields =
            [
                new FormField { Key = "f0", Label = "Rufname", Type = "text", Required = true },
                new FormField
                {
                    Key = "f1",
                    Label = "Are you willing to relocate?",
                    Type = "select",
                    Required = true,
                    Options =
                    [
                        new FieldOption { Value = "", Label = "Bitte wählen", Index = 0 },
                        new FieldOption { Value = "1", Label = "Ja", Index = 1 },
                    ],
                },
            ],
        };
        var dictionary = FormAutofillDictionary.FromJson(
            """{"firstName": ["rufname"]}""",
            """{"yes": ["ja"]}""");
        var answers = new List<CandidateAnswer>
        {
            new() { Key = "Are you willing to relocate?", Question = "Are you willing to relocate?", Answer = "yes" },
        };

        var mapping = ApplicationFormMapper.Map(snapshot, candidate, answers, "", null, dictionary);

        var name = Assert.Single(mapping.Fills, fill => fill.Key == "f0");
        Assert.Equal("Jane", name.Value);
        var relocate = Assert.Single(mapping.Fills, fill => fill.Key == "f1");
        Assert.Equal("1", relocate.Value);
        Assert.Equal(1, relocate.OptionIndex);
        Assert.Empty(mapping.Questions);
    }

    [Fact]
    public void Mapper_skips_playbook_reserved_fields()
    {
        var candidate = new CandidateProfile { FirstName = "Jane", LastName = "Example" };
        var snapshot = new PageSnapshot
        {
            Url = "https://acme.test/job/1",
            Fields =
            [
                new FormField { Key = "f0", Label = "Leave this field empty", Name = "beecatcher", Type = "text" },
                new FormField { Key = "f1", Label = "First name", Name = "firstName", Type = "text", Required = true },
            ],
        };
        var playbook = new AtsPlaybook("workday", "Workday", ["workday.com"], "", true, ["submit"], ["/done"], ["beecatcher"], "");

        var mapping = ApplicationFormMapper.Map(snapshot, candidate, [], "", null, null, playbook);

        Assert.DoesNotContain(mapping.Fills, fill => fill.Key == "f0");
        Assert.Contains(mapping.Fills, fill => fill.Key == "f1");
        Assert.Contains(mapping.Notes, note => note.Contains("Skipped reserved field"));
    }

    [Theory]
    [InlineData("fr2-f3", 2)]
    [InlineData("fr0-c1", 0)]
    [InlineData("fr11-f20", 11)]
    [InlineData("f3", 0)]
    [InlineData("", 0)]
    [InlineData("fr-f3", 0)]
    [InlineData("frX-f3", 0)]
    public void Frame_index_is_parsed_from_field_and_control_keys(string key, int expected)
    {
        Assert.Equal(expected, BrowserAutomation.ParseFrameIndex(key));
    }

    [Fact]
    public void Mapper_uploads_cv_to_single_combined_document_field()
    {
        var candidate = new CandidateProfile { FirstName = "Jane", LastName = "Example" };
        var snapshot = new PageSnapshot
        {
            Url = "https://acme.test/job/1",
            Fields =
            [
                // TEDi style: one combined upload whose label starts with the cover word and is truncated.
                new FormField { Key = "f0", Label = "Bewerbung hochladen * (required) | Bitte Anschreiben, Leben…", Name = "file", Type = "file", Required = true },
            ],
        };

        var mapping = ApplicationFormMapper.Map(snapshot, candidate, [], "Dear team,", null, null, null);

        var fill = Assert.Single(mapping.Fills, f => f.Kind == "file");
        Assert.Equal("f0", fill.Key);
        Assert.Equal("{cv}", fill.Value);
    }

    [Fact]
    public void Mapper_uses_cover_field_only_when_separate_from_cv_field()
    {
        var candidate = new CandidateProfile { FirstName = "Jane", LastName = "Example" };
        var twoFields = new PageSnapshot
        {
            Url = "https://acme.test/job/1",
            Fields =
            [
                new FormField { Key = "f0", Label = "Lebenslauf", Name = "cv", Type = "file" },
                new FormField { Key = "f1", Label = "Anschreiben", Name = "cover", Type = "file" },
            ],
        };
        var mapping = ApplicationFormMapper.Map(twoFields, candidate, [], "Dear team,", null, null, null);
        Assert.Contains(mapping.Fills, f => f.Key == "f0" && f.Value == "{cv}");
        Assert.Contains(mapping.Fills, f => f.Key == "f1" && f.Value == "{cover}");

        // One cover-only upload and no CV field at all: the dedicated cover letter field gets the cover letter.
        var coverOnly = new PageSnapshot
        {
            Url = "https://acme.test/job/1",
            Fields =
            [
                new FormField { Key = "f0", Label = "Anschreiben", Name = "cover", Type = "file" },
            ],
        };
        var coverOnlyMapping = ApplicationFormMapper.Map(coverOnly, candidate, [], "Dear team,", null, null, null);
        var fill = Assert.Single(coverOnlyMapping.Fills, f => f.Kind == "file");
        Assert.Equal("{cover}", fill.Value);
    }
}
