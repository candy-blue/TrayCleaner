param(
    [string]$Version = "1.0.0"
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

Write-Host "==> Building TrayHook.dll (Release|x64)..." -ForegroundColor Cyan
$vcxproj = Join-Path $root "src\TrayHook\TrayHook.vcxproj"
& $msbuild $vcxproj /p:Configuration=Release /p:Platform=x64 /m /nologo
if ($LASTEXITCODE -ne 0) {
    throw "TrayHook.dll build failed with exit code $LASTEXITCODE"
}

$dllPath = Join-Path $root "src\TrayHook\x64\Release\TrayHook.dll"
if (-not (Test-Path $dllPath)) {
    throw "Expected output DLL not found: $dllPath"
}

$distDir = Join-Path $root "dist"
if (Test-Path $distDir) {
    Remove-Item -Path $distDir -Recurse -Force
}
New-Item -ItemType Directory -Force -Path $distDir | Out-Null

$appProj = Join-Path $root "src\TrayCleaner\TrayCleaner.csproj"
$readmePath = Join-Path $root "README.md"
$licensePath = Join-Path $root "LICENSE"

function New-ReleaseZip {
    param(
        [string]$Flavor,
        [bool]$SelfContained
    )

    $stageDir = Join-Path $distDir "stage-$Flavor"
    New-Item -ItemType Directory -Force -Path $stageDir | Out-Null

    Write-Host "==> Publishing TrayCleaner ($Flavor, self-contained=$SelfContained)..." -ForegroundColor Cyan
    $publishArgs = @(
        "publish", $appProj,
        "-c", "Release",
        "-r", "win-x64",
        "--self-contained", ($SelfContained.ToString().ToLowerInvariant()),
        "-p:PublishSingleFile=true",
        "-p:DebugType=none",
        "-p:DebugSymbols=false",
        "-p:Version=$Version",
        "-o", $stageDir,
        "--nologo"
    )
    if ($SelfContained) {
        $publishArgs += "-p:IncludeNativeLibrariesForSelfExtract=true"
    }

    & dotnet @publishArgs
    if ($LASTEXITCODE -ne 0) {
        throw "dotnet publish ($Flavor) failed with exit code $LASTEXITCODE"
    }

    # Ensure TrayHook.dll is placed directly alongside TrayCleaner.exe
    Copy-Item -Path $dllPath -Destination (Join-Path $stageDir "TrayHook.dll") -Force
    Copy-Item -Path $readmePath -Destination (Join-Path $stageDir "README.md") -Force
    Copy-Item -Path $licensePath -Destination (Join-Path $stageDir "LICENSE") -Force

    # Strip any accidental debug symbol files
    Get-ChildItem -Path $stageDir -Filter "*.pdb" -Recurse | Remove-Item -Force

    $exeCheck = Join-Path $stageDir "TrayCleaner.exe"
    $dllCheck = Join-Path $stageDir "TrayHook.dll"
    if (-not (Test-Path $exeCheck)) { throw "Missing TrayCleaner.exe in $stageDir" }
    if (-not (Test-Path $dllCheck)) { throw "Missing TrayHook.dll in $stageDir" }

    $zipPath = Join-Path $distDir "TrayCleaner-v$Version-win-x64-$Flavor.zip"
    Compress-Archive -Path (Join-Path $stageDir "*") -DestinationPath $zipPath -CompressionLevel Optimal -Force
    Remove-Item -Path $stageDir -Recurse -Force

    $fi = Get-Item $zipPath
    $hash = (Get-FileHash -Path $zipPath -Algorithm SHA256).Hash
    Write-Host ("    Created: {0} ({1:N2} MB)" -f $fi.Name, ($fi.Length / 1MB)) -ForegroundColor Green
    Write-Host ("    SHA256 : {0}" -f $hash)
}

New-ReleaseZip -Flavor "portable" -SelfContained $false
New-ReleaseZip -Flavor "standalone" -SelfContained $true

Write-Host "`nPackaging complete!" -ForegroundColor Green
