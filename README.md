# Deep Space Radio: Probably Aotu Universe

An in-game radio for **Probably Stolen**. It brings a Chinese podcast network (Aotu Universe / 凹凸宇宙)
into the game as a radio you can tune while you play.

- 8 public shows, 1,300+ episodes, browsed by cover art → episode list → search / paging
- `F7` opens the window; the window is draggable and remembers its position
- Streaming playback: first sound in 1–2 s, no pre-download of the whole episode
- Resumes where the player stopped, after a game restart
- "Refresh episode list" button that re-syncs from the network and caches locally

Mod id: `aotu_radio` · Author: AWMTYSHDH · Built against `0.46` (0.46D)

---

## Why this repository exists

The mod works, but it uses one capability the guide marks **deprecated**: `native`,
for audio decoding only. This repository is here so that the request in the next section
can be read against real code rather than a description.

Everything else stays inside the rules: no Harmony patches, no `Process`, no `OpenURL`,
no computed-name reflection, no bundled third-party DLLs, data through `ModData`,
asset loading through embedded resources.

---

## The problem: AAC cannot be decoded at runtime on Windows

The podcast host serves two kinds of audio:

| Format | Episodes | Notes |
| --- | --- | --- |
| `.mp3` | 891 | plain MP3, fine |
| `.lrn.m4a` | 420 | AAC in an MP4 container, no MP3 counterpart on the CDN (probing `/uploads/<date>/<hash>.mp3` returns 404) |

Windows Unity cannot decode the second kind at runtime:

- `AudioType.ACC` is documented as *"Unity doesn't natively support this format."*
- `AudioType.AUDIOQUEUE`, the only streaming type that handles AAC, is iOS/macOS only.
- `UnityWebRequestMultimedia.GetAudioClip` waits for the **entire file** before it is
  playable — these episodes are ~40 MB, so a player would wait minutes after every click.
  Measured here: the request timed out at 110 s before finishing the download.

Editor import handles `.m4a` fine, but that is build-time re-encoding into a bundled
AudioClip — not runtime streaming from a URL.

So the mod decodes with **Windows Media Foundation** (`mfplat.dll` / `mfreadwrite.dll`):
the reader is opened on the URL, PCM is pulled into a ring buffer on a background
coroutine, and pushed into an `AudioClip` created with `AudioClip.Create(..., stream: true)`.
That yields first sound in 1–2 s and seeking that works. It also means four `DllImport`
entry points and a handful of `Marshal` calls — which is exactly what `native` means.

---

## The ask

Either of these would let the mod ship without `native`:

1. **A streaming audio entry point in `ModHelper`.**
   Something like `ModHelper.CreateAudioStream(url)` returning a handle with
   `Play / Pause / Seek(seconds) / Volume / Position / Duration / Dispose`.
   The game can carry the platform decoder itself; the mod side stays fully managed.
   This is not specific to this mod — any future mod that plays online audio needs it.

2. **An exception path for `native` scoped to audio decoding.**
   The surface is small and auditable: four imports (`MFStartup`, `MFCreateSourceReaderFromURL`,
   `MFCreateMediaType`, reader `ReadSample` / `SetCurrentPosition`), no filesystem, no network,
   no process control. Source is right here in `src/MfAudio.cs` (≈500 lines).

Happy to reshape the code around whatever interface you prefer, and to write the tests and docs.

---

## How it is built

```
src/ModEntry.cs      IMod entry, config, key bind, self-test hooks, resume lookup
src/RadioTicker.cs   per-frame driver: hotkey polling, pump sync results, timer
src/RadioData.cs     data model (Station / Episode), embedded JSON load
src/RadioWindow.cs   CustomUI window: show picker grid, episode list, player bar
src/RadioPlayer.cs   playback state machine, seek, resume persistence
src/MfAudio.cs       Media Foundation source reader → PCM ring buffer  (native)
src/RadioSync.cs     runtime episode sync over UnityWebRequest + coroutines
src/CoverCache.cs    embedded 320×320 cover textures
src/MiniJson.cs      small JSON reader (JsonUtility cannot parse this payload)
```

Build is a plain `csc` call (C# 5, no .NET SDK required):

```powershell
.\build-csc.ps1 -GameDir "D:\Steam\steamapps\common\Probably Stolen"
```

It compiles `src/*.cs` against the game's managed assemblies, embeds `data/channels.json`
and `data/covers/*.png` as resources, and copies the DLL + manifest into `Mods\aotu_radio\`.

`tools/build-data.ps1` regenerates `data/channels.json` and the covers from the network.

### What is *not* in this repository

Podcast audio, cover art and the episode snapshot are third-party content, so they are
not committed. The code fetches all of it at runtime; `tools/build-data.ps1` rebuilds the
embedded snapshot if you want a compilable tree.

---

## manifest

```xml
<Capabilities>
  <Capability>network</Capability>   <!-- episode list + audio CDN -->
  <Capability>native</Capability>    <!-- Media Foundation, audio decode only -->
</Capabilities>
```

No other capability is triggered by the code.

---

## License

MIT — see [LICENSE](LICENSE). Read it, question it, reuse it.
