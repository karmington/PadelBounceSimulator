using System.Diagnostics;
using System.Drawing.Drawing2D;
using System.Text.Json;

namespace PadelBounceSimulator;

public class SimulatorForm : Form
{
    private enum State { Aiming, Flying }
    private enum DragTarget { None, Ball, ArrowHead }
    private enum AimButton { None, Launch, SpinCounterClockwise, SpinClockwise }

    // Layout (pixels). The whole court is scaled to fit the window; see UpdateLayout.
    private const float HudHeight = 125f;        // room for the text lines and preset controls at the top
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

    private readonly BallSimulation sim = new();
    private readonly System.Windows.Forms.Timer frameTimer = new() { Interval = 16 }; // ~60 fps
    private readonly Stopwatch clock = Stopwatch.StartNew();
    private readonly List<(float X, float Y)> trail = []; // world coordinates, so it survives resizing
    private readonly List<(float X, float Y)> pathDots = []; // a point every PathDotSpacing along the path
    private (float X, float Y) lastPathPoint;
    private float distanceSinceDot;
    private readonly Font hudFont = new("Consolas", 10f);
    private readonly Font smallFont = new("Consolas", 7.5f);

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
    private DragTarget dragTarget;
    private float restTimer;
    private bool showFinalBall; // shot ended at the bounce limit: keep drawing the ball where it stopped
    private AimButton hoverAimButton;
    private int wheelAccumulator;

    // Launch parameters
    private float launchX = 2f;           // m from the left glass
    private float launchY = 1f;           // m
    private float launchSpeed = 22f;      // m/s, a moderately powerful drive (~80 km/h)
    private float launchAngle = 4f;       // degrees, counter-clockwise from +x (right); range (-180, 180]
    private float launchSpinRpm = -1500f; // positive = topspin, negative = backspin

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

        Controls.Add(copyPresetButton);
        Controls.Add(presetBox);
        Controls.Add(setPresetButton);

        UpdateLayout();
        LoadLastPreset();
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

        // Preset controls sit under the HUD text, between the corner insets.
        if (setPresetButton != null)
        {
            int x = (int)(InsetMargin + insetSize + 12f);
            int y = 8 + 4 * (hudFont.Height + 2) + 4;
            copyPresetButton.Location = new Point(x, y);
            presetBox.Location = new Point(copyPresetButton.Right + 8, y + (copyPresetButton.Height - presetBox.Height) / 2);
            setPresetButton.Location = new Point(presetBox.Right + 8, y);
        }
    }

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
            launchSpeed, launchAngle, launchSpinRpm);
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
        if (p.Speed is float speed) launchSpeed = Math.Clamp(speed, MinLaunchSpeed, MaxLaunchSpeed);
        if (p.Angle is float angle) launchAngle = NormalizeAngle(angle);
        if (p.SpinRpm is float spin) launchSpinRpm = Math.Clamp(spin, -MaxSpinRpm, MaxSpinRpm);
        ResetToLaunchPosition(); // show the new launch straight away
    }

    private void Launch()
    {
        float omega = LaunchAngularVelocitySign() * MathF.Abs(launchSpinRpm) * 2f * MathF.PI / 60f;
        sim.Launch(launchX, launchY, launchSpeed, launchAngle, omega);
        trail.Clear();
        pathDots.Clear();
        pathDots.Add((launchX, launchY));
        lastPathPoint = (launchX, launchY);
        distanceSinceDot = 0f;
        showFinalBall = false;
        restTimer = 0f;
        dragTarget = DragTarget.None;
        Capture = false;
        state = State.Flying;
    }

    /// <summary>
    /// Sign of the launch angular velocity (Box2D: counter-clockwise positive). Topspin means the top of
    /// the ball moves forward: clockwise when travelling right, counter-clockwise when travelling left.
    /// </summary>
    private float LaunchAngularVelocitySign()
    {
        bool travellingRight = MathF.Cos(launchAngle * MathF.PI / 180f) >= 0f;
        bool topspin = launchSpinRpm > 0f;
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

        if (state == State.Flying && !paused)
        {
            float simDt = dt * TimeScales[timeScaleIndex];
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
            case Keys.Up: launchSpeed = Math.Min(launchSpeed + 1f, MaxLaunchSpeed); break;
            case Keys.Down: launchSpeed = Math.Max(launchSpeed - 1f, MinLaunchSpeed); break;
            // Left turns the arrow counter-clockwise (aims higher), Right clockwise (aims lower).
            case Keys.Left: launchAngle = NormalizeAngle(launchAngle + 1f); break;
            case Keys.Right: launchAngle = NormalizeAngle(launchAngle - 1f); break;
            // Spin
            case Keys.E: launchSpinRpm = Math.Min(launchSpinRpm + SpinStepRpm, MaxSpinRpm); break;
            case Keys.Q: launchSpinRpm = Math.Max(launchSpinRpm - SpinStepRpm, -MaxSpinRpm); break;
            case Keys.M: sim.AirEffects = !sim.AirEffects; break;
            case Keys.T: timeScaleIndex = (timeScaleIndex + 1) % TimeScales.Length; break;
            case Keys.P: paused = !paused; break;
            default: return false;
        }
        return true;
    }

    // ---- Mouse: while aiming, drag the ball to move the launch position,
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
        PointF c = ToScreen(launchX, launchY);
        float a = launchAngle * MathF.PI / 180f;
        float len = launchSpeed * ArrowPixelsPerMps;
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
        if (state != State.Aiming)
        {
            return DragTarget.None;
        }

        float grab = GrabRadiusPixels * GrabRadiusPixels;
        float toBall = DistanceSquared(mouse, ToScreen(launchX, launchY));
        float toTip = DistanceSquared(mouse, LaunchArrowTip());
        // At low speeds the two overlap; pick whichever is closer.
        if (toTip <= grab && toTip <= toBall)
        {
            return DragTarget.ArrowHead;
        }
        return toBall <= grab ? DragTarget.Ball : DragTarget.None;
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        ActiveControl = null; // clicking the court takes focus out of the preset box
        if (e.Button == MouseButtons.Left && HitAimButton(e.Location) is var aimButton && aimButton != AimButton.None)
        {
            PressAimButton(aimButton);
            return;
        }
        if (e.Button == MouseButtons.Left)
        {
            dragTarget = HitTest(e.Location);
            Capture = dragTarget != DragTarget.None;
        }
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        switch (dragTarget)
        {
            case DragTarget.Ball:
            {
                var (x, y) = ToWorld(e.Location);
                SetLaunchPosition(x, y);
                break;
            }
            case DragTarget.ArrowHead:
            {
                PointF c = ToScreen(launchX, launchY);
                float dx = e.X - c.X, dy = c.Y - e.Y; // screen y is down, world y is up
                float speed = MathF.Sqrt(dx * dx + dy * dy) / ArrowPixelsPerMps;
                float angle = MathF.Atan2(dy, dx) * 180f / MathF.PI;
                // Snap to 0.5 m/s and 1 degree so values are easy to repeat.
                launchSpeed = Math.Clamp(MathF.Round(speed * 2f) / 2f, MinLaunchSpeed, MaxLaunchSpeed);
                launchAngle = NormalizeAngle(MathF.Round(angle));
                break;
            }
        }

        hoverAimButton = dragTarget == DragTarget.None ? HitAimButton(e.Location) : AimButton.None;
        DragTarget hover = dragTarget != DragTarget.None ? dragTarget : HitTest(e.Location);
        Cursor = hoverAimButton != AimButton.None ? Cursors.Hand : hover switch
        {
            DragTarget.Ball => Cursors.SizeAll,
            DragTarget.ArrowHead => Cursors.Cross,
            _ => Cursors.Default,
        };
    }

    /// <summary>Wheel up = toward topspin, wheel down = toward backspin, one <see cref="SpinStepRpm"/> per notch.</summary>
    protected override void OnMouseWheel(MouseEventArgs e)
    {
        base.OnMouseWheel(e);
        // Touchpads send fractions of a notch (Delta < 120); accumulate until a whole step.
        wheelAccumulator += e.Delta;
        int notches = wheelAccumulator / SystemInformation.MouseWheelScrollDelta;
        if (notches != 0)
        {
            wheelAccumulator -= notches * SystemInformation.MouseWheelScrollDelta;
            launchSpinRpm = Math.Clamp(launchSpinRpm + notches * SpinStepRpm, -MaxSpinRpm, MaxSpinRpm);
        }
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (e.Button == MouseButtons.Left)
        {
            dragTarget = DragTarget.None;
            Capture = false;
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
        DrawContacts(g);
        DrawBalls(g, includeAimUi: true);

        DrawCornerInset(g, LeftInsetRect, worldLeft: 0f, "Left corner");
        DrawCornerInset(g, RightInsetRect, worldLeft: BallSimulation.CourtLength - CornerInsetMeters, "Right corner");

        DrawHud(g);
    }

    private void DrawTrail(Graphics g)
    {
        if (trail.Count < 2)
        {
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
        if (state == State.Aiming)
        {
            if (showFinalBall)
            {
                var (fx, fy) = sim.Position;
                DrawBall(g, ToScreen(fx, fy), sim.Angle);
            }

            PointF c = ToScreen(launchX, launchY);
            if (includeAimUi)
            {
                DrawLaunchVector(g, c);
                DrawSpinArrow(g, c, LaunchAngularVelocitySign(), launchSpinRpm, 270f);
            }
            DrawBall(g, c, 0f);
            if (includeAimUi)
            {
                DrawSpinLabel(g, c, launchSpinRpm);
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
            DrawContacts(g);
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
        g.DrawString($"{launchSpeed:0.#} m/s, {launchAngle:0}°", hudFont, Brushes.White, tip.X + 6f, tip.Y - 8f);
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
        PointF c = ToScreen(launchX, launchY);
        float bottom = c.Y - labelClearance - hudFont.Height - gap;
        return new RectangleF(c.X - width / 2f, bottom - height, width, height);
    }

    /// <summary>The play button with a spin button either side: counter-clockwise on the left, clockwise on the right.</summary>
    private RectangleF AimButtonRect(AimButton button)
    {
        RectangleF play = LaunchButtonRect();
        const float gap = 4f;
        float offset = button switch
        {
            AimButton.SpinCounterClockwise => -(play.Width + gap),
            AimButton.SpinClockwise => play.Width + gap,
            _ => 0f,
        };
        play.Offset(offset, 0f);
        return play;
    }

    private AimButton HitAimButton(Point p)
    {
        if (state != State.Aiming)
        {
            return AimButton.None;
        }
        foreach (AimButton b in new[] { AimButton.Launch, AimButton.SpinCounterClockwise, AimButton.SpinClockwise })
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
                launchSpinRpm = Math.Clamp(launchSpinRpm + SpinStepRpmFor(button), -MaxSpinRpm, MaxSpinRpm);
                break;
        }
    }

    /// <summary>
    /// rpm change (topspin positive) for a spin button. Clockwise is topspin for a ball travelling right
    /// and backspin for one travelling left.
    /// </summary>
    private float SpinStepRpmFor(AimButton button)
    {
        bool travellingRight = MathF.Cos(launchAngle * MathF.PI / 180f) >= 0f;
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
            $"Launch  speed {launchSpeed,4:0.#} m/s [Up/Down]   angle {launchAngle,4:0} deg [Left/Right]   spin {SpinLabel(launchSpinRpm)} [Q/E, wheel]",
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
        float y = 8f;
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
            hudFont.Dispose();
            smallFont.Dispose();
            sim.Dispose();
        }
        base.Dispose(disposing);
    }
}
