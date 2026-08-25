namespace Client.Core;

public static class ActiveProfileDisplayResolver
{
    public static string? Resolve(string? runningProfileId, string? configuredProfileId)
    {
        return string.IsNullOrWhiteSpace(runningProfileId)
            ? configuredProfileId
            : runningProfileId;
    }
}
