param(
    [switch]$SelfContained
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
Set-Location $root

Write-Host "==> [1/3] Running Core unit tests..." -ForegroundColor Cyan
dotnet run --project tests\FarSight.Core.Tests\FarSight.Core.Tests.csproj -c Release
if ($LASTEXITCODE -ne 0) { throw "Unit tests failed!" }

Write-Host "`n==> [2/3] Publishing single-file FarSight.exe..." -ForegroundColor Cyan
$distDir = Join-Path $root "dist"
if (-not (Test-Path $distDir)) {
    New-Item -ItemType Directory -Force -Path $distDir | Out-Null
} else {
    # Preserve user's portable data/ (settings & logs) across rebuilds!
    Get-ChildItem $distDir -Exclude "data" | Remove-Item -Recurse -Force
}

$scFlag = if ($SelfContained) { "true" } else { "false" }
dotnet publish src\FarSight.App\FarSight.App.csproj `
    -c Release `
    -r win-x64 `
    --self-contained $scFlag `
    -p:PublishSingleFile=true `
    -p:IncludeNativeLibrariesForSelfExtract=true `
    -p:DebugType=None `
    -p:DebugSymbols=false `
    -o $distDir

if ($LASTEXITCODE -ne 0) { throw "Publish failed!" }

$exe = Get-Item (Join-Path $distDir "FarSight.exe")
$sizeMb = [Math]::Round($exe.Length / 1MB, 2)
Write-Host "`n==> [3/3] Done! Output: $($exe.FullName) ($sizeMb MB)" -ForegroundColor Green
