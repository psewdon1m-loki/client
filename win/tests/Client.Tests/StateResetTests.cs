using Client.Core;
using Client.Storage;
using Client.Telemetry;

namespace Client.Tests;

public sealed class StateResetTests
{
    [Fact]
    public async Task ProductionReset_RemovesLegacyIdentityAndStateExactlyOnce()
    {
        var temporaryRoot = Path.Combine(Path.GetTempPath(), "loki-state-reset-" + Guid.NewGuid().ToString("N"));
        var dataDirectory = Path.Combine(temporaryRoot, "LokiClient");
        var paths = CreatePaths(dataDirectory);
        try
        {
            Directory.CreateDirectory(paths.DataDirectory);
            Directory.CreateDirectory(paths.LogsDirectory);
            Directory.CreateDirectory(paths.RuntimeDirectory);
            Directory.CreateDirectory(paths.AssetsDirectory);
            Directory.CreateDirectory(paths.RuleSetsDirectory);

            var database = new ClientDatabase(paths.DatabasePath);
            database.Initialize();
            await new SettingsRepository(database).SaveAsync(new AppSettings
            {
                ActiveProfileId = "legacy-profile",
                AutoConnect = true,
                ManagedConnectionRequested = true,
                ManagedSubscriptionUrl = "https://watcher.example/sub/legacy-test-token"
            });
            var previousIdentity = await TelemetryIdentity.LoadOrCreateAsync(
                Path.Combine(paths.DataDirectory, "telemetry"));
            File.WriteAllText(Path.Combine(paths.DataDirectory, "onboarding.done"), "legacy");
            File.WriteAllText(Path.Combine(paths.DataDirectory, "loki.env"), "LOKI_WATCHER_ENDPOINT=https://legacy.example");
            File.WriteAllText(paths.LastKnownGoodConfigPath, "{\"outbounds\":[]}");
            File.WriteAllText(Path.Combine(paths.RuleSetsDirectory, "legacy.zip"), "legacy");

            Assert.True(ClientStateReset.ApplyIfNeeded(paths));
            Assert.False(File.Exists(paths.DatabasePath));
            Assert.False(File.Exists(Path.Combine(paths.DataDirectory, "onboarding.done")));
            Assert.False(File.Exists(Path.Combine(paths.DataDirectory, "loki.env")));
            Assert.False(Directory.Exists(Path.Combine(paths.DataDirectory, "telemetry")));
            Assert.True(File.Exists(Path.Combine(
                paths.DataDirectory,
                "migrations",
                ClientStateReset.ResetId + ".done.json")));

            var replacementIdentity = await TelemetryIdentity.LoadOrCreateAsync(
                Path.Combine(paths.DataDirectory, "telemetry"));
            Assert.NotEqual(previousIdentity.ClientId, replacementIdentity.ClientId);
            Assert.NotEqual(previousIdentity.ClientSecret, replacementIdentity.ClientSecret);
            Assert.False(replacementIdentity.EnrollmentConfirmed);

            var preservedAfterReset = Path.Combine(paths.DataDirectory, "new-state.txt");
            File.WriteAllText(preservedAfterReset, "created after reset");
            Assert.False(ClientStateReset.ApplyIfNeeded(paths));
            Assert.Equal("created after reset", File.ReadAllText(preservedAfterReset));
        }
        finally
        {
            if (Directory.Exists(temporaryRoot))
            {
                Directory.Delete(temporaryRoot, recursive: true);
            }
        }
    }

    [Fact]
    public void ProductionReset_ReplacesAnInvalidPartialMarker()
    {
        var temporaryRoot = Path.Combine(Path.GetTempPath(), "loki-reset-marker-" + Guid.NewGuid().ToString("N"));
        var dataDirectory = Path.Combine(temporaryRoot, "LokiClient");
        var paths = CreatePaths(dataDirectory);
        var migrations = Path.Combine(dataDirectory, "migrations");
        Directory.CreateDirectory(migrations);
        var marker = Path.Combine(migrations, ClientStateReset.ResetId + ".done.json");
        File.WriteAllText(marker, "{");
        File.WriteAllText(Path.Combine(dataDirectory, "legacy.db"), "legacy");

        try
        {
            Assert.True(ClientStateReset.ApplyIfNeeded(paths));
            Assert.False(File.Exists(Path.Combine(dataDirectory, "legacy.db")));
            using var document = System.Text.Json.JsonDocument.Parse(File.ReadAllBytes(marker));
            Assert.Equal(ClientStateReset.ResetId, document.RootElement.GetProperty("resetId").GetString());
        }
        finally
        {
            Directory.Delete(temporaryRoot, recursive: true);
        }
    }

    private static AppPaths CreatePaths(string root)
    {
        return new AppPaths
        {
            DataDirectory = root,
            DatabasePath = Path.Combine(root, "client.sqlite"),
            LogsDirectory = Path.Combine(root, "logs"),
            RuntimeDirectory = Path.Combine(root, "runtime"),
            AssetsDirectory = Path.Combine(root, "assets"),
            GeoDirectory = Path.Combine(root, "assets", "geo"),
            OverridesDirectory = Path.Combine(root, "assets", "overrides"),
            RuleSetsDirectory = Path.Combine(root, "assets", "rule-sets"),
            LastKnownGoodConfigPath = Path.Combine(root, "runtime", "last-known-good.json")
        };
    }
}
