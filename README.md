# Live Subtitles

A Jellyfin plugin that makes subtitles from the sound while someone watches. It's for Live TV, movies and shows that have no subtitles.

- **In the video player.** People pick **Live Subtitles** in the player's subtitle menu, also when a video has no subtitles.
- **On your own server.** Speech is turned into text on the graphics card (Intel, NVIDIA or AMD) or the processor. The sound is never sent anywhere.
- **About 100 languages.** The subtitles are in the language that is spoken.
- **Doesn't overload the server.** When it's too busy, people are told that these subtitles aren't available at this time.

## What to expect

- **They have mistakes.** Names and unclear speech often go wrong. For movies and shows, people first see a warning that these subtitles can be less accurate and can slow down their stream, and that other subtitles are the better choice.
- **Live TV plays about 12 seconds behind the broadcast** with them on, so the words are there in time.
- They aren't saved.
- They only show in Jellyfin's web client and in apps built on it.

## Requirements

- Jellyfin 12 on Linux (x64 or arm64), which includes the Docker image.
- A graphics card is recommended. A fast processor can do it for a few people at a time.

## Install

1. In Jellyfin, open **Dashboard → Plugins → Repositories → +**, name it `KyleRobi Beta` and add this URL:
   ```
   https://raw.githubusercontent.com/kylerobi/jellyfin-plugin-repo/main/manifest-beta.json
   ```
2. Install **Live Subtitles** from the catalog and restart Jellyfin.
3. Reload the web client, play something and open the subtitle menu.

## Settings

Under **Dashboard → Live Subtitles**:

| Setting | What it does |
| --- | --- |
| Offer them for Live TV, for movies and shows | Both on by default. |
| Speech model | How well words are recognized, and how much work it is. **Automatic** uses one that is there already, or else the recommended one. It's downloaded from huggingface.co the first time (75, 142 or 466 MB) and checked against its published checksum. |
| Turn speech into text on | The graphics card if there is one, or the processor only. |
| Not available when the server is this busy | 85% by default. NVIDIA and AMD cards tell how busy they are. For Intel cards, only what Jellyfin itself does with the card can be read; other programs show in how fast the card is. |
| Processor threads | 0 uses half of them, and at most 4. |

People are also told that they aren't available when one more viewer would be too much for the server, or when it can't keep up later on.

### With Subtitle Timing Fix

[Subtitle Timing Fix](https://github.com/kylerobi/jellyfin-plugin-subtitle-timing-fix) moves existing subtitles to the right time and uses the same speech models. With both installed, a model is only downloaded once, and they take turns on the graphics card. Neither needs the other.

### Graphics card

The speech engine uses Vulkan, which works with Intel, NVIDIA and AMD cards. In Docker, Jellyfin needs the same access as for transcoding:

- **Intel and AMD:** pass `/dev/dri` to the container. The drivers are part of Jellyfin's ffmpeg package.
- **NVIDIA:** use the NVIDIA runtime with `NVIDIA_DRIVER_CAPABILITIES=all`. The usual `compute,video,utility` leaves Vulkan out.

Without a usable card, or if its driver fails, the processor does the work. If a driver ever takes Jellyfin down, the plugin notices after the restart and stops using the card until you press **Try the graphics card again**.

## Build

`./build.sh` builds with the .NET SDK image into `dist/`. Copy the three DLLs and the `runtimes` folder into `plugins/Live Subtitles_<version>/`.

## Included software

- [whisper.cpp](https://github.com/ggml-org/whisper.cpp) and [Whisper.net](https://github.com/sandrohanea/whisper.net) 1.9.1 (MIT): the speech engine. `runtimes/` holds the unchanged Linux files of the Whisper.net.Runtime, Whisper.net.Runtime.NoAvx and Whisper.net.Runtime.Vulkan packages.
- [Silero VAD](https://github.com/snakers4/silero-vad) v6.2.0 (MIT): the voice detector.
- libgomp from GCC (GPL 3 with the GCC Runtime Library Exception), which Jellyfin's Docker image doesn't have.

The plugin itself is licensed under the [GPL 3](LICENSE).
