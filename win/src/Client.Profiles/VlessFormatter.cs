using Client.Core;

namespace Client.Profiles;

public static class VlessFormatter
{
    public static string Format(ProxyProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        if (!profile.IsVless || string.IsNullOrWhiteSpace(profile.UserId) || string.IsNullOrWhiteSpace(profile.Host) || profile.Port is < 1 or > 65535)
        {
            throw new ArgumentException("Profile is not a complete VLESS connection.", nameof(profile));
        }

        var query = new List<KeyValuePair<string, string>>
        {
            new("encryption", profile.Encryption),
            new("security", profile.Security),
            new("type", profile.Network)
        };
        Add(query, "flow", profile.Flow);
        Add(query, "sni", profile.Sni);
        Add(query, "fp", profile.Fingerprint);
        Add(query, "pbk", profile.PublicKey);
        Add(query, "sid", profile.ShortId);
        Add(query, "path", profile.Path);
        Add(query, "serviceName", profile.ServiceName);
        Add(query, "headerType", profile.HeaderType);
        Add(query, "host", profile.HostHeader);
        var host = profile.Host.Contains(':', StringComparison.Ordinal) && !profile.Host.StartsWith("[", StringComparison.Ordinal)
            ? $"[{profile.Host}]"
            : profile.Host;
        var encodedQuery = string.Join("&", query.Select(item => $"{Uri.EscapeDataString(item.Key)}={Uri.EscapeDataString(item.Value)}"));
        return $"vless://{Uri.EscapeDataString(profile.UserId)}@{host}:{profile.Port}?{encodedQuery}#{Uri.EscapeDataString(profile.Name)}";
    }

    private static void Add(ICollection<KeyValuePair<string, string>> values, string key, string? value)
    {
        if (!string.IsNullOrWhiteSpace(value))
        {
            values.Add(new KeyValuePair<string, string>(key, value));
        }
    }
}
