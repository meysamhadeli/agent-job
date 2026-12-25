using System.Text.Json.Serialization;

namespace AgentJob.Api.Features.Applications;

public sealed record FieldOption
{
    [JsonPropertyName("value")] public string Value { get; init; } = "";
    [JsonPropertyName("label")] public string Label { get; init; } = "";
    [JsonPropertyName("index")] public int Index { get; init; }
}

public sealed record FormField
{
    [JsonPropertyName("key")] public string Key { get; init; } = "";
    [JsonPropertyName("label")] public string Label { get; init; } = "";
    [JsonPropertyName("type")] public string Type { get; init; } = "text";
    [JsonPropertyName("name")] public string Name { get; init; } = "";
    [JsonPropertyName("autocomplete")] public string Autocomplete { get; init; } = "";
    [JsonPropertyName("required")] public bool Required { get; init; }
    [JsonPropertyName("value")] public string Value { get; init; } = "";
    [JsonPropertyName("checked")] public bool Checked { get; init; }
    [JsonPropertyName("invalid")] public bool Invalid { get; init; }
    [JsonPropertyName("error")] public string Error { get; init; } = "";
    [JsonPropertyName("options")] public List<FieldOption> Options { get; init; } = [];
    [JsonPropertyName("frame")] public int Frame { get; init; }
}

public sealed record PageControl
{
    [JsonPropertyName("key")] public string Key { get; init; } = "";
    [JsonPropertyName("text")] public string Text { get; init; } = "";
    [JsonPropertyName("kind")] public string Kind { get; init; } = "button";
    [JsonPropertyName("type")] public string ControlType { get; init; } = "";
    [JsonPropertyName("disabled")] public bool Disabled { get; init; }
    [JsonPropertyName("href")] public string Href { get; init; } = "";
    [JsonPropertyName("frame")] public int Frame { get; init; }
}

public sealed record PageSnapshot
{
    [JsonPropertyName("url")] public string Url { get; init; } = "";
    [JsonPropertyName("title")] public string Title { get; init; } = "";
    [JsonPropertyName("bodyText")] public string BodyText { get; init; } = "";
    [JsonPropertyName("hasPassword")] public bool HasPassword { get; init; }
    [JsonPropertyName("captchaSuspected")] public bool CaptchaSuspected { get; init; }
    [JsonPropertyName("autoCaptchaPending")] public bool AutoCaptchaPending { get; init; }
    [JsonPropertyName("autoCaptchaSolved")] public bool AutoCaptchaSolved { get; init; }
    [JsonPropertyName("loginSuspected")] public bool LoginSuspected { get; init; }
    [JsonPropertyName("successSuspected")] public bool SuccessSuspected { get; init; }
    [JsonPropertyName("alreadyApplied")] public bool AlreadyApplied { get; init; }
    [JsonPropertyName("fields")] public List<FormField> Fields { get; init; } = [];
    [JsonPropertyName("controls")] public List<PageControl> Controls { get; init; } = [];
}

public sealed record AutoCaptchaWait(bool Present, bool Solved, int WaitedMs, List<string>? Stages = null);

public sealed record FieldFill(
    string Key,
    string Kind,
    string Value,
    bool Check = false,
    int? OptionIndex = null,
    string Label = "",
    int Frame = 0);

public sealed record ApplicationFilledField(string Label, string Value, string Kind);

public sealed record QuestionRequest(
    string FieldKey,
    string Label,
    string FieldType,
    IReadOnlyList<FieldOption> Options);

public sealed record FormMapping(
    IReadOnlyList<FieldFill> Fills,
    IReadOnlyList<QuestionRequest> Questions,
    IReadOnlyList<string> Notes);

public sealed record ApplicationEvidence
{
    public string Url { get; init; } = "";
    public string PageTitle { get; init; } = "";
    public int FieldsFilled { get; init; }
    public List<ApplicationFilledField> FilledFields { get; init; } = [];
    public List<string> FilledLabels { get; init; } = [];
    public List<string> SkippedLabels { get; init; } = [];
    public List<string> Notes { get; init; } = [];
    public string? ConfirmationText { get; init; }
    public bool SubmitClicked { get; init; }
    public bool Confirmed { get; init; }
    public bool Unconfirmed { get; init; }
    public string Ats { get; init; } = "";
    public DateTimeOffset CapturedAt { get; init; }
}
