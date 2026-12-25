namespace AgentJob.Api.Features.Assistant;

/// <summary>Lightweight AI assessment stored as JSON on a listing.</summary>
public sealed record ListingAiEvaluation(
    string Verdict,
    int Score,
    string Summary,
    List<string> RedFlags,
    List<string> Gaps,
    List<string> Questions,
    string Recommendation);
