param([string]$RepositoryRoot = "")

$ErrorActionPreference = "Stop"
$root = if ([string]::IsNullOrWhiteSpace($RepositoryRoot)) {
    [System.IO.Path]::GetFullPath((Join-Path $PSScriptRoot "../.."))
} else {
    [System.IO.Path]::GetFullPath($RepositoryRoot)
}

$tracked = @(& git -C $root ls-files --cached --others --exclude-standard) | Where-Object {
    Test-Path -LiteralPath (Join-Path $root $_) -PathType Leaf
}
if ($LASTEXITCODE -ne 0) {
    throw "Could not enumerate tracked repository files."
}

$forbiddenPaths = $tracked | Where-Object {
    $_ -match '(^|/)loki\.env$' -or
    $_ -match '(^|/)smoke\.ps1$' -or
    $_ -match '\.(pfx|p12|key)$'
}
if ($forbiddenPaths) {
    throw "Forbidden secret-bearing files are tracked: $($forbiddenPaths -join ', ')"
}

$textExtensions = @('.cs', '.csproj', '.props', '.ps1', '.md', '.yml', '.yaml', '.json', '.sln', '.iss', '.txt', '.xaml', '.xml', '.example', '.pem')
$textFiles = $tracked | Where-Object {
    $extension = [IO.Path]::GetExtension($_).ToLowerInvariant()
    $textExtensions -contains $extension -or [IO.Path]::GetFileName($_) -in @('.gitignore', '.gitattributes')
}
$legacyRepositoryName = "pc" + "-client"
$oldNameMatches = foreach ($path in $textFiles) {
    Select-String -LiteralPath (Join-Path $root $path) -SimpleMatch $legacyRepositoryName | ForEach-Object { "$path`:$($_.LineNumber):$($_.Line)" }
}
if ($oldNameMatches) {
    throw "The legacy repository name is still tracked:`n$($oldNameMatches -join "`n")"
}

$secretPattern = '-----BEGIN (RSA |EC |OPENSSH )?PRIVATE KEY-----|https?://[^\s"'']+/sub/[A-Za-z0-9_-]{20,}'
$secretMatches = foreach ($path in $textFiles) {
    Select-String -LiteralPath (Join-Path $root $path) -Pattern $secretPattern | ForEach-Object { "$path`:$($_.LineNumber):$($_.Line)" }
}
if ($secretMatches) {
    throw "A private key or concrete subscription bearer appears in tracked content:`n$($secretMatches -join "`n")"
}

Write-Host "Repository secret/name guard passed for $($tracked.Count) tracked files."
