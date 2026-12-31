# P2S Monitor

[Français](README.fr.md)

A Windows desktop monitor for the Bambu Lab P2S. Follow print progress, layers, time remaining, estimated finish, temperatures, and AMS filament and humidity over your local network. Open the live camera when you need it.

![P2S Monitor demo showing print progress, AMS spool colors, and humidity](docs/demo.png)

[Xeneon demo at 2,560 × 720](docs/xeneon.png)

## Getting started

Extract the Windows x64 ZIP and run `P2SMonitor.exe`. When building locally, run `dist/win-x64/P2SMonitor.exe`. [GitHub Releases](https://github.com/3dnxstudio/p2s-monitor/releases)

Choose **Connect to P2S** and enter the printer’s local IPv4 address. You can enter the serial number and access code yourself or reuse the P2S profile stored by Bambu Studio. P2S Monitor can read that profile while Bambu Studio is closed.

The last working IP address and serial number are saved under your Windows account. Select **Remember the code for this Windows account** to reconnect on startup. Windows encrypts the saved code for the current account.

- **Language** switches between English and French. English is the default, and the app remembers your choice.
- **F11** toggles full screen. **Esc** returns to the resizable window.
- **Xeneon view** opens the dashboard on a detected 2,560 × 720 secondary display. The camera pane matches the 16:9 live feed, and the AMS sits below the print status.
- `--demo` runs an offline simulation at 30× speed. `--xeneon` opens the dedicated display view.

The app monitors local MQTT reports. The footer shows when it last received an update. The print panel shows the current phase, temperature targets, and printer alerts when available. The AMS panel shows spool colors, estimated filament remaining, and relative humidity when the printer reports them. A mint outline marks the active spool. A dash means the printer did not provide a value.

Open **Events** for recent print events seen by the app. Live events are saved to this Windows account. The same window lets you enable Windows notifications for print completion and problems during the current session.

## Local controls

Local controls are enabled by default, including on automatic connection. The connection dialog can turn them off for the session. Set the printer to **LAN Only** and enable **Developer Mode** on the P2S to use third-party controls. Pause, resume, cancel print, and light changes each require confirmation. Print actions show the job name when available. The light button appears when the printer reports a chamber light state. Commands wait for updated telemetry. Try the controls offline with `--demo`. [P2S manual](https://csm.bblcdn.com/hub/9425242c00344b0e801b6179f9a243aa.pdf#page=69)

## Local camera

Enable **LAN Only Liveview** on the P2S to expose its RTSPS camera stream. In the app, **Open stream** starts the camera session and **Close stream** ends it. Live playback follows the source frame rate up to 30 fps. Camera and telemetry use separate connections.

For H.264 and H.265 playback, place `ffmpeg.exe` next to P2S Monitor or add it to your PATH. Set `P2S_MONITOR_FFMPEG` to an absolute executable path to choose a specific decoder. The app can also reuse the decoder in Bambu Studio’s `cameratools` folder. FFmpeg receives video data over a local pipe. [FFmpeg downloads for Windows](https://ffmpeg.org/download.html#build-windows)

## Build and test

Use the .NET 10 SDK on Windows.

```powershell
dotnet run --project Tests/P2SMonitor.Checks.csproj
dotnet run --project Tests/P2SMonitor.Checks.csproj -- --decoder "$env:APPDATA\BambuStudio\cameratools\ffmpeg.exe"
dotnet publish -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:DebugType=none -o dist/win-x64
```

The first check covers localization and telemetry using synthetic data. The optional decoder check exercises H.264 playback using the specified executable. The last command builds the portable Windows x64 app. Install FFmpeg separately for camera playback.

A Git tag matching the version in `P2SMonitor.csproj` triggers the release workflow. The workflow runs the checks, creates the Windows ZIP with the application and .NET runtime license notices, and publishes it alongside its SHA-256 checksum. To build the same package locally, run `./scripts/New-Release.ps1 -Tag v0.3.1`, using the project’s current version.

Run **Windows checks** manually to select a different Windows runner. Run **Windows release** manually with an existing tag to rebuild it. For a published tag, select **Verify the assets of a published release** to compare the ZIP’s SHA-256 against its published checksum on an Ubuntu runner.

## Project layout

- `Connection/` handles local printer profiles, TLS validation, and MQTT subscriptions.
- `Telemetry/` merges partial printer reports and provides demo data.
- `Camera/` connects the RTSPS client to the video decoder.
- `Views/` contains the WPF views.
- `Localization/` contains the English and French UI strings. Add new translations in a `Strings.<language>.resx` file and register the language in the selector.
- `Tests/` checks localization, partial reports, estimated finish, sensors, AMS data, and optional video decoding.
- [Windows checks](.github/workflows/checks.yml) builds and tests the project without a printer and checks the portable executable.

## License

P2S Monitor is available under the [MIT License](LICENSE). See the [third-party notices](ThirdParty/README.md) for bundled components and the separately installed video decoder.

## Demo images

The [right](Assets/camera-mint-right.png) and [left](Assets/camera-mint-left.png) demo frames were recolored with the built-in ImageGen tool. Both edits used this prompt.

> Use case: precise-object-edit. This is a fixed simulated 3D printer camera frame. Recolor only the printed orange plastic electronics enclosure on the build plate to a soft medium sea-glass teal (#4DB8A6), and match the small reflection immediately below it. Preserve its exact shape, position, ridges and layer lines. Preserve the printer head, brass nozzle, cable, rail, walls, build plate, lighting, fixed camera perspective, registration and full 2:1 crop. Do not shift, resize or redesign the scene. The second frame will be paired with this one in a two-frame sequence. No text or overlays.

The original frames were also created with ImageGen.

- [camera-right.png](Assets/camera-right.png)
  > Use case: photorealistic-natural. Create one landscape still frame for a fictional 3D-printer chamber camera in a Windows demo. Landscape around 2:1, compose for a 2.45:1 center crop. Fixed internal wide-angle camera, looking slightly down from the front-left into a modern dark enclosed FDM printer. A partially printed vivid vermilion-orange ribbed electronics enclosure, about 80 mm wide, sits around the middle of the black removable build plate, with a square black-and-silver print head and metal nozzle directly above its upper edge. Keep nozzle, print head and orange piece all within the central half of the vertical canvas, and readable at small scale. Horizontal brushed metal gantry behind the head. Black and graphite machine, textured build surface, soft cool-white practical light from inside printer, subtle optical softness and realistic fine layer lines. The camera view fills the entire image. No exterior view, people, branding, labels, timestamp, text, interface overlay, border, or watermark.
- [camera-left.png](Assets/camera-left.png)
  > Use case: precise-object-edit. Make the next still of the exact same fixed 3D-printer chamber camera, for a simulated time-lapse. Edit only the print head with its nozzle and attached black cable: move it left along the horizontal metal rail, just over the left side of the same orange enclosure. Keep its scale, orientation, materials and lighting identical. Keep the 2:1 crop, camera position, framing, orange enclosure, plate, machine walls, lighting and rail exactly fixed. Reveal matching rail where head was. The orange enclosure is stationary and must not move or change. No text, interface, added elements or changes in perspective.
