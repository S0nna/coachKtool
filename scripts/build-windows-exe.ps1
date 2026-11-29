$ErrorActionPreference = "Stop"

$nodeCommand = Get-Command node.exe -ErrorAction SilentlyContinue
if (-not $nodeCommand) {
  throw "Node.js 26.9 or newer is required. Install the Windows x64 LTS release from https://nodejs.org/en/download/."
}

$nodeVersionText = (& $nodeCommand.Source --version).Trim()
if ($LASTEXITCODE -ne 0 -or $nodeVersionText -notmatch '^v(\d+)\.(\d+)\.(\d+)$') {
  throw "Could not read the installed Node.js version."
}
$nodeVersion = [version]($nodeVersionText.Substring(1))
if ($nodeVersion -lt [version]"26.9.0") {
  throw "Node.js 26.9 or newer is required for the built-in single-executable builder. Found $nodeVersionText."
}

$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot "..")).Path
$dotnetCommand = Get-Command dotnet.exe -ErrorAction SilentlyContinue
if (-not $dotnetCommand) {
  throw ".NET 10 SDK is required to build the tray application. Install it from https://dotnet.microsoft.com/download/dotnet/10.0."
}
$sdkList = (& $dotnetCommand.Source --list-sdks) -join "`n"
if ($LASTEXITCODE -ne 0 -or $sdkList -notmatch '(^|\n)10\.') {
  throw ".NET 10 SDK is required to build the tray application."
}

Push-Location $repoRoot
try {
  New-Item -ItemType Directory -Path "dist" -Force | Out-Null
  & $nodeCommand.Source --build-sea "scripts/sea-config.json"
  if ($LASTEXITCODE -ne 0) {
    throw "Node.js failed to build the local service executable."
  }

  $serviceExecutable = Join-Path $repoRoot "dist\CoachKtool-Service.exe"
  $publishDirectory = Join-Path $repoRoot "dist\tray-publish"
  $project = "windows-tray\CoachKtool.Tray.csproj"
  $nugetConfig = "scripts\NuGet.Config"
  & $dotnetCommand.Source restore $project --runtime win-x64 --configfile $nugetConfig "-p:ServiceExecutable=$serviceExecutable"
  if ($LASTEXITCODE -ne 0) {
    throw ".NET failed to restore the tray app's build dependencies."
  }
  & $dotnetCommand.Source publish $project --configuration Release --runtime win-x64 --self-contained true --no-restore --output $publishDirectory "-p:PublishSingleFile=true" "-p:IncludeNativeLibrariesForSelfExtract=true" "-p:ServiceExecutable=$serviceExecutable"
  if ($LASTEXITCODE -ne 0) {
    throw ".NET failed to publish the CoachKtool tray application."
  }
  Copy-Item -LiteralPath (Join-Path $publishDirectory "CoachKtool.exe") -Destination (Join-Path $repoRoot "dist\CoachKtool.exe") -Force
} finally {
  Pop-Location
}

$outputPath = Join-Path $repoRoot "dist\CoachKtool.exe"
if (-not (Test-Path -LiteralPath $outputPath)) {
  throw "The build completed without creating dist\CoachKtool.exe."
}
Write-Host "Created $outputPath"
