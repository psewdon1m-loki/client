# Cake Proxy VPN Windows client

Windows desktop client for Cake Proxy VPN. The client manages local proxy
state, Xray runtime assets, routing rule sets, telemetry commands, and
manifest based updates.

## Directory scope

This directory contains the Windows client within the cross-platform `client`
repository. Shared product and legal documentation lives in `../.docs`. The
watcher/server side is a separate repository and is not required for the client
to start, connect, or route traffic. Watcher integration is optional and
non-blocking.

## Runtime data

Application binaries are installed per user into:

```text
%LOCALAPPDATA%\Programs\Cake Proxy VPN
```

User state is stored separately in:

```text
%LOCALAPPDATA%\LokiClient
```

Ordinary installer updates replace application files without deleting user
profiles, connections, routing rule overrides, telemetry identity, or local
settings.

Version `0.1.68` is the deliberate one-time exception. Before any client
service opens the data directory, `production-state-reset-v1` removes legacy
state and leaves a durable marker under `LokiClient\migrations`. The welcome
guide is shown again, a new Watcher identity is enrolled, and the
`Инициализация` action obtains a new Watcher-managed connection. Subsequent
starts and later updates preserve the newly created state.

## Build

Use the bundled local .NET SDK when available:

```powershell
.\.dotnet\dotnet.exe test Client.sln --no-restore
.\scripts\publish.ps1
.\scripts\package-inno.ps1
```

The installer is written to:

```text
artifacts\installer\LokiClientSetup-<version>-win-x64.exe
```

For the full production release flow, including version bump, GitHub Release
assets, manifest verification, and rollback notes, see
[../.docs/release-guide.md](../.docs/release-guide.md).

## Production configuration

For production builds, create this local file before publishing:

```text
src\Client.App.Win\loki.env
```

Example:

```env
LOKI_WATCHER_ENDPOINT=https://cakeproject.shmoza.net
LOKI_WATCHER_SNI=cakeproject.shmoza.net
LOKI_TELEMETRY_ENDPOINT=https://cakeproject.shmoza.net
LOKI_TELEMETRY_SNI=cakeproject.shmoza.net
LOKI_UPDATE_REPOSITORY=psewdon1m-loki/client
LOKI_UPDATE_MANIFEST_URL=https://github.com/psewdon1m-loki/client/releases/latest/download/manifest.json
LOKI_UPDATE_FALLBACK_MANIFEST_URL=https://cakeproject.shmoza.net/manifest.json
LOKI_UPDATE_CHANNEL=stable
LOKI_UPDATE_CHECK_INTERVAL_MINUTES=360
LOKI_UPDATE_PUBLIC_KEY_PEM=<matching RSA public key in PEM form>
LOKI_UPDATE_REQUIRE_MANIFEST_SIGNATURE=true
```

`loki.env` is intentionally ignored by git, but the app project includes it in
publish output when the file exists.

`LOKI_WATCHER_ENDPOINT` is the machine-interface origin used by the welcome
initialization button, signed enrollment and managed-connection creation. The
legacy telemetry variables remain supported as fallbacks.

## Managed connection refresh

The welcome initialization action continues to the guide immediately and starts
the signed Watcher request in the background. Watcher returns one stable
`/sub/{token}` URL, which the client stores and reads through the Loki JSON
machine contract. The add-connection screen separately supports multiple direct
VLESS URIs, a PasarGuard subscription URL and this managed Loki URL. Only managed
Loki URLs participate in automatic or Settings-triggered refreshes.
The interval returned from Watcher Register as
`clients.heartbeat_interval_seconds` drives subsequent checks. Settings exposes
an automatic refresh toggle and a manual check. A failed fetch never replaces
the local SQLite snapshot, so the last working profiles remain available. When
subscription tracking is enabled in Watcher, the same periodic contact checks
the monthly renewal day and shows one in-client reminder per connection/month.

## Connection analytics

Failed scheduled or emergency connection-health checks are stored as bounded
`fail_analytics` JSON files under the local analytics outbox. On the next
Register-driven Watcher contact the client sends a signed analytics batch and
deletes only report IDs acknowledged by Watcher. Heartbeat remains a separate
telemetry event used for the live/offline status on the Watcher client card.

Settings also exposes `Расширенная аналитика включена/выключена`. When enabled,
the application runs the normal (not extended) Traffic Lab pipeline once per
day at 05:00 local time even while the proxy is disconnected, provided the
client process is running. Traffic Lab receives VLESS profiles in memory and
returns clean JSON; no result ZIP is produced for this flow. Disabling the
setting stops future scheduled runs, while already queued reports remain until
the server acknowledges them.

## Update flow

`LOKI_UPDATE_MANIFEST_URL` is only a bootstrap value. On enrollment and every
heartbeat, Watcher sends an update policy built from `github.repository` and
`watcher.public_sni` in Register. The client atomically caches that policy under
`%LOCALAPPDATA%\LokiClient\updates\watcher-policy.json`, downloads the primary
manifest directly from the registered GitHub repository, and uses Watcher's
`/manifest.json` as fallback. Local files and process environment variables are
bootstrap values only; a valid cached Register policy has priority over them.

Production Watcher configuration must publish
`updates.manifest_public_key_pem`. That policy makes the detached signature
mandatory even if the local bootstrap file initially says `false`.

The manifest tells the client which app installer, routing rule sets, and
watcher endpoint should be used.

Minimum release assets:

```text
manifest.json
manifest.json.sig
SHA256SUMS
LokiClientSetup-<version>-win-x64.exe
```

Optional remote routing assets:

```text
russia-smart.zip
global.zip
whitelist.zip
blacklist.zip
```

The installer already contains the default app assets, Xray binary, geo files,
and built-in routing rule sets. End users only need to download the installer.
Remote rule-set zip files are needed only when routing rules must be updated
independently from the application.

## Release manifest

Manifest files must be UTF-8 without BOM. The updater tolerates UTF-8 BOM, but
release artifacts should still be published without it.

Example:

```json
{
  "schemaVersion": 2,
  "productRole": "vpn-enus-windows-client",
  "runtime": "win-x64",
  "apiCompatibility": "watcher-v1",
  "channel": "stable",
  "repository": "psewdon1m-loki/client",
  "version": "<version>",
  "minimumVersion": "0.1.68",
  "publishedAt": "2026-05-11T00:00:00Z",
  "installer": {
    "url": "https://github.com/psewdon1m-loki/client/releases/download/v<version>/LokiClientSetup-<version>-win-x64.exe",
    "sha256": "<installer-sha256>",
    "bytes": 123456,
    "mandatory": false
  },
  "ruleSets": [],
  "watcher": null
}
```

`scripts/prepare-release.ps1 -ManifestSigningPrivateKeyPath <pem>` emits a
base64 RSA/SHA-256 `manifest.json.sig`. Put the matching public key into Watcher
Register as `updates.manifest_public_key_pem`; clients then require and verify
the detached signature. Without that Register value, HTTPS, repository pinning
and per-asset SHA-256 remain enforced but signature enforcement is disabled.

The updater also stages bounded snapshots of the current installed binaries
and client state under `%LOCALAPPDATA%\LokiClientUpdateHost`. A detached
supervisor launches the verified installer and waits for a version-bound health
marker from the new process. If startup does not succeed within 90 seconds, it
restores both snapshots and starts the previous version. On success the old
state snapshot is removed on a best-effort basis.

## CI and release automation

`.github/workflows/ci.yml` restores the locked NuGet graph, checks the
repository for committed secrets and the retired repository name, builds with
warnings as errors, runs tests, audits vulnerable packages, publishes a
self-contained candidate and runs CodeQL. TrafficLab source is checked out at
the pinned revision declared by the workflow; the client does not depend on an
uncommitted sibling checkout.

`.github/workflows/release.yml` runs only for exact `vX.Y.Z` tags. It validates
the tag against both project and installer versions, rebuilds and tests that
tag, creates and verifies the detached manifest signature, and uploads the exact
artifacts that were checked. `CLIENT_AUTHENTICODE_MODE=signed` additionally
requires the production PFX secrets and Authenticode-signs the app and
installer; explicit temporary `unsigned` mode instead requires both executables
to verify as `NotSigned`. Before upload the workflow scans both publish and
release trees, including zip members, for private keys, concrete subscription
bearers and high-risk local state files. It also requires the repository
variable `CLIENT_WATCHER_ENDPOINT`, derives the public manifest key from the
release private key, and materializes a fail-closed production `loki.env` before
compilation.

## Accepted temporary security exceptions

The current product decision intentionally remains unchanged in two areas:

- subscription TLS validation can be disabled and defaults to accepting an
  invalid certificate;
- the client secret, VLESS/subscription values, settings and last-known-good
  Xray configuration are stored in the current per-user files/SQLite database
  without device-bound encryption.

The real local smoke subscription remains in ignored `scripts/smoke.ps1` for
operator testing. CI scans tracked and non-ignored files so that value cannot
become a release or GitHub artifact accidentally.

## One-file release policy

For manual installation, publish `LokiClientRelease-<version>-win-x64.zip` as
the user-facing file. It contains the installer, manifest, and rule-set zips.

For automatic updates, Loki Watcher can read the bundled zip from GitHub Releases
and expose the installer/rule-set files through its own `/assets/...` endpoints.
Separate `manifest.json`, installer and rule-set assets remain supported as a
fallback for older releases.

## Routing rule sets

Installed default rule sets live in:

```text
src\Client.App.Win\Assets\rule-sets
```

User/runtime rule sets live in:

```text
%LOCALAPPDATA%\LokiClient\assets\rule-sets
```

Supported rule-set ids:

```text
russia-smart
global
whitelist
blacklist
```

Each remote rule-set zip should contain a JSON file with either:

```json
{ "rules": [] }
```

or a raw JSON array of rules.

## Verification checklist

Before publishing a release:

```powershell
.\.dotnet\dotnet.exe test Client.sln --no-restore
.\scripts\publish.ps1
.\scripts\package-inno.ps1
.\scripts\prepare-release.ps1
```

Then upload the contents of `artifacts\release` to the GitHub Release.
The full GitHub release procedure is documented in
[../.docs/release-guide.md](../.docs/release-guide.md).

## Local traffic lab

The multi-profile traffic tester lives at the workspace root:

```powershell
..\..\traffic-lab\run.ps1
```

It checks native desktop, env-based, Node/Electron-class and browser traffic
profiles against the local Loki proxy path.
