param(
    [ValidateSet("Release", "Debug")]
    [string]$Configuration = "Release"
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $MyInvocation.MyCommand.Path

$vswhere = "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe"
if (-not (Test-Path $vswhere)) {
    throw "vswhere.exe not found. Please install Visual Studio with C++ build tools."
}
$vsPath = & $vswhere -latest -property installationPath
if (-not $vsPath) {
    throw "Visual Studio installation not found."
}

$msbuild = Join-Path $vsPath "MSBuild\Current\Bin\MSBuild.exe"
if (-not (Test-Path $msbuild)) {
    throw "MSBuild.exe not found at $msbuild"
}

Write-Host "==> Building TrayHook.dll ($Configuration|x64)..." -ForegroundColor Cyan
$vcxproj = Join-Path $root "src\TrayHook\TrayHook.vcxproj"
& $msbuild $vcxproj /p:Configuration=$Configuration /p:Platform=x64 /m /nologo
if ($LASTEXITCODE -ne 0) {
    throw "TrayHook.dll build failed with exit code $LASTEXITCODE"
}

$dllPath = Join-Path $root "src\TrayHook\x64\$Configuration\TrayHook.dll"
if (-not (Test-Path $dllPath)) {
    throw "Expected output DLL not found: $dllPath"
}

Write-Host "==> Building TrayCleaner.exe ($Configuration)..." -ForegroundColor Cyan
$appProj = Join-Path $root "src\TrayCleaner\TrayCleaner.csproj"
dotnet build $appProj -c $Configuration --nologo
if ($LASTEXITCODE -ne 0) {
    throw "TrayCleaner build failed with exit code $LASTEXITCODE"
}

Write-Host "==> Building TrayHookTest.exe ($Configuration)..." -ForegroundColor Cyan
$testProj = Join-Path $root "src\TrayHookTest\TrayHookTest.csproj"
dotnet build $testProj -c $Configuration --nologo
if ($LASTEXITCODE -ne 0) {
    throw "TrayHookTest build failed with exit code $LASTEXITCODE"
}

Write-Host "`nBuild succeeded!" -ForegroundColor Green
Write-Host "  DLL : $dllPath"
Write-Host "  App : $(Join-Path $root "src\TrayCleaner\bin\$Configuration\net8.0-windows\TrayCleaner.exe")"
Write-Host "  Test: $(Join-Path $root "src\TrayHookTest\bin\$Configuration\net8.0-windows\TrayHookTest.exe")"
