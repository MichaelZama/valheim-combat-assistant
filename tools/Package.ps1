# Builds the plugin against the local assemblies named in local.props and assembles a clean package in artifacts/.
# The package contains only CombatAssistant.dll: no Valheim, Unity, BepInEx or Harmony binaries.
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
if (-not (Test-Path (Join-Path $root 'local.props'))) { throw 'local.props missing: copy local.props.example to local.props (see README.md)' }
dotnet build (Join-Path $root 'src/CombatAssistant.Valheim/CombatAssistant.Valheim.csproj') -c Release
if ($LASTEXITCODE -ne 0) { throw 'build failed' }
$out = Join-Path $root 'artifacts/BepInEx/plugins/CombatAssistant'
if (Test-Path (Join-Path $root 'artifacts')) { Remove-Item -Recurse -Force (Join-Path $root 'artifacts') }
New-Item -ItemType Directory -Force $out | Out-Null
Copy-Item (Join-Path $root 'src/CombatAssistant.Valheim/bin/Release/netstandard2.1/CombatAssistant.dll') $out
$hash = (Get-FileHash (Join-Path $out 'CombatAssistant.dll') -Algorithm SHA256).Hash
Write-Output "Package: $out"
Write-Output "CombatAssistant.dll SHA-256: $hash"
