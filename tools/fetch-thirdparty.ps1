# 拉取 third_party\SharpJaad.AAC（AAC-LC 解码内核，MIT）
#
# 解码器源码 72 个 .cs / 约 1.3 MB，不随仓库分发，编译前跑一次这个脚本即可：
#
#     .\tools\fetch-thirdparty.ps1
#
# 它从 GitHub 取 jimm98y/SharpJaad 的 main 分支包，只把 src\SharpJaad.AAC
# 解到 third_party\SharpJaad.AAC，顺手复制 LICENSE。之后就能直接跑 build-csc.ps1。

$ErrorActionPreference = 'Stop'

$here = Split-Path -Parent (Split-Path -Parent $MyInvocation.MyCommand.Path)
$dest = Join-Path $here 'third_party\SharpJaad.AAC'

if (Test-Path -LiteralPath $dest) {
    $n = (Get-ChildItem -LiteralPath $dest -Recurse -Filter *.cs).Count
    Write-Output "already present: $dest ($n .cs)"
    return
}

$tmp = Join-Path $env:TEMP ('sharpjaad-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Force -Path $tmp | Out-Null

$tgz = Join-Path $tmp 'src.tar.gz'
Write-Output 'downloading SharpJaad ...'
Invoke-WebRequest -Uri 'https://codeload.github.com/jimm98y/SharpJaad/tar.gz/refs/heads/main' -OutFile $tgz -UseBasicParsing

tar -xzf $tgz -C $tmp
if ($LASTEXITCODE -ne 0) { throw 'tar failed (需要 Windows 10 1803+ 自带的 tar.exe)' }

$found = Get-ChildItem -LiteralPath $tmp -Directory |
    ForEach-Object { Join-Path $_.FullName 'src\SharpJaad.AAC' } |
    Where-Object { Test-Path -LiteralPath $_ } |
    Select-Object -First 1
if (-not $found) { throw 'archive 里找不到 src\SharpJaad.AAC' }

New-Item -ItemType Directory -Force -Path (Split-Path -Parent $dest) | Out-Null
Copy-Item -LiteralPath $found -Destination $dest -Recurse -Force

$license = Get-ChildItem -LiteralPath $tmp -Recurse -Filter 'LICENSE*' | Select-Object -First 1
if ($license) {
    Copy-Item -LiteralPath $license.FullName -Destination (Join-Path $here 'third_party\SharpJaad.LICENSE.txt') -Force
}

Remove-Item -LiteralPath $tmp -Recurse -Force
$count = (Get-ChildItem -LiteralPath $dest -Recurse -Filter *.cs).Count
Write-Output "done: $dest ($count .cs)"
