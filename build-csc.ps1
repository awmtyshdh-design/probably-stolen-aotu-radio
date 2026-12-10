param(
    [string]$GameDir = "",
    [switch]$NoInstall
)

# Build AotuRadio.dll without the .NET SDK.
#
# 两个编译器：
#   - 内置的 .NET Framework csc.exe（/langversion:5）只能编纯 mod 代码；
#   - SharpJaad 的 AAC 解码器需要 C# 7.3 + unsafe，所以改用 Roslyn 的 csc.exe。
#     Roslyn 从 NuGet 拉一次后缓存到 %LOCALAPPDATA%\AotuRadioBuild，之后离线可用。
#
# 编译前先执行 tools\fetch-thirdparty.ps1 拉取 third_party\SharpJaad.AAC。
#
# Usage:
#   .\build-csc.ps1
#   .\build-csc.ps1 -GameDir "D:\Steam\steamapps\common\Probably Stolen"
#   .\build-csc.ps1 -NoInstall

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

# ---------------------------------------------------------------- Roslyn

$roslynVersion = '4.11.0'
$cacheRoot = Join-Path $env:LOCALAPPDATA 'AotuRadioBuild'
$roslynDir = Join-Path $cacheRoot "roslyn-$roslynVersion"
$csc = Join-Path $roslynDir 'tasks\net472\csc.exe'

if (-not (Test-Path -LiteralPath $csc)) {
    Write-Output "Roslyn not cached, downloading $roslynVersion ..."
    New-Item -ItemType Directory -Force -Path $cacheRoot | Out-Null
    $nupkg = Join-Path $cacheRoot "roslyn-$roslynVersion.nupkg"
    $zip = Join-Path $cacheRoot "roslyn-$roslynVersion.zip"
    Invoke-WebRequest -Uri "https://www.nuget.org/api/v2/package/Microsoft.Net.Compilers.Toolset/$roslynVersion" -OutFile $nupkg -UseBasicParsing
    Copy-Item -LiteralPath $nupkg -Destination $zip -Force
    Expand-Archive -LiteralPath $zip -DestinationPath $roslynDir -Force
    Remove-Item -LiteralPath $zip -Force
}
if (-not (Test-Path -LiteralPath $csc)) { throw "csc.exe not found after download: $csc" }

# ---------------------------------------------------------------- 引用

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
    if (Test-Path -LiteralPath $p) { $refs += "/r:`"$p`"" } else { Write-Warning "missing reference: $n" }
}

$outDir = Join-Path $here 'build'
if (-not (Test-Path -LiteralPath $outDir)) { New-Item -ItemType Directory -Path $outDir | Out-Null }
$dll = Join-Path $outDir 'AotuRadio.dll'

# ---------------------------------------------------------------- 源文件

$sources = @()
$sources += Get-ChildItem -LiteralPath (Join-Path $here 'src') -Filter *.cs | Select-Object -ExpandProperty FullName

# 第三方 AAC 解码器（MIT），整目录编进同一个 DLL，运行时不需要额外程序集
$tp = Join-Path $here 'third_party\SharpJaad.AAC'
if (Test-Path -LiteralPath $tp) {
    $sources += Get-ChildItem -LiteralPath $tp -Recurse -Filter *.cs | Select-Object -ExpandProperty FullName
} else {
    throw "third_party\SharpJaad.AAC missing (run tools\fetch-thirdparty.ps1 first)"
}
Write-Output ("sources: {0} files ({1} from third_party)" -f $sources.Count, ($sources.Count - (Get-ChildItem -LiteralPath (Join-Path $here 'src') -Filter *.cs).Count))

$dataFile = Join-Path $here 'data\channels.json'
if (-not (Test-Path -LiteralPath $dataFile)) { throw "data\channels.json missing: $dataFile" }

# 像素风封面：data\covers\c_<id>.png 一起编进 DLL，运行时按站名找资源
$coverRes = @()
$coverDir = Join-Path $here 'data\covers'
if (Test-Path -LiteralPath $coverDir) {
    foreach ($f in Get-ChildItem -LiteralPath $coverDir -Filter 'c_*.png') {
        $coverRes += "/resource:`"$($f.FullName)`",AotuRadio.covers.$($f.Name)"
    }
}
if ($coverRes.Count -eq 0) { Write-Warning 'no cover resources found under data\covers' }

# ---------------------------------------------------------------- 编译

$rsp = Join-Path $outDir 'build.rsp'
$lines = @(
    '/nologo',
    '/target:library',
    '/langversion:7.3',
    '/unsafe+',
    '/nostdlib+',
    '/optimize+',
    "/out:`"$dll`""
) + $refs +
    @("/resource:`"$dataFile`",AotuRadio.data.channels.json") +
    $coverRes +
    ($sources | ForEach-Object { "`"$_`"" })

Set-Content -LiteralPath $rsp -Value $lines -Encoding UTF8
& $csc "@$rsp"
if ($LASTEXITCODE -ne 0) { throw "csc failed" }
if (-not (Test-Path -LiteralPath $dll)) { throw "build output missing: $dll" }

Write-Output ("built: {0}  ({1:N0} bytes)" -f $dll, (Get-Item -LiteralPath $dll).Length)

if ($NoInstall) { return }

$dest = Join-Path $GameDir 'Mods\aotu_radio'
New-Item -ItemType Directory -Force -Path $dest | Out-Null
Copy-Item -LiteralPath $dll -Destination $dest -Force
Copy-Item -LiteralPath (Join-Path $here 'manifest.xml') -Destination $dest -Force
$dataDest = Join-Path $dest 'data'
New-Item -ItemType Directory -Force -Path $dataDest | Out-Null
Copy-Item -LiteralPath (Join-Path $here 'data\channels.json') -Destination $dataDest -Force
if (Test-Path -LiteralPath (Join-Path $here 'preview.png')) {
    Copy-Item -LiteralPath (Join-Path $here 'preview.png') -Destination $dest -Force
}

Write-Output "installed: $dest"
Get-ChildItem -LiteralPath $dest -Recurse -File | Select-Object FullName, Length | Format-Table -AutoSize | Out-String
