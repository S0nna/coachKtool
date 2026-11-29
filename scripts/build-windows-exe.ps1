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
Push-Location $repoRoot
try {
  New-Item -ItemType Directory -Path "dist" -Force | Out-Null
  & $nodeCommand.Source --build-sea "scripts/sea-config.json"
  if ($LASTEXITCODE -ne 0) {
    throw "Node.js failed to build CoachKtool.exe."
  }
} finally {
  Pop-Location
}

$outputPath = Join-Path $repoRoot "dist\CoachKtool.exe"
if (-not (Test-Path -LiteralPath $outputPath)) {
  throw "The build completed without creating dist\CoachKtool.exe."
}
Write-Host "Created $outputPath"
