# PadelBounceSimulator

A side-view padel court simulator for Windows that shows how a ball bounces off the ground, the back glass and the net, including spin and friction. Physics runs on [Box2D.NET](https://github.com/ikpil/Box2D.NET) (a C# port of Box2D v3.1), with air drag and Magnus lift added on top.

## Features

### Court
- Full 20 m court seen from the side: back glass (3 m) at both ends, net (0.88 m) in the middle
- Rulers on the ground (each half measured from its own glass) and on both glasses, with 10 cm / 50 cm / 1 m ticks
- Corner insets in the top corners: a 1 m x 1 m zoom of each ground/glass corner with a 10 cm grid and a 45° guide line
- Resizable window; the court scales to fit

### Ball physics
- Padel ball to FIP spec (57 g, 6.5 cm), hollow-shell rotational inertia
- Separate restitution and friction for ground, glass and net
- Air drag and Magnus lift from spin (toggle with **M**)
- Simulated in decimetres internally so Box2D's tolerances suit a 6.5 cm ball
- A shot stops at the 4th bounce, or when the ball leaves the screen or comes to rest

### Visualisation
- Ball path with a brighter dot every 10 cm of travel
- First contact marked with an X in the colour of the surface hit
- A spin arrow with the rpm at every contact, showing the spin after the collision (orange = topspin, cyan = backspin)
- Last-bounce readout: speed and spin in and out

## Controls

| Input | Action |
|---|---|
| **Space** | Launch |
| **W / A / S / D** or drag the ball | Move the launch position (10 cm steps) |
| **Up / Down** | Launch speed ±1 m/s |
| **Left / Right** or drag the arrowhead | Rotate the launch vector (1° steps) |
| **Q / E** | Spin toward backspin / topspin (250 rpm steps, max 3000 rpm) |
| **M** | Air drag + Magnus on/off |
| **T** | Slow motion (1x, 0.5x, 0.25x, 0.1x) |
| **P** | Pause |
| **R** | Back to aiming |

The launch arrow's length is to scale: 1 m of arrow = 10 m/s.

### Launch presets
- **Copy** puts the current launch on the clipboard as JSON and shows it in the text box
- **Paste** JSON into the text box to apply it immediately; **Set** (or Enter) applies hand-edited JSON
- Fields left out keep their current values

```json
{"x":2,"y":1,"speed":22,"angle":4,"spinRpm":-1500}
```

`x` is metres from the left glass, `y` height in metres, `speed` in m/s, `angle` in degrees counter-clockwise from pointing right, `spinRpm` positive for topspin and negative for backspin.

## Building

Requires the .NET 9 SDK (Windows).

```
dotnet build PadelBounceSimulator.sln
dotnet run --project PadelBounceSimulator
```

In VS Code, press F5 (launch and build configurations are in `.vscode/`).

### Sharing a build

```
dotnet publish PadelBounceSimulator\PadelBounceSimulator.csproj -p:PublishProfile=Friends
```

This produces a single self-contained `publish\PadelBounceSimulator.exe` (about 50 MB) that runs on 64-bit Windows without .NET installed. The exe is unsigned, so Windows SmartScreen may warn on first run ("More info" → "Run anyway"). Zip it before sending; many chat and mail tools block `.exe` files.

### Web version

`PadelBounceSimulator.Web` runs the same physics in the browser: `BallSimulation.cs` and Box2D.NET compiled to WebAssembly, with the UI ported to an HTML canvas (`wwwroot/app.js`). It has the same controls, and also works with touch.

```
powershell -ExecutionPolicy Bypass -File build-web.ps1
```

This creates `publish\PadelBounceSimulator-web.zip` (about 2 MB) with `index.html` at the root, ready for any static web host. On itch.io, make an HTML project, upload the zip and tick "This file will be played in the browser".

The page must be served over HTTP; opening `index.html` straight from disk doesn't work. To try it locally, unzip it and run e.g. `py -m http.server` in that folder, then open http://localhost:8000. The last Set or pasted launch is remembered in the browser's local storage.
