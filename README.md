# 深空电台：可能是凹凸宇宙

《Probably Stolen（深空当铺）》的游戏内电台 mod。把凹凸宇宙 8 个公开电台的 1300+ 期节目接进游戏，按 F7 打开窗口就能听。

## 特性

- 8 档电台、共 1311 期（mp3 891 / m4a 420），封面网格选台
- 按标题搜索 + 分页（每页 7 条），列表里高亮正在播的那一期（▶ + 深绿底）
- mp3 边下边播：缓存冷的节目两三秒出声，后台下完自动无缝换成完整文件
- m4a 走纯托管 AAC 解码，不依赖任何系统编解码器
- 关掉游戏再打开，自动从上次听到的位置续播（超过 15 天作废）
- 游戏内可刷新节目表（直连官方接口），结果缓存在 ModData
- 窗口可拖动，位置会记住；底部文字进度条 + 时间 / 时长 / 标题

## 能力声明

manifest 只声明 `network`。**没有 `native`**。

0.9.0 及以前用 Windows Media Foundation 解 AAC，但游戏从 2026-12-10 起拒绝激活带 native 的 mod。0.9.1 把这条路整体换掉：mp4 解容器、AAC 解码、流式拉数据全部改成托管代码，mod 里不再有任何平台调用。

## 目录结构

```
AotuRadio/
├─ manifest.xml          模组声明（id / 版本 / 能力）
├─ build-csc.ps1         用 Roslyn csc 直接编译，不需要 .NET SDK
├─ src/                  本 mod 源码（10 个 .cs）
├─ third_party/          SharpJaad.AAC 解码内核（需先跑 tools 脚本）
├─ tools/                fetch-thirdparty.ps1
└─ data/                 channels.json + 8 张封面（编进 DLL）
```

`third_party/SharpJaad.AAC`（72 个 .cs，约 1.3 MB）不随仓库分发，编译前拉一次：

```powershell
.\tools\fetch-thirdparty.ps1
```

## 编译

需要游戏本体（拿 UnityEngine 系列引用）。

```powershell
.\tools\fetch-thirdparty.ps1          # 仅第一次
.\build-csc.ps1                       # 编译并安装到 Mods\aotu_radio
.\build-csc.ps1 -NoInstall            # 只编译
.\build-csc.ps1 -GameDir "D:\Steam\steamapps\common\Probably Stolen"
```

编译器用 NuGet 上的 Roslyn csc（一次下载后缓存在 `%LOCALAPPDATA%\AotuRadioBuild`），因为内置的 .NET Framework csc 只能给到 C# 5，而解码器需要 7.3 + `unsafe`。

## 两个播放后端

### mp3（891 期）

早期直接用 `UnityWebRequestMultimedia.GetAudioClip` + `streamAudio`，但那要等整个响应结束才能 `Play()`，一期 78 MB 的节目冷启动要等半分钟以上。

现在改用自定义 `FileSink : DownloadHandlerScript` 直接把响应体写进 `<key>.part`，攒够 3 MB（或 25 秒超时）就 `File.Copy` 一份 `<key>.live.mp3` 用 `file://` 开声；后台继续把剩下的下完、`File.Move` 成正式缓存名；快放到临时文件尾部时 `SwapToFull()` 换完整文件，位置不回读 `source.time`（换 clip 当帧它还是 0）。

实测：70 MB 的一期首段 3.1 MB / 4.02 秒出声。

### m4a（420 期，包含 2026 年全部新节目）

- `Mp4Aac.cs`：手写 box 解析，从 moov → trak → mdia(`hdlr == 'soun'`) → minf → stbl 里取 stsd/mp4a/esds/ASC、stsz、stco/co64、stsc、stts，展开成逐帧绝对偏移
- `AacAudio.cs`：HTTP Range 按 256 KB 块拉流，首包 1 MB 拿下 moov，播放期间按 120 秒前置量补块；解码结果进 12 秒环形缓冲，`AudioClip.Create(stream: true)` 的 PCM 回调从环里取
- 渐进播放：`Position` 按音频线程真正取走的采样计，而不是解码进度，否则进度条会超前
- seek 往前退两帧，消掉 AAC 的 MDCT 重叠窗口

实测解码约 34 倍实时（每帧 0.68 ms），流式开声 2.7 秒左右。

## 数据

`data/channels.json` 由凹凸宇宙的 `itemsByCast` 接口抓取，只保留 `is_vip == 0` 的公开台：

```json
{"generated":"...","source":"...","stations":[
  {"id":15,"name":"...","about":"...","cover":"...",
   "episodes":[{"t":"标题","d":"2025-03-09","s":3588,"u":"https://...mp3","f":"mp3","p":0,"vip":0}]}
]}
```

`f` 是 `mp3` / `m4a`，`s` 是秒数。这份 json 和 8 张封面都编进 DLL 当嵌入资源，所以 mod 文件夹少个文件也不会挂。

运行时点「刷新节目表」会重新打接口，结果写 `ModData\aotu_radio\channels.cache.json`，下次启动优先用它。

## 已知限制

- 只处理普通 M4A（`ftyp` 后紧跟 `moov`），分片 MP4 / 多音轨 / 编辑列表不支持
- 同一个 CDN 地址在不同时间可能返回不同版本的音频（实测过同一期两个日期），缓存里存的哪版算哪版
- 节目表同步是串行拉的（8 个请求），全失败时只提示“同步失败”，不影响已缓存的列表

## 许可

本 mod 代码 MIT。`third_party/SharpJaad.AAC` 来自 [jimm98y/SharpJaad](https://github.com/jimm98y/SharpJaad)，MIT，许可证附在 `third_party/SharpJaad.LICENSE.txt`。

音频与节目信息版权归凹凸宇宙及各主播所有，本 mod 只做播放器，不包含任何音频文件。
