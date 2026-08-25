using System.Security.Cryptography;
using System.Text;

namespace Client.Core;

public static class ConnectionEndpointIdentity
{
    public static string Compute(ProxyProfile profile)
    {
        var material = string.Join('\n', new[]
        {
            profile.Protocol,
            profile.Host,
            profile.Port.ToString(System.Globalization.CultureInfo.InvariantCulture),
            profile.Encryption,
            profile.Security,
            profile.Network,
            profile.Flow ?? string.Empty,
            profile.Sni ?? string.Empty,
            profile.Fingerprint ?? string.Empty,
            profile.PublicKey ?? string.Empty,
            profile.ShortId ?? string.Empty,
            profile.Path ?? string.Empty,
            profile.ServiceName ?? string.Empty,
            profile.HeaderType ?? string.Empty,
            profile.HostHeader ?? string.Empty
        });
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(material))).ToLowerInvariant();
    }
}

public static class ConnectionCandidateSelector
{
    public static ConnectionHealthSnapshot? SelectBestFresh(
        IReadOnlyList<ProxyProfile> profiles,
        IReadOnlyList<ConnectionHealthSnapshot> snapshots,
        DateTimeOffset freshnessThreshold,
        string? exceptProfileId = null)
    {
        var profilesById = profiles.ToDictionary(
            profile => profile.Id,
            StringComparer.OrdinalIgnoreCase);
        var excludedEndpoint = exceptProfileId is not null
            && profilesById.TryGetValue(exceptProfileId, out var excludedProfile)
                ? ConnectionEndpointIdentity.Compute(excludedProfile)
                : null;

        return snapshots
            .Where(snapshot => profilesById.TryGetValue(snapshot.ProfileId, out var profile)
                && snapshot.ConfigRevision == ConnectionProfileRevision.Compute(profile))
            .Select(snapshot => new
            {
                Snapshot = snapshot,
                Endpoint = ConnectionEndpointIdentity.Compute(profilesById[snapshot.ProfileId])
            })
            .GroupBy(item => item.Endpoint, StringComparer.OrdinalIgnoreCase)
            .Select(group => group
                .OrderByDescending(item => item.Snapshot.CheckedAt)
                .ThenByDescending(item => item.Snapshot.Relevance)
                .First())
            .Where(item => excludedEndpoint is null
                || !item.Endpoint.Equals(excludedEndpoint, StringComparison.OrdinalIgnoreCase))
            .Where(item => item.Snapshot.Status == ConnectionHealthStatuses.Pass
                && item.Snapshot.CheckedAt >= freshnessThreshold)
            .OrderByDescending(item => item.Snapshot.Relevance)
            .ThenByDescending(item => item.Snapshot.CheckedAt)
            .Select(item => item.Snapshot)
            .FirstOrDefault();
    }
}

public sealed class ActiveRecoveryGate
{
    private readonly object _sync = new();
    private string? _activeProfileId;
    private bool _recoveryInProgress;

    public bool IsRecoveryInProgress
    {
        get
        {
            lock (_sync)
            {
                return _recoveryInProgress;
            }
        }
    }

    public void SetActive(string? profileId)
    {
        lock (_sync)
        {
            _activeProfileId = profileId;
            _recoveryInProgress = false;
        }
    }

    public bool TryBegin(string profileId)
    {
        lock (_sync)
        {
            if (_recoveryInProgress
                || !string.Equals(_activeProfileId, profileId, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            _recoveryInProgress = true;
            return true;
        }
    }

    public void Complete(string profileId)
    {
        lock (_sync)
        {
            if (string.Equals(_activeProfileId, profileId, StringComparison.OrdinalIgnoreCase))
            {
                _recoveryInProgress = false;
            }
        }
    }
}
