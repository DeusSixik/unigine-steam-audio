# Steam Audio для UNIGINE

Объёмный звук для C#-проектов UNIGINE на чистом [Steam Audio](https://valvesoftware.github.io/steam-audio/), без FMOD и
Wwise.

- 3D-звук в наушниках (HRTF)
- стены глушат звук, у каждого материала по-своему
- эхо комнат, посчитанное по их геометрии
- звук обходит препятствия через двери и проёмы

Проверено на UNIGINE 2.22 (обычная точность координат), Windows x64, .NET 8.

## Установка

Закройте редактор и выполните в этой папке:

```powershell
powershell -ExecutionPolicy Bypass -File install.ps1 "D:\MyProject"
```

Скрипт копирует три DLL в `bin`, компоненты в `data/steam_audio` и добавляет ссылку на `RakeAudio.dll` в `.csproj`.
Обновление ставится той же командой; свои правки в `data/steam_audio/*.cs` при этом затрутся.

Потом откройте проект в редакторе, и компоненты появятся в списке. С готовой игрой нужно отдавать `RakeAudio.dll`,
`rake_audio.dll`, `phonon.dll`, файл `LICENSE` и папку `licenses`.

## Быстрый старт

1. На любой узел повесьте `SteamAudioManager`. Он нужен один на мир.
2. На узел, который звучит, повесьте `SteamAudioSource` и выберите файл в `sound` (OGG, WAV, MP3, FLAC).
3. На стены, дома и рельеф повесьте `SteamAudioGeometry` и выберите материал.
4. Чтобы звук шёл через двери, поставьте вокруг здания `SteamAudioProbes`.

Слушатель: `Game.PlayerListener`, а если он не задан, текущая камера.

## Компоненты

| Компонент            | Что делает                                                                                                                                           |
|----------------------|------------------------------------------------------------------------------------------------------------------------------------------------------|
| `SteamAudioManager`  | Включает звук. Общая громкость, глушение стен (`wallMuffling`), эхо (`reverb`), обход препятствий (`paths`).                                         |
| `SteamAudioSource`   | Играет звук из узла. Из кода: `Play()`, `Play("путь")`, `Stop()`, `IsPlaying`, `Visibility`, `PathLoudness`. Для ветра и музыки выключите `spatial`. |
| `SteamAudioGeometry` | Меши и ландшафт узла и его детей мешают звуку. Не вешайте на траву и деревья.                                                                        |
| `SteamAudioProbes`   | Коробка, внутри которой звук ищет обход. `show` рисует её в игре.                                                                                    |

**Двери.** Включите у `SteamAudioGeometry` галочку `movable` и вызывайте `Rebuild()`, пока дверь двигается, примерно 10
раз в секунду.

**Коробки обхода.** И слушатель, и источник должны быть внутри какой-нибудь коробки. Пол должен попадать внутрь, верх
лучше держать чуть ниже потолка. Время загрузки быстро растёт с числом точек: 1400 точек считались 0,3 с, 3600 точек
почти 5 с. Держите до 1500 на все коробки, иначе увеличьте `spacing`.

**Эхо.** Комнате нужны пол, стены и потолок с `SteamAudioGeometry`.

## Ограничения

- До 128 звуков сразу, обход препятствий считается для 16 ближайших.
- Звук загружается в память целиком.
- Сборка с двойной точностью координат не проверялась.
- Только Windows x64.

## Что где лежит

- `plugin/`: то, что ставится в проект
- `native/`: исходники `rake_audio.dll` на C++
- `csharp/RakeAudio/`: обёртка для C#, работает и без UNIGINE
- `csharp/Demo/`: демо и самопроверка
- `external/`: Steam Audio 4.8.1, miniaudio 0.11.26, stb_vorbis

## Сборка из исходников

Нужны Visual Studio с C++, CMake 3.20+ и .NET 8 SDK. Обе команды обновляют DLL в `plugin/bin`.

```powershell
cmake -S native -B native/build -A x64
cmake --build native/build --config Release
dotnet build csharp/Demo -c Release
```

Демо в наушниках и проверка без них:

```powershell
dotnet run --project csharp/Demo -c Release
dotnet run --project csharp/Demo -c Release -- --selftest
```

## Лицензия

Код плагина: MIT, см. `LICENSE`. Чужой код внутри сохраняет свои лицензии:

- Steam Audio, © Valve Corporation: `licenses/Apache-2.0.txt`, её составные части: `licenses/steam-audio-third-party.md`
- miniaudio, © David Reid: `licenses/miniaudio.txt`
- stb_vorbis, © Sean Barrett: MIT или общественное достояние, текст в конце `external/miniaudio/stb_vorbis.c`

Плагин не связан с Valve и UNIGINE.
