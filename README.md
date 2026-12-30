# Live Subtitles

A Jellyfin plugin that makes subtitles from the sound while someone watches. It's for Live TV, movies and shows that have no subtitles.

- **In the video player.** People pick **Live Subtitles** in the player's subtitle menu, also when a video has no subtitles.
- **On your own server.** Speech is turned into text on the graphics card (Intel, NVIDIA or AMD) or the processor. The sound is never sent anywhere.
- **About 100 languages, translated if needed.** When someone wants subtitles in another language than the one that is spoken, they're translated, on your own server too.
- **Doesn't overload the server.** When it's too busy, people are told that these subtitles aren't available at this time.

## What to expect

- **They have mistakes.** Names and unclear speech often go wrong. For movies and shows, people first see a warning that these subtitles can be less accurate and can slow down their stream, and that other subtitles are the better choice.
- **Live TV plays about 12 seconds behind the broadcast** with them on, so the words are there in time.
- **Those of movies and shows are kept for the next time.** See below.
- **For most TV apps, the server converts the video while they're on.** See below.

## In your own language

When a video or channel is in another language than the person wants, the subtitles are translated:

- **Into which language:** the preferred subtitle language in each person's Jellyfin settings (**Settings → Subtitles**). If they have none, it's the server's own metadata language.
- **Between about 80 languages.** For others, the subtitles stay in the language that is spoken.
- **How good it is** depends most on how well the speech was understood: clear speech in a film or the news comes out well, but a word that was heard wrong is translated wrong too. For foreign speech, the **Most accurate** speech model is worth it if your server is fast enough.
- **What it needs:** a processor with AVX2 (most since 2013, or any arm64 one), a one-time download of 1.3 GB, and about 2 GB of memory while someone uses it. It runs on the processor and leaves the graphics card alone. Two minutes after the last use, the memory is free again.
- **It takes longer.** Live TV plays 2 to 6 seconds further behind the broadcast. A whole subtitle file for apps such as Neptune takes several minutes for an episode.
- Translations are kept for the next time as well, one per language.
- In a virtual machine, AVX2 is often hidden. The processor type "host" shows it.

You can turn it off in the settings. Then they're in the language that is spoken.

## TV apps and other apps

Jellyfin's web client and the apps built on it draw the subtitles over the video themselves. Apps with a player of their own get one more subtitle track, **Live Subtitles (may be inaccurate)**:

| App | How it gets the words | The video |
| --- | --- | --- |
| Jellyfin for Android TV (also on Google TV and Fire TV) | As text, a few seconds at a time | Stays as it is |
| Neptune, SenPlayer and others that play every video themselves | As a finished subtitle file, made when it's picked | Stays as it is |
| Most others, such as those for Apple TV, Roku and Samsung | Drawn into the picture | Converted by the server, which takes more of the graphics card or processor |

- The name of the track says when it's translated: **Live Subtitles in English (translated, may be inaccurate)**.
- Nothing is made in advance: only when someone turns them on.
- It takes a few seconds longer to start or to go somewhere else in the video.
- If the words aren't there in time, the video goes on without them for a moment.
- Every app that can play a video the server converts, and lists the subtitle tracks the server has, should work.
- **Apps that only take a finished file** list the track as **Make subtitles from the sound**. When someone picks it, the plugin listens to the whole movie or episode as fast as the server can, and sends the lines as they're made. With a fast graphics card that takes about a minute for an episode and a few minutes for a movie. It isn't confirmed yet whether Neptune and SenPlayer show the first lines right away or only when the file is complete. If nothing shows, pick the track again a little later. It's made once and then kept. Live TV isn't possible in these apps. Another app that works this way is recognized when someone picks the track in it: it can take a second try the first time.
- People who aren't allowed to have videos converted don't see the track.
- The words are drawn with the fonts on the server. Jellyfin's Docker image has none for Hindi and Thai, among others.

## Kept for the next time

What was heard in a movie or episode is kept, so the same sound isn't listened to twice:

- **Partly heard:** those words are there at once, and the plugin only listens to the rest.
- **Completely heard:** it's a normal subtitle file from then on. Apps that load such files show it without having the video converted, and people who aren't allowed to have videos converted can use it too. This goes for a video's main sound; other languages keep working as before.
- When someone stops after at least 80%, for example at the credits, the plugin listens to what is missing right away, unless the server is busy.
- People who watch the same movie at the same time share the work.
- When a video file is replaced, or you choose a more accurate speech model, they're made again.
- They're kept in the plugin's own folder, not next to your videos, and take about 0.2 MB per movie. The settings page can delete them all. Live TV isn't kept.

## Not confirmed yet

These parts were tested with programs that ask the server for the same things as the apps, not with the apps and devices themselves:

- **Neptune and SenPlayer:** whether they show lines while the file is still being made, and whether they wait long enough for a translated one.
- **Jellyfin for Android TV, and the apps that get the words drawn into the picture** (Apple TV, Roku, Samsung and others).
- **Speed on real graphics cards** from NVIDIA and AMD, and **arm64** servers.

If something doesn't work in your app, please [open an issue](https://github.com/kylerobi/jellyfin-plugin-live-subtitles/issues) with the app's name and version.

## Requirements

- Jellyfin 12 on Linux (x64 or arm64), which includes the Docker image.
- A graphics card is recommended. A fast processor can do it for a few people at a time.

## Install

1. In Jellyfin, open **Dashboard → Plugins → Repositories → +**, name it `KyleRobi` and add this URL:
   ```
   https://raw.githubusercontent.com/kylerobi/jellyfin-plugin-repo/main/manifest.json
   ```
2. Install **Live Subtitles** from the catalog and restart Jellyfin.
3. Reload the web client, play something and open the subtitle menu.

**Tabs and Menus:** Live Subtitles is meant to run together with [Tabs and Menus](https://github.com/kylerobi/jellyfin-plugin-tabs-and-menus). If that plugin is missing, the settings page offers to install it; if you still have Custom Tabs, it offers to replace it and keeps your tabs and settings. Live Subtitles works without it too.

## Settings

Under **Dashboard → Live Subtitles**:

| Setting | What it does |
| --- | --- |
| **General** | |
| When a movie or show already has subtitles | When to show Live Subtitles, in every player: only if there are no subtitles in the person's language (the default), only if there are no **synced** subtitles in it, or always. The language is the preferred subtitle language in each person's Jellyfin settings. If they have none, it's the server's own metadata language, or the spoken one when translating is off. Forced subtitles, ones for signs and songs, and ones without a language don't count. Synced means that [Subtitle Fixer](#with-subtitle-fixer) found them on time or moved them to the right time. |
| Live TV, Movies and shows | Where people can use them. Both on by default. |
| TV apps and other apps too | On by default. Adds the subtitle track described above. |
| Keep them for the next time | On by default. See above. |
| **Speech and translation** | |
| Speech model | How well words are recognized, and how much work it is. **Automatic** uses one that is there already, or else the recommended one. It's downloaded from huggingface.co the first time (75, 142 or 466 MB) and checked against its published checksum. |
| Translate them into the person's language | On by default. See above. |
| **Performance** | |
| Turn speech into text on | The graphics card if there is one, or the processor only. |
| Use the processor when the graphics card is too busy | Off by default. For example while Jellyfin converts a 4K video on the card. |
| Use both together for whole subtitle files | Off by default. For apps that only take a finished file: it's ready sooner, but the processor is busy during that time. |
| Processor threads | 0 uses half of them, and at most 4. |
| Not available from this load | 85% by default. NVIDIA and AMD cards tell how busy they are. For Intel cards, only what Jellyfin itself does with the card can be read; other programs show in how fast the card is. |

People are also told that they aren't available when one more viewer would be too much for the server, or when it can't keep up later on.

### With Subtitle Fixer

[Subtitle Fixer](https://github.com/kylerobi/jellyfin-plugin-subtitle-fixer) (before: Subtitle Timing Fix) moves existing subtitles to the right time and uses the same speech models. With both installed, a model is only downloaded once, and they take turns on the graphics card. Live Subtitles can also show up only when there are no subtitles that Subtitle Fixer has synced. Neither needs the other.

### Graphics card

The speech engine uses Vulkan, which works with Intel, NVIDIA and AMD cards. In Docker, Jellyfin needs the same access as for transcoding:

- **Intel and AMD:** pass `/dev/dri` to the container. The drivers are part of Jellyfin's ffmpeg package.
- **NVIDIA:** use the NVIDIA runtime with `NVIDIA_DRIVER_CAPABILITIES=all`. The usual `compute,video,utility` leaves Vulkan out.

Without a usable card, or if its driver fails, the processor does the work. If a driver ever takes Jellyfin down, the plugin notices after the restart and stops using the card until you press **Try the graphics card again**.

## Build

`./build.sh` builds with the .NET SDK image into `dist/`. Copy the three DLLs and the `runtimes` folder into `plugins/Live Subtitles_<version>/`.

## Included software

- [whisper.cpp](https://github.com/ggml-org/whisper.cpp) and [Whisper.net](https://github.com/sandrohanea/whisper.net) 1.9.1 (MIT): the speech engine. `runtimes/` holds the unchanged Linux files of the Whisper.net.Runtime, Whisper.net.Runtime.NoAvx and Whisper.net.Runtime.Vulkan packages.
- [llama.cpp](https://github.com/ggml-org/llama.cpp) (MIT): runs the translation model. `runtimes/translate/` holds the unchanged Linux files of the LLamaSharp.Backend.Cpu 1.1.2 package (the AVX2 build for x64).
- [Hy-MT3 1.8B](https://huggingface.co/tencent/Hy-MT3-1.8B-GGUF) by Tencent (Apache 2.0): the translation model. It isn't part of the plugin; it's downloaded when it's first needed and checked against its checksum.
- [Silero VAD](https://github.com/snakers4/silero-vad) v6.2.0 (MIT): the voice detector.
- libgomp from GCC (GPL 3 with the GCC Runtime Library Exception), which Jellyfin's Docker image doesn't have.

The plugin itself is licensed under the [GPL 3](LICENSE).
