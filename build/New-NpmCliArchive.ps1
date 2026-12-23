# Input is the verified, open Node distribution ZIP. Keep package paths relative to npm/.
param([Parameter(Mandatory=$true)]$Archive, [Parameter(Mandatory=$true)][string]$Prefix,
      [Parameter(Mandatory=$true)][string]$Destination)
$ErrorActionPreference='Stop'
$seen=New-Object 'System.Collections.Generic.HashSet[string]' ([StringComparer]::OrdinalIgnoreCase)
$out=[IO.Compression.ZipFile]::Open($Destination,[IO.Compression.ZipArchiveMode]::Create)
try {
  foreach($entry in $Archive.Entries){
    if(-not $entry.FullName.StartsWith($Prefix,[StringComparison]::Ordinal) -or -not $entry.Name){continue}
    $name=$entry.FullName.Substring($Prefix.Length)
    if($name -match '(^|/)(\.{1,2}|)(/|$)|[\\:]' -or -not $seen.Add($name)){throw "Unsafe or duplicate npm entry: $name"}
    $copy=$out.CreateEntry($name,[IO.Compression.CompressionLevel]::Optimal)
    $copy.LastWriteTime=$entry.LastWriteTime
    $inputStream=$entry.Open()
    try { $target=$copy.Open(); try { $inputStream.CopyTo($target) } finally { $target.Dispose() } }
    finally { $inputStream.Dispose() }
  }
  foreach($file in 'package.json','bin/npm-cli.js','lib/cli.js','LICENSE','node_modules/@npmcli/arborist/package.json'){
    if(-not $seen.Contains($file)){throw "Official Node archive lacks npm/$file"}
  }
  $reader=New-Object IO.StreamReader($Archive.GetEntry($Prefix+'package.json').Open())
  try { $package=$reader.ReadToEnd() | ConvertFrom-Json } finally { $reader.Dispose() }
  if($package.name -cne 'npm' -or $package.version -cne '10.9.8'){throw 'Official npm version mismatch'}
  Write-Output ('Bundled npm '+$package.version+' files='+$seen.Count)
} finally { $out.Dispose() }
