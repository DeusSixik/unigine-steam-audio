# Steam Audio for UNIGINE

Spatial audio for UNIGINE C# projects, built directly on [Steam Audio](https://valvesoftware.github.io/steam-audio/) — no FMOD or Wwise.

- 3D sound in headphones (HRTF)
- walls muffle sound, each material in its own way
- room reverb computed from actual room geometry
- sound travels around obstacles through doors and openings

Tested on UNIGINE 2.22 (single-precision coordinates), Windows x64, .NET 8.

## Installation

Download `SteamAudio.upackage` from the Releases page of this repository, then in UnigineEditor choose
**Packages → Import Package**, select the file, and click **Import Package**. That's all: the editor builds the components
and they appear in the list. Don't copy the `.upackage` into the project with a file manager, it won't be unpacked.

To update, import the newer package and choose to replace the duplicates, both assets and files, instead of keeping the existing ones.

<details>
<summary>Without the package</summary>

Close the editor and run this from the repository folder. The same command updates the plugin; any local edits to the
plugin's files in `data/steam_audio` will be overwritten.

```powershell
powershell -ExecutionPolicy Bypass -File install.ps1 "D:\MyProject"
```

</details>

Ship `rake_audio.dll`, `phonon.dll`, the `LICENSE` file, and the `licenses` folder with your built game. The package puts the last two into `docs/SteamAudio`.

## Quick start

1. Attach `SteamAudioManager` to any node. You need exactly one per world.
2. Attach `SteamAudioSource` to the node that should make sound and pick a file in `sound` (OGG, WAV, MP3, FLAC).
3. Attach `SteamAudioGeometry` to walls, buildings, and terrain, and pick a material.
4. To let sound travel through doors, place `SteamAudioProbes` around the building.

The listener is `Game.PlayerListener`, or the current camera if it is not set.

## Components

| Component            | What it does                                                                                                                                                    |
|----------------------|-----------------------------------------------------------------------------------------------------------------------------------------------------------------|
| `SteamAudioManager`  | Enables audio. Master volume, wall muffling (`wallMuffling`), reverb (`reverb`), obstacle pathing (`paths`).                                                      |
| `SteamAudioSource`   | Plays sound from the node. From code: `Play()`, `Play("path")`, `Stop()`, `IsPlaying`, `Visibility`, `PathLoudness`. Turn off `spatial` for wind and music.        |
| `SteamAudioGeometry` | Meshes and landscape of the node and its children block sound. Don't attach it to grass or trees.                                                                |
| `SteamAudioProbes`   | A box inside which sound searches for paths around obstacles. `show` draws it in game.                                                                           |

**Doors.** Enable the `movable` checkbox on `SteamAudioGeometry` and call `Rebuild()` about 10 times per second
while the door is moving.

**Pathing boxes.** Both the listener and the source must be inside some box. The floor should be inside it; keep the top
slightly below the ceiling. Load time grows quickly with the number of points: 1400 points took 0.3 s, 3600 points
almost 5 s. Keep it to 1500 points or fewer across all boxes; otherwise increase `spacing`.

**Reverb.** A room needs a floor, walls, and a ceiling with `SteamAudioGeometry`.

## Limitations

- Up to 128 simultaneous sounds; obstacle pathing is computed for the 16 nearest.
- Sounds are loaded fully into memory.
- Double-precision coordinate builds have not been tested.
- Windows x64 only.

## Repository layout

- `plugin/`: what gets installed into your project
- `native/`: C++ sources for `rake_audio.dll`
- `plugin/data/steam_audio/api/`: C# wrapper, works without UNIGINE too
- `demo/`: demo and self-test
- `external/`: Steam Audio 4.8.1, miniaudio 0.11.26, stb_vorbis

## Building from source

You need Visual Studio with C++, CMake 3.20+, and the .NET 8 SDK. The CMake build updates `rake_audio.dll` in `plugin/bin`.

```powershell
cmake -S native -B native/build -A x64
cmake --build native/build --config Release
dotnet build demo -c Release
```

Demo with headphones, and the self-test without them:

```powershell
dotnet run --project demo -c Release
dotnet run --project demo -c Release -- --selftest
```

### Making the package

UnigineEditor is the only tool that writes `.upackage` files:

1. Install the plugin into an empty project with `install.ps1`, and copy `LICENSE` and `licenses` to `docs/SteamAudio` there.
2. In the editor, right-click `data/steam_audio` in the Asset Browser and choose **Export As Package**.
3. With **Add External Files**, add `bin/phonon.dll`, `bin/rake_audio.dll`, and `docs/SteamAudio`. Check that both DLLs are in the list.
4. Click **Export Package**.

## License

MIT, see `LICENSE`.

## Third-party licenses

- Steam Audio, © Valve Corporation: `licenses/Apache-2.0.txt`; its bundled components: `licenses/steam-audio-third-party.md`
- miniaudio, © David Reid: `licenses/miniaudio.txt`
- stb_vorbis, © Sean Barrett: MIT or public domain, text at the end of `external/miniaudio/stb_vorbis.c`

This plugin is not affiliated with Valve or UNIGINE.