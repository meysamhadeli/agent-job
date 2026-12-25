namespace AgentJob.Api.Features.Applications;

/// <summary>
/// Recognizes applicant tracking systems from their public URLs using the ATS skill library
/// (<c>App_Data/ats-playbooks/*.md</c>). There is no hardcoded vendor table here: skills written
/// by the AI agent become detectable vendors automatically.
/// </summary>
public static class AtsDetector
{
    /// <summary>Returns a known ATS identifier, or empty when the URL is not recognized.</summary>
    public static string Detect(string? url) => AtsSkills.Current.Resolve(url)?.Name ?? "";

    public static string DetectForListing(string? directUrl, string? jobUrl)
    {
        var direct = Detect(directUrl);
        return direct.Length > 0 ? direct : Detect(jobUrl);
    }

    public static string Label(string vendor) => AtsSkills.Current.FindByVendor(vendor)?.Label ?? vendor;
}
