param(
    [string]$ReleaseDirectory = "artifacts/release",
    [string]$PublishDirectory = "artifacts/publish/win-x64"
)

$ErrorActionPreference = "Stop"
$root = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot ".."))
$maxTotalBytes = 1024L * 1024 * 1024
$maxFiles = 100000
$chunkBytes = 1024 * 1024
$overlapBytes = 1024
$forbiddenNames = @("smoke.ps1", "smoke.local.ps1")
$forbiddenExtensions = @(".pfx", ".p12", ".key", ".pem", ".sqlite", ".db")
$runtimeConfigKeys = @(
    "LOKI_WATCHER_ENDPOINT", "LOKI_WATCHER_SNI",
    "LOKI_TELEMETRY_ENDPOINT", "LOKI_TELEMETRY_SNI",
    "LOKI_TELEMETRY_UPLOAD_INTERVAL_MINUTES", "LOKI_TELEMETRY_COMMAND_POLL_SECONDS",
    "LOKI_UPDATE_REPOSITORY", "LOKI_UPDATE_MANIFEST_URL", "LOKI_UPDATE_FALLBACK_MANIFEST_URL",
    "LOKI_UPDATE_CHANNEL", "LOKI_UPDATE_CHECK_INTERVAL_MINUTES",
    "LOKI_UPDATE_PUBLIC_KEY_PEM", "LOKI_UPDATE_REQUIRE_MANIFEST_SIGNATURE"
)
$secretPattern = [regex]::new(
    '-----BEGIN (RSA |EC |OPENSSH )?PRIVATE KEY-----|https?://[^\s"'']+/sub/[A-Za-z0-9_-]{20,}',
    [Text.RegularExpressions.RegexOptions]::CultureInvariant)

function Resolve-ArtifactDirectory([string]$Value) {
    $candidate = if ([IO.Path]::IsPathRooted($Value)) {
        [IO.Path]::GetFullPath($Value)
    } else {
        [IO.Path]::GetFullPath((Join-Path $root $Value))
    }
    if (-not (Test-Path -LiteralPath $candidate -PathType Container)) {
        throw "Artifact directory does not exist: $candidate"
    }
    return $candidate
}

function Assert-SafeArtifactName([string]$Name) {
    $leaf = [IO.Path]::GetFileName($Name).ToLowerInvariant()
    $extension = [IO.Path]::GetExtension($leaf).ToLowerInvariant()
    if ($forbiddenNames -contains $leaf -or
        $forbiddenExtensions -contains $extension -or
        ($extension -eq ".env" -and $leaf -ne "loki.env")) {
        throw "Forbidden secret/state artifact: $Name"
    }
}

function Assert-PublicRuntimeConfig([string]$Path) {
    $file = Get-Item -LiteralPath $Path
    if ($file.Length -gt 64 * 1024) {
        throw "Runtime configuration exceeds its release limit: $Path"
    }
    foreach ($line in [IO.File]::ReadAllLines($Path, [Text.UTF8Encoding]::new($false))) {
        $value = $line.Trim()
        if ([string]::IsNullOrEmpty($value) -or $value.StartsWith('#')) {
            continue
        }
        $separator = $value.IndexOf('=')
        if ($separator -le 0) {
            throw "Malformed runtime configuration line in $Path"
        }
        $key = $value.Substring(0, $separator).Trim()
        if ($runtimeConfigKeys -notcontains $key -or
            ($key -match '(SECRET|TOKEN|PASSWORD)' -and $key -ne 'LOKI_UPDATE_PUBLIC_KEY_PEM')) {
            throw "Non-public runtime configuration key found in release: $key"
        }
    }
}

function Test-SecretBytes([byte[]]$Bytes, [int]$Count, [string]$Label, [byte[]]$Previous) {
    $combined = [byte[]]::new($Previous.Length + $Count)
    if ($Previous.Length -gt 0) {
        [Array]::Copy($Previous, 0, $combined, 0, $Previous.Length)
    }
    [Array]::Copy($Bytes, 0, $combined, $Previous.Length, $Count)
    $text = [Text.Encoding]::GetEncoding(28591).GetString($combined)
    $withoutNulls = $text.Replace(([string][char]0), '')
    if ($secretPattern.IsMatch($text) -or $secretPattern.IsMatch($withoutNulls)) {
        throw "Private key or concrete subscription bearer found in release artifact: $Label"
    }
    $keep = [Math]::Min($overlapBytes, $combined.Length)
    $tail = [byte[]]::new($keep)
    if ($keep -gt 0) {
        [Array]::Copy($combined, $combined.Length - $keep, $tail, 0, $keep)
    }
    return $tail
}

function Assert-StreamClean([IO.Stream]$Stream, [string]$Label) {
    $buffer = [byte[]]::new($chunkBytes)
    $previous = [byte[]]::new(0)
    while (($read = $Stream.Read($buffer, 0, $buffer.Length)) -gt 0) {
        $previous = Test-SecretBytes $buffer $read $Label $previous
    }
}

function Assert-ZipClean([string]$Path) {
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $archive = [IO.Compression.ZipFile]::OpenRead($Path)
    try {
        if ($archive.Entries.Count -gt $maxFiles) {
            throw "Release archive contains too many entries: $Path"
        }
        $archiveBytes = 0L
        foreach ($entry in $archive.Entries) {
            $name = $entry.FullName.Replace('\', '/')
            if ($name.StartsWith('/') -or $name -match '(^|/)\.\.(/|$)') {
                throw "Unsafe release archive path: $name"
            }
            if ([string]::IsNullOrEmpty($entry.Name)) {
                continue
            }
            Assert-SafeArtifactName $name
            if ($entry.Name.Equals("loki.env", [StringComparison]::OrdinalIgnoreCase)) {
                throw "Loose runtime configuration is not allowed inside the release zip: $name"
            }
            $archiveBytes += $entry.Length
            if ($archiveBytes -gt $maxTotalBytes) {
                throw "Release archive exceeds the uncompressed scan limit: $Path"
            }
            $stream = $entry.Open()
            try {
                Assert-StreamClean $stream "$Path::$name"
            }
            finally {
                $stream.Dispose()
            }
        }
    }
    finally {
        $archive.Dispose()
    }
}

$directories = @(
    (Resolve-ArtifactDirectory $ReleaseDirectory),
    (Resolve-ArtifactDirectory $PublishDirectory)
) | Select-Object -Unique
$files = @($directories | ForEach-Object { Get-ChildItem -LiteralPath $_ -File -Recurse })
if ($files.Count -eq 0 -or $files.Count -gt $maxFiles) {
    throw "Release artifact file count is invalid: $($files.Count)"
}
$totalBytes = ($files | Measure-Object -Property Length -Sum).Sum
if ($totalBytes -gt $maxTotalBytes) {
    throw "Release artifacts exceed the scan limit."
}

foreach ($file in $files) {
    Assert-SafeArtifactName $file.FullName
    if ($file.Name.Equals("loki.env", [StringComparison]::OrdinalIgnoreCase)) {
        Assert-PublicRuntimeConfig $file.FullName
    }
    $stream = [IO.File]::Open($file.FullName, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::Read)
    try {
        Assert-StreamClean $stream $file.FullName
    }
    finally {
        $stream.Dispose()
    }
    if ($file.Extension.Equals(".zip", [StringComparison]::OrdinalIgnoreCase)) {
        Assert-ZipClean $file.FullName
    }
}

Write-Host "Release artifact secret/high-risk-file guard passed for $($files.Count) files."
