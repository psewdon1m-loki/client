# Loki clients

Cross-platform client repository for Cake Proxy VPN.

## Repository layout

```text
client/
├─ win/       Windows desktop client, tests, build and release tooling
├─ apk/       Android client workspace
└─ .docs/     Shared product, legal and release documentation
```

Platform-specific source, build output and local tooling must stay inside the
corresponding platform directory. Shared contracts and documentation belong at
the repository root.

## Windows client

The production Windows client is in [`win/`](win/README.md). Run its build and
release commands from that directory:

```powershell
Set-Location .\win
.\.dotnet\dotnet.exe test Client.sln --no-restore
.\scripts\publish.ps1
.\scripts\package-inno.ps1
```

## Android client

The Android workspace is reserved in [`apk/`](apk/README.md). Android source,
Gradle files, tests and build output should remain under that directory.

## Shared documentation

Project documentation lives in [`.docs/`](.docs/README.md). Legal files used by
the Windows installer also remain there so future platform clients can reference
the same documents.
