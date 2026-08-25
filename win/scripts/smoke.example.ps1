param(
    [Parameter(Mandatory = $true)]
    [ValidatePattern('^https://')]
    [string]$SubscriptionUrl,
    [switch]$AllowInvalidSubscriptionTls,
    [switch]$TestSystemProxy
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
$dotnet = Join-Path $root ".dotnet/dotnet.exe"
if (-not (Test-Path -LiteralPath $dotnet)) {
    $userDotnet = Join-Path $env:USERPROFILE ".dotnet/dotnet.exe"
    $dotnet = if (Test-Path -LiteralPath $userDotnet) { $userDotnet } else { "dotnet" }
}

$arguments = @(
    "--project",
    (Join-Path $root "tools/Client.Smoke/Client.Smoke.csproj"),
    "-c",
    "Release",
    "--",
    $SubscriptionUrl
)
if ($AllowInvalidSubscriptionTls) {
    $arguments += "--allow-invalid-subscription-tls"
}
if ($TestSystemProxy) {
    $arguments += "--test-system-proxy"
}

& $dotnet run @arguments
if ($LASTEXITCODE -ne 0) {
    throw "Client smoke failed with exit code $LASTEXITCODE."
}
