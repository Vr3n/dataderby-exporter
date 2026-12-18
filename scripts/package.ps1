param(
    [string]$Configuration = "Release",
    [string]$Version = "0.1.0"
)

$ErrorActionPreference = "Stop"

$root = Split-Path -Parent $PSScriptRoot
$project = Join-Path $root "plugin\Exporter\dataderby-exporter.csproj"
$dist = Join-Path $root "dist"
$stageRoot = Join-Path $dist "stage"
$packageName = "dataderby-exporter-$Version"
$stage = Join-Path $stageRoot $packageName
$zip = Join-Path $dist "$packageName.zip"
$sha = "$zip.sha256"

dotnet build $project -c $Configuration --nologo -v:minimal
if ($LASTEXITCODE -ne 0) { throw "dotnet build failed with exit code $LASTEXITCODE" }

$dll = Join-Path $root "plugin\Exporter\bin\$Configuration\dataderby-exporter.dll"
if (-not (Test-Path $dll)) { throw "Built plugin not found: $dll" }

if (Test-Path $stageRoot) { Remove-Item $stageRoot -Recurse -Force }
New-Item -ItemType Directory -Force $stage | Out-Null

$pluginDir = Join-Path $stage "BepInEx\plugins\dataderby-exporter"
New-Item -ItemType Directory -Force $pluginDir | Out-Null
Copy-Item $dll (Join-Path $pluginDir "dataderby-exporter.dll") -Force
Copy-Item (Join-Path $root "README.md") (Join-Path $stage "README.md") -Force
Copy-Item (Join-Path $root "CHANGELOG.md") (Join-Path $stage "CHANGELOG.md") -Force

if (Test-Path $zip) { Remove-Item $zip -Force }
if (Test-Path $sha) { Remove-Item $sha -Force }

Compress-Archive -Path (Join-Path $stage "*") -DestinationPath $zip -CompressionLevel Optimal
$hash = (Get-FileHash $zip -Algorithm SHA256).Hash.ToLowerInvariant()
"$hash  $packageName.zip" | Set-Content $sha -Encoding ascii
Remove-Item $stageRoot -Recurse -Force

Write-Output "Package: $zip"
Write-Output "SHA256:  $hash"
