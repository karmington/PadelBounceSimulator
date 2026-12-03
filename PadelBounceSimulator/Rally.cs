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
    // Player.MoveSpeed at the head centre: 12 m/s flat out sends a ball at rest away at ~17 m/s.
    private const float PlayerRacketFollowTime = 0.05f;

    // Click strokes: the racket is given a speed (up to Player.Power) and slows down with this time constant
    // (a 15 m/s stroke travels ~1.5 m). The mouse takes over again below StrokeEndSpeed.
    public const float StrokeEndSpeed = 2f;          // fastest point of the head: centre speed + rotation at the tip
    // Rotation up to Player.Spin: 300 rpm is ~31 rad/s, a fast wrist flick (~4.7 m/s at the head's tip).
    // Slowing down like the stroke, a rotation of w turns the racket by about w * StrokeDecayTime in all.
    private const float StrokeDecayTime = 0.1f;

    // AI: gets into position at Ai.MoveSpeed, then swings through the ball along its face normal (up to
    // Ai.Power), brushing up it for topspin (Ai.Spin). Its racket is always solid: while the ball isn't
    // its to play (e.g. a serve that hasn't bounced, which it mustn't touch), it steps out of the ball's path.
    private const float AiFastestReturnPerPower = 0.65f; // fastest return (horizontal m/s) per m/s of Ai.Power
    private const float AiMaxAimErrorDegrees = 10f;      // at accuracy 0
    private const float AiMaxPaceError = 0.2f;           // at accuracy 0
    private const float AiMaxPredictionError = 3f;       // m of misjudged landing spot, at prediction accuracy 0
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
    private float aiReactionTimer;     // s left before the AI reacts to the player's last hit
    private Action<float, float>? stepCallback;

    // The AI's aim error for its next return, drawn when the player hits (see AiAttributes.Accuracy), from a
    // small seeded generator whose state is copied with the rally, so a copy run ahead predicts the same errors.
    private float aiAimError;  // degrees
    private float aiPaceError; // fraction
    private bool aiJudgedOut;  // the AI has called the player's last shot out, so it won't volley it
    private uint randomState = 0x9E3779B9u;

    /// <summary>The player's racket (left). Changes apply straight away.</summary>
    public PlayerAttributes Player { get; } = PlayerAttributes.DefaultPlayer();

    /// <summary>The AI's racket (right) as it plays now: <see cref="AiBase"/> at the current <see cref="AiSkill"/>.</summary>
    public AiAttributes Ai { get; } = AiAttributes.DefaultAi();

    /// <summary>
    /// The AI's stats at skill 1 ("full", the attributes file). Set these (then call <see cref="ApplyAiSkill"/>,
    /// or <see cref="Start"/>) rather than <see cref="Ai"/>, which is recomputed from them.
    /// </summary>
    public AiAttributes AiBase { get; } = AiAttributes.DefaultAi();

    /// <summary>
    /// The AI's skill: 1 (<see cref="AiBase"/>) at the start of play, up by its learn rate for each rally you win, to
    /// <see cref="AiAttributes.MaxSkill"/> (200%).
    /// </summary>
    public float AiSkill { get; private set; } = 1f;

    /// <summary>Rallies (points) the AI has learned from since <see cref="Start"/>: the ones you won.</summary>
    public int RalliesPlayed { get; private set; }

    /// <summary>Sets <see cref="Ai"/> from <see cref="AiBase"/> at <paramref name="skill"/> (by default the current skill).</summary>
    public void ApplyAiSkill(float? skill = null)
    {
        AiSkill = Math.Clamp(skill ?? AiSkill, 1f, AiAttributes.MaxSkill);
        Ai.CopyFrom(AiAttributes.AtSkill(AiBase, AiSkill));
    }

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

    /// <summary>Padel score: points (15/30/40, golden point), games and sets.</summary>
    public PadelScore Score { get; } = new();

    /// <summary>Who serves the current point: 0 = you, 1 = AI. The AI serves first; it switches after every point.</summary>
    public int Server { get; private set; } = 1;

    /// <summary>Where the ball waits for the serve: 15 cm behind the server's service line, at waist height.</summary>
    public (float X, float Y) ServePosition => Server == 0 ? (ServeX, ServeY) : (BallSimulation.CourtLength - ServeX, ServeY);

    /// <summary>True while the ball waits for your serve.</summary>
    public bool PlayerServing => Server == 0 && sim.IsHeld;

    // The AI's serve: the ball hangs this long (game time) before it swings, so you can get ready.
    private const float AiServeDelay = 0.8f;
    private const float AiServeLandFromNet = 3.5f; // it aims at the middle of your service box (6.95 m deep)
    private float aiServeTimer;

    /// <summary>Winner of the last point (0 = player, 1 = AI, -1 = none yet) and why it ended.</summary>
    public int LastPointWinner { get; private set; } = -1;
    public string LastPointReason { get; private set; } = "";

    /// <summary>
    /// Whether the last point ended on a foul (an error: own-side bounce, back glass before the ground, a
    /// volleyed serve, out without bouncing in) rather than a winner, and where the ball was when it ended.
    /// </summary>
    public bool LastPointFoul { get; private set; }
    public (float X, float Y) LastPointPosition { get; private set; }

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
        Score.Reset();
        Server = 1; // the AI serves first
        LastPointWinner = -1;
        LastPointReason = "";
        RalliesPlayed = 0;
        ApplyAiSkill(1f); // a new game: the AI starts at its full stats and improves rally by rally
        Array.Fill(aiLearnedLift, float.NaN); // and learns its launches afresh
        Array.Fill(aiLearnedSpin, 0f);
        Serve();
    }

    public void Stop()
    {
        sim.EndStroke(0);
        sim.RacketsEnabled = false;
    }

    /// <summary>A new ball hangs still behind the server's service line until it is served (the same server: replaying a point doesn't switch).</summary>
    public void Serve()
    {
        var (sx, sy) = ServePosition;
        sim.Hold(sx, sy);
        if (IsStroking)
        {
            sim.EndStroke(0); // a new ball: the racket stops where it is
        }
        processedBounces = 0;
        lastHitter = -1;
        bouncedOnOpponentSide = false;
        groundBounces = 0;
        serveInPlay = true;
        aiSwingTime = -1f;
        aiReactionTimer = 0f;
        aiJudgedOut = false;
        aiShot = AiShot.Undecided;
        offReceiverGlass = false;
        lastContactStep = int.MinValue / 2;
        sim.SetRacketSolid(1, true); // the AI racket is always physical (it dodges balls it mustn't touch)
        IsOver = false;
        PlayerHits = AiHits = 0;
        if (Server == 1)
        {
            PrepareAiServe();
        }
    }

    /// <summary>
    /// The AI's serve: it plans a serve into the middle of your service box, with this point's aim error, and
    /// stands its racket just behind the ball on that swing line; it swings after <see cref="AiServeDelay"/>.
    /// </summary>
    private void PrepareAiServe()
    {
        aiShot = AiShot.Serve;
        aiPlanAge = int.MaxValue;
        aiServeTimer = AiServeDelay;
        float miss = 1f - Ai.Accuracy;
        aiAimError = miss * AiMaxAimErrorDegrees * NextSigned();
        aiPaceError = miss * AiMaxPaceError * NextSigned();
        var (bx, by) = sim.Position;
        var (nx, ny, _) = PlanAiShot(bx, by, (0f, 0f));
        float angle = MathF.Atan2(-nx, ny);
        var (px, py) = ClampRacketTarget(bx - nx * AiWaitDistance, by - ny * AiWaitDistance, angle, side: 1);
        sim.PlaceRacket(1, px, py, angle);
    }

    /// <summary>
    /// A serve from (bx, by) into your service box: the flattest launch (-5 to 25 degrees) that lands
    /// <see cref="AiServeLandFromNet"/> short of the net and clears it by 15 cm.
    /// </summary>
    private (float X, float Y) PlanServe(float bx, float by)
    {
        float target = BallSimulation.NetX - AiServeLandFromNet;
        for (float deg = -5f; deg <= 25f; deg += 2.5f)
        {
            float a = deg * MathF.PI / 180f, cos = MathF.Cos(a), sin = MathF.Sin(a);
            float lo = 3f, hi = Math.Max(Ai.Power, 4f);
            if (LandX(bx, by, -hi * cos, hi * sin) > target)
            {
                continue; // can't reach that far at this angle
            }
            for (int i = 0; i < 14; i++)
            {
                float mid = (lo + hi) / 2f;
                if (LandX(bx, by, -mid * cos, mid * sin) > target) lo = mid; else hi = mid;
            }
            float s = (lo + hi) / 2f;
            if (HeightAtNet(bx, by, -s * cos, s * sin) >= BallSimulation.NetHeight + 0.15f)
            {
                return (-s * cos, s * sin);
            }
        }
        return (-8f, 3f); // a gentle ball over
    }

    /// <summary>
    /// Copies the rules' state from <paramref name="other"/> (which runs on another simulation), e.g. to run a
    /// copy of the point ahead. The simulation itself is copied with <see cref="BallSimulation.CopyStateFrom"/>.
    /// </summary>
    public void CopyStateFrom(Rally other)
    {
        (processedBounces, lastHitter, bouncedOnOpponentSide, groundBounces, serveInPlay, aiSwingTime) =
            (other.processedBounces, other.lastHitter, other.bouncedOnOpponentSide, other.groundBounces, other.serveInPlay, other.aiSwingTime);
        (aiReactionTimer, aiAimError, aiPaceError, randomState, aiJudgedOut) =
            (other.aiReactionTimer, other.aiAimError, other.aiPaceError, other.randomState, other.aiJudgedOut);
        (aiShot, aiPlannedLaunch, aiPlanAge) = (other.aiShot, other.aiPlannedLaunch, other.aiPlanAge);
        (aiSwingLaunch, aiLiftUsed) = (other.aiSwingLaunch, other.aiLiftUsed);
        other.aiLearnedLift.CopyTo(aiLearnedLift, 0);
        other.aiLearnedSpin.CopyTo(aiLearnedSpin, 0);
        (stepCount, lastContactStep, offReceiverGlass) = (other.stepCount, other.lastContactStep, other.offReceiverGlass);
        Player.CopyFrom(other.Player);
        Ai.CopyFrom(other.Ai);
        AiBase.CopyFrom(other.AiBase);
        (AiSkill, RalliesPlayed) = (other.AiSkill, other.RalliesPlayed);
        Score.CopyFrom(other.Score);
        (Server, aiServeTimer) = (other.Server, other.aiServeTimer);
        DirectionalSwing = other.DirectionalSwing;
        (PlayerTarget, PlayerAngleDegrees, IsOver, PlayerHits, AiHits) =
            (other.PlayerTarget, other.PlayerAngleDegrees, other.IsOver, other.PlayerHits, other.AiHits);
        (PlayerPoints, AiPoints, LastPointWinner, LastPointReason) =
            (other.PlayerPoints, other.AiPoints, other.LastPointWinner, other.LastPointReason);
        (LastPointFoul, LastPointPosition) = (other.LastPointFoul, other.LastPointPosition);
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
        speed = Math.Clamp(speed, 0f, Player.Power);
        float w = Math.Clamp(rotationRpm, -Player.Spin, Player.Spin) * 2f * MathF.PI / 60f;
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
            // After every stroke the racket snaps back upright (at the racket's top turn rate, ~40 rad/s).
            PlayerAngleDegrees = 90f;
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
            Award(lastHitter, "the ball went out of play after bouncing in", foul: false);
        }
        else
        {
            Award(1 - lastHitter, "the ball went out without bouncing in", foul: true);
        }
    }

    /// <summary>True if <paramref name="x"/> is in the service box of half <paramref name="side"/>: from the net to the service line (on it counts as in).</summary>
    private static bool InServiceBox(float x, int side) => side == 1
        ? x <= BallSimulation.CourtLength - ServiceLineFromGlass
        : x >= ServiceLineFromGlass;

    /// <param name="foul">The point was lost by an error (a fault) rather than won by a winning shot.</param>
    private void Award(int winner, string reason, bool foul)
    {
        if (IsOver)
        {
            return; // the point was already decided
        }
        IsOver = true;
        if (winner == 0) PlayerPoints++; else AiPoints++;
        Score.PointWon(winner);
        Server = 1 - Server; // the serve switches after every point
        // The AI learns only from the rallies you win (counted, so 20 x 0.05 is exactly 200%); losing one
        // doesn't make it better.
        if (winner == 0)
        {
            RalliesPlayed++;
        }
        ApplyAiSkill(1f + RalliesPlayed * AiBase.LearnRate);
        LastPointWinner = winner;
        LastPointReason = reason;
        LastPointFoul = foul;
        LastPointPosition = sim.Position;
    }

    /// <summary>
    /// Control scheme. Off ("even"): the racket follows the mouse with the same top speed every way. On
    /// ("directional"): full speed horizontally but only <see cref="PlayerAttributes.VerticalSwing"/> of it
    /// vertically, on an ellipse between, since a lob needs far less ball speed than a drive.
    /// </summary>
    public bool DirectionalSwing { get; set; }

    /// <summary>Moves both rackets and advances the simulation by <paramref name="dt"/> seconds.</summary>
    public void Advance(float dt, Action<float, float>? onStep = null)
    {
        if (!IsStroking) // a stroke ignores the player's target until it has slowed down
        {
            float angle = PlayerAngleDegrees * MathF.PI / 180f;
            var (px, py) = ClampRacketTarget(PlayerTarget.X, PlayerTarget.Y, angle, side: 0);
            float maxSpeedY = DirectionalSwing ? Player.MoveSpeed * Player.VerticalSwing : Player.MoveSpeed;
            sim.SetRacketTarget(0, px, py, angle, Player.MoveSpeed, PlayerRacketFollowTime, maxSpeedY);
        }

        // The AI decides every physics step (not every frame), so a fast ball can't skip past its swing window.
        stepCallback = onStep;
        UpdateAi();
        sim.Advance(dt, OnStep);
    }

    private void OnStep(float x, float y)
    {
        stepCallback?.Invoke(x, y);
        stepCount++;
        aiReactionTimer = Math.Max(0f, aiReactionTimer - 1f / 600f); // one physics step
        aiServeTimer = Math.Max(0f, aiServeTimer - 1f / 600f);
        UpdateStroke();
        ApplyRules();
        UpdateAi();
    }

    /// <summary>
    /// Scoring, applied to each new contact. After a shot:
    /// - its first ground bounce must be in the opponent's half, else the opponent wins the point;
    /// - a second ground bounce wins the point for the hitter (the attacker);
    /// - hitting the opponent's back glass before the ground loses it (point for the defender);
    /// - the serve must bounce before it is returned; volleying it gives the point to the server;
    /// - the serve's first bounce must be in the receiver's service box (between the net and the service
    ///   line), else the receiver wins the point;
    /// - a hit must be on the hitter's own side, not the hitter's second in a row, and of a ball coming towards
    ///   the hitter (or back out off their own glass), else the opponent wins the point (see <see cref="IllegalContact"/>).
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
                {
                    int hitter = b.Racket >= 0 ? b.Racket : side;
                    if (hitter == lastHitter && stepCount - lastContactStep <= ContactGraceSteps)
                    {
                        lastContactStep = stepCount; // still the same hit (a contact can last a few steps)
                        break;
                    }
                    lastContactStep = stepCount;
                    if (lastHitter >= 0 && IllegalContact(b, hitter, side) is string why)
                    {
                        Award(1 - hitter, why, foul: true);
                        break;
                    }
                    if (serveInPlay && lastHitter >= 0 && hitter != lastHitter && !bouncedOnOpponentSide)
                    {
                        Award(lastHitter, "the serve was volleyed before it bounced", foul: true);
                        break;
                    }
                    if (lastHitter >= 0 && hitter != lastHitter)
                    {
                        serveInPlay = false; // the receiver has returned the serve
                    }
                    lastHitter = hitter;
                    bouncedOnOpponentSide = false;
                    offReceiverGlass = false;
                    groundBounces = 0;
                    if (hitter == 1) AiHits++; else PlayerHits++;
                    if (hitter == 1 && aiShot != AiShot.Undecided)
                    {
                        LearnFromAiHit(b); // how the ball really left, for its next shots
                    }
                    if (hitter == 0)
                    {
                        aiReactionTimer = Ai.ReactionDelay; // the AI's reaction starts from the player's contact
                        float miss = 1f - Ai.Accuracy;
                        aiAimError = miss * AiMaxAimErrorDegrees * NextSigned();
                        aiPaceError = miss * AiMaxPaceError * NextSigned();
                        // Line call: will this go out (past the AI's back glass before the ground)? Judged
                        // with an error that shrinks with prediction accuracy.
                        float judgedLanding = sim.PredictLandingX()
                            + (1f - Ai.PredictionAccuracy) * AiMaxPredictionError * NextSigned();
                        aiJudgedOut = judgedLanding > BallSimulation.CourtLength;
                        aiShot = AiShot.Undecided; // the AI picks its reply once the ball reaches its half
                    }
                    break;
                }

                case Surface.Ground when lastHitter >= 0:
                    groundBounces++;
                    if (groundBounces == 1)
                    {
                        if (side != 1 - lastHitter)
                        {
                            Award(1 - lastHitter, "the ball bounced on the hitter's own side", foul: true);
                        }
                        else if (serveInPlay && !InServiceBox(b.ContactPoint.X, side))
                        {
                            Award(1 - lastHitter, "the serve landed past the service line", foul: true);
                        }
                        else
                        {
                            bouncedOnOpponentSide = true;
                        }
                    }
                    else
                    {
                        Award(lastHitter, "two bounces", foul: false);
                    }
                    break;

                case Surface.Glass when lastHitter >= 0:
                    if (!bouncedOnOpponentSide && side == 1 - lastHitter)
                    {
                        Award(side, "the ball hit the back glass before the ground", foul: true);
                    }
                    else if (side == 1 - lastHitter)
                    {
                        offReceiverGlass = true; // it comes back out off the receiver's glass: still theirs to play
                    }
                    break;
            }
        }
    }

    // Contacts by the same racket within this many physics steps (50 ms) count as one hit.
    private const int ContactGraceSteps = 30;
    private const float AwaySpeed = 0.5f; // m/s; a ball moving away from the hitter faster than this can't be hit
    private int stepCount;                // physics steps run, for timing contacts
    private int lastContactStep = int.MinValue / 2;
    private bool offReceiverGlass;        // the current shot has come back off the receiver's back glass

    /// <summary>
    /// Why a new hit by <paramref name="hitter"/> is illegal, or null if it is legal. A hit must be on the
    /// hitter's own side of the net (rackets can reach over it), must not be the hitter's second hit in a row,
    /// and the ball must be coming towards the hitter, except a ball coming back out off the hitter's own back
    /// glass (played as in padel).
    /// </summary>
    private string? IllegalContact(BounceInfo b, int hitter, int ballSide)
    {
        if (ballSide != hitter)
        {
            return "the ball was hit on the opponent's side of the net";
        }
        if (hitter == lastHitter)
        {
            return "the ball was hit twice";
        }
        float away = hitter == 0 ? b.VelocityIn.X : -b.VelocityIn.X; // > 0: moving towards the opponent
        if (away > AwaySpeed && !offReceiverGlass)
        {
            return "the ball was hit while moving away from the hitter";
        }
        return null;
    }

    /// <summary>
    /// AI for the right racket. It works out the face angle and swing speed that send the ball to a landing
    /// spot on the player's side, waits just behind the ball on that swing line, then swings through it.
    /// Goes back to its start position after hitting, or while the ball is on the player's side.
    /// </summary>
    private void UpdateAi()
    {
        bool aiServing = Server == 1 && sim.IsHeld && lastHitter < 0 && !IsOver;
        if (aiReactionTimer > 0f || (aiServing && aiServeTimer > 0f))
        {
            // Still reacting to the player's hit, or waiting to serve: the racket holds where it is (still solid).
            var (hx, hy, ha) = sim.GetRacket(1);
            aiSwingTime = -1f;
            sim.SetRacketTarget(1, hx, hy, ha, Ai.MoveSpeed);
            return;
        }
        var (rx, ry, _) = sim.GetRacket(1);
        var (bx, by) = sim.Position;
        float tx = BallSimulation.CourtLength - RacketStartFromGlass, ty = RacketStartY;
        float angle = 80f * MathF.PI / 180f; // ready position: nearly upright, face slightly open
        float speed = Ai.MoveSpeed;
        bool swing = false;
        // Play the ball once the player has hit it into this half: after it bounces, or as a volley unless it's
        // the serve or the AI has judged it out (then it steps aside and lets it go).
        bool aiToPlay = aiServing || (lastHitter == 0 && (bouncedOnOpponentSide || (!serveInPlay && !aiJudgedOut)));
        if (!IsOver && aiToPlay && bx > BallSimulation.NetX)
        {
            if (aiShot == AiShot.Undecided)
            {
                // Chosen once per ball, as it comes into this half: a lob now and then if you're at the net.
                // Against a net player mostly lobs and dipping passes, so it doesn't get a ball at chest height.
                bool playerAtNet = sim.GetRacket(0).X >= BallSimulation.NetX - AiNetZone;
                float r = playerAtNet ? (NextSigned() + 1f) / 2f : 1f;
                aiShot = r < Ai.LobChance ? AiShot.Lob : r < Ai.LobChance + Ai.PassChance ? AiShot.Pass : AiShot.Flat;
                aiPlanAge = int.MaxValue; // plan afresh
            }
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
                // Through the ball along the face normal at the swing speed, and up along the face at the
                // brush speed: (ny, -nx) is "up" the back of a ball going left, which gives it topspin.
                // Capped at half the swing speed: a steeper brush slides off the ball instead of driving it.
                float brush = Math.Min(Ai.Spin * 2f * MathF.PI / 60f * BallSimulation.RacketHeadLength / 2f, swingSpeed / 2f);
                float brushDistance = AiSwingDistance * brush / swingSpeed;
                tx = bx + nx * AiSwingDistance + ny * brushDistance;
                ty = by + ny * AiSwingDistance - nx * brushDistance;
                speed = MathF.Sqrt(swingSpeed * swingSpeed + brush * brush);
            }
            else
            {
                // Wait behind the ball on the swing line.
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
        (tx, ty) = ClampRacketTarget(tx, ty, angle, side: 1);
        if (!aiToPlay && !IsOver)
        {
            // The racket is always solid, so a ball that isn't the AI's to play (above all a serve that hasn't
            // bounced: touching it is a foul) must not meet it. Step out of its path if needed.
            (tx, ty) = DodgeBall(tx, ty, angle, rx, ry);
        }
        sim.SetRacketTarget(1, tx, ty, angle, speed);
    }

    // Dodging: the ball's path is predicted (gravity only) until it reaches the ground, and the racket head
    // kept at least AiDodgeClearance from it, beyond touching distance.
    private const float AiDodgeClearance = 0.15f;  // m between the ball's surface and the racket's
    private const float AiDodgeHorizon = 1.2f;     // s of ball path considered
    private const float AiDodgeStep = 0.02f;       // s between path samples
    private const float AiDodgeGrid = 0.25f;       // m between the spots considered for stepping aside
    private readonly List<(float X, float Y)> ballPath = [];

    /// <summary>
    /// Returns (<paramref name="x"/>, <paramref name="y"/>) if a racket there at <paramref name="angle"/> is
    /// clear of the ball's coming path; otherwise the clear spot in the AI's half nearest to where the racket
    /// is now (<paramref name="rx"/>, <paramref name="ry"/>), so it steps aside rather than through the path.
    /// </summary>
    private (float X, float Y) DodgeBall(float x, float y, float angle, float rx, float ry)
    {
        PredictBallPath();
        if (ballPath.Count == 0 || IsClear(x, y, angle))
        {
            return (x, y);
        }
        (float X, float Y) best = (x, y);
        float bestDistance = float.MaxValue;
        for (float cx = BallSimulation.NetX + 0.3f; cx < BallSimulation.CourtLength - 0.1f; cx += AiDodgeGrid)
        {
            for (float cy = 0.2f; cy <= 2.6f; cy += AiDodgeGrid)
            {
                var (px, py) = ClampRacketTarget(cx, cy, angle, side: 1);
                float d = (px - rx) * (px - rx) + (py - ry) * (py - ry);
                if (d < bestDistance && IsClear(px, py, angle))
                {
                    (best, bestDistance) = ((px, py), d);
                }
            }
        }
        return best;
    }

    /// <summary>Ball positions every <see cref="AiDodgeStep"/> until it reaches the ground or leaves the court.</summary>
    private void PredictBallPath()
    {
        ballPath.Clear();
        var (x, y) = sim.Position;
        var (vx, vy) = sim.Velocity;
        if (sim.IsHeld)
        {
            return; // a waiting serve isn't going anywhere
        }
        for (float t = 0f; t < AiDodgeHorizon; t += AiDodgeStep)
        {
            x += vx * AiDodgeStep;
            vy -= 9.81f * AiDodgeStep;
            y += vy * AiDodgeStep;
            if (y < BallSimulation.BallRadius || x < 0f || x > BallSimulation.CourtLength)
            {
                break; // after the bounce the ball is the AI's to play; past the glass it's gone
            }
            ballPath.Add((x, y));
        }
    }

    /// <summary>True if a racket head at (x, y) and <paramref name="angle"/> stays clear of the predicted ball path.</summary>
    private bool IsClear(float x, float y, float angle)
    {
        float ux = MathF.Cos(angle), uy = MathF.Sin(angle);
        const float half = BallSimulation.RacketHeadLength / 2f;
        const float r = BallSimulation.BallRadius + BallSimulation.RacketThickness / 2f + AiDodgeClearance;
        foreach (var (px, py) in ballPath)
        {
            float t = Math.Clamp((px - x) * ux + (py - y) * uy, -half, half); // closest point on the head's axis
            float dx = px - (x + ux * t), dy = py - (y + uy * t);
            if (dx * dx + dy * dy < r * r)
            {
                return false;
            }
        }
        return true;
    }

    /// <summary>
    /// Face normal (pointing at the player's side) and swing speed for a return. First the launch velocity u
    /// for the chosen shot (<see cref="PlanLaunch"/>), put off by the aim error drawn for this ball
    /// (<see cref="AiAttributes.Accuracy"/>). For a heavy racket moving along its normal n at speed S, a ball
    /// arriving with velocity v leaves with u = v + (1 + e)(S - v.n) n, so n must lie along u - v and
    /// S = |u - v| / (1 + e) + v.n.
    /// </summary>
    private (float Nx, float Ny, float Speed) PlanAiShot(float bx, float by, (float X, float Y) v)
    {
        // Planning runs a few hundred flight predictions, so it is refreshed every few steps, not every one.
        if (aiPlanAge >= AiReplanSteps)
        {
            aiPlannedLaunch = LessBrushLift(PlanLaunch(bx, by)); // the brush adds the rest
            aiPlanAge = 0;
        }
        aiPlanAge++;
        var (ux, uy) = aiPlannedLaunch;

        // Accuracy: turn the planned launch by the aim error and scale it by the pace error.
        float e = aiAimError * MathF.PI / 180f, pace = 1f + aiPaceError;
        (ux, uy) = ((ux * MathF.Cos(e) - uy * MathF.Sin(e)) * pace, (ux * MathF.Sin(e) + uy * MathF.Cos(e)) * pace);
        aiSwingLaunch = (ux, uy); // what the swing asks for, to compare with how the ball really leaves

        float dx = ux - v.X, dy = uy - v.Y;
        float len = MathF.Sqrt(dx * dx + dy * dy);
        if (len < 1e-3f)
        {
            return (-1f, 0f, Ai.MoveSpeed);
        }
        float nx = dx / len, ny = dy / len;
        if (nx > -0.2f)
        {
            // The face must point back towards the net side; keep it from turning edge-on or backwards.
            nx = -0.2f;
            ny = MathF.Sign(ny) * MathF.Sqrt(1f - nx * nx);
        }
        float speed = len / (1f + BallSimulation.RacketApparentRestitution) + (v.X * nx + v.Y * ny);
        return (nx, ny, Math.Clamp(speed, 1f, Ai.Power));
    }

    // Shot planning. Flights are predicted with drag and the spin learned for the shot type, at this step.
    private const float PlanStep = 1f / 100f;
    private const int AiReplanSteps = 6;          // physics steps between plans (100 Hz)
    private const float AiNetZone = 3f;           // you count as "at the net" within this of it
    private const float FlatMinLandFromGlass = 1.5f; // flat shots must land at least this far in from your glass
    private const float FlatMinLandFromNet = 0.5f;
    private const float LobLandFromGlass = 2f;    // lobs land this far from your glass
    private const float LobClearance = 1.2f;      // m above your racket head where the lob passes over it

    private const float PassNetWindow = 0.25f;     // a pass crosses the net at most this far above it, aiming at the middle
    private const float PassMaxHeightAtYou = 0.5f; // and is this low or lower when it reaches your racket's x
    // The ball leaves the AI's racket climbing faster than the swing asks (the topspin brush, and friction with
    // the incoming ball and its spin), and keeps some spin, which the plain flight model doesn't know. Both grow
    // with pace and spin, so the AI learns them from its own hits, per shot type: after each hit it compares the
    // ball's real upward speed and spin with what it asked for, and moves its estimate this far towards them.
    // Shots are then planned as they will really fly (with that spin) and the racket is asked for that much
    // less upward speed. Until a shot type has been played, the lift is guessed as BrushLift x sqrt(brush speed)
    // (fitted headlessly at default spin) and the spin as none.
    private const float BrushLift = 0.5f;
    private const float LaunchLearnRate = 0.6f;
    private readonly float[] aiLearnedLift = [float.NaN, float.NaN, float.NaN, float.NaN, float.NaN]; // m/s, by AiShot; NaN: not yet
    private readonly float[] aiLearnedSpin = new float[5];                                   // rad/s, by AiShot
    private (float X, float Y) aiSwingLaunch; // the ball velocity the current swing aims for (aim error included)

    /// <summary>Spin (rad/s) the AI expects its ball to carry for the current shot type, for planning flights.</summary>
    private float ExpectedSpin => aiLearnedSpin[(int)aiShot];

    /// <summary>After an AI hit: learn how the ball really left compared with what the swing asked for.</summary>
    private void LearnFromAiHit(BounceInfo hit)
    {
        int shot = (int)aiShot;
        // The swing asked for aiSwingLaunch, which already had the expected lift taken off: the real lift is
        // whatever the ball gained on top of it.
        float lift = hit.VelocityOut.Y - aiSwingLaunch.Y;
        aiLearnedLift[shot] = float.IsNaN(aiLearnedLift[shot]) ? lift : aiLearnedLift[shot] + LaunchLearnRate * (lift - aiLearnedLift[shot]);
        aiLearnedSpin[shot] += LaunchLearnRate * (hit.SpinOut - aiLearnedSpin[shot]);
    }

    private float aiLiftUsed; // the lift taken off the current plan

    private enum AiShot { Undecided, Flat, Lob, Pass, Serve }

    /// <summary>Speed (m/s) the AI's face slides up the ball while swinging (see the swing in <see cref="UpdateAi"/>).</summary>
    private float AiBrushSpeed => Ai.Spin * 2f * MathF.PI / 60f * BallSimulation.RacketHeadLength / 2f;

    /// <summary>
    /// The launch to ask of the racket for a ball that should really fly at <paramref name="launch"/>. The brush
    /// is capped at half the swing speed (as in the swing), estimated from the launch and the incoming ball.
    /// </summary>
    private (float X, float Y) LessBrushLift((float X, float Y) launch)
    {
        var (vx, vy) = sim.Velocity;
        float swing = MathF.Sqrt((launch.X - vx) * (launch.X - vx) + (launch.Y - vy) * (launch.Y - vy))
            / (1f + BallSimulation.RacketApparentRestitution);
        float brush = Math.Min(AiBrushSpeed, swing / 2f);
        float learned = aiLearnedLift[(int)aiShot];
        aiLiftUsed = float.IsNaN(learned) ? BrushLift * MathF.Sqrt(brush) : learned;
        return (launch.X, launch.Y - aiLiftUsed);
    }
    private AiShot aiShot;                        // chosen once per ball (reset on each of your hits)
    private (float X, float Y) aiPlannedLaunch;   // ball velocity the AI wants after its hit (before aim error)
    private int aiPlanAge = int.MaxValue;         // steps since the plan was made

    /// <summary>The launch velocity for the chosen shot from (bx, by), falling back pass → lob → flat when one isn't possible.</summary>
    private (float X, float Y) PlanLaunch(float bx, float by) => aiShot switch
    {
        AiShot.Lob => PlanLob(bx, by) ?? PlanFlat(bx, by),
        AiShot.Pass => PlanPass(bx, by) ?? PlanLob(bx, by) ?? PlanFlat(bx, by),
        AiShot.Serve => PlanServe(bx, by),
        _ => PlanFlat(bx, by),
    };

    /// <summary>
    /// A dipping pass against a net player: the fastest shot that crosses the net low (in the middle of
    /// <see cref="PassNetWindow"/> above it), is at most <see cref="PassMaxHeightAtYou"/> high when it reaches your
    /// racket's x (or lands before it), and lands in. Null if none can.
    /// </summary>
    private (float X, float Y)? PlanPass(float bx, float by)
    {
        float playerX = sim.GetRacket(0).X;
        float target = BallSimulation.NetHeight + PassNetWindow / 2f;
        float fastest = Math.Max(Ai.Power * AiFastestReturnPerPower, 5f);
        for (float h = fastest; h >= 4f; h -= 0.5f)
        {
            if (SolveForNetHeight(bx, by, h, target) is not float vy)
            {
                continue;
            }
            var (land, atYou) = BallSimulation.PredictFlight(bx, by, -h, vy, ExpectedSpin, sim.AirEffects, playerX, PlanStep);
            if (land > BallSimulation.NetX - FlatMinLandFromNet)
            {
                break; // already too short; slower only lands shorter
            }
            if (land >= FlatMinLandFromGlass && (float.IsNaN(atYou) || atYou <= PassMaxHeightAtYou))
            {
                return (-h, vy);
            }
        }
        return null;
    }

    /// <summary>Upward launch speed that crosses the net at <paramref name="height"/> with horizontal speed h, or null if out of reach.</summary>
    private float? SolveForNetHeight(float bx, float by, float h, float height)
    {
        // Height at the net rises with the upward launch speed: bisect.
        float lo = -12f, hi = 15f;
        if (HeightAtNet(bx, by, -h, hi) < height)
        {
            return null; // can't get up to it at this pace
        }
        for (int i = 0; i < 14; i++)
        {
            float mid = (lo + hi) / 2f;
            if (HeightAtNet(bx, by, -h, mid) < height) lo = mid; else hi = mid;
        }
        return (lo + hi) / 2f;
    }

    /// <summary>
    /// The fastest shot (horizontal launch speed up to <see cref="AiFastestReturnPerPower"/> x power) that
    /// crosses the net in the middle of the <see cref="AiAttributes.NetWindow"/> above it and lands in your half.
    /// </summary>
    private (float X, float Y) PlanFlat(float bx, float by)
    {
        float target = BallSimulation.NetHeight + Ai.NetWindow / 2f;
        float fastest = Math.Max(Ai.Power * AiFastestReturnPerPower, 5f);
        for (float h = fastest; h >= 4f; h -= 0.5f)
        {
            if (SolveForNetHeight(bx, by, h, target) is not float vy)
            {
                continue;
            }
            float land = BallSimulation.PredictFlight(bx, by, -h, vy, ExpectedSpin, sim.AirEffects, float.NaN, PlanStep).LandX;
            if (land > BallSimulation.NetX - FlatMinLandFromNet)
            {
                break; // already too short; slower only lands shorter
            }
            if (land >= FlatMinLandFromGlass && LandsInIfHitHarder(bx, by, -h, vy))
            {
                return (-h, vy); // the fastest that lands in, with a margin (faster ones were too deep)
            }
        }
        return (-6f, 3f); // nothing fits: a gentle ball back
    }

    // Safety margin for flat shots: they must still land in if hit this much harder and higher, so the faster
    // the shot (the more a small error carries), the further from your glass it is aimed.
    private const float MarginPace = 1.03f, MarginDegrees = 1f;

    private bool LandsInIfHitHarder(float bx, float by, float vx, float vy)
    {
        // Clockwise for a ball going left (and counter-clockwise going right) turns it upwards.
        float a = MarginDegrees * MathF.PI / 180f * MathF.Sign(vx);
        float hx = (vx * MathF.Cos(a) - vy * MathF.Sin(a)) * MarginPace, hy = (vx * MathF.Sin(a) + vy * MathF.Cos(a)) * MarginPace;
        return BallSimulation.PredictFlight(bx, by, hx, hy, ExpectedSpin, sim.AirEffects, float.NaN, PlanStep).LandX >= BallSimulation.BallRadius;
    }

    /// <summary>Height (m) at which a ball launched from (bx, by) at (vx, vy) crosses the net; -1 if it lands first.</summary>
    private float HeightAtNet(float bx, float by, float vx, float vy)
    {
        float y = BallSimulation.PredictFlight(bx, by, vx, vy, ExpectedSpin, sim.AirEffects, BallSimulation.NetX, PlanStep).YAtProbe;
        return float.IsNaN(y) ? -1f : y;
    }

    /// <summary>
    /// A lob landing <see cref="LobLandFromGlass"/> from your glass and passing <see cref="LobClearance"/> above
    /// your racket head: the flattest launch angle (40-75 degrees) that does both, or null if none can.
    /// </summary>
    private (float X, float Y)? PlanLob(float bx, float by)
    {
        var (px, py, _) = sim.GetRacket(0);
        for (float deg = 40f; deg <= 75f; deg += 5f)
        {
            float a = deg * MathF.PI / 180f, cos = MathF.Cos(a), sin = MathF.Sin(a);
            // Further with more speed: bisect the speed for the landing spot.
            float lo = 3f, hi = 30f;
            if (LandX(bx, by, -hi * cos, hi * sin) > LobLandFromGlass)
            {
                continue; // can't reach that deep at this angle
            }
            for (int i = 0; i < 14; i++)
            {
                float mid = (lo + hi) / 2f;
                if (LandX(bx, by, -mid * cos, mid * sin) > LobLandFromGlass) lo = mid; else hi = mid;
            }
            float s = (lo + hi) / 2f;
            float overYou = BallSimulation.PredictFlight(bx, by, -s * cos, s * sin, ExpectedSpin, sim.AirEffects, px, PlanStep).YAtProbe;
            if (!float.IsNaN(overYou) && overYou >= py + LobClearance)
            {
                return (-s * cos, s * sin);
            }
        }
        return null;
    }

    private float LandX(float bx, float by, float vx, float vy) =>
        BallSimulation.PredictFlight(bx, by, vx, vy, ExpectedSpin, sim.AirEffects, float.NaN, PlanStep).LandX;

    /// <summary>Uniform in [-1, 1) from a xorshift generator (deterministic, and copied by <see cref="CopyStateFrom"/>).</summary>
    private float NextSigned()
    {
        randomState ^= randomState << 13;
        randomState ^= randomState >> 17;
        randomState ^= randomState << 5;
        return (randomState >> 8) / (float)(1 << 24) * 2f - 1f;
    }

    /// <summary>A racket head may reach this far past the net into the opponent's half (the ball must still be hit on your own side).</summary>
    public const float OverNetReach = 0.5f;

    /// <summary>
    /// Keeps a racket head in its own half (or up to <see cref="OverNetReach"/> past the net), inside the glass
    /// and above the ground. Rackets are kinematic bodies, which never collide with each other or the net.
    /// </summary>
    public static (float X, float Y) ClampRacketTarget(float x, float y, float angle, int side)
    {
        const float wallGap = 0.15f;
        float minX = side == 0 ? wallGap : BallSimulation.NetX - OverNetReach;
        float maxX = side == 0 ? BallSimulation.NetX + OverNetReach : BallSimulation.CourtLength - wallGap;
        float minY = MathF.Abs(MathF.Sin(angle)) * BallSimulation.RacketHeadLength / 2f + BallSimulation.RacketThickness / 2f + 0.01f;
        return (Math.Clamp(x, minX, maxX), Math.Clamp(y, minY, BallSimulation.GlassHeight));
    }
}
