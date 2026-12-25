using System.Text.Json;

namespace AgentJob.Api.Features.Applications;

/// <summary>
/// User-editable matching dictionaries for form fields and option labels. Values are stored
/// as JSON in the app settings so new label synonyms can be added without changing code.
/// </summary>
public sealed class FormAutofillDictionary
{
    public static readonly FormAutofillDictionary Empty = new(
        new Dictionary<string, List<string>>(),
        new Dictionary<string, List<string>>());

    public FormAutofillDictionary(
        IReadOnlyDictionary<string, List<string>> fieldPatterns,
        IReadOnlyDictionary<string, List<string>> optionSynonyms)
    {
        FieldPatterns = fieldPatterns;
        OptionSynonyms = optionSynonyms;
    }

    /// <summary>Extra label phrases per field concept, for example <c>{"firstName": ["rufname"]}</c>.</summary>
    public IReadOnlyDictionary<string, List<string>> FieldPatterns { get; }

    /// <summary>Option text synonyms per canonical value, for example <c>{"yes": ["ja", "oui"]}</c>.</summary>
    public IReadOnlyDictionary<string, List<string>> OptionSynonyms { get; }

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true,
    };

    public static FormAutofillDictionary FromJson(string? fieldPatternsJson, string? optionSynonymsJson)
    {
        var fieldPatterns = ParseMap(fieldPatternsJson);
        var optionSynonyms = ParseMap(optionSynonymsJson);
        if (fieldPatterns.Count == 0 && optionSynonyms.Count == 0) return Empty;
        return new FormAutofillDictionary(fieldPatterns, optionSynonyms);
    }

    public IReadOnlyList<string> PhrasesFor(string concept) =>
        FieldPatterns.TryGetValue(concept, out var phrases) ? phrases : [];

    public IReadOnlyList<string> SynonymsFor(string value) =>
        OptionSynonyms.TryGetValue(value, out var synonyms) ? synonyms : [];

    private static Dictionary<string, List<string>> ParseMap(string? json)
    {
        var result = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        var text = (json ?? "").Trim();
        if (text.Length == 0) return result;
        try
        {
            using var document = JsonDocument.Parse(text);
            if (document.RootElement.ValueKind != JsonValueKind.Object) return result;
            foreach (var property in document.RootElement.EnumerateObject())
            {
                var key = property.Name.Trim();
                if (key.Length == 0) continue;
                var values = new List<string>();
                if (property.Value.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in property.Value.EnumerateArray())
                    {
                        var textValue = item.ValueKind == JsonValueKind.String ? item.GetString() : item.ToString();
                        if (!string.IsNullOrWhiteSpace(textValue)) values.Add(textValue.Trim());
                    }
                }
                else if (property.Value.ValueKind == JsonValueKind.String)
                {
                    var single = property.Value.GetString();
                    if (!string.IsNullOrWhiteSpace(single)) values.Add(single.Trim());
                }
                if (values.Count > 0) result[key] = values;
            }
        }
        catch (JsonException)
        {
            // Invalid dictionary JSON is ignored; built-in matching keeps working.
            return new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        }
        return result;
    }
}
