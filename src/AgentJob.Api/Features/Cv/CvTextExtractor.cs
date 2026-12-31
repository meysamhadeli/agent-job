using System.Text;
using System.Text.RegularExpressions;
using UglyToad.PdfPig;

namespace AgentJob.Api.Features.Cv;

public sealed class CvFormatException(string message) : Exception(message);

/// <summary>Reads a CV from PDF, TXT or Markdown and suggests skills it mentions.</summary>
public static partial class CvTextExtractor
{
    public const long MaxBytes = 5 * 1024 * 1024;
    private const int MaxChars = 200_000;

    private static readonly (string Skill, string Pattern)[] KnownSkills =
    [
        ("C#", @"(?<![A-Za-z0-9])c\s*#"),
        (".NET", @"\.net(?![A-Za-z0-9])"),
        ("ASP.NET Core", @"asp\.?net\s*core"),
        ("Entity Framework Core", @"entity\s*framework(?:\s*core)?"),
        ("REST APIs", @"rest(?:ful)?\s*apis?"),
        ("Microservices", @"micro\s*services?"),
        ("SQL", @"(?<![A-Za-z0-9])sql(?![A-Za-z0-9])"),
        ("SQL Server", @"sql\s*server"),
        ("PostgreSQL", @"postgres(?:ql)?"),
        ("Azure", @"(?<![A-Za-z0-9])azure(?![A-Za-z0-9])"),
        ("Azure DevOps", @"azure\s*devops"),
        ("AWS", @"(?<![A-Za-z0-9])aws(?![A-Za-z0-9])"),
        ("Docker", @"docker"),
        ("Kubernetes", @"kubernetes|(?<![A-Za-z0-9])k8s(?![A-Za-z0-9])"),
        ("React", @"(?<![A-Za-z0-9])react(?:\.js|js)?(?![A-Za-z0-9])"),
        ("Angular", @"angular"),
        ("TypeScript", @"type\s*script"),
        ("JavaScript", @"java\s*script"),
        ("Blazor", @"blazor"),
        ("WPF", @"(?<![A-Za-z0-9])wpf(?![A-Za-z0-9])"),
        ("WinForms", @"win\s*forms"),
        ("Python", @"python"),
        ("CI/CD", @"ci\s*/\s*cd|continuous\s+(?:integration|delivery)"),
        ("Unit Testing", @"unit\s*test(?:ing|s)"),
        ("Git", @"(?<![A-Za-z0-9])git(?![A-Za-z0-9])"),
        ("Linux", @"linux"),
        ("Redis", @"redis"),
        ("RabbitMQ", @"rabbit\s*mq"),
        ("Kafka", @"kafka"),
        ("GraphQL", @"graph\s*ql"),
        ("Machine Learning", @"machine\s*learning"),
        ("LLM", @"(?<![A-Za-z0-9])llms?(?![A-Za-z0-9])"),
        // Beyond the C# stack: the scorer uses this list to spot skills a posting asks for that
        // the candidate does not list, so "Java" or "SAP" must be recognised as asks.
        ("Java", @"(?<![A-Za-z0-9])java(?!\s*script)(?![A-Za-z0-9])"),
        ("C++", @"c\+\+"),
        ("PHP", @"(?<![A-Za-z0-9])php(?![A-Za-z0-9])"),
        ("Ruby", @"(?<![A-Za-z0-9])ruby(?![A-Za-z0-9])"),
        ("Go", @"(?<![A-Za-z0-9])golang(?![A-Za-z0-9])"),
        ("Rust", @"(?<![A-Za-z0-9])rust(?![A-Za-z0-9])"),
        ("Swift", @"(?<![A-Za-z0-9])swift(?![A-Za-z0-9])"),
        ("Kotlin", @"kotlin"),
        ("Scala", @"(?<![A-Za-z0-9])scala(?![A-Za-z0-9])"),
        ("Spring Boot", @"spring\s*boot"),
        ("Node.js", @"node\.?js"),
        ("Vue.js", @"vue(?:\.?js)?(?![A-Za-z0-9])"),
        ("Next.js", @"next\.?js"),
        ("MongoDB", @"mongo\s*db"),
        ("MySQL", @"my\s*sql"),
        ("Oracle", @"(?<![A-Za-z0-9])oracle(?![A-Za-z0-9])"),
        ("Terraform", @"terraform"),
        ("Ansible", @"ansible"),
        ("Jenkins", @"jenkins"),
        ("Jira", @"(?<![A-Za-z0-9])jira(?![A-Za-z0-9])"),
        ("SAP", @"(?<![A-Za-z0-9])sap(?![A-Za-z0-9])"),
        ("Salesforce", @"salesforce"),
        ("Power BI", @"power\s*bi"),
        ("gRPC", @"grpc"),
        ("SignalR", @"signal\s*r(?![A-Za-z0-9])"),
        ("Elasticsearch", @"elastic\s*search"),
        ("COBOL", @"cobol"),
        ("Delphi", @"delphi"),
        ("Visual Basic", @"visual\s*basic|vb\.?net"),
        ("Razor", @"(?<![A-Za-z0-9])razor(?![A-Za-z0-9])"),
        ("PowerShell", @"power\s*shell"),
        ("Selenium", @"selenium"),
        ("Playwright", @"playwright"),
        ("Azure Functions", @"azure\s*functions"),
        ("Azure Kubernetes Service", @"azure\s*kubernetes\s*service|(?<![A-Za-z0-9])aks(?![A-Za-z0-9])"),
    ];

    public static string Extract(Stream stream, string fileName)
    {
        var extension = Path.GetExtension(fileName).ToLowerInvariant();
        switch (extension)
        {
            case ".pdf":
                return ExtractPdf(stream);
            case ".txt":
            case ".md":
            case ".markdown":
                using (var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true))
                    return Clamp(reader.ReadToEnd());
            default:
                throw new CvFormatException("Upload a PDF, TXT or Markdown CV.");
        }
    }

    private static string ExtractPdf(Stream stream)
    {
        try
        {
            using var document = PdfDocument.Open(stream);
            var builder = new StringBuilder();
            foreach (var page in document.GetPages())
            {
                builder.AppendLine(page.Text);
                if (builder.Length >= MaxChars) break;
            }
            var text = Clamp(builder.ToString());
            if (string.IsNullOrWhiteSpace(text)) throw new CvFormatException("The PDF did not contain readable text.");
            return text;
        }
        catch (CvFormatException)
        {
            throw;
        }
        catch (Exception)
        {
            throw new CvFormatException("Could not read this PDF. Upload a text PDF, TXT or Markdown CV.");
        }
    }

    private static string Clamp(string text)
    {
        var trimmed = text.Replace("\r\n", "\n").Trim();
        return trimmed.Length <= MaxChars ? trimmed : trimmed[..MaxChars];
    }

    public static List<string> SuggestSkills(string cvText)
    {
        if (string.IsNullOrWhiteSpace(cvText)) return [];
        var found = new List<string>();
        foreach (var (skill, pattern) in KnownSkills)
            if (Regex.IsMatch(cvText, pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(200)))
                found.Add(skill);
        return found;
    }
}
