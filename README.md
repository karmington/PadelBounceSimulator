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

### Play mode (desktop app)

The app opens in play mode: a rally against a simple AI. **Stop** (or **Esc**) goes back to the simulator, and **Play** at the top centre starts playing again.

| Input | Action |
|---|---|
| Mouse | Move your racket (left side); move fast to swing hard |
| Mouse wheel | Tilt the racket: down opens the face (more lift), up closes it |
| Click | Launch mode: freeze play and set up a stroke for your racket (see below); on a waiting serve, or during a rally if **L** is on |
| Hold right button | Slow time: eases to half speed while held, back when released (the racket keeps following the mouse) |
| **Space** | New ball (replays the point, no score) |
| **T** | Time scale (play mode starts at 0.5x) |
| **C** | Control scheme: even (1:1, at start) or directional racket speed (see below) |
| **F** | Focus (the time-radius slow-down) on or off (on at start) |
| **L** | Click to launch during a rally on or off (off at start) |
| **Esc** | Back to the simulator |

- **Your options** are buttons right of the left corner zoom: **Controls** (even 1:1 or directional, also **C**), **Focus** (on or off, also **F**) and **Rally click launch** (also **L**). Each shows its current setting.
- Each of your serves starts in launch mode, frozen with the serve stroke already set up (the last serve, or the default). **Esc** drops the setup if you'd rather hit the serve with the mouse.
- **Focus**: two dashed rings around your racket head, with radii of 3 m (outer) and 0.5 m (inner). While the ball is inside the outer ring, time slows linearly with its distance, from normal speed at the outer ring down to 0.1x at the inner ring, and stays at 0.1x inside it: focus never takes time below 0.1x (a slower speed set with T, or a pause, is kept). It works on top of the other time scales (T, slow time), doesn't apply to a waiting serve, and the ghost preview replays with it. The rings brighten as the ball gets closer. **F** turns focus off (no slow-down, no circle) and on again; the choice is shown in your stats. Focus is on at every start.
- **Controls**: the mouse is 1:1 in x and y (one scale for both axes). In the default **even** scheme the racket follows it with the same top speed every way (your `moveSpeed`). Since a lob needs far less ball speed than a drive, **C** switches to the **directional** scheme: full speed horizontally but only `verticalSwing` of it vertically (60%: 12 m/s forward, 7.2 m/s up), on an ellipse between, so lobs are gentler while drives keep their pace. The choice is shown in your stats; every start is in the even scheme. Launch-mode strokes use their own speed either way.
- All time changes ease over 0.1 s (smoothstep) instead of jumping: slow motion, the T time scale, pausing, and switching between play and the simulator.
- A new ball hangs still at waist height (1 m), 15 cm behind the server's service line, until it is served. The score and the reason for each point are shown under the Stop button. When a point is decided, the point text gets a white ping (a fading outline), and if it ended on a foul (own-side bounce, a serve past the service line, back glass before the ground, a volleyed serve, out without bouncing in, an illegal hit) a red ping marks where the ball was, also in the corner zooms; a ball that went out is pinged at the edge of the court. Two bounces and out after bouncing in are winners, not fouls.
- **Score**: padel scoring under the Stop button: points 0/15/30/40 with a golden point at 40-40 (the next point wins the game), games to 6 with a 2-game lead, and a tiebreak at 6-6 (first to 7 points, by 2) for a 7-6 set; then games and sets. **The server switches after every point**, marked with •; the AI serves first. After each point the line under the score says who won it and why, and any game or set it won.
- **The AI's serve**: the ball hangs 15 cm behind its service line; after a moment (0.8 s of game time) it serves into the middle of your service box. Let it bounce: volleying a serve gives the point to the server.
- Scoring, after each shot:
  - the first bounce must be in the opponent's half, otherwise the opponent wins the point;
  - two bounces win the point for the attacker (the last hitter);
  - hitting the opponent's back glass before the ground gives the point to the defender;
  - the serve must bounce before it is returned (the AI waits for it); volleying it gives the point to the server;
  - the serve's first bounce must be in the receiver's service box, between the net and the service line (on the line counts as in); past it is a fault, point to the receiver;
  - leaving the court or stopping: the hitter wins if the shot had already bounced in, otherwise the opponent does;
  - a hit must be on your own side of the net, of a ball coming towards you (or back out off your own back glass), and not your second hit in a row; otherwise the point goes to the opponent. Contacts by the same racket within 50 ms count as one hit.
- Rackets can reach up to 50 cm past the net into the opponent's half, and pass through each other (and the net): only the ball collides with them.
- Glass after the bounce, your own glass and the net are all in play.
- Rackets are Box2D kinematic capsules with the head's real size (30 cm, 38 mm thick). The racket restitution (0.45) is the "apparent" value for a hand-held racket, so your swing, capped at 12 m/s and following the mouse with a slight lag so small flicks give moderate swings, sends a ball at rest away at up to ~17 m/s.
- The AI picks a shot once per ball, as it comes into its half, then works out the face angle and swing speed for it (flights predicted with drag):
  - **Flat** (default): the fastest shot that crosses the net within its net window (from the net top up to `netWindow` above it, aimed at the middle) and still lands in, at least 1.5 m in from your glass.
  - If your racket is within 3 m of the net, it mostly doesn't give you a ball at chest height:
    - **Lob** (`lobChance`): landing 2 m from your glass, passing at least 1.2 m above your racket head.
    - **Dipping pass** (`passChance`): the fastest shot that crosses the net low (in the bottom 25 cm above it) and is at most 0.5 m high when it reaches you, or lands before you. If no pass is possible it lobs, then plays flat.
    - Otherwise flat.
  - The ball leaves the AI's racket climbing faster than its swing aims (its topspin brush, and friction with your ball and its spin) and keeps some spin. The AI learns both from its own hits, per shot type (flat, lob, pass), and plans the next shots with them; this matters more as its skill and pace grow. Flat shots also keep a safety margin: they must still land in if hit 3% harder and 1° higher. Its racket is always physical, so when the ball isn't its to play, above all a serve that hasn't bounced (touching it is a foul: point to the server), it predicts the ball's path to the ground and steps out of it, keeping 15 cm clear. Each time your racket touches the ball, the AI's racket holds still for its reaction time before it starts moving.
- **Attributes** for both players are read at startup from `%LOCALAPPDATA%\PadelBounceSimulator\attributes.json` (written with the defaults if missing; fields left out keep their defaults):

  | Attribute | You (default) | AI (default) |
  |---|---|---|
  | `moveSpeed` (m/s) | Racket top speed following the mouse (12) | Top speed getting into position (9) |
  | `power` (m/s) | Stroke speed cap (25) | Swing speed cap; its fastest flat shot leaves at 0.65x this horizontally (20) |
  | `spin` (rpm) | Stroke rotation cap (300) | Brushes up the back of the ball for topspin, the face sliding as fast as a racket tip turning at this rate, at most half the swing speed (100) |
  | `verticalSwing` (0.2-1) | Directional controls only: vertical top speed as a fraction of `moveSpeed` (0.6) | |
  | `reactionDelay` (s) | | Game time the racket holds still after each touch of your racket on the ball (0.25) |
  | `accuracy` (0-1) | | Each return is off by up to (1 - accuracy) x 10° in direction and x 20% in pace (0.8) |
  | `predictionAccuracy` (0-1) | | Line calls: on each of your hits it predicts where the ball lands (drag and spin included) and won't volley a ball it judges out (past its back glass before the ground); it steps aside and only plays it if it bounces in. The judged spot is off by up to (1 - predictionAccuracy) x 3 m (0.8) |
  | `netWindow` (m) | | Height of the window above the net its flat shots aim through (0.5) |
  | `lobChance` (0-1) | | Chance of a lob while you're within 3 m of the net (0.35) |
  | `passChance` (0-1) | | Chance of a dipping pass while you're within 3 m of the net; at most 1 - `lobChance`, the rest are flat (0.4) |
  | `learnRate` (0-1) | | How fast it improves: skill gained per rally you win (0.05: from 100% to 200% in 20 won rallies) |

- **The AI improves as you play.** Its stats in the file are skill 1 ("Full"). Each game (entering play) it starts there, and every rally (point) you win adds `learnRate` to its skill (losing one leaves it as it is), up to 2 (200%). Each stat scales with the skill in the direction that is better: move speed, power, spin and the lob and pass chances times the skill (the two chances scaled down together if they would add up to more than 1, which happens from about 135% with the defaults); the reaction time divided by it; accuracy and reading with their error divided by it (so 0.8 becomes 0.9 at 200%). The net window doesn't change. The stats under the right corner zoom show its current skill and stats.
- **Strokes**: clicking freezes play and shows the simulator's launch arrow on your racket, starting at 15 m/s and pointing at the ball. Here the arrow is the racket's velocity (up to 25 m/s), not the ball's, drawn to the same scale as a launch. Set it like a launch: drag the arrowhead or use the arrow keys. Drag the racket itself to move it (within your half, not onto the ball); the wheel tilts it. Moving the racket costs time: play runs on (ball, AI, your racket held still) by the distance moved divided by your move speed, e.g. 1.2 m at 12 m/s advances 0.1 s.
  - **Rotation**: Q/E or the rotation slider add rotation to the stroke, up to 300 rpm in 25 rpm steps (orange = counter-clockwise, to the right of the slider's centre; cyan = clockwise, to the left). The racket turns about its head centre as it moves and slows down with the stroke, so 300 rpm turns it about 150° in all. Turning the face closed or open during the hit steers the ball and gives it spin. After every stroke the racket snaps back upright (within 1° about 60 ms of game time after the stroke ends). Swing with **Space** or the ▶ button; **Esc** or the ✕ button beside it cancels and play carries on.
  - **Sliders** above the ▶ button: speed on top (filled from the left, 0.5 m/s steps, up to your power), rotation below it (centred on zero). Drag them, or click the track to jump there. They work for the simulator's launch too, where the lower slider is the ball's spin (right = topspin).
  - The racket is struck: it moves off at that velocity, holding its angle, and slows down (time constant 0.1 s, so a 12 m/s stroke travels about 1 m). It hits the ball only if its path meets it, and the hit is scored like any other.
  - The mouse doesn't move the racket until the stroke has slowed under 2 m/s (at the head's fastest point, rotation included) (or reached the edge of your half, the glass or the ground). The pointer is then put back on the racket.
  - Because the racket slows from the start, it hits harder the closer it starts to the ball.
  - Strokes have their own vector, so they don't change the simulator's launch.
  - **Ghost preview**: while you set up a stroke, a copy of the point is run ahead with it and replayed on a loop at play speed: a see-through racket (yours) and ball, with the ball's predicted path dotted. The opponent's play isn't shown: the preview ends when the AI's racket would reach the ball. It updates as you change the stroke or move the racket.
  - **X** swings from a standstill: time starts at 0 and eases up to the normal play speed over 1 second.
  - **Serves are remembered**: a stroke on a waiting serve is saved (racket position and tilt, stroke speed, angle and rotation) to `%LOCALAPPDATA%\PadelBounceSimulator\last-serve.json`, also across restarts. Clicking on the next waiting serve puts the racket back there with the same arrow, so **Space** repeats it, or adjust it first. Until a serve has been saved (or after deleting the file), the serve starts as a slice that lands in the middle of the opponent's service box: racket 10 cm behind the ball, face open 20°, 11 m/s slightly downwards. Strokes during a rally start at 15 m/s, aimed at the ball.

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
