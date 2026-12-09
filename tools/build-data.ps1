# 从抓取到的官方 App 原始 JSON 生成 mod 用的 data/channels.json
# 输入：apk/stations.json（36 个电台元数据） + apk/raw/cast_<id>.json（每台全部单集）
# 范围：只保留主播台 is_vip == 0 的公开电台；单集上的 is_vip 保留为 vip 字段（列表打 ◆）
#
# 为什么不用原来的 CSV：CSV 里的「时长」列是 time_str，超过 1 小时是 h:mm:ss（01:11:05），
# 旧脚本只认 m:ss，导致 558 期时长被写成 0（游戏里显示 00:00）。这里直接取秒数字段 time。

$ErrorActionPreference = 'Stop'

$root = 'C:\Users\13744\Doubao\chats\2026-12-09\new-chat'
$stationsJson = Join-Path $root 'apk\stations.json'
$rawDir = Join-Path $root 'apk\raw'
$outDir = Join-Path $root 'AotuRadio\data'
$out = Join-Path $outDir 'channels.json'

if (-not (Test-Path -LiteralPath $outDir)) { New-Item -ItemType Directory -Path $outDir | Out-Null }

$metaRaw = Get-Content -LiteralPath $stationsJson -Raw -Encoding UTF8 | ConvertFrom-Json
$meta = @{}
$public = New-Object System.Collections.ArrayList
foreach ($s in $metaRaw.data.data) {
    $meta[[int]$s.id] = $s
    if ([int]$s.is_vip -eq 0) { [void]$public.Add([int]$s.id) }
}

$list = New-Object System.Collections.ArrayList
foreach ($id in $public) {
    $file = Join-Path $rawDir ("cast_{0}.json" -f $id)
    if (-not (Test-Path -LiteralPath $file)) { Write-Warning "missing $file"; continue }

    $j = Get-Content -LiteralPath $file -Raw -Encoding UTF8 | ConvertFrom-Json
    $items = @($j.data.items.data)

    $eps = New-Object System.Collections.ArrayList
    foreach ($it in $items) {
        $url = [string]$it.play_url
        if (-not $url) { continue }
        $fmt = 'mp3'
        if ($url -match '\.m4a($|\?)') { $fmt = 'm4a' }
        [void]$eps.Add([pscustomobject]@{
            t   = [string]$it.name
            d   = [string]$it.pubdate
            s   = [int]$it.time
            u   = $url
            f   = $fmt
            p   = [long]$it.play_count
            vip = $(if ([int]$it.is_vip -eq 1) { 1 } else { 0 })
        })
    }

    $m = $meta[$id]
    $about = ''
    if ($m) { $about = ([string]$m.desc) -replace '\s+', ' ' }
    if ($about.Length -gt 140) { $about = $about.Substring(0, 140) }

    [void]$list.Add([pscustomobject]@{
        id       = $id
        name     = $(if ($m) { [string]$m.name } else { '' })
        about    = $about
        cover    = $(if ($m) { [string]$m.image } else { '' })
        episodes = @($eps)
    })
}

$sorted = @($list | Sort-Object { ($_.episodes | Measure-Object -Property p -Sum).Sum } -Descending)

$obj = [pscustomobject]@{
    generated = '2026-12-09'
    source    = 'api.aotuyuzhou.com'
    stations  = $sorted
}

$json = $obj | ConvertTo-Json -Depth 6 -Compress
[System.IO.File]::WriteAllText($out, $json, (New-Object System.Text.UTF8Encoding($false)))

$total = ($sorted | ForEach-Object { $_.episodes.Count } | Measure-Object -Sum).Sum
$zero = ($sorted | ForEach-Object { $_.episodes } | Where-Object { $_.s -le 0 }).Count
$hours = [math]::Round((($sorted | ForEach-Object { $_.episodes } | Measure-Object -Property s -Sum).Sum) / 3600, 1)
Write-Output ("stations={0} episodes={1} zeroDuration={2} hours={3} bytes={4}" -f $sorted.Count, $total, $zero, $hours, (Get-Item -LiteralPath $out).Length)
$sorted | ForEach-Object { Write-Output ("  {0,-4} {1,-16} {2,5} eps" -f $_.id, $_.name, $_.episodes.Count) }
