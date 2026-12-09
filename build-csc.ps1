param(
    [string]$GameDir = "",
    [switch]$NoInstall
)

# Build AotuRadio without the .NET SDK, using the C# compiler that ships with Windows
# (.NET Framework 4.x csc.exe) and the game's own Managed assemblies as references.
# Usage:
#   .\build-csc.ps1
#   .\build-csc.ps1 -GameDir "D:\Steam\steamapps\common\Probably Stolen"

$ErrorActionPreference = 'Stop'
$here = Split-Path -Parent $MyInvocation.MyCommand.Path

if (-not $GameDir) {
    $candidates = @(
        "C:\Program Files (x86)\Steam\steamapps\common\Probably Stolen",
        "D:\Steam\steamapps\common\Probably Stolen",
        "D:\SteamLibrary\steamapps\common\Probably Stolen",
        "E:\SteamLibrary\steamapps\common\Probably Stolen"
    )
    foreach ($c in $candidates) { if (Test-Path -LiteralPath $c) { $GameDir = $c; break } }
}
if (-not $GameDir -or -not (Test-Path -LiteralPath $GameDir)) {
    throw "Game folder not found. Pass -GameDir '<path to Probably Stolen>'"
}

$managed = Join-Path $GameDir 'Probably Stolen_Data\Managed'
if (-not (Test-Path -LiteralPath $managed)) { throw "Managed folder not found: $managed" }

$csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
if (-not (Test-Path -LiteralPath $csc)) { throw "csc.exe not found: $csc" }

$refNames = @(
    'mscorlib.dll', 'netstandard.dll', 'System.dll', 'System.Core.dll',
    'Assembly-CSharp.dll', 'UnityEngine.dll', 'UnityEngine.CoreModule.dll',
    'UnityEngine.JSONSerializeModule.dll', 'UnityEngine.AudioModule.dll',
    'UnityEngine.InputLegacyModule.dll', 'UnityEngine.VideoModule.dll',
    'UnityEngine.UnityWebRequestModule.dll', 'UnityEngine.UnityWebRequestAudioModule.dll',
    'UnityEngine.UI.dll', 'UnityEngine.IMGUIModule.dll', 'UnityEngine.ImageConversionModule.dll',
    'UnityEngine.TextRenderingModule.dll', 'UnityEngine.UIModule.dll',
    'UnityEngine.PhysicsModule.dll', 'Unity.TextMeshPro.dll'
)
$refs = @()
foreach ($n in $refNames) {
    $p = Join-Path $managed $n
    if (Test-Path -LiteralPath $p) { $refs += "/r:$p" } else { Write-Warning "missing reference: $n" }
}

$outDir = Join-Path $here 'build'
if (-not (Test-Path -LiteralPath $outDir)) { New-Item -ItemType Directory -Path $outDir | Out-Null }
$dll = Join-Path $outDir 'AotuRadio.dll'

$sources = Get-ChildItem -LiteralPath (Join-Path $here 'src') -Filter *.cs | Select-Object -ExpandProperty FullName
$dataFile = Join-Path $here 'data\channels.json'
if (-not (Test-Path -LiteralPath $dataFile)) { throw "data\channels.json missing: $dataFile" }

# covers: data\covers\c_<id>.png are embedded alongside channels.json
$coverRes = @()
$coverDir = Join-Path $here 'data\covers'
if (Test-Path -LiteralPath $coverDir) {
    foreach ($f in Get-ChildItem -LiteralPath $coverDir -Filter 'c_*.png') {
        $coverRes += "/resource:$($f.FullName),AotuRadio.covers.$($f.Name)"
    }
}
if ($coverRes.Count -eq 0) { Write-Warning 'no cover resources found under data\covers' }

& $csc /noconfig /nologo /target:library /langversion:5 "/out:$dll" /nostdlib+ $refs `
    "/resource:$dataFile,AotuRadio.data.channels.json" $coverRes $sources
if ($LASTEXITCODE -ne 0) { throw "csc failed" }
if (-not (Test-Path -LiteralPath $dll)) { throw "build output missing: $dll" }

if ($NoInstall) { Write-Output "built: $dll"; return }

$dest = Join-Path $GameDir 'Mods\aotu_radio'
New-Item -ItemType Directory -Force -Path $dest | Out-Null
Copy-Item -LiteralPath $dll -Destination $dest -Force
Copy-Item -LiteralPath (Join-Path $here 'manifest.xml') -Destination $dest -Force
$dataDest = Join-Path $dest 'data'
New-Item -ItemType Directory -Force -Path $dataDest | Out-Null
Copy-Item -LiteralPath (Join-Path $here 'data\channels.json') -Destination $dataDest -Force

Write-Output "installed: $dest"
Get-ChildItem -LiteralPath $dest -Recurse -File | Select-Object FullName, Length | Format-Table -AutoSize | Out-String
