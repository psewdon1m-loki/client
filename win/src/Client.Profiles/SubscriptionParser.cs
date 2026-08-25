using System.Text;
using System.Security.Cryptography;
using Client.Core;

namespace Client.Profiles;

public sealed class SubscriptionParser
{
    private readonly VlessParser _vlessParser = new();

    public IReadOnlyList<ProxyProfile> ParseContent(
        string content,
        string sourceUrl,
        string sourceKind = ProfileSourceKinds.PasarGuard)
    {
        if (string.IsNullOrWhiteSpace(content))
        {
            return Array.Empty<ProxyProfile>();
        }

        var normalized = DecodeIfBase64(content.Trim());
        var profiles = new List<ProxyProfile>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var line in normalized.Split(new[] { "\r\n", "\n", "\r" }, StringSplitOptions.RemoveEmptyEntries))
        {
            var candidate = line.Trim();
            if (!candidate.StartsWith("vless://", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var parsed = _vlessParser.Parse(candidate, sourceUrl);
            if (!parsed.Success || parsed.Value is null)
            {
                continue;
            }

            var profile = parsed.Value with
            {
                Id = CreateStableId(parsed.Value, sourceUrl),
                SourceKind = sourceKind
            };
            var key = profile.Id;
            if (seen.Add(key))
            {
                profiles.Add(profile);
            }
        }

        return profiles;
    }

    public IReadOnlyList<ProxyProfile> ParseDirectContent(string content)
    {
        if (string.IsNullOrWhiteSpace(content))
        {
            return [];
        }

        var profiles = new List<ProxyProfile>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in content.Split(new[] { "\r\n", "\n", "\r" }, StringSplitOptions.RemoveEmptyEntries))
        {
            var candidate = line.Trim();
            if (!candidate.StartsWith("vless://", StringComparison.OrdinalIgnoreCase) || !seen.Add(candidate))
            {
                continue;
            }

            var parsed = _vlessParser.Parse(candidate);
            if (parsed.Success && parsed.Value is not null)
            {
                profiles.Add(parsed.Value with
                {
                    Id = CreateDirectStableId(candidate),
                    SourceKind = ProfileSourceKinds.Direct
                });
            }
        }

        return profiles;
    }

    private static string CreateStableId(ProxyProfile profile, string sourceUrl)
    {
        var identity = string.Join('\n',
            sourceUrl.Trim(),
            profile.Name,
            profile.Host.ToLowerInvariant(),
            profile.Port,
            profile.Network.ToLowerInvariant(),
            profile.Security.ToLowerInvariant(),
            profile.Sni?.ToLowerInvariant() ?? string.Empty,
            profile.Path ?? string.Empty,
            profile.ServiceName ?? string.Empty);
        var digest = SHA256.HashData(Encoding.UTF8.GetBytes(identity));
        return $"subscription-{Convert.ToHexString(digest[..16]).ToLowerInvariant()}";
    }

    private static string CreateDirectStableId(string vlessUrl)
    {
        var digest = SHA256.HashData(Encoding.UTF8.GetBytes(vlessUrl.Trim()));
        return $"direct-{Convert.ToHexString(digest[..16]).ToLowerInvariant()}";
    }

    private static string DecodeIfBase64(string content)
    {
        if (content.Contains("vless://", StringComparison.OrdinalIgnoreCase))
        {
            return content;
        }

        var compact = content.Replace("\r", string.Empty).Replace("\n", string.Empty).Trim();
        if (compact.Length == 0)
        {
            return content;
        }

        try
        {
            compact = compact.PadRight(compact.Length + ((4 - compact.Length % 4) % 4), '=');
            var bytes = Convert.FromBase64String(compact);
            var decoded = Encoding.UTF8.GetString(bytes);
            return decoded.Contains("vless://", StringComparison.OrdinalIgnoreCase) ? decoded : content;
        }
        catch (FormatException)
        {
            return content;
        }
    }
}
