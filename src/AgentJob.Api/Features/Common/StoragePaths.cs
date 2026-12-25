namespace AgentJob.Api.Features.Common;

public sealed class StoragePaths(string dataDirectory)
{
    public string DataDirectory { get; } = Path.GetFullPath(dataDirectory);
    public string CvDirectory => Path.Combine(DataDirectory, "cv");
    public string DefaultChromeProfileDirectory => Path.Combine(DataDirectory, "chrome-profile");

    public string EnsureDirectory(string path)
    {
        Directory.CreateDirectory(path);
        return path;
    }
}
