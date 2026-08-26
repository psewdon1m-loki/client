param(
    [string]$Repository = "psewdon1m-loki/client",
    [string]$Channel = "stable",
    [string]$Runtime = "win-x64",
    [string]$MinimumVersion = "0.1.68",
    [string]$InstallerDirectory = "artifacts/installer",
    [string]$ReleaseDirectory = "artifacts/release",
    [string[]]$RuleSetIds = @("russia-smart", "global", "whitelist", "blacklist"),
    [string]$WatcherEndpoint = "https://cakeproject.shmoza.net",
    [string]$WatcherSni = "cakeproject.shmoza.net",
    [string]$ManifestSigningPrivateKeyPath = ""
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot

$projectPath = Join-Path $root "src/Client.App.Win/Client.App.Win.csproj"
[xml]$project = Get-Content -LiteralPath $projectPath
$version = $project.Project.PropertyGroup.Version
if ([string]::IsNullOrWhiteSpace($version)) {
    throw "Version was not found in $projectPath."
}
if ($Repository -notmatch '^[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+$') {
    throw "Repository must use the owner/name form."
}
if ($Channel -notmatch '^[A-Za-z0-9_.-]+$' -or $Runtime -notmatch '^[A-Za-z0-9_.-]+$') {
    throw "Channel or runtime contains unsupported characters."
}
$parsedVersion = [Version]::new()
$parsedMinimumVersion = [Version]::new()
if (-not [Version]::TryParse($version, [ref]$parsedVersion) -or
    -not [Version]::TryParse($MinimumVersion, [ref]$parsedMinimumVersion) -or
    $parsedMinimumVersion -gt $parsedVersion) {
    throw "Version and MinimumVersion must be numeric versions, and MinimumVersion cannot exceed Version."
}
if (-not [string]::IsNullOrWhiteSpace($WatcherEndpoint)) {
    $watcherUri = $null
    if (-not [Uri]::TryCreate($WatcherEndpoint, [UriKind]::Absolute, [ref]$watcherUri) -or
        $watcherUri.Scheme -ne 'https' -or
        -not [string]::IsNullOrEmpty($watcherUri.UserInfo) -or
        $watcherUri.AbsolutePath -ne '/' -or
        -not [string]::IsNullOrEmpty($watcherUri.Query) -or
        -not [string]::IsNullOrEmpty($watcherUri.Fragment) -or
        -not [string]::Equals($watcherUri.DnsSafeHost, $WatcherSni, [StringComparison]::OrdinalIgnoreCase)) {
        throw "WatcherEndpoint must be an HTTPS origin and WatcherSni must match its host."
    }
    $WatcherEndpoint = $watcherUri.AbsoluteUri.TrimEnd('/')
    $WatcherSni = $watcherUri.DnsSafeHost
}

$installerName = "LokiClientSetup-$version-$Runtime.exe"
$bundleName = "LokiClientRelease-$version-$Runtime.zip"
$installerSource = Join-Path $root (Join-Path $InstallerDirectory $installerName)

if (-not (Test-Path -LiteralPath $installerSource)) {
    throw "Installer was not found: $installerSource. Run scripts/publish.ps1 and scripts/package-inno.ps1 first."
}

$releasePath = Join-Path $root $ReleaseDirectory
New-Item -ItemType Directory -Force -Path $releasePath | Out-Null

Get-ChildItem -LiteralPath $releasePath -File | Remove-Item -Force

$installerRelease = Join-Path $releasePath $installerName
Copy-Item -LiteralPath $installerSource -Destination $installerRelease -Force

$installerHash = (Get-FileHash -LiteralPath $installerRelease -Algorithm SHA256).Hash.ToLowerInvariant()
$publishedAt = (Get-Date).ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ")
$ruleSetAssets = @()

foreach ($ruleSetId in $RuleSetIds) {
    $ruleSetSource = Join-Path $root "src/Client.App.Win/Assets/rule-sets/$ruleSetId.json"
    if (-not (Test-Path -LiteralPath $ruleSetSource)) {
        continue
    }

    $ruleSetZipName = "$ruleSetId.zip"
    $ruleSetZipPath = Join-Path $releasePath $ruleSetZipName
    $ruleSetTemp = Join-Path ([System.IO.Path]::GetTempPath()) ("loki-rule-set-" + [System.Guid]::NewGuid().ToString("N"))
    New-Item -ItemType Directory -Force -Path $ruleSetTemp | Out-Null
    try {
        Copy-Item -LiteralPath $ruleSetSource -Destination (Join-Path $ruleSetTemp "$ruleSetId.json") -Force
        Compress-Archive -Path (Join-Path $ruleSetTemp "$ruleSetId.json") -DestinationPath $ruleSetZipPath -Force
    }
    finally {
        Remove-Item -LiteralPath $ruleSetTemp -Recurse -Force -ErrorAction SilentlyContinue
    }

    $ruleSetHash = (Get-FileHash -LiteralPath $ruleSetZipPath -Algorithm SHA256).Hash.ToLowerInvariant()
    $ruleSetBytes = (Get-Item -LiteralPath $ruleSetZipPath).Length
    $ruleSetAssets += [ordered]@{
        id = $ruleSetId
        version = $version
        url = "https://github.com/$Repository/releases/download/v$version/$ruleSetZipName"
        sha256 = $ruleSetHash
        bytes = $ruleSetBytes
    }
}

$manifest = [ordered]@{
    schemaVersion = 2
    productRole = "vpn-enus-windows-client"
    runtime = $Runtime
    apiCompatibility = "watcher-v1"
    channel = $Channel
    repository = $Repository
    version = $version
    minimumVersion = $MinimumVersion
    publishedAt = $publishedAt
    installer = [ordered]@{
        url = "https://github.com/$Repository/releases/download/v$version/$installerName"
        sha256 = $installerHash
        bytes = (Get-Item -LiteralPath $installerRelease).Length
        mandatory = $false
    }
    ruleSets = $ruleSetAssets
    watcher = if ([string]::IsNullOrWhiteSpace($WatcherEndpoint)) {
        $null
    } else {
        [ordered]@{
            endpoint = $WatcherEndpoint
            sni = $WatcherSni
        }
    }
}

$manifestPath = Join-Path $releasePath "manifest.json"
$manifestJson = $manifest | ConvertTo-Json -Depth 8
[System.IO.File]::WriteAllText($manifestPath, $manifestJson, [System.Text.UTF8Encoding]::new($false))

$manifestSignaturePath = "$manifestPath.sig"
if (-not [string]::IsNullOrWhiteSpace($ManifestSigningPrivateKeyPath)) {
    $privateKeyPath = [System.IO.Path]::GetFullPath($ManifestSigningPrivateKeyPath)
    if (-not (Test-Path -LiteralPath $privateKeyPath)) {
        throw "Manifest signing private key was not found: $privateKeyPath"
    }
    $openssl = Get-Command openssl -ErrorAction SilentlyContinue
    if ($null -eq $openssl) {
        throw "OpenSSL is required when ManifestSigningPrivateKeyPath is set."
    }

    $binarySignaturePath = "$manifestSignaturePath.bin"
    try {
        & $openssl.Source dgst -sha256 -sign $privateKeyPath -out $binarySignaturePath $manifestPath
        if ($LASTEXITCODE -ne 0) {
            throw "OpenSSL failed to sign manifest.json."
        }
        $signature = [Convert]::ToBase64String([System.IO.File]::ReadAllBytes($binarySignaturePath))
        [System.IO.File]::WriteAllText($manifestSignaturePath, $signature, [System.Text.UTF8Encoding]::new($false))
    }
    finally {
        Remove-Item -LiteralPath $binarySignaturePath -Force -ErrorAction SilentlyContinue
    }
}

$bundlePath = Join-Path $releasePath $bundleName
$bundleTemp = Join-Path ([System.IO.Path]::GetTempPath()) ("loki-release-" + [System.Guid]::NewGuid().ToString("N"))
New-Item -ItemType Directory -Force -Path $bundleTemp | Out-Null
try {
    Copy-Item -LiteralPath $installerRelease -Destination (Join-Path $bundleTemp $installerName) -Force
    Copy-Item -LiteralPath $manifestPath -Destination (Join-Path $bundleTemp "manifest.json") -Force
    if (Test-Path -LiteralPath $manifestSignaturePath) {
        Copy-Item -LiteralPath $manifestSignaturePath -Destination (Join-Path $bundleTemp "manifest.json.sig") -Force
    }
    foreach ($ruleSetId in $RuleSetIds) {
        $ruleSetZipPath = Join-Path $releasePath "$ruleSetId.zip"
        if (Test-Path -LiteralPath $ruleSetZipPath) {
            Copy-Item -LiteralPath $ruleSetZipPath -Destination (Join-Path $bundleTemp "$ruleSetId.zip") -Force
        }
    }
    Compress-Archive -Path (Join-Path $bundleTemp "*") -DestinationPath $bundlePath -Force
}
finally {
    Remove-Item -LiteralPath $bundleTemp -Recurse -Force -ErrorAction SilentlyContinue
}

$bundleHash = (Get-FileHash -LiteralPath $bundlePath -Algorithm SHA256).Hash.ToLowerInvariant()
$manifestHash = (Get-FileHash -LiteralPath $manifestPath -Algorithm SHA256).Hash.ToLowerInvariant()
$checksums = Get-ChildItem -LiteralPath $releasePath -File |
    Where-Object { $_.Name -ne "SHA256SUMS" } |
    Sort-Object Name |
    ForEach-Object {
        $hash = (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
        "$hash  $($_.Name)"
    }
[System.IO.File]::WriteAllLines(
    (Join-Path $releasePath "SHA256SUMS"),
    $checksums,
    [System.Text.UTF8Encoding]::new($false))

Write-Host "Prepared release assets in $releasePath"
Write-Host "$installerName sha256:$installerHash"
Write-Host "manifest.json sha256:$manifestHash"
Write-Host "$bundleName sha256:$bundleHash"
