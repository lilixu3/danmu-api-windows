param(
  [Parameter(Mandatory=$true)][string]$NodeModulesDirectory,
  [switch]$Validate
)
# @dan-uni/dan-any 3.4.1/3.4.2/3.6.6 npm tarballs ship without the legacy subpaths that
# pre-1.22 cores import (./adapters and ./core/main/pure). The v3 package is installed
# alongside @dan-uni/dan-any-ext-ass 2.2.3, whose nested @dan-uni/dan-any 2.3.9 still
# owns the legacy entry points. Add the two compat forwarders and expose them in
# package.json exports so old and new cores keep working; fail closed when either side
# of the layout is missing, unexpected, or has drifted.
# ASCII-only on purpose: PowerShell 5.1 decodes BOM-less scripts with the system ANSI codepage.
$ErrorActionPreference = 'Stop'

$modules = [IO.Path]::GetFullPath($NodeModulesDirectory)
if (-not (Test-Path -LiteralPath $modules -PathType Container)) { throw ('Missing node_modules directory: ' + $modules) }

$v3Dir = Join-Path $modules '@dan-uni\dan-any'
$v3Package = Join-Path $v3Dir 'package.json'
$legacyDir = Join-Path $modules '@dan-uni\dan-any-ext-ass\node_modules\@dan-uni\dan-any'
$legacyPackage = Join-Path $legacyDir 'package.json'

if (-not (Test-Path -LiteralPath $v3Package -PathType Leaf)) { throw ('Missing @dan-uni/dan-any package: ' + $v3Package) }
if (-not (Test-Path -LiteralPath $legacyPackage -PathType Leaf)) { throw ('Missing legacy @dan-uni/dan-any under dan-any-ext-ass: ' + $legacyPackage) }

$v3 = Get-Content -LiteralPath $v3Package -Raw | ConvertFrom-Json
if ($v3.name -ne '@dan-uni/dan-any' -or $v3.version -notin @('3.4.1', '3.4.2', '3.6.6')) {
  throw ('Unexpected @dan-uni/dan-any version: ' + $v3.version)
}
if (-not $v3.exports) { throw 'Missing @dan-uni/dan-any exports object' }
$legacy = Get-Content -LiteralPath $legacyPackage -Raw | ConvertFrom-Json
if ($legacy.name -ne '@dan-uni/dan-any' -or $legacy.version -ne '2.3.9') {
  throw ('Unexpected legacy @dan-uni/dan-any version: ' + $legacy.version)
}
foreach ($required in @(
  (Join-Path $legacyDir 'dist\adapters.mjs'),
  (Join-Path $legacyDir 'dist\core\main\pure.mjs')
)) {
  if (-not (Test-Path -LiteralPath $required -PathType Leaf)) { throw ('Legacy dan-any entry is missing: ' + $required) }
}

$exports = @{
  './adapters' = './compat/adapters.mjs'
  './core/main/pure' = './compat/pure.mjs'
}
$compatDir = Join-Path $v3Dir 'compat'
$files = @{
  'adapters.mjs' = "export * from '../../dan-any-ext-ass/node_modules/@dan-uni/dan-any/dist/adapters.mjs';`n"
  'pure.mjs' = "export * from '../../dan-any-ext-ass/node_modules/@dan-uni/dan-any/dist/core/main/pure.mjs';`n"
}
$utf8 = New-Object Text.UTF8Encoding($false)

if ($Validate) {
  foreach ($name in $files.Keys) {
    $path = Join-Path $compatDir $name
    if (-not (Test-Path -LiteralPath $path -PathType Leaf)) { throw ('Missing dan-any compat bridge: ' + $path) }
    $bytes = [IO.File]::ReadAllBytes($path)
    $expected = $utf8.GetBytes($files[$name])
    if ($bytes.Length -ne $expected.Length) { throw ('Unexpected dan-any compat bridge bytes: ' + $path) }
    for ($i = 0; $i -lt $bytes.Length; $i++) {
      if ($bytes[$i] -ne $expected[$i]) { throw ('Unexpected dan-any compat bridge bytes: ' + $path) }
    }
  }
  foreach ($key in $exports.Keys) {
    $actual = $v3.exports.PSObject.Properties[$key]
    if (-not $actual -or $actual.Value -ne $exports[$key]) { throw ('Missing or unexpected dan-any compat export: ' + $key) }
  }
  Write-Output ('dan-any compat bridge verified: ' + $compatDir)
  return
}

New-Item -ItemType Directory -Path $compatDir -Force | Out-Null
foreach ($name in $files.Keys) {
  [IO.File]::WriteAllText((Join-Path $compatDir $name), $files[$name], $utf8)
}
$changed = $false
foreach ($key in $exports.Keys) {
  $actual = $v3.exports.PSObject.Properties[$key]
  if ($actual) {
    if ($actual.Value -ne $exports[$key]) { throw ('Unexpected existing dan-any export: ' + $key + ' = ' + $actual.Value) }
    continue
  }
  $v3.exports | Add-Member -NotePropertyName $key -NotePropertyValue $exports[$key]
  $changed = $true
}
if ($changed) {
  $serialized = $v3 | ConvertTo-Json -Depth 100
  [IO.File]::WriteAllText($v3Package, $serialized + "`n", $utf8)
}
Write-Output ('dan-any compat bridge written: ' + $compatDir)
