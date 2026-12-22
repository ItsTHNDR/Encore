<p align="center">
  <img src="screenshots/logo.png" width="110" alt="Encore">
</p>

<h1 align="center">Encore</h1>

<p align="center">Instant replay and screen recorder that never turns itself off.</p>

<p align="center">
  <img src="screenshots/home.png" width="860" alt="Home">
</p>

## Use
Run `Encore.exe`. It sits in the tray and starts with Windows.

| Key | What it does |
|---|---|
| `Ctrl+F10` | **Save replay**: the last minutes, as far back as you set it (15 seconds to 20 minutes) |
| `Ctrl+F9` | **Record**: from now until you press it again |
| `Ctrl+F8` | **Pause** the recording. Instant Replay keeps going |
| `Ctrl+F11` | **Screenshot** of the monitor your mouse is on |
| `Ctrl+F7` | **Mute your mic** in clips. Discord still hears you |

Change any of them in **Keybinds**, mouse buttons work too.

- **Clips** go to `Videos\Encore`, in a folder per game or app. With nothing maximized they go to `Desktop`. Settings can move them, or split replays, recordings and screenshots.
- **Editor**: trim, crop, mute, set the volume of the game, Discord and your mic on their own, or shrink a clip to fit Discord. Saving asks: replace the original or make a copy.
- **Other monitors** can be recorded too, each in its own file with its own settings.

Needs Windows 11 and an Nvidia graphics card.

## Screenshots
<table>
  <tr>
    <td><img src="screenshots/clips.png" alt="Clips"></td>
    <td><img src="screenshots/editor.png" alt="Editor"></td>
  </tr>
  <tr>
    <td align="center"><b>Clips</b></td>
    <td align="center"><b>Editor</b></td>
  </tr>
  <tr>
    <td><img src="screenshots/keys.png" alt="Keybinds"></td>
    <td><img src="screenshots/recording.png" alt="Recording"></td>
  </tr>
  <tr>
    <td align="center"><b>Keybinds</b></td>
    <td align="center"><b>Recording</b></td>
  </tr>
</table>

## Good to know
- It never touches the game: Windows hands over the picture, the graphics card's own video chip packs it. About 1% of the card, 8% of one CPU core.
- A second tiny Encore watches the first and brings it back if it crashes or freezes. A recording that got cut off (crash, power cut) is repaired at the next start.
- Replays stay in memory. Only long ones spill to a temporary file.
- Every clip has four sound tracks: everything together, game, Discord, mic. Players play the first one.
- Settings and the log are in `%APPDATA%\Encore`.

## Build
.NET 11 SDK. If Encore is running, quit it first (`Encore.exe --quit` or the tray menu).
```
dotnet publish src -c Release -o dist
```
