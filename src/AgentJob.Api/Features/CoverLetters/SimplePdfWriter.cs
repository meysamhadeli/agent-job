using System.Globalization;
using System.Text;

namespace AgentJob.Api.Features.CoverLetters;

/// <summary>Minimal PDF 1.4 text writer: one Helvetica font, wrapped lines and multiple pages.</summary>
public static class SimplePdfWriter
{
    private const double PageWidth = 612;
    private const double PageHeight = 792;
    private const double MarginX = 58;
    private const double MarginTop = 738;
    private const double MarginBottom = 62;
    private const double LineHeight = 15;
    private const double FontSize = 11;
    private const int MaxCharsPerLine = 88;

    public static byte[] Render(string text)
    {
        var pages = Paginate(string.IsNullOrWhiteSpace(text) ? "" : text.Replace("\r\n", "\n").Replace('\r', '\n'));
        if (pages.Count == 0) pages.Add([""]);

        var objects = new List<byte[]>();
        objects.Add(Ascii("<< /Type /Catalog /Pages 2 0 R >>"));
        var pageObjectNumbers = Enumerable.Range(0, pages.Count).Select(index => 5 + index * 2).ToList();
        var kids = string.Join(' ', pageObjectNumbers.Select(number => $"{number} 0 R"));
        objects.Add(Ascii($"<< /Type /Pages /Kids [{kids}] /Count {pages.Count} >>"));
        objects.Add(Ascii("<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding >>"));

        foreach (var lines in pages)
        {
            var stream = BuildPageContent(lines);
            var contentBytes = Encoding.Latin1.GetBytes(stream);
            objects.Add(Ascii($"<< /Length {contentBytes.Length} >>\nstream\n").Concat(contentBytes).Concat(Ascii("\nendstream")).ToArray());
            objects.Add(Ascii(
                $"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 {PageWidth.ToString(CultureInfo.InvariantCulture)} {PageHeight.ToString(CultureInfo.InvariantCulture)}] " +
                "/Resources << /Font << /F1 3 0 R >> >> /Contents 4 0 R >>"));
        }

        // Page objects point at their own content object; fix the placeholder above by rebuilding page objects.
        for (var index = 0; index < pages.Count; index++)
        {
            var pageObjectIndex = 3 + index * 2 + 1;
            var contentObjectNumber = 4 + index * 2;
            objects[pageObjectIndex] = Ascii(
                $"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 {PageWidth.ToString(CultureInfo.InvariantCulture)} {PageHeight.ToString(CultureInfo.InvariantCulture)}] " +
                $"/Resources << /Font << /F1 3 0 R >> >> /Contents {contentObjectNumber} 0 R >>");
        }

        using var output = new MemoryStream();
        Write(output, "%PDF-1.4\n%\u00e2\u00e3\u00cf\u00d3\n");
        var offsets = new List<long>();
        for (var index = 0; index < objects.Count; index++)
        {
            offsets.Add(output.Position);
            Write(output, $"{index + 1} 0 obj\n");
            output.Write(objects[index]);
            Write(output, "\nendobj\n");
        }
        var xrefOffset = output.Position;
        Write(output, $"xref\n0 {objects.Count + 1}\n");
        Write(output, "0000000000 65535 f \n");
        foreach (var offset in offsets)
            Write(output, $"{offset.ToString("D10", CultureInfo.InvariantCulture)} 00000 n \n");
        Write(output, $"trailer\n<< /Size {objects.Count + 1} /Root 1 0 R >>\nstartxref\n{xrefOffset}\n%%EOF\n");
        return output.ToArray();
    }

    private static List<List<string>> Paginate(string text)
    {
        var pages = new List<List<string>>();
        var current = new List<string>();
        var lines = new List<string>();
        foreach (var raw in text.Split('\n'))
        {
            if (raw.Length == 0)
            {
                lines.Add("");
                continue;
            }
            var remaining = raw;
            while (remaining.Length > MaxCharsPerLine)
            {
                var cut = remaining.LastIndexOf(' ', Math.Min(MaxCharsPerLine, remaining.Length - 1));
                if (cut <= 0) cut = MaxCharsPerLine;
                lines.Add(remaining[..cut]);
                remaining = remaining[(cut + (remaining[cut] == ' ' ? 1 : 0))..];
            }
            lines.Add(remaining);
        }

        var maxLines = (int)Math.Floor((MarginTop - MarginBottom) / LineHeight) + 1;
        foreach (var line in lines)
        {
            if (current.Count >= maxLines)
            {
                pages.Add(current);
                current = [];
            }
            current.Add(line);
        }
        if (current.Count > 0) pages.Add(current);
        return pages;
    }

    private static string BuildPageContent(List<string> lines)
    {
        var builder = new StringBuilder();
        builder.Append("BT\n");
        builder.Append(CultureInfo.InvariantCulture, $"/F1 {FontSize} Tf\n");
        var y = MarginTop;
        builder.Append(CultureInfo.InvariantCulture, $"{MarginX} {y} Td\n");
        for (var index = 0; index < lines.Count; index++)
        {
            if (index > 0)
            {
                y -= LineHeight;
                builder.Append(CultureInfo.InvariantCulture, $"0 {-LineHeight} Td\n");
            }
            builder.Append('(').Append(Escape(lines[index])).Append(") Tj\n");
        }
        builder.Append("ET");
        return builder.ToString();
    }

    private static string Escape(string line)
    {
        var builder = new StringBuilder(line.Length);
        foreach (var ch in line)
        {
            var mapped = ch <= 0xFF ? ch : '?';
            if (mapped is '\\' or '(' or ')') builder.Append('\\').Append(mapped);
            else if (mapped < 0x20) builder.Append(' ');
            else builder.Append(mapped);
        }
        return builder.ToString();
    }

    private static byte[] Ascii(string value) => Encoding.ASCII.GetBytes(value);

    private static void Write(Stream stream, string value) => stream.Write(Encoding.ASCII.GetBytes(value));
}
