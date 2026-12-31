![Beetle - control an ELK-BLEDOM LED strip from your PC](./banner-image.png)

# Beetle

Control a Philips WiZ or ELK-BLEDOM LED strip from Windows. Turn it on and off, pick a colour,
set the brightness, and run an ambient mode that keeps the strip in tune with your screen.

Built with C# / .NET 10 / Avalonia 12, in the same code-first, dark-and-accented style as the
other Fezcode apps. No cloud, no account, no background service: just the app and your strip.

<p align="center">
  <img src="./docs/screenshots/main.png" alt="Beetle connected to a strip, with power and the colour picker" width="360">
  &nbsp;
  <img src="./docs/screenshots/ambient.png" alt="Beetle's ambient mode with sample area and colour boost" width="360">
</p>

## Features

- **Connect** to a **Philips WiZ** strip over your local network, with no cloud involved, or to an
  **ELK-BLEDOM** over Bluetooth LE. One scan finds both, and Beetle reconnects to the last one on launch.
- **Power** the strip on and off.
- **Colour**: a saturation/value square, a hue strip, a hex field and twelve presets. The colour
  streams to the strip as you drag.
- **Brightness**: the strip's hardware brightness, 0 to 100%.
- **Ambient mode**: samples your screen about 25 times a second and eases the strip toward its
  average colour.
  - **Color mode**: **Average** follows everything in the sample area. **Selective** first sets
    aside black, white and greys and follows only the colours that are left, so a red logo on a
    white page lights the strip red rather than a washed-out pink. With no colour on screen at all,
    the strip keeps its last colour. **Vivid** follows the strongest colour on screen: coloured
    pixels vote by hue (vivid ones count most) and only the winning hue is averaged, so green
    grass under a blue sky lights the strip green instead of blending toward cyan.
  - **Sample area**: follow the full screen, the center, an edge, or drag out any area you like.
  - **Colour boost**: brightens and saturates colourful parts of the screen so a dark red reads as
    red on the strip, while dark greys and black stay dark.
- **Rainbow mode**: cycles the strip smoothly through every colour, from one trip every 60 seconds
  to one every 3, adjustable while it runs.
- **Music mode**: reacts to whatever your PC is playing (music, video, games; never the
  microphone). Loudness sets the brightness, flaring on each hit and fading quickly; each beat
  moves the colour round the wheel. Beetle adapts to the overall volume, so quiet and loud tracks
  both move the strip, and a Sensitivity slider sets how strongly it reacts. With nothing playing
  the strip settles to a dim glow.
  - **Beat colours**: pick colours from the swatches (or add the Color card's current colour) and
    each beat jumps to the next one in the order you picked them, holding it until the next beat.
    Red, white and blue, say, instead of the whole wheel. **All colours** goes back to the wheel.
- **Fireworks**: a bright burst, a crackling fade, then the next colour.
- **Scenes** (WiZ only): play the scenes built into the strip, such as Fireplace, Party or Ocean. The
  strip runs them by itself, so they carry on after you quit Beetle.
- Ambient, rainbow, music and fireworks take turns: starting one stops the others.
- **Lives in the tray.** Closing the window keeps Beetle running, ambient mode included. Click
  the tray icon to bring it back, or right-click it to turn the strip on or off, start or stop
  an effect, or quit. Launching Beetle again shows the copy that is already running.
- **Two themes**, Carapace and Scarab. Beetle remembers your strip, colour, brightness, sample
  area, boost and theme.

<p align="center">
  <img src="./docs/screenshots/scarab.png" alt="Beetle in the Scarab theme" width="360">
</p>

## Install

Run `Beetle-Setup-0.1.5.exe`, attached to the [GitHub releases](https://github.com/fezcode/Beetle/releases).
It installs per user, offers Desktop and Start Menu shortcuts, and keeps your settings when you
uninstall. Beetle is also listed in [Airlift](https://github.com/fezcode/Airlift).

Beetle runs on the [.NET 10 runtime](https://dotnet.microsoft.com/download/dotnet/10.0), which
the installer does not bundle. If it is missing, Windows offers to download it the first time
Beetle starts.

## Use

1. Get the strip ready.
   - **WiZ**: set it up in the WiZ app on the same network as this PC (the PC can be on a cable). If
     Beetle says the strip refused a command, open **Settings > Security > Allow Local** in the WiZ app
     and choose **Allow all controls**; unplug the strip for 10 seconds if that isn't enough. This lets
     any device on your network control your WiZ lights.
   - **ELK-BLEDOM**: power it and make sure its phone app is not connected to it: it stops
     advertising while anything is connected, which hides it from scans.
2. Open Beetle and press **Scan**, then **Connect**.
3. Use **Power**, **Color** and **Brightness**, or press **Start ambient**. The colour picker
   pauses while ambient mode runs.
4. Close the window when you are done with it; Beetle carries on from the tray. Choose
   **Quit Beetle** from the tray icon's menu to exit completely.

```
Beetle -v, --version       print the version
Beetle -h, --help          print help
```

Settings live in `%LOCALAPPDATA%\Fezcode\Beetle\settings.json`.

## Build

Requires the .NET 10 SDK on Windows.

```powershell
.\build.ps1 -Run              # build and launch
.\build.ps1 -Test             # build and run the tests
.\build.ps1 -Test -Publish    # tests, then a framework-dependent dist/win-x64/desktop
.\build-installer.ps1 -SkipBuild   # package dist/installer/Beetle-Setup-0.1.5.exe with Forge
.\version.ps1                 # check the version is consistent everywhere
```

The installer is built with Fezcode's Forge, expected at `../Forge/build/forge.exe`.
See [AGENTS.md](AGENTS.md) for the full release flow.

## How it works

- **Drivers.** Effects talk to `StripController`, which passes each request to the connected strip's
  driver (`ILedStrip`): `WizStrip` or `ElkStrip`. `StripHub` scans for both kinds and picks the driver.
- **WiZ.** `WizStrip` sends small JSON messages over UDP port 38899. Colours are streamed without
  waiting for each reply, and only the newest is sent again if the strip doesn't confirm it. A poll
  every few seconds notices a strip that has gone away. WiZ publishes no protocol; `WizProtocol.cs`
  follows [pywizlight](https://github.com/sbidy/pywizlight) and measurements on a real strip.
- **Bluetooth.** `Beetle.Core` talks to an ELK-BLEDOM through Windows' built-in Bluetooth LE stack
  (the WinRT `Windows.Devices.Bluetooth` APIs). It writes to GATT characteristic `fff3` under
  service `fff0`, without response, which is the channel the strip expects.
- **ELK-BLEDOM protocol.** Commands are the 9-byte ELK-BLEDOM frames, `7E ... EF`, in `LedCommands.cs`. The
  vendor publishes no protocol; these come from community reverse-engineering, so a frame that
  misbehaves on a particular unit is a one-line change there.
- **Ambient.** `ScreenSampler` shrinks the chosen area of the primary monitor to a 128x72 image and
  reduces it to one colour (`ColorAnalysis`). The grab uses DXGI Desktop Duplication
  (`DxgiScreenGrab`): the GPU area-averages the frame down through mipmaps, so the CPU reads only a
  few kilobytes, and a screen that hasn't changed costs nothing. Where duplication is unavailable it
  falls back to GDI (`GdiScreenGrab`). The colour is the plain
  average, or in selective mode the average of only the pixels with at least 25% saturation and 15%
  brightness, or in vivid mode the weighted average of only the pixels near the dominant hue
  (24 hue buckets weighted by saturation² × value). `AmbientController` applies the colour
  boost, eases the strip toward each sample, and sends a frame only when the colour has moved
  enough to be worth a write.
- **Music.** `LoopbackAudioSource` captures the default output device through WASAPI loopback (via
  NAudio) and feeds `MusicAnalyzer`, which measures loudness against a slowly fading peak and counts
  a beat when the bass (below about 150 Hz) jumps well above its recent average. `MusicController`
  turns that into brightness and hue about 30 times a second. The strip is a single zone, so it shows one colour at a time.

| Project | Contents |
|---|---|
| `Beetle.Core` | Colour maths, selective colour analysis, music analysis and audio capture, strip drivers (WiZ, ELK-BLEDOM), screen sampler, controllers, settings. No UI dependency. |
| `Beetle.Desktop` | The Avalonia app: theme, UI helpers, window chrome, colour picker, area picker, tray icon, main window. |
| `Beetle.Tests` | xUnit tests for frame encoding, the WiZ driver (against a simulated light), fireworks, colour maths, boost, selective analysis, music analysis, rainbow, sample areas and controller behaviour. |

## Limits

- Windows only. Avalonia is cross-platform; Bluetooth and the screen grab are not.
- Ambient mode samples the primary monitor.
- Beetle shows one colour on the whole strip, on RGBIC strips too.
- A WiZ strip goes no dimmer than 10%.
- Brightness is sent as 0 to 100. Some ELK-BLEDOM variants expect another scale; if yours ignores
  it, adjust `LedCommands.Brightness`.

## License

[MIT](LICENSE.txt). The bundled fonts, DM Sans and Manrope, keep their own SIL Open Font Licenses.
[NAudio](https://github.com/naudio/NAudio) is used under the MIT License.

## Application icon

The approved transparent artwork is `Beetle.Desktop/Assets/icon-master.png`. Run `python scripts/make-icon.py` with Python and Pillow to regenerate the PNG sizes, Windows ICO and raster-backed SVG wrapper. Generated assets are committed; normal builds do not require Python.
