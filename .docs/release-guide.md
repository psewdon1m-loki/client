# Loki Client Release Guide

This guide describes the production release process for the Windows client:
version bump, installer build, GitHub Release assets, update manifest, and
verification.

Run all commands from the `client/win/` directory unless another path is shown.

## Release Model

The client supports two distribution paths:

1. Manual install for new users:
   `LokiClientRelease-<version>-win-x64.zip`.

2. Automatic updates for installed users:
   `manifest.json` points to the installer and remote rule-set zip assets.
   The primary manifest URL should be served by Loki Watcher. GitHub Releases
   stay available as fallback.

User data is stored separately from app binaries:

```text
%LOCALAPPDATA%\Programs\Cake Proxy VPN   app binaries
%LOCALAPPDATA%\LokiClient                user data, settings, identity, rules
```

Normal installer updates must not delete `%LOCALAPPDATA%\LokiClient`. This keeps:

- connections and imported subscriptions;
- active routing mode and local rule-set updates;
- telemetry identity and client id;
- watcher/updater endpoint overrides;
- user settings such as auto updates and logs upload.

### One-time migration in 0.1.68

Version `0.1.68` intentionally contains `production-state-reset-v1`. On the
first application start after this code reaches a device, the client deletes
the old contents of `%LOCALAPPDATA%\LokiClient`, writes a durable migration
marker, creates a new device identity and opens the first-launch welcome guide.
The old profiles, subscriptions, Watcher client id/secret, settings and
last-known-good Xray configuration are not migrated.

This reset is performed by the application before storage, telemetry or the
main controller are initialized. It runs exactly once per Windows user. The
migration marker is retained under `LokiClient\migrations`, so all later
updates use the normal state-preserving path. After the welcome guide, the
`Инициализация` action enrolls the new identity with Watcher and asks Watcher
to create and bind a new managed, refreshable connection.

Do not remove or rename `production-state-reset-v1` in later releases until
the legacy installed population has been migrated. Do not reuse that id for a
different migration.

## Prerequisites

Install or verify:

- Windows 10/11 x64.
- .NET 8 SDK.
- Inno Setup 6 with `ISCC.exe` available in `PATH`.
- Git LFS configured for the client repository.
- Access to the GitHub repository `psewdon1m-loki/client`.
- Production Authenticode certificate and timestamp service access when
  `CLIENT_AUTHENTICODE_MODE=signed`.
- RSA private key for detached `manifest.json` signing.

The tag workflow requires these repository settings:

```text
secret CLIENT_MANIFEST_SIGNING_KEY_PEM
variable CLIENT_AUTHENTICODE_MODE=unsigned|signed
variable CLIENT_WATCHER_ENDPOINT=https://<production-watcher-origin>
```

`CLIENT_CODESIGN_PFX_BASE64` and `CLIENT_CODESIGN_PASSWORD` are additionally
required only in `signed` mode. `unsigned` is an explicit temporary release
mode: the application and installer must both verify as `NotSigned`, while the
detached manifest signature, per-asset SHA-256 values and all other release
gates remain mandatory. Manual installation in this mode can show Windows
SmartScreen and `Unknown publisher` warnings.

The workflow derives the public manifest key from the private key and creates
the ignored `loki.env` before build. A production tag therefore cannot silently
publish a client that falls back to localhost or accepts unsigned manifests.

Use the local SDK when present:

```powershell
.\.dotnet\dotnet.exe --info
```

If `.dotnet\dotnet.exe` is not present, the scripts try
`%USERPROFILE%\.dotnet\dotnet.exe`, then `dotnet` from `PATH`.

## Production Env

Before publishing, create:

```text
src\Client.App.Win\loki.env
```

Production example:

```env
LOKI_WATCHER_ENDPOINT=https://cakeproject.shmoza.net
LOKI_WATCHER_SNI=cakeproject.shmoza.net
LOKI_TELEMETRY_ENDPOINT=https://cakeproject.shmoza.net
LOKI_TELEMETRY_SNI=cakeproject.shmoza.net
LOKI_TELEMETRY_UPLOAD_INTERVAL_MINUTES=60
LOKI_TELEMETRY_COMMAND_POLL_SECONDS=300
LOKI_UPDATE_REPOSITORY=psewdon1m-loki/client
LOKI_UPDATE_MANIFEST_URL=https://github.com/psewdon1m-loki/client/releases/latest/download/manifest.json
LOKI_UPDATE_FALLBACK_MANIFEST_URL=https://cakeproject.shmoza.net/manifest.json
LOKI_UPDATE_CHANNEL=stable
LOKI_UPDATE_CHECK_INTERVAL_MINUTES=360
LOKI_UPDATE_PUBLIC_KEY_PEM=<matching RSA public key in PEM form>
```

`loki.env` is ignored by git and must not be committed. The app project copies
it into publish output only when the file exists.

## Version Bump

Update both files to the same version.

In `src\Client.App.Win\Client.App.Win.csproj`:

```xml
<Version>0.1.60</Version>
<AssemblyVersion>0.1.60.0</AssemblyVersion>
<FileVersion>0.1.60.0</FileVersion>
<InformationalVersion>0.1.60</InformationalVersion>
```

In `installer\LokiClient.iss`:

```text
#define MyAppVersion "0.1.60"
```

Use plain semantic versions without `v` in project files. GitHub tags should
include `v`, for example `v0.1.60`.

## Pre-Release Checks

Check the working tree and confirm only intended source/docs changes are
present:

```powershell
git status --short
```

Run tests:

```powershell
.\.dotnet\dotnet.exe test Client.sln --no-restore
```

If local `.dotnet` is unavailable:

```powershell
dotnet test Client.sln --no-restore
```

Expected result:

```text
Passed! - Failed: 0
```

## Build Installer

Publish the self-contained Windows app:

```powershell
powershell -ExecutionPolicy Bypass -File .\scripts\publish.ps1
```

Output:

```text
artifacts\publish\win-x64
```

Build the Inno Setup installer:

```powershell
powershell -ExecutionPolicy Bypass -File .\scripts\package-inno.ps1
```

Output:

```text
artifacts\installer\LokiClientSetup-<version>-win-x64.exe
```

If `ISCC.exe` is not found, install Inno Setup 6 or add it to `PATH`.

## Prepare GitHub Release Assets

Generate the release directory and detached manifest signature:

```powershell
powershell -ExecutionPolicy Bypass -File .\scripts\prepare-release.ps1 `
  -ManifestSigningPrivateKeyPath <path-to-private-key.pem>
```

Default production arguments are:

```text
Repository:      psewdon1m-loki/client
Channel:         stable
Runtime:         win-x64
MinimumVersion:  0.1.68
WatcherEndpoint: https://cakeproject.shmoza.net
WatcherSni:      cakeproject.shmoza.net
Rule sets:       russia-smart, global, whitelist, blacklist
```

Keep `MinimumVersion` at `0.1.68` for later normal releases. This preserves the
legacy-device migration floor without making every post-migration update a new
mandatory reset boundary.

Override when needed:

```powershell
powershell -ExecutionPolicy Bypass -File .\scripts\prepare-release.ps1 `
  -Repository "psewdon1m-loki/client" `
  -Channel "stable" `
  -WatcherEndpoint "https://cakeproject.shmoza.net" `
  -WatcherSni "cakeproject.shmoza.net"
```

Output:

```text
artifacts\release\manifest.json
artifacts\release\manifest.json.sig
artifacts\release\SHA256SUMS
artifacts\release\LokiClientSetup-<version>-win-x64.exe
artifacts\release\LokiClientRelease-<version>-win-x64.zip
artifacts\release\russia-smart.zip
artifacts\release\global.zip
artifacts\release\whitelist.zip
artifacts\release\blacklist.zip
```

The schema-v2 manifest binds the product role, runtime, Watcher API
compatibility, byte size and SHA256 of every downloadable artifact. The script
also prints SHA256 values for:

- installer;
- manifest;
- full release zip.

## GitHub Release

Create a GitHub Release in `psewdon1m-loki/client`.

Use:

```text
tag:   v<version>
title: v<version>
```

Upload all files from:

```text
artifacts\release
```

Upload all of them, not only the full zip. The full zip is for manual download,
but automatic updates still need the individual assets referenced by
`manifest.json`:

- `manifest.json`
- `manifest.json.sig`
- `SHA256SUMS`
- `LokiClientSetup-<version>-win-x64.exe`
- `russia-smart.zip`
- `global.zip`
- `whitelist.zip`
- `blacklist.zip`
- `LokiClientRelease-<version>-win-x64.zip`

For the one-time migration release, use this rollout order:

1. Deploy the updated Watcher and set `github.repository` to
   `psewdon1m-loki/client`.
2. Put the RSA public key matching the release secret into
   `updates.manifest_public_key_pem`.
3. Verify Watcher enrollment and `client/connections/initialize` against the
   production PasarGuard configuration.
4. Publish the signed client `v0.1.68` release.
5. Test one legacy device end-to-end before broad rollout.

## Release Notes Template

Use this minimal release body:

```markdown
v<version>

Client release.

Assets:
- LokiClientRelease-<version>-win-x64.zip
- LokiClientSetup-<version>-win-x64.exe
- manifest.json
- routing rule-set zips
```

## Verify Published Release

After publishing, open these URLs in a browser or with PowerShell:

```text
https://github.com/psewdon1m-loki/client/releases/download/v<version>/manifest.json
https://github.com/psewdon1m-loki/client/releases/download/v<version>/LokiClientSetup-<version>-win-x64.exe
https://github.com/psewdon1m-loki/client/releases/download/v<version>/russia-smart.zip
```

Verify local hashes:

```powershell
Get-FileHash .\artifacts\release\* -Algorithm SHA256
```

Check that `manifest.json` has the same hashes as the uploaded files.

Check zip contents:

```powershell
Expand-Archive .\artifacts\release\LokiClientRelease-<version>-win-x64.zip -DestinationPath $env:TEMP\loki-release-check -Force
Get-ChildItem $env:TEMP\loki-release-check
```

Expected files:

```text
LokiClientSetup-<version>-win-x64.exe
manifest.json
russia-smart.zip
global.zip
whitelist.zip
blacklist.zip
```

## Watcher Verification

Watcher is the primary source of update truth in production. After the GitHub
Release is published, verify:

```text
https://cakeproject.shmoza.net/manifest.json
```

When a manifest public key is configured in Watcher, also verify
`/manifest.json.sig`. In this mode Watcher verifies and serves the exact signed
GitHub bytes; it does not rewrite the signed JSON.

On the Watcher dashboard, check:

- latest client version;
- watcher endpoint;
- rule-set list and hashes;
- client update-state reports after a client checks for updates.

## Client Smoke Test

Install on a clean user profile or test VM:

1. Download `LokiClientRelease-<version>-win-x64.zip`.
2. Extract it.
3. Run `LokiClientSetup-<version>-win-x64.exe`.
4. Start Loki.
5. Import a connection or subscription.
6. Connect.
7. Confirm Windows system proxy is enabled.
8. Confirm traffic works through the proxy.
9. Confirm the client appears on Watcher dashboard.
10. Use Settings -> Request update.
11. Confirm update-state appears on Watcher dashboard.

Local traffic-path lab:

1. Connect Loki with the routing mode being tested.
2. From the workspace root, run `.\traffic-lab\run.ps1`.
3. Open the generated JSON/CSV report under `traffic-lab\artifacts`.
4. Confirm explicit/env profiles report
   `likelyReachedXray=true`.
5. Confirm direct profiles report `likelyReachedXray=false`.
6. Use system profiles to verify whether normal Windows system proxy consumers
   are actually reaching Xray.

Special 0.1.68 migration test:

1. Install previous release.
2. Import connections and change settings; record the Watcher client id.
3. Update through the normal client updater.
4. Confirm the client opens the welcome guide and old connections/settings are
   absent.
5. Complete the guide and press `Инициализация`.
6. Confirm Watcher sees a new client id and creates a new managed connection
   with a new subscription URL.
7. Restart and update once more; confirm the reset does not run again and the
   new state is preserved.

For releases after this one, use the ordinary upgrade test: connection data,
telemetry identity, routing settings and client id must remain unchanged.

## Updating Only Rule Sets

For production, rule-set updates should still be represented by a new manifest
served by Watcher. The client compares rule-set hashes and downloads changed
zip files.

Recommended process:

1. Update JSON files in `src\Client.App.Win\Assets\rule-sets`.
2. Bump client version if the app is also changing.
3. Build a normal release if an installer is needed.
4. If only rule sets changed, Watcher may serve a manifest that points to new
   rule-set zip assets without requiring app installation.

The current `prepare-release.ps1` expects an installer for the same version.
Use the full release process unless Watcher-side manifest management is handling
rule-only updates.

## Updating Watcher Endpoint

To move clients to a new watcher endpoint:

1. Publish a manifest with:

```json
"watcher": {
  "endpoint": "https://new-watcher.example.com",
  "sni": "new-watcher.example.com"
}
```

2. Clients receive it during auto update or Settings -> Request update.
3. Client writes the new endpoint into `%LOCALAPPDATA%\LokiClient\loki.env`.
4. Client reconfigures telemetry and future update checks use the new endpoint.

Keep the old watcher endpoint online long enough for active clients to migrate.

## Rollback

If a release is broken:

1. Do not delete the release immediately; clients may be downloading assets.
2. The detached update supervisor keeps bounded snapshots of the currently
   installed binaries and pre-update client state outside
   `%LOCALAPPDATA%\LokiClient`.
3. If the candidate does not start and write the version-bound health marker
   within 90 seconds, the supervisor restores both snapshots and launches the
   previous version. A successful candidate removes the sensitive state
   snapshot on a best-effort basis.
4. Publish or serve a newer signed manifest that points to a corrected stable
   installer/rule sets.
5. Keep Watcher online so clients can receive the correction.
6. If the problem is only in rule sets, publish corrected rule-set zip files
   and update manifest hashes.

## Common Issues

`dotnet test` says no SDKs were found:

- Use `.\.dotnet\dotnet.exe` or `%USERPROFILE%\.dotnet\dotnet.exe`.
- Install .NET 8 SDK if needed.

`package-inno.ps1` cannot find `ISCC.exe`:

- Install Inno Setup 6.
- Add its install directory to `PATH`.

Auto updates do not see the release:

- Confirm `manifest.json` exists in the GitHub Release assets.
- Confirm Watcher serves `/manifest.json`.
- Confirm `LOKI_UPDATE_MANIFEST_URL` points to Watcher.
- Confirm `LOKI_UPDATE_FALLBACK_MANIFEST_URL` points to GitHub latest release.
- Confirm manifest `channel` matches `LOKI_UPDATE_CHANNEL`.

Rule sets show as missing:

- Upload individual `*.zip` rule-set assets.
- Confirm manifest hashes match uploaded files.
- Confirm each zip contains a valid JSON rule-set file.

Client id changed unexpectedly:

- Verify the installer did not delete `%LOCALAPPDATA%\LokiClient`.
- Do not run uninstall cleanup when testing updates unless a full removal is
  intended.

## Final Checklist

Before announcing a production release:

- Version bumped in `.csproj` and `.iss`.
- `src\Client.App.Win\loki.env` contains production endpoints.
- `scripts\verify-repository.ps1` reports no tracked secret or old repository
  name.
- `dotnet test` passed.
- `publish.ps1` passed.
- `package-inno.ps1` passed.
- `prepare-release.ps1` passed.
- `verify-release-artifacts.ps1` passed for the final publish and release trees.
- All files from `artifacts\release` uploaded to GitHub Release.
- Client executable and installer match `CLIENT_AUTHENTICODE_MODE`: valid
  production Authenticode signatures in `signed` mode, or explicitly
  `NotSigned` in temporary `unsigned` mode.
- `manifest.json.sig` validates against the public key distributed by Watcher.
- GitHub Release tag is `v<version>`.
- Published manifest URLs return HTTP 200.
- Watcher `/manifest.json` returns the expected version.
- Test install works.
- Test update request reports to Watcher.
