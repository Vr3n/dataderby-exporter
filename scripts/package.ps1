param(
    [string]$Configuration = "Release",
    [string]$Version = "0.1.0",
    [string]$BepInExVersion = "6.0.0-be.793",
    [string]$BepInExCommit = "dbc82f0",
    [string]$BepInExUrl = "https://builds.bepinex.dev/projects/bepinex_be/793/BepInEx-Unity.IL2CPP-win-x64-6.0.0-be.793%2Bdbc82f0.zip",
    [string]$BepInExSha256 = "5b63d7d0e92a2448ccd13b738ff95ff1cc1026c6d718555d4df8e6c824953ac4",
    [string]$BepInExZip = ""
)

$ErrorActionPreference = "Stop"

$root = Split-Path -Parent $PSScriptRoot
$project = Join-Path $root "plugin\Exporter\dataderby-exporter.csproj"
$dist = Join-Path $root "dist"
$cache = Join-Path $root ".cache"
$stageRoot = Join-Path $dist "stage"
$packageName = "dataderby-exporter-$Version"
$bundleName = "dataderby-exporter-$Version-bepinex-$BepInExVersion-win-x64"

dotnet build $project -c $Configuration --nologo -v:minimal
if ($LASTEXITCODE -ne 0) { throw "dotnet build failed with exit code $LASTEXITCODE" }

$dll = Join-Path $root "plugin\Exporter\bin\$Configuration\dataderby-exporter.dll"
if (-not (Test-Path $dll)) { throw "Built plugin not found: $dll" }

if (Test-Path $stageRoot) { Remove-Item $stageRoot -Recurse -Force }
New-Item -ItemType Directory -Force $stageRoot | Out-Null

function New-PluginStage([string]$stage) {
    New-Item -ItemType Directory -Force $stage | Out-Null
    $pluginDir = Join-Path $stage "BepInEx\plugins\dataderby-exporter"
    New-Item -ItemType Directory -Force $pluginDir | Out-Null
    Copy-Item $dll (Join-Path $pluginDir "dataderby-exporter.dll") -Force
    Copy-Item (Join-Path $root "README.md") (Join-Path $stage "README.md") -Force
    Copy-Item (Join-Path $root "CHANGELOG.md") (Join-Path $stage "CHANGELOG.md") -Force
    Copy-Item (Join-Path $root "THIRD-PARTY-NOTICES.md") (Join-Path $stage "THIRD-PARTY-NOTICES.md") -Force
}

function Publish-Zip([string]$stage, [string]$zipPath) {
    $shaPath = "$zipPath.sha256"
    if (Test-Path $zipPath) { Remove-Item $zipPath -Force }
    if (Test-Path $shaPath) { Remove-Item $shaPath -Force }
    Compress-Archive -Path (Join-Path $stage "*") -DestinationPath $zipPath -CompressionLevel Optimal
    $hash = (Get-FileHash $zipPath -Algorithm SHA256).Hash.ToLowerInvariant()
    "$hash  $(Split-Path -Leaf $zipPath)" | Set-Content $shaPath -Encoding ascii
    Write-Output "Package: $zipPath"
    Write-Output "SHA256:  $hash"
}

# 1) Plugin-only package (for users who already have BepInEx).
$pluginStage = Join-Path $stageRoot "$packageName-plugin"
New-PluginStage $pluginStage
Publish-Zip $pluginStage (Join-Path $dist "$packageName.zip")

# 2) Bundled package with the pinned official BepInEx IL2CPP Windows x64 build.
$bundleStage = Join-Path $stageRoot "$packageName-bundle"
New-Item -ItemType Directory -Force $bundleStage | Out-Null

if (-not [string]::IsNullOrWhiteSpace($BepInExZip) -and (Test-Path $BepInExZip)) {
    $bepZip = (Resolve-Path $BepInExZip).Path
} else {
    New-Item -ItemType Directory -Force $cache | Out-Null
    $bepZip = Join-Path $cache "BepInEx-Unity.IL2CPP-win-x64-$BepInExVersion+$BepInExCommit.zip"
    if (-not (Test-Path $bepZip)) {
        Write-Output "Downloading official BepInEx build from $BepInExUrl"
        Invoke-WebRequest -Uri $BepInExUrl -OutFile $bepZip -UseBasicParsing
    }
}

$actualBepHash = (Get-FileHash $bepZip -Algorithm SHA256).Hash.ToLowerInvariant()
if ($actualBepHash -ne $BepInExSha256.ToLowerInvariant()) {
    throw "BepInEx archive SHA256 mismatch. Expected $BepInExSha256 but got $actualBepHash ($bepZip)"
}

Expand-Archive -LiteralPath $bepZip -DestinationPath $bundleStage -Force
$bundlePluginDir = Join-Path $bundleStage "BepInEx\plugins\dataderby-exporter"
New-Item -ItemType Directory -Force $bundlePluginDir | Out-Null
Copy-Item $dll (Join-Path $bundlePluginDir "dataderby-exporter.dll") -Force
Copy-Item (Join-Path $root "README.md") (Join-Path $bundleStage "README.md") -Force
Copy-Item (Join-Path $root "CHANGELOG.md") (Join-Path $bundleStage "CHANGELOG.md") -Force
Copy-Item (Join-Path $root "THIRD-PARTY-NOTICES.md") (Join-Path $bundleStage "THIRD-PARTY-NOTICES.md") -Force

Publish-Zip $bundleStage (Join-Path $dist "$bundleName.zip")

Remove-Item $stageRoot -Recurse -Force
