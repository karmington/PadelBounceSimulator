using System.Diagnostics;
using System.Drawing.Drawing2D;
using System.Text.Json;

namespace PadelBounceSimulator;

public class SimulatorForm : Form
{
    // RacketAiming: play mode is frozen while the player sets up a stroke for their racket.
    private enum State { Aiming, Flying, RacketAiming }
    private enum DragTarget { None, Ball, ArrowHead }
    // Two rows above the launch ball: [- X +] over [spin-ccw > spin-cw]. X (cancel) only for a racket stroke.
    private enum AimButton { None, Launch, SpinCounterClockwise, SpinClockwise, Cancel, SpeedDown, SpeedUp }

    // Layout (pixels). The whole court is scaled to fit the window; see UpdateLayout.
    private const float HudHeight = 150f;        // room for the Play button, text lines and preset controls at the top
    private const float GroundRulerHeight = 34f; // room for the ground ruler below the court
    private const float SideMargin = 50f;        // room for the glass rulers outside each glass
    private const float ViewHeightMeters = 4f;   // visible height above the ground (glass is 3 m)
    private const float CornerInsetMeters = 1f;  // each corner inset shows 1 m x 1 m
    private const float InsetMargin = 8f;

    private static readonly float[] TimeScales = [1f, 0.5f, 0.25f, 0.1f];
    private const int MaxTrail = 8000; // points, recorded per physics step (600 Hz) when moving
    private const float PathDotSpacing = 0.1f; // m of travel between path dots
    private const float PathDotRadius = 1.6f;  // px
    private static readonly Color PathDotColor = Color.FromArgb(255, 255, 140);
    private const int FadingTrailDots = 40; // play mode: the trail fades out over this many path dots

    private static readonly Color GroundColor = Color.Green;
    private static readonly Color GlassColor = Color.DodgerBlue;
    private static readonly Color NetColor = Color.LightGray;

    // Launch arrow length scales with the court: 1 m of arrow = 10 m/s (i.e. distance covered in 0.1 s).
    private const float ArrowSeconds = 0.1f;
    private const float GrabRadiusPixels = 15f; // the ball is only a few px, so allow a generous grab area
    private const float MinBallDrawRadius = 3f; // px; true size is too small to see at full-court scale
    // Heavy pro slice/topspin in padel is roughly 2000-3000 rpm (lower than tennis: softer ball, solid racket).
    private const float MaxSpinRpm = 3000f;
    private const float SpinStepRpm = 250f;
    private const float MaxSpinArcDegrees = 300f; // arc length of the spin arrow at MaxSpinRpm
    private const float MinBounceSpeedForMarker = 0.5f; // m/s into the surface
    private const float ContactArrowRadius = 24f;       // px; room for a 4-digit rpm inside the arc
    private const float KeyMoveStep = 0.1f;     // m per WASD press, matches the ruler's small ticks
    private const float MinLaunchSpeed = 1f, MaxLaunchSpeed = 40f;   // m/s
    private const float RestSpeed = 0.05f;      // m/s; below this the ball counts as stopped
    private const float RestTimeBeforeReset = 1f;
    private const int MaxBounces = 4; // the shot stops at this contact (ground, glass or net)

    // Play mode: rally with the mouse-controlled left racket against a simple AI on the right (see Rally).
    private const float RacketTiltStepDegrees = 5f;    // per mouse wheel notch
    private const float RallyEndPause = 1.5f;          // s before the next serve (time to read who won the point)
    private static readonly Color LeftRacketColor = Color.Crimson;
    private static readonly Color RightRacketColor = Color.MediumOrchid;
    private static readonly Color RacketHandleColor = Color.FromArgb(220, 220, 220);

    private readonly BallSimulation sim = new();
    private readonly System.Windows.Forms.Timer frameTimer = new() { Interval = 16 }; // ~60 fps
    private readonly Stopwatch clock = Stopwatch.StartNew();
    private readonly List<(float X, float Y)> trail = []; // world coordinates, so it survives resizing
    private readonly List<(float X, float Y)> pathDots = []; // a point every PathDotSpacing along the path
    private (float X, float Y) lastPathPoint;
    private float distanceSinceDot;
    private readonly Font hudFont = new("Consolas", 10f);
    private readonly Font smallFont = new("Consolas", 7.5f);
    private readonly CrossCursor crossCursor = new(opacity: 0.7f); // the racket pointer: white cross, 30% transparent

    // Launch presets as JSON: copy the current launch, or paste one to apply it.
    private readonly Button copyPresetButton;
    private readonly TextBox presetBox;
    private readonly Button setPresetButton;
    private bool settingPresetText; // true while Copy fills the box, so it isn't re-applied as a paste
    private static readonly JsonSerializerOptions PresetJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
    };
    private static readonly Color PresetBoxColor = Color.FromArgb(30, 30, 30);
    private static readonly Color PresetBoxValidColor = Color.FromArgb(20, 60, 20);
    private static readonly Color PresetBoxInvalidColor = Color.FromArgb(70, 20, 20);

    // Current layout, recomputed when the window is resized.
    private float pixelsPerMeter;
    private float originX; // screen x of court x = 0 (left glass)
    private float groundY; // screen y of the ground
    private float insetSize; // side of each square corner inset: 1/3 of the window height

    private State state = State.Aiming;
    private double lastFrameTime;
    private bool paused;
    private int timeScaleIndex;

    // Time scale actually used: eases (smoothstep, TimeEaseSeconds) to TargetTimeScale whenever that changes,
    // so time scale steps, pausing and slow motion never jump.
    private const float TimeEaseSeconds = 0.1f;
    private const float SlowMotionFactor = 0.5f; // holding the mouse button in slow-motion mode halves time
    private float timeScale = 1f;
    private float easeFrom = 1f, easeTo = 1f, easeElapsed = TimeEaseSeconds;
    private bool slowMotionHeld;

    private float TargetTimeScale =>
        paused ? 0f : TimeScales[timeScaleIndex] * (slowMotionHeld ? SlowMotionFactor : 1f);

    /// <summary>Advances the time scale ease by <paramref name="dt"/> real seconds and returns the scale to use.</summary>
    private float UpdateTimeScale(float dt)
    {
        float target = TargetTimeScale;
        if (target != easeTo)
        {
            (easeFrom, easeTo, easeElapsed) = (timeScale, target, 0f); // start from wherever the last ease got to
        }
        easeElapsed = Math.Min(easeElapsed + dt, TimeEaseSeconds);
        float t = easeElapsed / TimeEaseSeconds;
        timeScale = easeFrom + (easeTo - easeFrom) * t * t * (3f - 2f * t);
        return timeScale;
    }
    private DragTarget dragTarget;
    private float restTimer;
    private bool showFinalBall; // shot ended at the bounce limit: keep drawing the ball where it stopped
    private AimButton hoverAimButton;
    private int wheelAccumulator;

    // Launch parameters. The simulator and the racket launch share the aiming UI but keep their own
    // vectors, so aiming from the racket in play mode doesn't change the simulator's launch.
    private float launchX = 2f;           // m from the left glass
    private float launchY = 1f;           // m
    private readonly LaunchVector simLaunch = new(22f, 4f, -1500f); // a moderately powerful drive (~80 km/h)
    private const float DefaultStrokeSpeed = 15f; // m/s; each stroke starts at this speed, aimed at the ball
    private readonly LaunchVector racketLaunch = new(DefaultStrokeSpeed, 0f, 0f); // a racket stroke
    private const float StrokeRotationStepRpm = 25f;
    private bool strokeInProgress; // the racket is moving from a stroke: the mouse doesn't control it
    private (float X, float Y) racketDragOffset; // racket centre minus the grab point, while dragging the racket

    private sealed class LaunchVector(float speed, float angle, float spinRpm)
    {
        public float Speed = speed;     // m/s
        public float Angle = angle;     // degrees, counter-clockwise from +x (right); range (-180, 180]
        // Ball launch: positive = topspin, negative = backspin.
        // Racket stroke: the racket's rotation, positive = counter-clockwise.
        public float SpinRpm = spinRpm;
    }

    /// <summary>The launch vector being aimed: the racket's while aiming from it, otherwise the simulator's.</summary>
    private LaunchVector Aim => state == State.RacketAiming ? racketLaunch : simLaunch;

    private bool IsAiming => state is State.Aiming or State.RacketAiming;

    /// <summary>Where the aimed arrow starts: the launch ball, or the racket head's centre.</summary>
    private (float X, float Y) LaunchPoint
    {
        get
        {
            if (state != State.RacketAiming)
            {
                return (launchX, launchY);
            }
            var (x, y, _) = sim.GetRacket(0);
            return (x, y);
        }
    }

    // A racket stroke has a lower top speed, and its "spin" is the racket's own rotation (a few hundred rpm);
    // the ball's spin comes from how the racket meets it.
    private float MaxAimSpeed => state == State.RacketAiming ? Rally.MaxStrokeSpeed : MaxLaunchSpeed;
    private float MaxAimSpin => state == State.RacketAiming ? Rally.MaxStrokeRotationRpm : MaxSpinRpm;
    private float AimSpinStep => state == State.RacketAiming ? StrokeRotationStepRpm : SpinStepRpm;

    private void AddAimSpin(float rpm) => Aim.SpinRpm = Math.Clamp(Aim.SpinRpm + rpm, -MaxAimSpin, MaxAimSpin);

    /// <summary>Angular velocity sign of the aimed spin (counter-clockwise positive).</summary>
    private float AimAngularVelocitySign() =>
        state == State.RacketAiming ? MathF.Sign(Aim.SpinRpm) : LaunchAngularVelocitySign();

    // Play mode state
    private readonly Button playButton;
    private readonly Rally rally;
    private bool playMode;
    private float rallyEndTimer;
    private const int PlayTimeScaleIndex = 1; // play mode runs at half speed (TimeScales[1] = 0.5)
    private int timeScaleBeforePlay;

    // What the mouse button does in play: set up a stroke (launch), or slow time while held (slow motion).
    private readonly Button mouseModeButton;
    private bool slowMotionMode;

    public SimulatorForm()
    {
        Text = "Padel Bounce Simulator";
        ClientSize = new Size(1400, 600);
        MinimumSize = new Size(700, 400);
        StartPosition = FormStartPosition.CenterScreen;
        BackColor = Color.Black;
        DoubleBuffered = true;
        ResizeRedraw = true;

        copyPresetButton = CreatePresetButton("Copy");
        copyPresetButton.Click += OnCopyPreset;
        setPresetButton = CreatePresetButton("Set");
        setPresetButton.Click += OnSetPreset;

        var pasteAwareBox = new PasteAwareTextBox
        {
            Width = 420,
            BorderStyle = BorderStyle.FixedSingle,
            BackColor = PresetBoxColor,
            ForeColor = Color.White,
            Font = hudFont,
            PlaceholderText = "Paste launch JSON here",
            TabStop = false,
        };
        pasteAwareBox.Pasted += OnPresetPasted;
        presetBox = pasteAwareBox;
        presetBox.TextChanged += OnPresetTextChanged;
        presetBox.KeyDown += OnPresetKeyDown;

        rally = new Rally(sim);
        playButton = CreatePresetButton("Play");
        playButton.Click += OnPlayClicked;
        mouseModeButton = CreatePresetButton("");
        mouseModeButton.Width = 150;
        mouseModeButton.Visible = false; // play mode only
        mouseModeButton.Click += OnMouseModeClicked;
        UpdateMouseModeButton();

        Controls.Add(copyPresetButton);
        Controls.Add(presetBox);
        Controls.Add(setPresetButton);
        Controls.Add(playButton);
        Controls.Add(mouseModeButton);

        UpdateLayout();
        LoadLastPreset();
        LoadServeStroke();
        frameTimer.Tick += OnFrame;
        frameTimer.Start();
    }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        // Start timing from when the window is visible, so the first frame doesn't
        // include window-creation time.
        lastFrameTime = clock.Elapsed.TotalSeconds;
        // Windows focuses the first control (the preset box) on startup; start with the keyboard on the simulator.
        ActiveControl = null;
    }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        UpdateLayout();
    }

    /// <summary>Scales the court to the largest size that fits, centred horizontally, ground at the bottom.</summary>
    private void UpdateLayout()
    {
        float w = Math.Max(ClientSize.Width, 1);
        float h = Math.Max(ClientSize.Height, 1);
        insetSize = MathF.Floor(h / 3f);
        float topReserved = Math.Max(HudHeight, insetSize + 2f * InsetMargin);
        float fitWidth = (w - 2f * SideMargin) / BallSimulation.CourtLength;
        float fitHeight = (h - topReserved - GroundRulerHeight) / ViewHeightMeters;
        pixelsPerMeter = Math.Max(Math.Min(fitWidth, fitHeight), 1f);
        originX = (w - BallSimulation.CourtLength * pixelsPerMeter) / 2f;
        groundY = h - GroundRulerHeight;

        // Play button at the top centre; preset controls under the HUD text, between the corner insets.
        if (playButton != null)
        {
            playButton.Location = new Point((int)((w - playButton.Width) / 2f), 8);
            if (mouseModeButton != null)
            {
                mouseModeButton.Location = new Point(playButton.Right + 8, 8);
            }
            int x =(int)(InsetMargin + insetSize + 12f);
            int y = (int)HudTop + 4 * (hudFont.Height + 2) + 4;
            copyPresetButton.Location = new Point(x, y);
            presetBox.Location = new Point(copyPresetButton.Right + 8, y + (copyPresetButton.Height - presetBox.Height) / 2);
            setPresetButton.Location = new Point(presetBox.Right + 8, y);
        }
    }

    /// <summary>Top of the HUD text, below the Play button.</summary>
    private float HudTop => 8f + (playButton?.Height ?? 0) + 6f;

    private Button CreatePresetButton(string text)
    {
        var button = new Button
        {
            Text = text,
            Size = new Size(80, hudFont.Height + 12), // fixed, so "Copied!" doesn't shift the text box
            FlatStyle = FlatStyle.Flat,
            BackColor = Color.FromArgb(45, 45, 45),
            ForeColor = Color.White,
            Font = hudFont,
            TabStop = false,
        };
        button.FlatAppearance.BorderColor = Color.FromArgb(110, 110, 110);
        return button;
    }

    // ---- Launch presets (JSON) ----

    private sealed record LaunchPreset(float? X, float? Y, float? Speed, float? Angle, float? SpinRpm);

    private async void OnCopyPreset(object? sender, EventArgs e)
    {
        var preset = new LaunchPreset(
            MathF.Round(launchX, 3), MathF.Round(launchY, 3),
            Aim.Speed, Aim.Angle, Aim.SpinRpm);
        string json = JsonSerializer.Serialize(preset, PresetJsonOptions);
        Clipboard.SetText(json);

        // Show it in the box too. It's the current launch already, so don't re-apply it.
        settingPresetText = true;
        presetBox.Text = json;
        settingPresetText = false;
        presetBox.BackColor = PresetBoxValidColor;
        ActiveControl = null; // give the keyboard back to the simulator

        copyPresetButton.Text = "Copied!";
        await Task.Delay(1500);
        copyPresetButton.Text = "Copy";
    }

    /// <summary>Applies the JSON in the box (e.g. after editing it by hand).</summary>
    private void OnSetPreset(object? sender, EventArgs e)
    {
        if (UpdatePresetBoxValidity() is { } preset)
        {
            ApplyPreset(preset);
            SaveLastPreset();
        }
        ActiveControl = null;
    }

    // The last applied preset is saved and loaded as the launch on the next start.
    private static readonly string LastPresetPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "PadelBounceSimulator", "last-launch.json");

    private void SaveLastPreset()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(LastPresetPath)!);
            File.WriteAllText(LastPresetPath, presetBox.Text.Trim());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Not being able to remember the preset shouldn't interrupt the simulator.
        }
    }

    /// <summary>On startup, applies the last saved preset (if any) and shows it in the box.</summary>
    private void LoadLastPreset()
    {
        string json;
        try
        {
            if (!File.Exists(LastPresetPath))
            {
                return;
            }
            json = File.ReadAllText(LastPresetPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return;
        }

        settingPresetText = true;
        presetBox.Text = json;
        settingPresetText = false;
        if (UpdatePresetBoxValidity() is { } preset)
        {
            ApplyPreset(preset);
        }
    }

    // ---- Serve stroke (JSON): the last stroke used on a serve is saved and set up again on the next one ----

    /// <summary>
    /// Racket head centre (m) and tilt (degrees, 90 = upright), and the stroke's speed (m/s), angle (degrees)
    /// and rotation (rpm, counter-clockwise positive; 0 in files saved before rotation existed).
    /// </summary>
    private sealed record ServeStroke(float X, float Y, float Tilt, float Speed, float Angle, float Rotation = 0f);

    private static readonly string LastServePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "PadelBounceSimulator", "last-serve.json");

    private ServeStroke? lastServe;

    /// <summary>
    /// Serve set up until one has been played (and saved): a slice. The racket starts 10 cm behind the ball,
    /// face open 20 degrees, and swings at 11 m/s slightly downwards. Headless tests: the ball leaves at
    /// ~14 m/s with ~770 rpm backspin, clears the net by ~27 cm and lands near the middle of the service box
    /// (13.6 m); +-1 m/s or +-2 degrees still lands at least 2 m inside it.
    /// </summary>
    private static readonly ServeStroke DefaultServe = new(
        X: Rally.ServeX - 0.10f, Y: Rally.ServeY, Tilt: 110f, Speed: 11f, Angle: -5f);

    private void SaveServeStroke(ServeStroke serve)
    {
        lastServe = serve;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(LastServePath)!);
            File.WriteAllText(LastServePath, JsonSerializer.Serialize(serve, PresetJsonOptions));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Not being able to remember the serve shouldn't interrupt play.
        }
    }

    private void LoadServeStroke()
    {
        try
        {
            if (File.Exists(LastServePath))
            {
                lastServe = JsonSerializer.Deserialize<ServeStroke>(File.ReadAllText(LastServePath), PresetJsonOptions);
                if (lastServe is { Speed: <= 0f })
                {
                    lastServe = null; // missing fields come back as 0: not a usable serve
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            lastServe = null; // a missing or broken file just means no saved serve
        }
    }

    /// <summary>While typing, only show whether the JSON is valid; Set or Enter applies it.</summary>
    private void OnPresetTextChanged(object? sender, EventArgs e)
    {
        if (!settingPresetText)
        {
            UpdatePresetBoxValidity();
        }
    }

    /// <summary>A paste is applied straight away if valid, then the box is left as if Enter was pressed.</summary>
    private void OnPresetPasted(object? sender, EventArgs e)
    {
        if (UpdatePresetBoxValidity() is { } preset)
        {
            ApplyPreset(preset);
            SaveLastPreset();
            ActiveControl = null;
        }
    }

    /// <summary>TextBox that raises <see cref="Pasted"/> after any paste (Ctrl+V, Shift+Insert or context menu).</summary>
    private sealed class PasteAwareTextBox : TextBox
    {
        private const int WM_PASTE = 0x0302;

        public event EventHandler? Pasted;

        protected override void WndProc(ref Message m)
        {
            base.WndProc(ref m);
            if (m.Msg == WM_PASTE)
            {
                Pasted?.Invoke(this, EventArgs.Empty);
            }
        }
    }

    /// <summary>Parses the box, tints it green (valid) or red (invalid), and returns the preset if valid.</summary>
    private LaunchPreset? UpdatePresetBoxValidity()
    {
        string text = presetBox.Text.Trim();
        if (text.Length == 0)
        {
            presetBox.BackColor = PresetBoxColor;
            return null;
        }

        LaunchPreset? preset = null;
        try
        {
            preset = JsonSerializer.Deserialize<LaunchPreset>(text, PresetJsonOptions);
        }
        catch (JsonException)
        {
        }

        bool valid = preset != null && (preset.X ?? preset.Y ?? preset.Speed ?? preset.Angle ?? preset.SpinRpm) != null;
        presetBox.BackColor = valid ? PresetBoxValidColor : PresetBoxInvalidColor;
        return valid ? preset : null;
    }

    private void OnPresetKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.KeyCode == Keys.Enter)
        {
            OnSetPreset(sender, e); // Enter = Set
            e.SuppressKeyPress = true; // no error beep from a single-line text box
        }
    }

    private void ApplyPreset(LaunchPreset p)
    {
        SetLaunchPosition(p.X ?? launchX, p.Y ?? launchY);
        if (p.Speed is float speed) Aim.Speed = Math.Clamp(speed, MinLaunchSpeed, MaxLaunchSpeed);
        if (p.Angle is float angle) Aim.Angle = NormalizeAngle(angle);
        if (p.SpinRpm is float spin) Aim.SpinRpm = Math.Clamp(spin, -MaxSpinRpm, MaxSpinRpm);
        ResetToLaunchPosition(); // show the new launch straight away
    }

    /// <summary>
    /// Launches the aimed vector: in the simulator it is the ball's velocity, in play mode it is a stroke
    /// given to the player's racket, which hits the ball only if its path meets it.
    /// </summary>
    private void Launch()
    {
        dragTarget = DragTarget.None;
        Capture = false;
        if (state == State.RacketAiming)
        {
            if (sim.IsHeld)
            {
                // A serve: remember it (racket pose and stroke) to set up the next serve the same way.
                var (rx, ry, _) = sim.GetRacket(0);
                SaveServeStroke(new ServeStroke(MathF.Round(rx, 3), MathF.Round(ry, 3),
                    rally.PlayerAngleDegrees, Aim.Speed, Aim.Angle, Aim.SpinRpm));
            }
            rally.Stroke(Aim.Speed, Aim.Angle, Aim.SpinRpm);
            strokeInProgress = true;
            state = State.Flying; // play resumes; the ball and its trail carry on
            Cursor = crossCursor.Cursor;
            hoverAimButton = AimButton.None;
            return;
        }

        float omega = LaunchAngularVelocitySign() * MathF.Abs(Aim.SpinRpm) * 2f * MathF.PI / 60f;
        sim.Launch(launchX, launchY, Aim.Speed, Aim.Angle, omega);
        ResetPath(launchX, launchY);
        showFinalBall = false;
        restTimer = 0f;
        state = State.Flying;
    }

    private void ResetPath(float x, float y)
    {
        trail.Clear();
        pathDots.Clear();
        pathDots.Add((x, y));
        lastPathPoint = (x, y);
        distanceSinceDot = 0f;
    }

    // ---- Play mode: the left racket follows the mouse, the right one is a simple AI ----

    private void OnPlayClicked(object? sender, EventArgs e)
    {
        if (playMode) ExitPlay();
        else EnterPlay();
        ActiveControl = null; // keep Space for serving, not for pressing the button again
    }

    private void OnMouseModeClicked(object? sender, EventArgs e)
    {
        slowMotionMode = !slowMotionMode;
        slowMotionHeld = false;
        if (state == State.RacketAiming)
        {
            CancelRacketAim(); // its arrow and buttons need clicks, which now slow time instead
        }
        UpdateMouseModeButton();
        ActiveControl = null; // keep Space for serving
    }

    private void UpdateMouseModeButton() =>
        mouseModeButton.Text = slowMotionMode ? "Click: slow time" : "Click: launch";

    private void EnterPlay()
    {
        playMode = true;
        playButton.Text = "Stop";
        copyPresetButton.Visible = presetBox.Visible = setPresetButton.Visible = false;
        mouseModeButton.Visible = true;
        dragTarget = DragTarget.None;
        Capture = false;
        paused = false;
        timeScaleBeforePlay = timeScaleIndex;
        timeScaleIndex = PlayTimeScaleIndex;

        rally.Start();
        StartRallyPath();
        ReturnToRacket();
    }

    /// <summary>
    /// Puts the pointer back on the racket and holds the racket there, so it doesn't jump (and swing
    /// through the ball) on the next mouse move.
    /// </summary>
    private void ReturnToRacket()
    {
        var (rx, ry, _) = sim.GetRacket(0);
        rally.PlayerTarget = (rx, ry);
        Cursor.Position = PointToScreen(Point.Round(ToScreen(rx, ry)));
        Cursor = crossCursor.Cursor;
        hoverAimButton = AimButton.None;
    }

    /// <summary>
    /// Freezes play and aims a stroke for the player's racket. The arrow is the racket's velocity. On a
    /// waiting serve it starts as the last serve, or <see cref="DefaultServe"/> (racket pose included);
    /// otherwise at <see cref="DefaultStrokeSpeed"/>, pointing from the racket at the ball.
    /// </summary>
    private void BeginRacketAim()
    {
        dragTarget = DragTarget.None;
        if (sim.IsHeld)
        {
            ServeStroke serve = lastServe ?? DefaultServe;
            rally.PlacePlayerRacket(serve.X, serve.Y, serve.Tilt); // stays put if that would overlap the ball
            racketLaunch.Speed = Math.Clamp(serve.Speed, MinLaunchSpeed, Rally.MaxStrokeSpeed);
            racketLaunch.Angle = NormalizeAngle(serve.Angle);
            racketLaunch.SpinRpm = Math.Clamp(serve.Rotation, -Rally.MaxStrokeRotationRpm, Rally.MaxStrokeRotationRpm);
            rally.PlayerTarget = (sim.GetRacket(0).X, sim.GetRacket(0).Y); // hold the racket still while aiming
        }
        else
        {
            var (rx, ry, _) = sim.GetRacket(0);
            rally.PlayerTarget = (rx, ry); // hold the racket still while aiming
            var (bx, by) = sim.Position;
            racketLaunch.Speed = DefaultStrokeSpeed;
            racketLaunch.Angle = NormalizeAngle(MathF.Round(MathF.Atan2(by - ry, bx - rx) * 180f / MathF.PI));
            racketLaunch.SpinRpm = 0f;
        }
        state = State.RacketAiming;
        Cursor = Cursors.Default;
    }

    private void CancelRacketAim()
    {
        state = State.Flying;
        dragTarget = DragTarget.None;
        Capture = false;
        ReturnToRacket();
    }

    private void ExitPlay()
    {
        playMode = false;
        playButton.Text = "Play";
        copyPresetButton.Visible = presetBox.Visible = setPresetButton.Visible = true;
        mouseModeButton.Visible = false;
        slowMotionHeld = false;
        rally.Stop();
        strokeInProgress = false;
        timeScaleIndex = timeScaleBeforePlay;
        sim.Launch(launchX, launchY, 0f, 0f, 0f); // parks the ball and clears the rally's contacts
        trail.Clear();
        pathDots.Clear();
        showFinalBall = false;
        Cursor = Cursors.Default;
        ResetToLaunchPosition();
    }

    private void Serve()
    {
        rally.Serve();
        StartRallyPath();
    }

    private void StartRallyPath()
    {
        ResetPath(Rally.ServeX, Rally.ServeY);
        rallyEndTimer = 0f;
        restTimer = 0f;
        state = State.Flying;
    }

    private void StepPlay(float dt, float simDt)
    {
        rally.Advance(simDt, AddTrailPoint);
        if (strokeInProgress && !rally.IsStroking)
        {
            // The stroke has slowed under Rally.StrokeEndSpeed: the mouse takes the racket from where it is.
            strokeInProgress = false;
            ReturnToRacket();
        }
        if (trail.Count > MaxTrail)
        {
            trail.RemoveRange(0, trail.Count - MaxTrail);
        }
        if (pathDots.Count > MaxTrail)
        {
            pathDots.RemoveRange(0, pathDots.Count - MaxTrail);
        }

        // A waiting serve hangs still on purpose, so it doesn't count as having come to rest.
        if (!rally.IsOver && !sim.IsHeld && (IsOffscreen() || HasComeToRest(simDt)))
        {
            rally.End();
        }
        if (rally.IsOver)
        {
            rallyEndTimer += dt;
            if (rallyEndTimer >= RallyEndPause)
            {
                Serve();
            }
        }
    }

    /// <summary>
    /// Sign of the launch angular velocity (Box2D: counter-clockwise positive). Topspin means the top of
    /// the ball moves forward: clockwise when travelling right, counter-clockwise when travelling left.
    /// </summary>
    private float LaunchAngularVelocitySign()
    {
        bool travellingRight = MathF.Cos(Aim.Angle * MathF.PI / 180f) >= 0f;
        bool topspin = Aim.SpinRpm > 0f;
        return travellingRight == topspin ? -1f : 1f;
    }

    private static float NormalizeAngle(float degrees)
    {
        degrees %= 360f;
        if (degrees > 180f) degrees -= 360f;
        if (degrees <= -180f) degrees += 360f;
        return degrees;
    }

    private void ResetToLaunchPosition()
    {
        state = State.Aiming;
        // The previous trail stays visible for comparison until the next launch.
    }

    private void OnFrame(object? sender, EventArgs e)
    {
        double now = clock.Elapsed.TotalSeconds;
        float dt = (float)(now - lastFrameTime);
        lastFrameTime = now;

        float scale = UpdateTimeScale(dt);
        float simDt = dt * scale;

        if (playMode)
        {
            // Play is frozen while aiming from the racket, and once a pause has eased all the way down.
            if (scale > 0f && state != State.RacketAiming)
            {
                StepPlay(dt, simDt);
            }
            Invalidate();
            return;
        }

        if (state == State.Flying && scale > 0f)
        {
            bool running = sim.Advance(simDt, AddTrailPoint, MaxBounces);
            if (trail.Count > MaxTrail)
            {
                trail.RemoveRange(0, trail.Count - MaxTrail);
            }

            if (!running)
            {
                ResetToLaunchPosition();
                showFinalBall = true; // leave the ball visible where it stopped
            }
            else if (IsOffscreen() || HasComeToRest(simDt))
            {
                ResetToLaunchPosition();
            }
        }
        Invalidate();
    }

    private bool IsOffscreen()
    {
        var (x, y) = sim.Position;
        PointF p = ToScreen(x, y);
        float r = BallDrawRadius;
        // Above the top is not offscreen: gravity brings the ball back.
        return p.X < -r || p.X > ClientSize.Width + r || p.Y > ClientSize.Height + r;
    }

    private bool HasComeToRest(float simDt)
    {
        var (vx, vy) = sim.Velocity;
        restTimer = vx * vx + vy * vy < RestSpeed * RestSpeed ? restTimer + simDt : 0f;
        return restTimer > RestTimeBeforeReset;
    }

    private void AddTrailPoint(float x, float y)
    {
        AddPathDots(x, y);

        // Skip points that haven't moved a visible amount (e.g. ball at rest).
        if (trail.Count > 0)
        {
            var (lx, ly) = trail[^1];
            float dx = x - lx, dy = y - ly;
            if (dx * dx + dy * dy < 0.002f * 0.002f)
            {
                return;
            }
        }
        trail.Add((x, y));
    }

    /// <summary>Walks the path segment to (x, y), dropping a dot every <see cref="PathDotSpacing"/> of travel.</summary>
    private void AddPathDots(float x, float y)
    {
        var (px, py) = lastPathPoint;
        float dx = x - px, dy = y - py;
        float segment = MathF.Sqrt(dx * dx + dy * dy);
        float travelled = 0f;
        while (distanceSinceDot + (segment - travelled) >= PathDotSpacing)
        {
            travelled += PathDotSpacing - distanceSinceDot;
            float t = travelled / segment;
            pathDots.Add((px + dx * t, py + dy * t));
            distanceSinceDot = 0f;
        }
        distanceSinceDot += segment - travelled;
        lastPathPoint = (x, y);
    }

    /// <summary>
    /// Keyboard shortcuts. Handled here rather than in OnKeyDown so arrow keys and Space reach the
    /// simulator instead of moving focus between controls or clicking the button. While the preset
    /// text box has focus, keys go to it as normal.
    /// </summary>
    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if (!presetBox.Focused && (keyData & Keys.Modifiers) == Keys.None && HandleShortcut(keyData))
        {
            return true;
        }
        return base.ProcessCmdKey(ref msg, keyData);
    }

    private bool HandleShortcut(Keys key)
    {
        if (playMode)
        {
            bool racketAiming = state == State.RacketAiming;
            switch (key)
            {
                case Keys.Escape when racketAiming: CancelRacketAim(); return true;
                case Keys.Escape: ExitPlay(); return true;
                case Keys.Space when !racketAiming: Serve(); return true;
                // While aiming a stroke, launch and the vector keys work as in the simulator (no spin keys).
                case Keys.Space or Keys.Up or Keys.Down or Keys.Left or Keys.Right or Keys.Q or Keys.E when racketAiming: break;
                case Keys.M or Keys.T or Keys.P: break; // air, time scale and pause work in play mode too
                default: return false;
            }
        }

        switch (key)
        {
            case Keys.Space: Launch(); break;
            case Keys.R: ResetToLaunchPosition(); break;
            // Launch position
            case Keys.W: SetLaunchPosition(launchX, launchY + KeyMoveStep); break;
            case Keys.S: SetLaunchPosition(launchX, launchY - KeyMoveStep); break;
            case Keys.A: SetLaunchPosition(launchX - KeyMoveStep, launchY); break;
            case Keys.D: SetLaunchPosition(launchX + KeyMoveStep, launchY); break;
            // Launch vector
            case Keys.Up: AddAimSpeed(1f); break;
            case Keys.Down: AddAimSpeed(-1f); break;
            // Left turns the arrow counter-clockwise (aims higher), Right clockwise (aims lower).
            case Keys.Left: Aim.Angle = NormalizeAngle(Aim.Angle + 1f); break;
            case Keys.Right: Aim.Angle = NormalizeAngle(Aim.Angle - 1f); break;
            // Spin (a stroke: the racket's rotation, E counter-clockwise)
            case Keys.E: AddAimSpin(AimSpinStep); break;
            case Keys.Q: AddAimSpin(-AimSpinStep); break;
            case Keys.M: sim.AirEffects = !sim.AirEffects; break;
            case Keys.T: timeScaleIndex = (timeScaleIndex + 1) % TimeScales.Length; break;
            case Keys.P: paused = !paused; break;
            default: return false;
        }
        return true;
    }

    // ---- Mouse: while aiming, drag the ball (or, for a stroke, the racket) to move the launch position,
    //      or drag the arrowhead to set launch speed and angle ----

    /// <summary>Moves the launch point, keeping the ball on the court, above the ground and on screen.</summary>
    private void SetLaunchPosition(float x, float y)
    {
        float r = BallSimulation.BallRadius;
        float top = groundY / pixelsPerMeter - r; // top of the window
        launchX = Math.Clamp(x, r, BallSimulation.CourtLength - r);
        launchY = Math.Clamp(y, r, Math.Max(top, r));
    }

    private PointF LaunchArrowTip()
    {
        var (x, y) = LaunchPoint;
        PointF c = ToScreen(x, y);
        float a = Aim.Angle * MathF.PI / 180f;
        float len = Aim.Speed * ArrowPixelsPerMps;
        return new PointF(c.X + len * MathF.Cos(a), c.Y - len * MathF.Sin(a));
    }

    private float ArrowPixelsPerMps => ArrowSeconds * pixelsPerMeter;

    private static float DistanceSquared(Point a, PointF b)
    {
        float dx = a.X - b.X, dy = a.Y - b.Y;
        return dx * dx + dy * dy;
    }

    private DragTarget HitTest(Point mouse)
    {
        if (!IsAiming)
        {
            return DragTarget.None;
        }

        // DragTarget.Ball is the arrow's origin: the launch ball, or while aiming a stroke the racket head.
        float grab = GrabRadiusPixels * GrabRadiusPixels;
        float toBall = state == State.RacketAiming
            ? DistanceSquaredToRacketHead(mouse)
            : DistanceSquared(mouse, ToScreen(launchX, launchY));
        float toTip = DistanceSquared(mouse, LaunchArrowTip());
        // At low speeds the two overlap; pick whichever is closer.
        if (toTip <= grab && toTip <= toBall)
        {
            return DragTarget.ArrowHead;
        }
        return toBall <= grab ? DragTarget.Ball : DragTarget.None;
    }

    /// <summary>Squared screen distance from <paramref name="mouse"/> to the player's racket head (a segment).</summary>
    private float DistanceSquaredToRacketHead(Point mouse)
    {
        var (x, y, angle) = sim.GetRacket(0);
        float half = BallSimulation.RacketHeadLength / 2f;
        PointF a = ToScreen(x - MathF.Cos(angle) * half, y - MathF.Sin(angle) * half);
        PointF b = ToScreen(x + MathF.Cos(angle) * half, y + MathF.Sin(angle) * half);
        float abx = b.X - a.X, aby = b.Y - a.Y;
        float t = Math.Clamp(((mouse.X - a.X) * abx + (mouse.Y - a.Y) * aby) / Math.Max(abx * abx + aby * aby, 1e-6f), 0f, 1f);
        return DistanceSquared(mouse, new PointF(a.X + abx * t, a.Y + aby * t));
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        ActiveControl = null; // clicking the court takes focus out of the preset box
        if (playMode && slowMotionMode)
        {
            // Slow-motion mode: time eases to half while the button is held; the racket keeps following the mouse.
            if (e.Button == MouseButtons.Left)
            {
                slowMotionHeld = true;
                Capture = true; // so the release arrives even outside the window
            }
            return;
        }
        if (playMode && state != State.RacketAiming)
        {
            // A click in play freezes it to aim a stroke (not during one); while aiming, clicks fall
            // through to the normal arrow drag and aim buttons below.
            if (e.Button == MouseButtons.Left && !strokeInProgress)
            {
                BeginRacketAim();
            }
            return;
        }
        if (e.Button == MouseButtons.Left && HitAimButton(e.Location) is var aimButton && aimButton != AimButton.None)
        {
            PressAimButton(aimButton);
            return;
        }
        if (e.Button == MouseButtons.Left)
        {
            dragTarget = HitTest(e.Location);
            Capture = dragTarget != DragTarget.None;
            if (dragTarget == DragTarget.Ball && state == State.RacketAiming)
            {
                // Keep the grabbed point under the pointer instead of jumping the centre to it.
                var (rx, ry, _) = sim.GetRacket(0);
                var (mx, my) = ToWorld(e.Location);
                racketDragOffset = (rx - mx, ry - my);
            }
        }
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (playMode && state != State.RacketAiming)
        {
            if (!strokeInProgress) // the mouse doesn't control the racket during a stroke
            {
                rally.PlayerTarget = ToWorld(e.Location);
            }
            return;
        }

        if (IsAiming)
        {
            switch (dragTarget)
            {
                case DragTarget.Ball when state == State.RacketAiming:
                {
                    var (x, y) = ToWorld(e.Location);
                    // Not onto the ball: the racket stays where it last fitted.
                    rally.PlacePlayerRacket(x + racketDragOffset.X, y + racketDragOffset.Y, rally.PlayerAngleDegrees);
                    break;
                }
                case DragTarget.Ball:
                {
                    var (x, y) = ToWorld(e.Location);
                    SetLaunchPosition(x, y);
                    break;
                }
                case DragTarget.ArrowHead:
                {
                    var (lx, ly) = LaunchPoint;
                    PointF c = ToScreen(lx, ly);
                    float dx = e.X - c.X, dy = c.Y - e.Y; // screen y is down, world y is up
                    float speed = MathF.Sqrt(dx * dx + dy * dy) / ArrowPixelsPerMps;
                    float angle = MathF.Atan2(dy, dx) * 180f / MathF.PI;
                    // Snap to 0.5 m/s and 1 degree so values are easy to repeat.
                    Aim.Speed = Math.Clamp(MathF.Round(speed * 2f) / 2f, MinLaunchSpeed, MaxAimSpeed);
                    Aim.Angle = NormalizeAngle(MathF.Round(angle));
                    break;
                }
            }

            hoverAimButton = dragTarget == DragTarget.None ? HitAimButton(e.Location) : AimButton.None;
            DragTarget hover = dragTarget != DragTarget.None ? dragTarget : HitTest(e.Location);
            Cursor = hoverAimButton != AimButton.None ? Cursors.Hand : hover switch
            {
                DragTarget.Ball => Cursors.SizeAll,
                DragTarget.ArrowHead => crossCursor.Cursor,
                _ => Cursors.Default,
            };
        }
    }

    /// <summary>Wheel up = toward topspin, wheel down = toward backspin, one <see cref="SpinStepRpm"/> per notch.</summary>
    protected override void OnMouseWheel(MouseEventArgs e)
    {
        base.OnMouseWheel(e);
        // Touchpads send fractions of a notch (Delta < 120); accumulate until a whole step.
        wheelAccumulator += e.Delta;
        int notches = wheelAccumulator / SystemInformation.MouseWheelScrollDelta;
        if (notches != 0 && playMode)
        {
            // Wheel up tilts the racket clockwise: the top leans forward and the face closes.
            // A stroke holds the racket's angle; while aiming one, the frozen racket turns straight away.
            wheelAccumulator -= notches * SystemInformation.MouseWheelScrollDelta;
            float tilt = Math.Clamp(rally.PlayerAngleDegrees - notches * RacketTiltStepDegrees, 0f, 180f);
            if (state == State.RacketAiming)
            {
                var (rx, ry, _) = sim.GetRacket(0);
                rally.PlacePlayerRacket(rx, ry, tilt); // not if it would turn into the ball
            }
            else if (!strokeInProgress)
            {
                rally.PlayerAngleDegrees = tilt;
            }
        }
        else if (notches != 0)
        {
            wheelAccumulator -= notches * SystemInformation.MouseWheelScrollDelta;
            Aim.SpinRpm = Math.Clamp(Aim.SpinRpm + notches * SpinStepRpm, -MaxSpinRpm, MaxSpinRpm);
        }
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (e.Button == MouseButtons.Left)
        {
            dragTarget = DragTarget.None;
            slowMotionHeld = false; // time eases back up
            Capture = false;
        }
    }

    /// <summary>Losing the mouse (e.g. Alt+Tab while holding) ends slow motion, as a release would.</summary>
    protected override void OnMouseCaptureChanged(EventArgs e)
    {
        base.OnMouseCaptureChanged(e);
        if (!Capture)
        {
            slowMotionHeld = false;
        }
    }

    // ---- Rendering ----

    private PointF ToScreen(float x, float y) => new(originX + x * pixelsPerMeter, groundY - y * pixelsPerMeter);

    private (float X, float Y) ToWorld(Point p) => ((p.X - originX) / pixelsPerMeter, (groundY - p.Y) / pixelsPerMeter);

    private float BallDrawRadius => Math.Max(BallSimulation.BallRadius * pixelsPerMeter, MinBallDrawRadius);

    private static Color SurfaceColor(Surface s) => s switch
    {
        Surface.Ground => GroundColor,
        Surface.Glass => GlassColor,
        _ => NetColor,
    };

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        Graphics g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;

        DrawCourt(g);
        DrawRulers(g);
        DrawTrail(g);
        if (!playMode)
        {
            DrawContacts(g);
        }
        DrawRackets(g);
        DrawBalls(g, includeAimUi: true);

        DrawCornerInset(g, LeftInsetRect, worldLeft: 0f, "Left corner");
        DrawCornerInset(g, RightInsetRect, worldLeft: BallSimulation.CourtLength - CornerInsetMeters, "Right corner");

        if (playMode)
        {
            DrawScore(g);
        }
        else
        {
            DrawHud(g);
        }
    }

    /// <summary>Play mode: the score under the Play button, and after each point who won it and why.</summary>
    private void DrawScore(Graphics g)
    {
        float cx = ClientSize.Width / 2f;
        float y = playButton.Bottom + 8f;
        string score = $"You {rally.PlayerPoints}  -  {rally.AiPoints} AI";
        SizeF size = g.MeasureString(score, hudFont);
        g.DrawString(score, hudFont, Brushes.White, cx - size.Width / 2f, y);

        bool racketAiming = state == State.RacketAiming;
        string? note = racketAiming
            ? "Stroke: drag the racket to move it, the arrow [arrows] for speed and direction; rotation [Q/E, buttons], tilt [wheel], swing [Space], cancel [Esc]"
            : rally.IsOver && rally.LastPointWinner >= 0
            ? $"Point to {(rally.LastPointWinner == 0 ? "you" : "AI")}: {rally.LastPointReason}"
            : sim.IsHeld
            ? slowMotionMode ? "Serve: hit the ball (hold the mouse button to slow time)" : "Serve: hit the ball, or click to set up a stroke"
            : null;
        if (note != null)
        {
            Color color = racketAiming ? Color.White
                : !rally.IsOver ? Color.Gray : rally.LastPointWinner == 0 ? Color.LightGreen : Color.Salmon;
            using var brush = new SolidBrush(color);
            SizeF noteSize = g.MeasureString(note, hudFont);
            g.DrawString(note, hudFont, brush, cx - noteSize.Width / 2f, y + size.Height + 2f);
        }
    }

    /// <summary>Both rackets in play mode, edge-on: a slab for the head and a thinner handle.</summary>
    private void DrawRackets(Graphics g)
    {
        if (!playMode)
        {
            return;
        }
        // The handle may reach below the ground when the head is low; don't draw that part.
        GraphicsState saved = g.Save();
        g.IntersectClip(new RectangleF(-10000f, -10000f, 20000f, groundY + 10000f));
        DrawRacket(g, 0, LeftRacketColor);
        DrawRacket(g, 1, RightRacketColor);
        g.Restore(saved);
    }

    private void DrawRacket(Graphics g, int side, Color color)
    {
        var (x, y, angle) = sim.GetRacket(side);
        PointF c = ToScreen(x, y);
        float dx = MathF.Cos(angle), dy = -MathF.Sin(angle); // head direction on screen
        float half = BallSimulation.RacketHeadLength / 2f * pixelsPerMeter;
        PointF top = new(c.X + dx * half, c.Y + dy * half);
        PointF bottom = new(c.X - dx * half, c.Y - dy * half);
        float handle = BallSimulation.RacketHandleLength * pixelsPerMeter;
        PointF grip = new(bottom.X - dx * handle, bottom.Y - dy * handle);

        using (var handlePen = new Pen(RacketHandleColor, Math.Max(0.026f * pixelsPerMeter, 2f)))
        {
            handlePen.StartCap = handlePen.EndCap = LineCap.Round;
            g.DrawLine(handlePen, bottom, grip);
        }
        using var headPen = new Pen(color, Math.Max(BallSimulation.RacketThickness * pixelsPerMeter, 3f));
        headPen.StartCap = headPen.EndCap = LineCap.Round;
        g.DrawLine(headPen, bottom, top);
    }

    private void DrawTrail(Graphics g)
    {
        if (trail.Count < 2)
        {
            return;
        }
        if (playMode)
        {
            DrawFadingTrail(g);
            return;
        }
        var points = new PointF[trail.Count];
        for (int i = 0; i < trail.Count; i++)
        {
            points[i] = ToScreen(trail[i].X, trail[i].Y);
        }
        using var trailPen = new Pen(Color.FromArgb(90, Color.Yellow), 1f);
        g.DrawLines(trailPen, points);

        using var dotBrush = new SolidBrush(PathDotColor);
        foreach (var (x, y) in pathDots)
        {
            PointF p = ToScreen(x, y);
            g.FillEllipse(dotBrush, p.X - PathDotRadius, p.Y - PathDotRadius, PathDotRadius * 2f, PathDotRadius * 2f);
        }
    }

    /// <summary>
    /// Play mode trail: only the last <see cref="FadingTrailDots"/> path dots (4 m of travel), fading from full
    /// brightness at the ball to nothing, with the line under them fading the same way.
    /// </summary>
    private void DrawFadingTrail(Graphics g)
    {
        float fadeLength = FadingTrailDots * PathDotSpacing; // m of path

        // Line: walk back from the ball, fading with distance travelled. Alpha is quantised so pens can be reused.
        const int levels = 16;
        var pens = new Pen?[levels + 1];
        try
        {
            float distance = 0f;
            for (int i = trail.Count - 1; i > 0 && distance < fadeLength; i--)
            {
                var (x1, y1) = trail[i];
                var (x0, y0) = trail[i - 1];
                distance += MathF.Sqrt((x1 - x0) * (x1 - x0) + (y1 - y0) * (y1 - y0));
                int level = (int)MathF.Round(levels * Math.Max(0f, 1f - distance / fadeLength));
                if (level == 0)
                {
                    break;
                }
                Pen pen = pens[level] ??= new Pen(Color.FromArgb(90 * level / levels, Color.Yellow), 1f);
                g.DrawLine(pen, ToScreen(x0, y0), ToScreen(x1, y1));
            }
        }
        finally
        {
            foreach (Pen? pen in pens)
            {
                pen?.Dispose();
            }
        }

        // Dots: the newest at full brightness, the 40th back nearly gone.
        int count = Math.Min(FadingTrailDots, pathDots.Count);
        for (int k = 0; k < count; k++)
        {
            var (x, y) = pathDots[pathDots.Count - 1 - k];
            int alpha = (int)(255f * (1f - (float)k / FadingTrailDots));
            using var brush = new SolidBrush(Color.FromArgb(alpha, PathDotColor));
            PointF p = ToScreen(x, y);
            g.FillEllipse(brush, p.X - PathDotRadius, p.Y - PathDotRadius, PathDotRadius * 2f, PathDotRadius * 2f);
        }
    }

    private void DrawContacts(Graphics g)
    {
        // First contact marker, in the colour of the surface that was hit.
        if (sim.FirstBounce is { } first)
        {
            DrawCross(g, ToScreen(first.ContactPoint.X, first.ContactPoint.Y), SurfaceColor(first.Surface));
        }

        // Spin after each collision, drawn at its contact point on the side the ball came from.
        foreach (BounceInfo b in sim.Bounces)
        {
            float normalSpeedIn = b.Surface == Surface.Ground ? -b.VelocityIn.Y : MathF.Abs(b.VelocityIn.X);
            if (normalSpeedIn < MinBounceSpeedForMarker)
            {
                continue; // skip the tiny bounces at the end of a roll
            }
            PointF p = ToScreen(b.ContactPoint.X, b.ContactPoint.Y);
            // GDI+ angles: 270 = above, 180 = left, 0 = right.
            float centreAngle = b.Surface == Surface.Ground ? 270f : b.VelocityIn.X > 0f ? 180f : 0f;
            float rpmOut = OmegaToRpm(b.SpinOut, b.VelocityOut.X);
            DrawSpinArrow(g, p, b.SpinOut, rpmOut, centreAngle, r: ContactArrowRadius, width: 2f, minLength: 60f);
            DrawContactSpinNumber(g, p, rpmOut, centreAngle);
        }
    }

    /// <summary>The flying ball, or while aiming the launch ball (plus the stopped ball, if any).</summary>
    private void DrawBalls(Graphics g, bool includeAimUi)
    {
        if (IsAiming)
        {
            // The stopped ball, or the frozen ball in play while aiming from the racket.
            if (showFinalBall || state == State.RacketAiming)
            {
                var (fx, fy) = sim.Position;
                DrawBall(g, ToScreen(fx, fy), sim.Angle);
            }

            var (lx, ly) = LaunchPoint;
            PointF c = ToScreen(lx, ly);
            if (includeAimUi)
            {
                DrawLaunchVector(g, c);
                // The arc is scaled to the aim's own maximum. For a stroke it is the racket's rotation,
                // orange counter-clockwise, cyan clockwise (like the spin buttons).
                float arcRpm = Aim.SpinRpm * MaxSpinRpm / MaxAimSpin;
                DrawSpinArrow(g, c, AimAngularVelocitySign(), arcRpm, 270f);
            }
            if (state != State.RacketAiming) // a stroke's arrow starts at the racket: no launch ball
            {
                DrawBall(g, c, 0f);
            }
            if (includeAimUi)
            {
                DrawSpinLabel(g, c, Aim.SpinRpm);
                DrawAimButtons(g);
            }
        }
        else
        {
            var (bx, by) = sim.Position;
            DrawBall(g, ToScreen(bx, by), sim.Angle);
        }
    }

    // ---- Corner insets: a 1 m x 1 m zoom of each ground/glass corner ----

    private RectangleF LeftInsetRect => new(InsetMargin, InsetMargin, insetSize, insetSize);

    private RectangleF RightInsetRect => new(ClientSize.Width - InsetMargin - insetSize, InsetMargin, insetSize, insetSize);

    /// <summary>
    /// Draws the court region [worldLeft, worldLeft + 1 m] x [0, 1 m] into <paramref name="rect"/>
    /// by temporarily switching the view transform, so the normal drawing code renders it zoomed.
    /// </summary>
    private void DrawCornerInset(Graphics g, RectangleF rect, float worldLeft, string title)
    {
        if (rect.Width < 40f)
        {
            return;
        }

        using (var bg = new SolidBrush(Color.FromArgb(18, 18, 18)))
        {
            g.FillRectangle(bg, rect);
        }

        const float pad = 6f; // keeps the glass and ground lines off the border
        float insetPpm = (rect.Width - 2f * pad) / CornerInsetMeters;
        float insetOriginX = rect.Left + pad - worldLeft * insetPpm;
        float insetGroundY = rect.Bottom - pad;

        GraphicsState saved = g.Save();
        g.SetClip(rect);
        (float ppm, float ox, float gy) = (pixelsPerMeter, originX, groundY);
        (pixelsPerMeter, originX, groundY) = (insetPpm, insetOriginX, insetGroundY);
        try
        {
            DrawInsetGrid(g, worldLeft);
            DrawCourt(g);
            DrawTrail(g);
            if (!playMode)
            {
                DrawContacts(g);
            }
            DrawRackets(g);
            DrawBalls(g, includeAimUi: false);
        }
        finally
        {
            (pixelsPerMeter, originX, groundY) = (ppm, ox, gy);
            g.Restore(saved);
        }

        using (var border = new Pen(Color.FromArgb(90, 90, 90), 1f))
        {
            g.DrawRectangle(border, rect.X, rect.Y, rect.Width, rect.Height);
        }
        // Title at the top on the glass side: the 45 degree line ends in the opposite top corner.
        string label = $"{title}, 1 m";
        SizeF size = g.MeasureString(label, smallFont);
        float lx = worldLeft < BallSimulation.NetX ? rect.Left + 10f : rect.Right - size.Width - 10f;
        g.DrawString(label, smallFont, Brushes.Gray, lx, rect.Top + 4f);
    }

    /// <summary>10 cm grid over the inset region, brighter every 50 cm.</summary>
    private void DrawInsetGrid(Graphics g, float worldLeft)
    {
        using var minor = new Pen(Color.FromArgb(38, 38, 38), 1f);
        using var major = new Pen(Color.FromArgb(70, 70, 70), 1f);
        int lines = (int)MathF.Round(CornerInsetMeters * 10f);
        PointF bottomLeft = ToScreen(worldLeft, 0f);
        PointF topRight = ToScreen(worldLeft + CornerInsetMeters, CornerInsetMeters);
        for (int i = 0; i <= lines; i++)
        {
            Pen pen = i % 5 == 0 ? major : minor;
            float x = ToScreen(worldLeft + i * 0.1f, 0f).X;
            float y = ToScreen(0f, i * 0.1f).Y;
            g.DrawLine(pen, x, bottomLeft.Y, x, topRight.Y);
            g.DrawLine(pen, bottomLeft.X, y, topRight.X, y);
        }

        // 45 degree line from the ground/glass corner into the court.
        bool leftCorner = worldLeft < BallSimulation.NetX;
        float cornerX = leftCorner ? worldLeft : worldLeft + CornerInsetMeters;
        float farX = leftCorner ? cornerX + CornerInsetMeters : cornerX - CornerInsetMeters;
        using var diagonal = new Pen(Color.FromArgb(150, 150, 150), 1f) { DashStyle = DashStyle.Dash };
        g.DrawLine(diagonal, ToScreen(cornerX, 0f), ToScreen(farX, CornerInsetMeters));
    }

    private void DrawCourt(Graphics g)
    {
        using (var groundPen = new Pen(GroundColor, 3f))
        {
            g.DrawLine(groundPen, 0, groundY, ClientSize.Width, groundY);
        }

        using (var glassPen = new Pen(GlassColor, 3f))
        {
            foreach (float x in new[] { 0f, BallSimulation.CourtLength })
            {
                PointF top = ToScreen(x, BallSimulation.GlassHeight);
                g.DrawLine(glassPen, top.X, groundY, top.X, top.Y);
            }
        }

        // Service lines, 6.95 m either side of the net: a short white mark on the ground.
        using (var servicePen = new Pen(Color.White, 2f))
        {
            foreach (float x in new[] { Rally.ServiceLineFromGlass, BallSimulation.CourtLength - Rally.ServiceLineFromGlass })
            {
                float sx = ToScreen(x, 0f).X;
                g.DrawLine(servicePen, sx, groundY - 1.5f, sx, groundY - 7f);
            }
        }

        PointF netTop = ToScreen(BallSimulation.NetX, BallSimulation.NetHeight);
        using (var netPen = new Pen(NetColor, 2f))
        {
            g.DrawLine(netPen, netTop.X, groundY, netTop.X, netTop.Y);
        }
    }

    /// <summary>
    /// Ticks every 10 cm (when there's room), longer at 50 cm, longest with a label at each metre.
    /// Ground ruler sits below the ground line; each half is measured from its own glass, increasing
    /// towards the net. Glass rulers sit outside each glass, measured up from the ground.
    /// </summary>
    private void DrawRulers(Graphics g)
    {
        using var groundPens = new RulerPens(GroundColor);
        using var glassPens = new RulerPens(GlassColor);
        using var groundBrush = new SolidBrush(GroundColor);
        using var glassBrush = new SolidBrush(GlassColor);

        const float lineOffset = 2f; // half the surface line width, so ticks start at its edge
        bool showSmallTicks = 0.1f * pixelsPerMeter >= 3f;

        // Ground: two halves, each from its glass (0) to the net.
        int halfTicks = (int)MathF.Round(BallSimulation.NetX * 10f);
        float top = groundY + lineOffset;
        for (int i = 0; i <= halfTicks; i++)
        {
            if (i % 5 != 0 && !showSmallTicks)
            {
                continue;
            }
            var (pen, len) = groundPens.ForTick(i);
            float d = i * 0.1f;
            foreach (float xWorld in new[] { d, BallSimulation.CourtLength - d })
            {
                if (i == halfTicks && xWorld != d)
                {
                    continue; // the net tick is shared by both halves
                }
                float x = ToScreen(xWorld, 0f).X;
                g.DrawLine(pen, x, top, x, top + len);
                if (i % 10 == 0 && i > 0)
                {
                    string label = $"{i / 10} m";
                    SizeF size = g.MeasureString(label, hudFont);
                    g.DrawString(label, hudFont, groundBrush, x - size.Width / 2f, top + len + 1f);
                }
            }
        }

        // Glass: height above the ground, on the outside of each glass.
        int glassTicks = (int)MathF.Round(BallSimulation.GlassHeight * 10f);
        foreach (int side in new[] { -1, 1 }) // -1 = left glass (ruler extends left), +1 = right glass
        {
            float glassX = ToScreen(side < 0 ? 0f : BallSimulation.CourtLength, 0f).X;
            for (int i = 0; i <= glassTicks; i++)
            {
                if (i % 5 != 0 && !showSmallTicks)
                {
                    continue;
                }
                float y = groundY - i * 0.1f * pixelsPerMeter;
                var (pen, len) = glassPens.ForTick(i);
                float start = glassX + side * lineOffset;
                float end = start + side * len;
                g.DrawLine(pen, start, y, end, y);
                if (i % 10 == 0 && i > 0)
                {
                    string label = $"{i / 10} m";
                    SizeF size = g.MeasureString(label, hudFont);
                    float lx = side > 0 ? end + 2f : end - 2f - size.Width;
                    g.DrawString(label, hudFont, glassBrush, lx, y - size.Height / 2f);
                }
            }
        }
    }

    /// <summary>Pens and tick lengths for the 10 cm / 50 cm / 1 m ruler marks.</summary>
    private sealed class RulerPens(Color color) : IDisposable
    {
        private readonly Pen small = new(Color.FromArgb(160, color), 1f);
        private readonly Pen half = new(color, 1.5f);
        private readonly Pen metre = new(color, 2.5f);

        public (Pen Pen, float Length) ForTick(int tenthsOfMetre) =>
            tenthsOfMetre % 10 == 0 ? (metre, 12f)
            : tenthsOfMetre % 5 == 0 ? (half, 8f)
            : (small, 4f);

        public void Dispose()
        {
            small.Dispose();
            half.Dispose();
            metre.Dispose();
        }
    }

    private static void DrawCross(Graphics g, PointF p, Color color)
    {
        const float s = 9f;
        using var pen = new Pen(Brighten(color), 3f);
        g.DrawLine(pen, p.X - s, p.Y - s, p.X + s, p.Y + s);
        g.DrawLine(pen, p.X - s, p.Y + s, p.X + s, p.Y - s);
    }

    /// <summary>Same hue at full brightness with a little white mixed in, e.g. green (0,128,0) -> (51,255,51).</summary>
    private static Color Brighten(Color c)
    {
        int max = Math.Max((int)c.R, Math.Max(c.G, c.B));
        float scale = 255f / Math.Max(1, max);
        const float white = 0.2f;
        int Channel(int v) => (int)Math.Min(255f, v * scale * (1f - white) + 255f * white);
        return Color.FromArgb(c.A, Channel(c.R), Channel(c.G), Channel(c.B));
    }

    /// <summary>Padel ball (at least <see cref="MinBallDrawRadius"/> so it stays visible), with a marker line to show rotation.</summary>
    private void DrawBall(Graphics g, PointF c, float angle)
    {
        float r = BallDrawRadius;
        g.FillEllipse(Brushes.Yellow, c.X - r, c.Y - r, r * 2, r * 2);
        using var markerPen = new Pen(Color.Black, 1.5f);
        g.DrawLine(markerPen, c.X, c.Y, c.X + r * MathF.Cos(angle), c.Y - r * MathF.Sin(angle));
    }

    /// <summary>Arrow in the launch direction, length proportional to launch speed.</summary>
    private void DrawLaunchVector(Graphics g, PointF c)
    {
        PointF tip = LaunchArrowTip();

        bool active = dragTarget == DragTarget.ArrowHead;
        using var pen = new Pen(active ? Color.Orange : Color.White, 2f);
        pen.CustomEndCap = new AdjustableArrowCap(4f, 5f);
        g.DrawLine(pen, c, tip);
        g.DrawString($"{Aim.Speed:0.#} m/s, {Aim.Angle:0}°", hudFont, Brushes.White, tip.X + 6f, tip.Y - 8f);
    }

    /// <summary>
    /// Curved arrow around <paramref name="c"/> showing a spin.
    /// Rotation sense follows <paramref name="angularVelocity"/> (counter-clockwise positive, only the sign is used),
    /// arc length is proportional to |<paramref name="topspinRpm"/>| (full <see cref="MaxSpinArcDegrees"/> at
    /// <see cref="MaxSpinRpm"/>), and colour is orange for topspin, cyan for backspin relative to travel.
    /// <paramref name="centreAngle"/> is where the arc is centred, in GDI+ degrees (clockwise from +x, 270 = up).
    /// </summary>
    private static void DrawSpinArrow(Graphics g, PointF c, float angularVelocity, float topspinRpm, float centreAngle,
        float r = 14f, float width = 1.5f, float minLength = 20f)
    {
        if (Math.Abs(topspinRpm) < 0.5f)
        {
            return;
        }

        float length = Math.Clamp(MaxSpinArcDegrees * Math.Abs(topspinRpm) / MaxSpinRpm, minLength, 340f);
        // GDI+ sweeps are clockwise-positive on screen; counter-clockwise spin sweeps negative.
        float sweep = angularVelocity > 0f ? -length : length;
        float start = centreAngle - sweep / 2f;

        using var pen = new Pen(topspinRpm > 0f ? Color.Orange : Color.Cyan, width);
        pen.CustomEndCap = new AdjustableArrowCap(3f, 4f);
        g.DrawArc(pen, c.X - r, c.Y - r, r * 2, r * 2, start, sweep);
    }

    /// <summary>
    /// Spin in rpm inside a contact point's spin arrow: offset from the contact point towards
    /// <paramref name="centreAngle"/> just far enough that the text clears the surface line.
    /// </summary>
    private void DrawContactSpinNumber(Graphics g, PointF p, float rpm, float centreAngle)
    {
        string text = $"{Math.Abs(rpm):0}";
        // Typographic format measures the glyphs tightly, without GDI+'s default padding.
        StringFormat format = StringFormat.GenericTypographic;
        SizeF size = g.MeasureString(text, smallFont, PointF.Empty, format);
        float a = centreAngle * MathF.PI / 180f;
        float dx = MathF.Cos(a), dy = MathF.Sin(a); // GDI+ screen direction (y down)
        const float gap = 3f;
        float cx = p.X + dx * (size.Width / 2f + gap);
        float cy = p.Y + dy * (size.Height / 2f + gap);
        Color color = rpm > 0.5f ? Color.Orange : rpm < -0.5f ? Color.Cyan : Color.Gray;
        using var brush = new SolidBrush(color);
        g.DrawString(text, smallFont, brush, cx - size.Width / 2f, cy - size.Height / 2f, format);
    }

    /// <summary>Small play button above the launch ball's rpm label; clicking it launches (same as Space).</summary>
    private RectangleF LaunchButtonRect()
    {
        const float width = 26f, height = 18f, gap = 4f;
        const float labelClearance = 18f; // matches DrawSpinLabel
        var (x, y) = LaunchPoint;
        PointF c = ToScreen(x, y);
        float bottom =c.Y - labelClearance - hudFont.Height - gap;
        return new RectangleF(c.X - width / 2f, bottom - height, width, height);
    }

    /// <summary>
    /// The play button with a spin button either side (counter-clockwise left, clockwise right), and above
    /// them speed down, cancel and speed up.
    /// </summary>
    private RectangleF AimButtonRect(AimButton button)
    {
        RectangleF play = LaunchButtonRect();
        const float gap = 4f;
        float column = button switch
        {
            AimButton.SpinCounterClockwise or AimButton.SpeedDown => -1f,
            AimButton.SpinClockwise or AimButton.SpeedUp => 1f,
            _ => 0f,
        };
        bool topRow = button is AimButton.Cancel or AimButton.SpeedDown or AimButton.SpeedUp;
        play.Offset(column * (play.Width + gap), topRow ? -(play.Height + gap) : 0f);
        return play;
    }

    private AimButton[] VisibleAimButtons() => state == State.RacketAiming
        ? [AimButton.Launch, AimButton.SpinCounterClockwise, AimButton.SpinClockwise, AimButton.Cancel, AimButton.SpeedDown, AimButton.SpeedUp]
        : [AimButton.Launch, AimButton.SpinCounterClockwise, AimButton.SpinClockwise, AimButton.SpeedDown, AimButton.SpeedUp];

    private void AddAimSpeed(float mps) => Aim.Speed = Math.Clamp(Aim.Speed + mps, MinLaunchSpeed, MaxAimSpeed);

    private AimButton HitAimButton(Point p)
    {
        if (!IsAiming)
        {
            return AimButton.None;
        }
        foreach (AimButton b in VisibleAimButtons())
        {
            if (AimButtonRect(b).Contains(p))
            {
                return b;
            }
        }
        return AimButton.None;
    }

    private void PressAimButton(AimButton button)
    {
        switch (button)
        {
            case AimButton.Launch:
                hoverAimButton = AimButton.None;
                Launch();
                break;
            case AimButton.SpinClockwise:
            case AimButton.SpinCounterClockwise:
                AddAimSpin(SpinStepRpmFor(button));
                break;
            case AimButton.SpeedDown:
                AddAimSpeed(-1f);
                break;
            case AimButton.SpeedUp:
                AddAimSpeed(1f);
                break;
            case AimButton.Cancel:
                hoverAimButton = AimButton.None;
                CancelRacketAim();
                break;
        }
    }

    /// <summary>
    /// rpm change (topspin positive) for a spin button. Clockwise is topspin for a ball travelling right
    /// and backspin for one travelling left. For a stroke it is the racket's rotation (counter-clockwise positive).
    /// </summary>
    private float SpinStepRpmFor(AimButton button)
    {
        if (state == State.RacketAiming)
        {
            return button == AimButton.SpinClockwise ? -StrokeRotationStepRpm : StrokeRotationStepRpm;
        }
        bool travellingRight = MathF.Cos(Aim.Angle * MathF.PI / 180f) >= 0f;
        bool clockwise = button == AimButton.SpinClockwise;
        return clockwise == travellingRight ? SpinStepRpm : -SpinStepRpm;
    }

    private void DrawAimButtons(Graphics g)
    {
        DrawLaunchButton(g);
        foreach (AimButton b in new[] { AimButton.SpinCounterClockwise, AimButton.SpinClockwise })
        {
            RectangleF r = AimButtonRect(b);
            DrawAimButtonFrame(g, r, hoverAimButton == b);

            // Curved arrow in the button's rotation direction, coloured by the spin it adds.
            const float radius = 5f;
            float cx = r.X + r.Width / 2f, cy = r.Y + r.Height / 2f;
            bool clockwise = b == AimButton.SpinClockwise;
            float sweep = clockwise ? 260f : -260f; // GDI+ sweeps are clockwise-positive
            float start = 270f - sweep / 2f;
            using var pen = new Pen(SpinStepRpmFor(b) > 0f ? Color.Orange : Color.Cyan, 1.5f);
            pen.CustomEndCap = new AdjustableArrowCap(3f, 3f);
            g.DrawArc(pen, cx - radius, cy - radius, radius * 2f, radius * 2f, start, sweep);
        }

        // Top row: - and + change the speed, X cancels a stroke. Drawn as strokes so they stay crisp.
        using var glyphPen = new Pen(Color.White, 2f);
        foreach (AimButton b in VisibleAimButtons())
        {
            if (b is not (AimButton.Cancel or AimButton.SpeedDown or AimButton.SpeedUp))
            {
                continue;
            }
            RectangleF r = AimButtonRect(b);
            DrawAimButtonFrame(g, r, hoverAimButton == b);
            float cx = r.X + r.Width / 2f, cy = r.Y + r.Height / 2f;
            const float s = 4.5f;
            if (b == AimButton.Cancel)
            {
                glyphPen.Color = Color.Salmon;
                g.DrawLine(glyphPen, cx - s, cy - s, cx + s, cy + s);
                g.DrawLine(glyphPen, cx - s, cy + s, cx + s, cy - s);
                glyphPen.Color = Color.White;
                continue;
            }
            g.DrawLine(glyphPen, cx - s, cy, cx + s, cy);
            if (b == AimButton.SpeedUp)
            {
                g.DrawLine(glyphPen, cx, cy - s, cx, cy + s);
            }
        }
    }

    private static void DrawAimButtonFrame(Graphics g, RectangleF r, bool hover)
    {
        using (var fill = new SolidBrush(hover ? Color.FromArgb(70, 110, 70) : Color.FromArgb(45, 45, 45)))
        {
            g.FillRectangle(fill, r);
        }
        using var border = new Pen(hover ? Color.LightGreen : Color.FromArgb(140, 140, 140), 1f);
        g.DrawRectangle(border, r.X, r.Y, r.Width, r.Height);
    }

    private void DrawLaunchButton(Graphics g)
    {
        RectangleF r = LaunchButtonRect();
        DrawAimButtonFrame(g, r, hoverAimButton == AimButton.Launch);

        // Right-facing triangle, centred.
        float cx = r.X + r.Width / 2f, cy = r.Y + r.Height / 2f;
        const float h = 5f; // half height of the triangle
        PointF[] triangle =
        [
            new(cx - h * 0.8f, cy - h),
            new(cx - h * 0.8f, cy + h),
            new(cx + h * 1.0f, cy),
        ];
        g.FillPolygon(Brushes.White, triangle);
    }

    /// <summary>Spin in rpm centred above the ball, clear of the spin arrow, coloured like it.</summary>
    private void DrawSpinLabel(Graphics g, PointF c, float rpm)
    {
        string text = $"{Math.Abs(rpm):0} rpm";
        Color color = rpm > 0.5f ? Color.Orange : rpm < -0.5f ? Color.Cyan : Color.Gray;
        SizeF size = g.MeasureString(text, hudFont);
        const float clearance = 18f; // spin arrow radius plus its arrowhead
        using var brush = new SolidBrush(color);
        g.DrawString(text, hudFont, brush, c.X - size.Width / 2f, c.Y - clearance - size.Height);
    }

    private void DrawHud(Graphics g)
    {
        var lines = new List<string>
        {
            $"Launch  speed {Aim.Speed,4:0.#} m/s [Up/Down]   angle {Aim.Angle,4:0} deg [Left/Right]   spin {SpinLabel(Aim.SpinRpm)} [Q/E, wheel]",
        };

        if (state == State.Aiming)
        {
            string stopped = showFinalBall ? $"Stopped after {MaxBounces} bounces.   " : "";
            lines.Add($"{stopped}Move ball [WASD or drag]   set vector [arrows or drag arrowhead]   launch [Space]");
        }
        else
        {
            var (vx, vy) = sim.Velocity;
            float speed = MathF.Sqrt(vx * vx + vy * vy);
            lines.Add($"Ball    speed {speed,5:0.0} m/s   spin {SpinLabel(OmegaToRpm(sim.AngularVelocity, vx))}   reset [R]");
        }

        lines.Add($"Air drag + Magnus: {(sim.AirEffects ? "on" : "off")} [M]   time x{TimeScales[timeScaleIndex]} [T]   {(paused ? "PAUSED " : "")}[P]");

        if (sim.LastBounce is { } b)
        {
            float inSpeed = MathF.Sqrt(b.VelocityIn.X * b.VelocityIn.X + b.VelocityIn.Y * b.VelocityIn.Y);
            float outSpeed = MathF.Sqrt(b.VelocityOut.X * b.VelocityOut.X + b.VelocityOut.Y * b.VelocityOut.Y);
            lines.Add($"Last bounce ({b.Surface.ToString().ToLowerInvariant()}):  in {inSpeed:0.0} m/s, {SpinLabel(OmegaToRpm(b.SpinIn, b.VelocityIn.X))}"
                    + $"  ->  out {outSpeed:0.0} m/s, {SpinLabel(OmegaToRpm(b.SpinOut, b.VelocityOut.X))}");
        }

        // Text sits between the two corner insets.
        float x = InsetMargin + insetSize + 12f;
        float y = HudTop;
        foreach (string line in lines)
        {
            g.DrawString(line, hudFont, Brushes.White, x, y);
            y += hudFont.Height + 2;
        }
    }

    /// <summary>Converts angular velocity to rpm where positive means topspin relative to the travel direction.</summary>
    private static float OmegaToRpm(float omega, float vx)
    {
        float rpm = omega * 60f / (2f * MathF.PI);
        return vx >= 0f ? -rpm : rpm;
    }

    private static string SpinLabel(float rpm) => rpm switch
    {
        > 0.5f => $"{rpm:0} rpm topspin",
        < -0.5f => $"{-rpm:0} rpm backspin",
        _ => "none",
    };

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            frameTimer.Dispose();
            copyPresetButton.Dispose();
            presetBox.Dispose();
            setPresetButton.Dispose();
            playButton.Dispose();
            mouseModeButton.Dispose();
            hudFont.Dispose();
            smallFont.Dispose();
            crossCursor.Dispose();
            sim.Dispose();
        }
        base.Dispose(disposing);
    }
}
