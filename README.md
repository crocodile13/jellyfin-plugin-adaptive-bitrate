<p align="center"><img src="assets/logo.svg" width="120" alt="Adaptive Bitrate logo"></p>

<h1 align="center">Adaptive Bitrate for Jellyfin</h1>

<p align="center">
  <a href="https://github.com/crocodile13/jellyfin-plugin-adaptive-bitrate/actions/workflows/ci.yml"><img alt="CI" src="https://github.com/crocodile13/jellyfin-plugin-adaptive-bitrate/actions/workflows/ci.yml/badge.svg"></a>
  <a href="https://github.com/crocodile13/jellyfin-plugin-adaptive-bitrate/actions/workflows/integration.yml"><img alt="Integration" src="https://github.com/crocodile13/jellyfin-plugin-adaptive-bitrate/actions/workflows/integration.yml/badge.svg"></a>
  <img alt="Jellyfin 12.2 to 12.4" src="https://img.shields.io/badge/Jellyfin-12.2%E2%80%9312.4-00a4dc">
  <a href="LICENSE"><img alt="GPL-3.0" src="https://img.shields.io/badge/license-GPL--3.0-blue"></a>
</p>

<p align="center"><b>English</b> · <a href="README.fr.md">Français</a></p>

Quality that follows the network, without a cut. Jellyfin measures the connection once, when playback starts, and then streams a single quality: when the network weakens (Wi-Fi in another room, a train, a busy evening), the picture stops to buffer, or playback restarts at a lower quality. This plugin puts a **real quality ladder** in every HLS stream Jellyfin serves, so the player steps down when the network weakens and back up when it recovers — on its own, without restarting.

## How it works

- When Jellyfin builds an HLS playlist, I add lower qualities under the one it chose, always down to 700 kb/s, in regular steps (each at least half the bitrate above, 4 at most), with a picture size that fits the bitrate.
- **Each quality is produced by Jellyfin itself**, with the same audio track, the same subtitles (burned-in ones too) and the same playback session: only the bitrate and picture size change.
- **The player switches by itself**: hls.js in the browser, ExoPlayer on Android, AVPlayer on Apple devices. It loads and buffers the new quality *before* switching, at a segment boundary: no cut, no restart, the sound and subtitles go on.
- **A quality nobody uses costs nothing**: it is only encoded when a player switches to it, and Jellyfin stops the previous encoding as soon as the new one starts.
- The adaptive stream instead of direct play when the network has little margin (automatic): the video is copied as is while the network keeps up, and only transcoded when the player steps down.
- **The server protects itself** (on by default): when it can no longer keep up, a new playback gets Jellyfin's normal behaviour, as without the plugin. A cap on simultaneous encodes (automatic from the processor), no ladder while an encode falls behind real time, a circuit breaker after failed encodes, a short ladder when only one slot is left, disk space checked. Each measure can be turned off on its own; a playback already started is never touched. The player picks its quality; the server only measures.
- **Diagnostic overlay** (off by default): during playback in the browser, the quality downloaded, the bitrate actually received, the buffer, the picture displayed, dropped frames and the latest changes.

Every switch is checked on a real Jellyfin in CI, on the segments themselves (the next quality starts exactly where the previous one ended, on a key frame, with the same audio) and in Google Chrome with the network throttled during playback.

## Installation

**Jellyfin 12.2 to 12.4**.

1. Dashboard → Plugins → Repositories → add `https://raw.githubusercontent.com/crocodile13/jellyfin-plugin-adaptive-bitrate/main/manifest.json`.
2. Catalogue → **Adaptive Bitrate** → Install, then restart Jellyfin.
3. Dashboard → **Adaptive Bitrate**: it works as is; the page shows recent playbacks and their quality changes.

## Settings

| Setting | Default | What it does |
|---|---|---|
| Players concerned | outside the local network | the local network is almost always enough; "all" helps with weak Wi-Fi or powerline |
| Lower qualities offered | 4 | how many qualities under the starting one (0 = none) |
| Maximum gap between two qualities | 0.5 | each quality has at least this share of the bitrate above; the ladder always reaches the minimum |
| Minimum video bitrate | 700 kb/s | no quality below |
| Higher qualities offered | 0 | above the starting quality, when the network improves (never beyond the file; exceeds the player's own limit) |
| Adaptive stream instead of direct play | automatic | direct play when the player announces at least twice the file's bitrate (margin adjustable), the adaptive stream (video copied as is, transcoded only when the player steps down) when the margin is tight; direct play kept when the transcode folder lacks room. Videos only |
| Server protection | on | cap on simultaneous encodes (0 = automatic: one per two and a half cores without hardware acceleration, none by count with it), encode falling behind, circuit breaker (3 failures in 5 min: 10 min without a ladder), short ladder near the cap, disk space; one checkbox per measure |
| Diagnostic overlay | off | administrators only, or everyone |
| Excluded apps | none | apps that keep Jellyfin's stream as is |

More in the [wiki](https://github.com/crocodile13/jellyfin-plugin-adaptive-bitrate/wiki).

## Limits

- Live TV is left as is (opening a live stream is slow; Jellyfin does the same).
- A file played directly (not through HLS) has a single quality. In automatic mode, direct play is only kept when the network has room to spare.
- The adaptive stream writes the video into Jellyfin's transcode folder. With a small folder, turn on "Delete segments" and "Throttle transcodes" in Jellyfin's transcoding settings; the status box says how many adaptive playbacks the folder can hold at once.
- A player that ignores the qualities of an HLS playlist keeps the first one, as before.

## Contributing

Bug reports and ideas are welcome ([issues](https://github.com/crocodile13/jellyfin-plugin-adaptive-bitrate/issues)); see [CONTRIBUTING.md](CONTRIBUTING.md). I review and merge pull requests.

## AI

I build this plugin with Claude Code (Anthropic). I decide what goes in, I review every change, and CI plus the integration test on a real Jellyfin check each one.

## License

GPL-3.0.
