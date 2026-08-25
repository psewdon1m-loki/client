using Client.Core;
using System.Net.Http.Json;
using System.Text.Json;

namespace Client.Profiles;

public sealed class SubscriptionClient(HttpClient httpClient)
{
    private readonly SubscriptionParser _parser = new();

    public static SubscriptionClient Create(bool allowInvalidTls = false)
    {
        if (!allowInvalidTls)
        {
            return new SubscriptionClient(new HttpClient());
        }

        var handler = new HttpClientHandler
        {
            ServerCertificateCustomValidationCallback = HttpClientHandler.DangerousAcceptAnyServerCertificateValidator
        };
        return new SubscriptionClient(new HttpClient(handler));
    }

    public async Task<OperationResult<IReadOnlyList<ProxyProfile>>> FetchAsync(
        string url,
        CancellationToken cancellationToken = default,
        string sourceKind = ProfileSourceKinds.PasarGuard)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            return OperationResult<IReadOnlyList<ProxyProfile>>.Fail("Некорректный subscription URL.");
        }

        using var response = await httpClient.GetAsync(uri, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            return OperationResult<IReadOnlyList<ProxyProfile>>.Fail($"Subscription вернул HTTP {(int)response.StatusCode}.");
        }

        var content = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        var profiles = _parser.ParseContent(content, url, sourceKind);
        return profiles.Count == 0
            ? OperationResult<IReadOnlyList<ProxyProfile>>.Fail("В subscription нет поддерживаемых VLESS профилей.")
            : OperationResult<IReadOnlyList<ProxyProfile>>.Ok(profiles);
    }

    public async Task<OperationResult<ManagedSubscriptionSnapshot>> FetchManagedAsync(
        string url,
        CancellationToken cancellationToken = default)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            return OperationResult<ManagedSubscriptionSnapshot>.Fail("Некорректная кастомная ссылка.");
        }

        var builder = new UriBuilder(uri);
        var queryParts = builder.Query.TrimStart('?')
            .Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Where(part => !part.StartsWith("format=", StringComparison.OrdinalIgnoreCase))
            .Append("format=json");
        builder.Query = string.Join('&', queryParts);

        using var response = await httpClient.GetAsync(builder.Uri, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            return OperationResult<ManagedSubscriptionSnapshot>.Fail(
                $"Панель вернула HTTP {(int)response.StatusCode}.");
        }

        ManagedSubscriptionPayload? payload;
        try
        {
            payload = await response.Content
                .ReadFromJsonAsync<ManagedSubscriptionPayload>(cancellationToken: cancellationToken)
                .ConfigureAwait(false);
        }
        catch (JsonException)
        {
            return OperationResult<ManagedSubscriptionSnapshot>.Fail("Ссылка не является кастомной ссылкой Loki.");
        }

        if (payload is null
            || !string.Equals(payload.Type, "loki-managed-subscription", StringComparison.Ordinal)
            || string.IsNullOrWhiteSpace(payload.ConnectionId)
            || payload.Configurations.Count == 0)
        {
            return OperationResult<ManagedSubscriptionSnapshot>.Fail("Ссылка не является готовой кастомной ссылкой Loki.");
        }

        var profiles = _parser
            .ParseContent(string.Join('\n', payload.Configurations), url, ProfileSourceKinds.Watcher)
            .Select(profile => profile with
            {
                SubscriptionConnectionId = payload.ConnectionId,
                SubscriptionCreatedAt = payload.CreatedAt,
                SubscriptionRenewalDate = payload.SubscriptionRenewalDate,
                TrackSubscription = payload.TrackSubscription
            })
            .ToArray();
        if (profiles.Length == 0)
        {
            return OperationResult<ManagedSubscriptionSnapshot>.Fail("В кастомной подписке нет поддерживаемых VLESS-подключений.");
        }

        return OperationResult<ManagedSubscriptionSnapshot>.Ok(new ManagedSubscriptionSnapshot(
            payload.ConnectionId,
            payload.CreatedAt,
            payload.SubscriptionRenewalDate,
            payload.TrackSubscription,
            profiles));
    }

    private sealed record ManagedSubscriptionPayload
    {
        public string Type { get; init; } = string.Empty;
        public int Version { get; init; }
        public string ConnectionId { get; init; } = string.Empty;
        public DateTimeOffset CreatedAt { get; init; }
        public DateOnly SubscriptionRenewalDate { get; init; }
        public bool TrackSubscription { get; init; }
        public IReadOnlyList<string> Configurations { get; init; } = [];
    }
}

public sealed record ManagedSubscriptionSnapshot(
    string ConnectionId,
    DateTimeOffset CreatedAt,
    DateOnly SubscriptionRenewalDate,
    bool TrackSubscription,
    IReadOnlyList<ProxyProfile> Profiles);
