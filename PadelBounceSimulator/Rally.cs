namespace PadelBounceSimulator;

/// <summary>
/// Play mode rules on top of <see cref="BallSimulation"/>: the serve, the player's racket target, a simple
/// AI on the right racket, and when a rally ends. Has no UI, so it can be run headlessly.
/// Racket 0 is the player's (left half), racket 1 the AI's (right half).
/// </summary>
public sealed class Rally(BallSimulation sim)
{
    public const float ServiceLineFromGlass = 3.05f;  // service lines are 6.95 m from the net
    public const float RacketStartFromGlass = 2.2f;   // starting position, behind the service line
    public const float RacketStartY = 1f;             // head centre height
    // A new ball waits here, still: 15 cm behind the service line, at waist height (~1 m).
    public const float ServeX = ServiceLineFromGlass - 0.15f, ServeY = 1.0f;
    // The court is drawn at ~65 px per metre, so small hand movements are big racket movements. The player's
    // racket follows the mouse with a slow time constant (small flicks give moderate swings) and a cap of
    // 12 m/s at the head centre: flat out sends a ball at rest away at ~17 m/s.
    private const float PlayerRacketMaxSpeed = 12f;
    private const float PlayerRacketFollowTime = 0.05f;

    // Click strokes: the racket is given a speed and slows down with this time constant (a 15 m/s stroke
    // travels ~1.5 m). The mouse takes over again below StrokeEndSpeed.
    public const float MaxStrokeSpeed = 25f;
    public const float StrokeEndSpeed = 2f;          // fastest point of the head: centre speed + rotation at the tip
    // ~31 rad/s, a fast wrist flick (~4.7 m/s at the head's tip). Slowing down like the stroke, a rotation
    // of w turns the racket by about w * StrokeDecayTime in all: up to ~180 degrees.
    public const float MaxStrokeRotationRpm = 300f;
    private const float StrokeDecayTime = 0.1f;

    // AI: gets into position at AiMoveSpeed, then swings through the ball along its face normal. Its racket
    // is only solid during the swing, so it can't clip the ball by accident while getting into position.
    private const float AiMoveSpeed = 9f;
    private const float AiMaxSwingSpeed = 20f;
    private const float AiWaitDistance = 0.45f;  // how far behind the ball (along the swing) it waits
    private const float AiSwingDistance = 0.5f;  // starts the swing when the ball is this close in front
    private const float AiReach = 0.10f;         // ball must be within this of the head centre, across the face
    private const float AiMinHitHeight = 0.3f;   // lets low balls rise after the bounce before hitting
    private const float AiMaxSwingTime = 0.12f;  // s; gives up a swing that hasn't met the ball

    private int processedBounces;      // entries of sim.Bounces already applied to the rules
    private int lastHitter = -1;       // 0 = player, 1 = AI, -1 = the serve hasn't been struck yet
    private bool bouncedOnOpponentSide; // the last shot has bounced in the opponent's half
    private int groundBounces;         // ground bounces of the last shot
    private bool serveInPlay;          // the serve hasn't been returned yet, so it must bounce first
    private float aiSwingTime = -1f;   // time into the current swing, or -1 when not swinging
    private Action<float, float>? stepCallback;

    /// <summary>Where the player wants the left racket's head centre (m), e.g. under the mouse.</summary>
    public (float X, float Y) PlayerTarget { get; set; } = (RacketStartFromGlass, RacketStartY);

    /// <summary>Player racket angle in degrees: 90 = upright, more tilts the top back (opens the face).</summary>
    public float PlayerAngleDegrees { get; set; } = 90f;

    /// <summary>True once the point has been decided (or <see cref="End"/> was called).</summary>
    public bool IsOver { get; private set; }

    /// <summary>Racket hits by the player and by the AI since the serve.</summary>
    public int PlayerHits { get; private set; }
    public int AiHits { get; private set; }

    /// <summary>Points won since play mode started.</summary>
    public int PlayerPoints { get; private set; }
    public int AiPoints { get; private set; }

    /// <summary>Winner of the last point (0 = player, 1 = AI, -1 = none yet) and why it ended.</summary>
    public int LastPointWinner { get; private set; } = -1;
    public string LastPointReason { get; private set; } = "";

    /// <summary>Puts both rackets at their starting positions and serves.</summary>
    public void Start()
    {
        sim.RacketsEnabled = true;
        sim.EndStroke(0);
        PlayerTarget = (RacketStartFromGlass, RacketStartY);
        PlayerAngleDegrees = 90f;
        sim.PlaceRacket(0, RacketStartFromGlass, RacketStartY, MathF.PI / 2f);
        sim.PlaceRacket(1, BallSimulation.CourtLength - RacketStartFromGlass, RacketStartY, MathF.PI / 2f);
        PlayerPoints = AiPoints = 0;
        LastPointWinner = -1;
        LastPointReason = "";
        Serve();
    }

    public void Stop()
    {
        sim.EndStroke(0);
        sim.RacketsEnabled = false;
    }

    /// <summary>A new ball hangs still behind the left service line until the player serves it.</summary>
    public void Serve()
    {
        sim.Hold(ServeX, ServeY);
        processedBounces = 0;
        lastHitter = -1;
        bouncedOnOpponentSide = false;
        groundBounces = 0;
        serveInPlay = true;
        aiSwingTime = -1f;
        sim.SetRacketSolid(1, false);
        IsOver = false;
        PlayerHits = AiHits = 0;
    }

    /// <summary>True while a stroke started by <see cref="Stroke"/> is moving the player's racket.</summary>
    public bool IsStroking => sim.IsStroking(0);

    /// <summary>
    /// Strikes the player's racket: it moves off at <paramref name="speed"/> m/s towards
    /// <paramref name="angleDegrees"/> and slows down, ignoring <see cref="PlayerTarget"/> until it is below
    /// <see cref="StrokeEndSpeed"/> or reaches the edge of its half. It also turns at
    /// <paramref name="rotationRpm"/> (counter-clockwise positive) about the head centre, slowing down the same
    /// way. Whatever it meets on the way it hits, and the hit is scored like any other.
    /// </summary>
    public void Stroke(float speed, float angleDegrees, float rotationRpm = 0f)
    {
        float a = angleDegrees * MathF.PI / 180f;
        speed = Math.Clamp(speed, 0f, MaxStrokeSpeed);
        float w = Math.Clamp(rotationRpm, -MaxStrokeRotationRpm, MaxStrokeRotationRpm) * 2f * MathF.PI / 60f;
        sim.StartStroke(0, speed * MathF.Cos(a), speed * MathF.Sin(a), w, StrokeDecayTime);
    }

    /// <summary>
    /// Moves the player's racket straight to a pose (head centre in m, tilt in degrees) while play is frozen,
    /// e.g. while setting up a stroke. Kept in its half; refused (returns false) if the head would overlap
    /// the ball, which would knock it when play resumes.
    /// </summary>
    public bool PlacePlayerRacket(float x, float y, float tiltDegrees)
    {
        tiltDegrees = Math.Clamp(tiltDegrees, 0f, 180f);
        float a = tiltDegrees * MathF.PI / 180f;
        (x, y) = ClampRacketTarget(x, y, a, side: 0);
        if (HeadOverlapsBall(x, y, a))
        {
            return false;
        }
        sim.PlaceRacket(0, x, y, a);
        PlayerTarget = (x, y);
        PlayerAngleDegrees = tiltDegrees;
        return true;
    }

    private bool HeadOverlapsBall(float x, float y, float angle)
    {
        var (bx, by) = sim.Position;
        float ux = MathF.Cos(angle), uy = MathF.Sin(angle);
        const float half = BallSimulation.RacketHeadLength / 2f;
        float t = Math.Clamp((bx - x) * ux + (by - y) * uy, -half, half); // closest point on the head's axis
        float dx = bx - (x + ux * t), dy = by - (y + uy * t);
        const float r = BallSimulation.BallRadius + BallSimulation.RacketThickness / 2f + 0.005f;
        return dx * dx + dy * dy < r * r;
    }

    /// <summary>Ends the stroke once it has slowed down or left the racket's area; the racket then holds still.</summary>
    private void UpdateStroke()
    {
        if (!IsStroking)
        {
            return;
        }
        var (x, y, angle) = sim.GetRacket(0);
        var (cx, cy) = ClampRacketTarget(x, y, angle, side: 0);
        if (sim.StrokeSpeed(0) < StrokeEndSpeed || cx != x || cy != y)
        {
            sim.EndStroke(0);
            PlayerTarget = (cx, cy); // mouse control resumes from here
            // Keep the angle the stroke turned the racket to (within the wheel's range), rather than turning back.
            PlayerAngleDegrees = Math.Clamp(angle * 180f / MathF.PI, 0f, 180f);
        }
    }

    /// <summary>
    /// Ends the point when the ball leaves the court or stops: the hitter wins if the shot had already
    /// bounced in the opponent's half, otherwise the opponent does.
    /// </summary>
    public void End()
    {
        if (lastHitter < 0)
        {
            IsOver = true;
            return;
        }
        if (bouncedOnOpponentSide)
        {
            Award(lastHitter, "the ball went out of play after bouncing in");
        }
        else
        {
            Award(1 - lastHitter, "the ball went out without bouncing in");
        }
    }

    private void Award(int winner, string reason)
    {
        if (IsOver)
        {
            return; // the point was already decided
        }
        IsOver = true;
        if (winner == 0) PlayerPoints++; else AiPoints++;
        LastPointWinner = winner;
        LastPointReason = reason;
    }

    /// <summary>Moves both rackets and advances the simulation by <paramref name="dt"/> seconds.</summary>
    public void Advance(float dt, Action<float, float>? onStep = null)
    {
        if (!IsStroking) // a stroke ignores the player's target until it has slowed down
        {
            float angle = PlayerAngleDegrees * MathF.PI / 180f;
            var (px, py) = ClampRacketTarget(PlayerTarget.X, PlayerTarget.Y, angle, side: 0);
            sim.SetRacketTarget(0, px, py, angle, PlayerRacketMaxSpeed, PlayerRacketFollowTime);
        }

        // The AI decides every physics step (not every frame), so a fast ball can't skip past its swing window.
        stepCallback = onStep;
        UpdateAi();
        sim.Advance(dt, OnStep);
    }

    private void OnStep(float x, float y)
    {
        stepCallback?.Invoke(x, y);
        UpdateStroke();
        ApplyRules();
        UpdateAi();
    }

    /// <summary>
    /// Scoring, applied to each new contact. After a shot:
    /// - its first ground bounce must be in the opponent's half, else the opponent wins the point;
    /// - a second ground bounce wins the point for the hitter (the attacker);
    /// - hitting the opponent's back glass before the ground loses it (point for the defender);
    /// - the serve must bounce before it is returned; volleying it gives the point to the server.
    /// Glass after the bounce, the hitter's own glass and the net are all in play.
    /// </summary>
    private void ApplyRules()
    {
        IReadOnlyList<BounceInfo> bounces = sim.Bounces;
        for (; processedBounces < bounces.Count && !IsOver; processedBounces++)
        {
            BounceInfo b = bounces[processedBounces];
            int side = b.ContactPoint.X < BallSimulation.NetX ? 0 : 1; // half (or glass) the contact is on
            switch (b.Surface)
            {
                case Surface.Racket:
                    if (serveInPlay && lastHitter >= 0 && side != lastHitter && !bouncedOnOpponentSide)
                    {
                        Award(lastHitter, "the serve was volleyed before it bounced");
                        break;
                    }
                    if (lastHitter >= 0 && side != lastHitter)
                    {
                        serveInPlay = false; // the receiver has returned the serve
                    }
                    lastHitter = side;
                    bouncedOnOpponentSide = false;
                    groundBounces = 0;
                    if (side == 1) AiHits++; else PlayerHits++;
                    break;

                case Surface.Ground when lastHitter >= 0:
                    groundBounces++;
                    if (groundBounces == 1)
                    {
                        if (side == 1 - lastHitter)
                        {
                            bouncedOnOpponentSide = true;
                        }
                        else
                        {
                            Award(1 - lastHitter, "the ball bounced on the hitter's own side");
                        }
                    }
                    else
                    {
                        Award(lastHitter, "two bounces");
                    }
                    break;

                case Surface.Glass when lastHitter >= 0:
                    if (!bouncedOnOpponentSide && side == 1 - lastHitter)
                    {
                        Award(side, "the ball hit the back glass before the ground");
                    }
                    break;
            }
        }
    }

    /// <summary>
    /// AI for the right racket. It works out the face angle and swing speed that send the ball to a landing
    /// spot on the player's side, waits just behind the ball on that swing line, then swings through it.
    /// Goes back to its start position after hitting, or while the ball is on the player's side.
    /// </summary>
    private void UpdateAi()
    {
        var (rx, ry, _) = sim.GetRacket(1);
        var (bx, by) = sim.Position;
        float tx = BallSimulation.CourtLength - RacketStartFromGlass, ty = RacketStartY;
        float angle = 80f * MathF.PI / 180f; // ready position: nearly upright, face slightly open
        float speed = AiMoveSpeed;
        bool swing = false;
        // Play the ball once the player has hit it into this half; a serve only after it has bounced.
        bool aiToPlay = lastHitter == 0 && (!serveInPlay || bouncedOnOpponentSide);
        if (!IsOver && aiToPlay && bx > BallSimulation.NetX)
        {
            var (nx, ny, swingSpeed) = PlanAiShot(bx, by, sim.Velocity);
            angle = MathF.Atan2(-nx, ny); // racket axis (head direction): the face normal turned 90 degrees clockwise

            float dx = bx - rx, dy = by - ry;
            float along = dx * nx + dy * ny;   // > 0: ball in front of the face
            float across = -dx * ny + dy * nx; // offset along the racket axis
            const float contact = BallSimulation.BallRadius + BallSimulation.RacketThickness / 2f;
            bool ballInReach = along > contact + 0.01f && along < AiSwingDistance && MathF.Abs(across) < AiReach;

            if (aiSwingTime >= 0f && aiSwingTime < AiMaxSwingTime && along > 0f)
            {
                swing = true; // keep swinging through
            }
            else if (by >= AiMinHitHeight && ballInReach)
            {
                swing = true; // start a swing
                aiSwingTime = 0f;
            }

            if (swing)
            {
                tx = bx + nx * AiSwingDistance;
                ty = by + ny * AiSwingDistance;
                speed = swingSpeed;
            }
            else
            {
                // Wait behind the ball on the swing line (passing through it is fine: not solid yet).
                tx = bx - nx * AiWaitDistance;
                ty = Math.Max(by - ny * AiWaitDistance, AiMinHitHeight);
            }
        }

        if (swing)
        {
            aiSwingTime += 1f / 600f;
        }
        else
        {
            aiSwingTime = -1f;
        }
        sim.SetRacketSolid(1, swing);
        (tx, ty) = ClampRacketTarget(tx, ty, angle, side: 1);
        sim.SetRacketTarget(1, tx, ty, angle, speed);
    }

    /// <summary>
    /// Face normal (pointing at the player's side) and swing speed for a return. First a launch velocity u
    /// that lands deep on the player's side and clears the net (simple ballistics, aiming short of the
    /// target because drag is ignored). For a heavy racket moving along its normal n at speed S, a ball
    /// arriving with velocity v leaves with u = v + (1 + e)(S - v.n) n, so n must lie along u - v and
    /// S = |u - v| / (1 + e) + v.n.
    /// </summary>
    private static (float Nx, float Ny, float Speed) PlanAiShot(float bx, float by, (float X, float Y) v)
    {
        const float g = 9.81f, landX = 3.5f, netClearance = 0.8f;
        float ux = -12f, uy = 0f;
        for (float h = 13f; h >= 6f; h -= 1f)
        {
            float t = (bx - landX) / h;
            ux = -h;
            uy = (0.5f * g * t * t - by) / t;
            float tn = (bx - BallSimulation.NetX) / h;
            if (by + uy * tn - 0.5f * g * tn * tn >= BallSimulation.NetHeight + netClearance)
            {
                break; // the fastest return that clears the net
            }
        }

        float dx = ux - v.X, dy = uy - v.Y;
        float len = MathF.Sqrt(dx * dx + dy * dy);
        if (len < 1e-3f)
        {
            return (-1f, 0f, AiMoveSpeed);
        }
        float nx = dx / len, ny = dy / len;
        if (nx > -0.2f)
        {
            // The face must point back towards the net side; keep it from turning edge-on or backwards.
            nx = -0.2f;
            ny = MathF.Sign(ny) * MathF.Sqrt(1f - nx * nx);
        }
        float speed = len / (1f + BallSimulation.RacketApparentRestitution) + (v.X * nx + v.Y * ny);
        return (nx, ny, Math.Clamp(speed, 1f, AiMaxSwingSpeed));
    }

    /// <summary>Keeps a racket head in its own half, inside the glass and above the ground.</summary>
    public static (float X, float Y) ClampRacketTarget(float x, float y, float angle, int side)
    {
        const float wallGap = 0.15f;
        float minX = side == 0 ? wallGap : BallSimulation.NetX + wallGap;
        float maxX = side == 0 ? BallSimulation.NetX - wallGap : BallSimulation.CourtLength - wallGap;
        float minY = MathF.Abs(MathF.Sin(angle)) * BallSimulation.RacketHeadLength / 2f + BallSimulation.RacketThickness / 2f + 0.01f;
        return (Math.Clamp(x, minX, maxX), Math.Clamp(y, minY, BallSimulation.GlassHeight));
    }
}
