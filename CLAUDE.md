# Working on this repository

Jellyfin plugin (C#, `Jellyfin.Plugin.LiveSubtitles/`) that makes subtitles from the sound while someone watches Live TV, a movie or a show. Targets **Jellyfin 12 / .NET 10 only**, on Linux only. See README.md.

## How it works

- `Listening/Listener.cs` runs one loop per player. All of them share one `SpeechEngine`, one piece at a time, so the time that takes is the measure of how much more the server can do (`MostLoad`). `ServerLoad` reads how busy the graphics card or the processor is before the first one starts. When the card is too busy, or turns out to be too slow, the processor takes over if `ProcessorWhenBusy` is on (`ChooseAsync`, `SwitchAsync`; off by default, the maintainer's choice). `Conversions` first ends the same device's old conversion with burned-in subtitles of the same video: it isn't needed after the switch, but keeps the card at 100%.
- `FileSound` reads the video itself. `LiveSound` reads the HLS pieces that Jellyfin's ffmpeg writes for that player, found by its play session, so the times are the player's.
- `SpeechCutter` cuts in pauses; `SpeechWriter` listens again to what the model left out. Giving the model the words before as a prompt made it worse (measured).
- A channel plays right at its newest piece, so `client.js` goes back once by `Behind` (or holds the video when there's nothing to go back to yet).
- **In the player** (`client.js`): Jellyfin's `playbackManager` comes from its webpack modules (found by what the module contains, so it survives new ids). The menu entry keeps the chosen track's `data-id`, so Jellyfin does nothing with it itself. Subtitle Fixer adds an entry with the class `stf-sync` to the same menu.
- **With Subtitle Fixer** (kylerobi/jellyfin-plugin-subtitle-fixer, before: Subtitle Timing Fix; its ids, folder and lane keep the old name): `ModelStore` also looks in that plugin's folder, and waits for a download that is going on there; that plugin does the same with this one's folder. Both take turns on the graphics card through a semaphore in `AppDomain` data (`KyleRobi.SpeechGpuLane`). Keep these names, the file names and `runtimes/` the same in both. Changes to `SpeechEngine`, `ModelStore` and `AudioReader` usually belong in both.
- **Android TV app** (`AppProfile`, `AppText`): gets WebVTT over HLS, so the video isn't converted. Its request for one piece of text waits until the words are there. `AppProfile` adds the made-up format `livevtt` to the app's profile, because with `webvtt` Jellyfin would pick a whole file. Only for apps whose code shows that they turn such a track on by themselves and wait for it (`TakeText`). A channel's pieces of text mirror Jellyfin's own, and `LiveSound.Clock` puts them on the stream's clock.
- **Other apps with their own player** (`Apps/`): `AppTrack` adds a track to the media sources that no app can draw itself (external `dvbsub`), so Jellyfin always burns it in. `Pictures` replaces that input in ffmpeg's command by PNG pictures over a socket, 4 a second. The overlay waits for the next picture, so words are never late and nothing is made ahead of the player (`Ahead`). When ffmpeg's input ends, the video goes on without subtitles. Never make a subtitle file in advance: the maintainer doesn't want that. Only what someone watched or picked is kept.
- **Apps that load a file** (`Apps/AppFile.cs`: Neptune and SenPlayer, plus others once they ask for `Stream.dvbsub` while playing): they play every video themselves and never let the server convert. They get a made-up `srt` track; its request starts `Listener.MakeWhole` and is answered while the lines are made. The address needs no sign-in, so it only works for videos such an app was told about or is playing. The work stops 30 s after nobody waits for it or plays the video. `Listener.HelpAsync` (setting `ProcessorToo`) has the processor work from the end towards the graphics card. Whether Neptune and SenPlayer show lines before the file is complete isn't known.
- `Services/Synced.cs` (setting `OnlySyncedCount`) reads `checked.json` and `history.json` of Subtitle Fixer (folder `SubtitleTimingFix`): synced means that plugin checked, moved or matched the track. Its names for a track, `file` and `video#number`, must stay the same in both.
- `Services/Wanted.cs` (setting `OnlyWhenMissing`) decides whether a movie or show gets them offered at all: `AppTrack` for apps, `Missing/{id}` for `client.js`. Requests for the video itself always keep the track, or the numbers of what is playing would change.
- **Kept ones** (`Services/KeptStore.cs`, `Listening/Transcript.cs`): one `Transcript` per file and sound, shared by everyone who watches it, saved in `kept/` in the plugin's data folder. When it's complete there's an `.srt`, and `AppTrack` lists that instead of the made-up track. A request for a subtitle file doesn't say which sound is playing, so only the main sound gets one. Apps that would take it only in pieces (`Hls`) and aren't in `TakeText` still get it drawn (`NoFile`). `Listener.FillIn` listens to the last bit after someone stops.
- **Translating** (`Services/Translator.cs`, `Services/LanguageModel.cs`): on the processor only, with llama.cpp called directly (LLamaSharp's own library needs newer Microsoft.Extensions versions than Jellyfin has). The struct layouts in `LanguageModel` belong to exactly the files in `runtimes/translate/` (LLamaSharp.Backend.Cpu 1.1.2, AVX2 build); check them again when those change. Without AVX2 it's 15 times slower, so it's not offered. The prompt must keep the model's own special words, or it answers worse.
- `Viewer.Words` is what was heard, `Viewer.Shown` what people see (the same one when nothing is translated); everything that shows lines uses `Shown`. `Listener.TranslateAsync` translates groups of whole sentences (`Sentences`), up to 4 at once, ahead of the player. Without a graphics card it takes turns with the speech model. `Wanted.Language` decides into which language; a request for a subtitle file has no user, so `AppFile.LanguageFor` finds out who was offered it.
- The file `translation-busy` is there while the translation model is loaded for the first time, so a crash turns translating off until an administrator tries again.
- For a channel, `ChannelSound` opens the same address as Jellyfin's ffmpeg: the HLS pieces can't be used, because they wait for the words. Jellyfin numbers no streams (-1) of some channels, hence `NoVideo` in `Pictures`.
- Jellyfin empties its transcode folder when `TranscodeManager` is created, which can be after the first channel was opened. `EarlyStart` creates it earlier.
- Apps that show the server's web page are listed in `AppTrack.WithWebPage`. Others that do get both, so `client.js` takes the extra track out of the menu.
- `GpuChoice` keeps a "busy" file, so a driver crash that takes Jellyfin down turns the graphics card off.
- **No AVX2** (common in virtual machines): only `libggml-cpu` of the Vulkan build needs it, so `SpeechEngine.WithoutAvx2` loads that file from the NoAvx build. Test with `DOTNET_EnableAVX2=0`.
- Jellyfin's API leaves out null values, so in the web files test with `!x`, not `x === null`.
- **whisper.cpp can end the whole process** (a failed WHISPER_ASSERT takes Jellyfin down, no exception): timing words (DTW) in under 0.16 s of audio does. `SpeechEngine` avoids it with a single segment, a word limit and a minimum clip length; keep all three. After changing whisper.cpp or these options, run hundreds of clips through it.
- Jellyfin's Docker image has no libgomp (shipped in `runtimes/`), and its Vulkan loader and Intel/AMD drivers are in `/usr/lib/jellyfin-ffmpeg/lib`.
- No Windows native libraries in the zip: Jellyfin tries to load every `.dll` it finds.

## Test builds before pull requests

The maintainer tests every change on their own server **before** a PR is opened, through the beta catalog (no zip files):
1. Commit on the working branch and push. **Don't open a PR yet.**
2. Ask the maintainer, then push the same commit to `beta`. The workflow publishes `beta-<version>` and adds it to `manifest-beta.json` (KyleRobi Beta catalog). Tell them the version and what to test.
3. Open the PR only after they confirm it works.

Test builds are numbered `<latest release>.<100 + commit count>` (`0.1.0.<n>` before the first release).

## Testing

- The settings page follows the other plugins: tabs, cards, short texts, a longer explanation in `.lsub-more` (becomes an (i) popup), and a Save bar that stays in view.
- Docker `jellyfin/jellyfin:latest` with the build output in `/config/plugins/LiveSubtitles_<v>/`, alone and next to Subtitle Fixer. For Live TV, an M3U tuner with a small server that loops a video with ffmpeg is enough.
- `LIVESUBTITLES_TEST_MODELS` replaces the address the speech and translation models come from. `LIVESUBTITLES_TEST_VULKAN=1` uses Vulkan without a graphics card (Mesa's llvmpipe, far too slow for real use).
- `LIVESUBTITLES_TEST_LOAD` is a file with a number from 0 to 1 that replaces how busy the server is, or two of them: the card and the processor.
- Without a graphics card, test with the tiny model and 4 threads, and nothing else running: transcoding on the processor and a browser already take much of it.

## Releases

- v0.x are betas; v1.0.0 is the first production release.
- Releases happen after the PR is merged, from the latest `main`, with the **Publish release** button, only after asking the maintainer and getting a yes each time:
  `gh api -X POST repos/kylerobi/jellyfin-plugin-live-subtitles/actions/workflows/build.yml/dispatches -f ref=main -f 'inputs[release_version]=X.Y.Z' -f 'inputs[changelog]=What changed, for people updating'`
- Never delete or recreate a release after the workflow ran; never edit `manifest.json` by hand except to remove a broken entry or reword a changelog. A release's version can't be reused.
- After any beta or release, refresh the catalog: `gh api -X POST repos/kylerobi/jellyfin-plugin-repo/actions/workflows/update-catalog.yml/dispatches -f ref=main`.
- Changelogs are for users, in plain words (`Changelog:` lines in commit messages; `Changelog: none` to skip).

## Tabs and Menus notice

The settings page starts with a notice that asks for the Tabs and Menus plugin (`needsTabsAndMenus`). Every plugin of the catalog has the same block; its source is `docs/needs-tabs-and-menus.html` in jellyfin-plugin-tabs-and-menus. Change it there first, then copy it. A production release with it has to come after Tabs and Menus 2.1.0 is in production.
