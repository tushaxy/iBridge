param(
    [ValidateSet("win-x64", "win-arm64")]
    [string]$Runtime = "win-x64",
    [switch]$SkipTests
)

$ErrorActionPreference = "Stop"
$scriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$windowsRoot = Split-Path -Parent $scriptDir
$localDotnet = "$env:LOCALAPPDATA\Microsoft\dotnet\dotnet.exe"
$dotnet = $null
if (Get-Command dotnet -ErrorAction SilentlyContinue) {
    $sdks = & dotnet --list-sdks 2>$null
    if ($sdks) { $dotnet = "dotnet" }
}
if (-not $dotnet -and (Test-Path $localDotnet)) {
    $dotnet = $localDotnet
}
if (-not $dotnet) {
    throw ".NET 10 SDK not found."
}

Push-Location $windowsRoot
try {
    if (-not $SkipTests) {
        Write-Host "Running automated test suite..."
        & $dotnet test "tests\iBridge.Tests\iBridge.Tests.csproj" -c Release
        if ($LASTEXITCODE -ne 0) { throw "Tests failed." }
    }

    $platform = if ($Runtime -eq "win-arm64") { "ARM64" } else { "x64" }
    $outDir = Join-Path $windowsRoot "artifacts\$Runtime"
    if (Test-Path $outDir) { Remove-Item $outDir -Recurse -Force }

    Write-Host "Publishing iBridge.App ($Runtime)..."
    & $dotnet publish "src\iBridge.App\iBridge.App.csproj" `
        -c Release `
        -r $Runtime `
        -p:Platform=$platform `
        --self-contained true `
        -o $outDir
    if ($LASTEXITCODE -ne 0) { throw "Publish failed." }

    $hashes = Get-ChildItem $outDir -File | ForEach-Object {
        $h = (Get-FileHash $_.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
        "$h  $($_.Name)"
    }
    $hashes | Set-Content (Join-Path $outDir "SHA256SUMS.txt") -Encoding UTF8
    Write-Host "Release bundle ready at: $outDir"
}
finally {
    Pop-Location
}
