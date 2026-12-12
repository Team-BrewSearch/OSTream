# OSTream
[![Ask DeepWiki](https://img.shields.io/badge/Ask%20DeepWiki-Team--BrewSearch%2FOSTream-blue)](https://deepwiki.com/Team-BrewSearch/OSTream)

OSTream is a desktop client for [KHInsider](https://downloads.khinsider.com/), a site that hosts video game soundtracks. It browses the catalog, streams tracks, and downloads albums to disk. It runs on Windows and Linux and is built with Avalonia and .NET 10.

## Features

### Browse

- Album lists from KHInsider: Latest additions, Top 40, Most favorited, and New & popular.
- Search the KHInsider catalog by name.
- Album pages with cover art, platform tags, and related albums.

### Listen

- Stream FLAC, MP3, OGG Vorbis, and WAV tracks in the app.
- Play, pause, seek, shuffle, and repeat.
- A play queue that can insert tracks next or append them.
- System media controls: MPRIS on Linux and the media overlay on Windows.

### Download

- Download whole albums, single tracks, or playlists.
- Pick a preferred format. When an album lacks it, OSTream falls back to an available one.
- Saves the album cover next to the tracks.
- Downloads three tracks at a time and skips files that are already complete, so a stopped download resumes where it left off.

### Library

- Favorites, playlists, and the last 100 played tracks.
- Light, dark, and system themes.
- Discord Rich Presence shows the current track when Discord is running.

### Scrobble

- Optional [ListenBrainz](https://listenbrainz.org/) scrobbling, including now playing updates.
- Connect with your user token in Settings, then pause or resume scrobbling without disconnecting.
- Listens are matched to MusicBrainz recordings and releases so ListenBrainz gets the right artist, cover art, and links.
- Listens that cannot be sent are queued on disk and retried, up to 500 unsent listens. When the queue is full, the oldest listen is discarded and will not be retried.

## Keyboard shortcuts

| Key | Action |
|---|---|
| Space | Play or pause |
| Left / Right | Seek 5 seconds |
| Shift+Left / Shift+Right | Previous or next track |
| Shift+Up / Shift+Down | Volume |
| M | Mute |
| S | Shuffle |
| R | Cycle repeat mode |
| Q | Show or hide the side panel |
| / or Ctrl+K | Search |
| Alt+Left / Alt+Right | Back or forward |

## Build

Install the [.NET 10 SDK](https://dotnet.microsoft.com/download). On Linux, also install OpenAL Soft from your distribution (`libopenal1` on Debian and Ubuntu, `openal` on Arch, `openal-soft` on Fedora). Windows builds bundle it.

Run from source:

```bash
cd src
dotnet run --project Frontend/OSTream.Frontend.csproj
```

Publish single-file builds for win-x86, win-x64, linux-x64, and linux-arm64 into `src/publish/`:

```bash
cd src
./publish.sh
```

The script asks which systems to publish (enter numbers, e.g. `1 3`, or leave blank/0 for all). Each selected system's binaries are then compressed, with max compression, into its own `.7z` archive named after that system's folder (e.g. `src/publish/win-x64.7z`); the original per-system folders are removed.

## Data

Settings, the library, and logs live in the `OSTream` folder under the user's application data directory (`~/.config/OSTream` on Linux, `%APPDATA%\OSTream` on Windows). Set `KHI_CONFIG_DIR` to use another folder. Logs are in its `logs` folder; `ostream.1.log` is the previous session.

The ListenBrainz token is stored in `settings.json`, and listens waiting to be sent are kept in `listenbrainz.json`.

## License

See [LICENSE](LICENSE).
