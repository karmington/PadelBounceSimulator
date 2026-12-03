using Box2D.NET;
using static Box2D.NET.B2Bodies;
using static Box2D.NET.B2MathFunction;
using static Box2D.NET.B2Shapes;
using static Box2D.NET.B2Types;
using static Box2D.NET.B2Worlds;

namespace PadelBounceSimulator;

/// <summary>
/// Box2D world containing a full padel court seen from the side (ground, back glass at both
/// ends, net in the middle) and a padel ball. Court x runs from 0 (left glass) to
/// <see cref="CourtLength"/> (right glass).
/// The public API is in SI units (metres, m/s, rad/s). Internally the world is
/// simulated in decimetres: Box2D's tolerances (linear slop 0.005 units,
/// restitution threshold 1 unit/s) are tuned for metre-sized objects, which is
/// far too coarse for a 6.5 cm ball. One sim unit = 1 dm makes them 0.5 mm and 0.1 m/s.
/// </summary>
public sealed class BallSimulation : IDisposable
{
    private const float U = 10f; // sim units per metre

    // Padel ball (FIP rules: 6.35-6.77 cm diameter, 56.0-59.4 g).
    public const float BallRadius = 0.0325f;
    public const float BallMass = 0.057f;
    // Pressurised rubber shell: between a thin shell (2/3) and a solid sphere (2/5).
    private const float InertiaFactor = 0.6f;

    // Surfaces. Ground restitution follows the FIP drop test (2.54 m drop -> 1.35-1.45 m rebound, e ~ 0.74).
    // Glass and friction values are estimates; tweak to taste.
    // Court (FIP): 20 m long, back glass 3 m high, net 0.88 m at the centre.
    public const float CourtLength = 20f;
    public const float NetX = CourtLength / 2f;
    public const float NetHeight = 0.88f;
    public const float GlassHeight = 3.0f;
    private const float GroundRestitution = 0.74f;
    private const float GroundFriction = 0.6f;   // turf with sand
    private const float GlassRestitution = 0.70f;
    private const float GlassFriction = 0.35f;
    // A net is a loose mesh that soaks up most of the ball's energy; modelled as a rigid but very dead surface.
    private const float NetRestitution = 0.1f;
    private const float NetFriction = 0.8f;
    private const float BallRollingResistance = 0.02f;

    // Air
    private const float AirDensity = 1.2f;   // kg/m^3
    private const float DragCoefficient = 0.55f;

    private const float TimeStep = 1f / 600f;
    private const int SubSteps = 4;

    private const ulong GroundMaterial = 1, GlassMaterial = 2, BallMaterial = 3, NetMaterial = 4, RacketMaterial = 5;

    // Rackets (play mode). Seen from the side a padel racket is edge-on: a 38 mm slab.
    // Max length is 45.5 cm; the head is modelled as a capsule, the handle is only drawn.
    public const float RacketHeadLength = 0.30f;
    public const float RacketHandleLength = 0.155f;
    public const float RacketThickness = 0.038f;
    // The racket is kinematic (infinitely heavy), so this is the "apparent" restitution of a real hand-held
    // racket (~6x the ball's mass), which loses speed to recoil: ~0.4-0.45 for padel and tennis rackets.
    public const float RacketApparentRestitution = 0.45f;
    private const float RacketFriction = 0.5f;
    // Rackets chase their target pose with this time constant, so fast mouse moves become fast swings.
    private const float RacketFollowTime = 0.02f;
    private const float MaxRacketTurnRate = 40f; // rad/s

    private sealed class Racket
    {
        public B2BodyId Body;
        public B2ShapeId Shape;
        public float TargetX, TargetY, TargetAngle, MaxSpeed;
        public float MaxSpeedY; // vertical speed cap; MaxSpeed is the horizontal one (equal: the same cap every way)
        public float FollowTime = RacketFollowTime;
        // A stroke: the racket was given a velocity and moves freely (ignoring its target), slowing down.
        public bool Stroking;
        public float StrokeVx, StrokeVy, StrokeW, StrokeDecay; // m/s, rad/s (counter-clockwise), and the per-step factor
    }

    private readonly Racket[] rackets = [new(), new()];
    private bool racketsEnabled;

    private readonly B2WorldId world;
    private readonly B2BodyId ball;
    private float accumulator;

    public bool AirEffects { get; set; } = true;
    private readonly List<BounceInfo> bounces = [];

    /// <summary>All surface contacts since the last launch, in order.</summary>
    public IReadOnlyList<BounceInfo> Bounces => bounces;
    public BounceInfo? FirstBounce => bounces.Count > 0 ? bounces[0] : null;
    public BounceInfo? LastBounce => bounces.Count > 0 ? bounces[^1] : null;

    public BallSimulation()
    {
        B2WorldDef worldDef = b2DefaultWorldDef();
        worldDef.gravity = new B2Vec2(0f, -9.81f * U);
        worldDef.maximumLinearSpeed = 100f * U;
        // Ball material uses 1.0 for both, so a contact takes the surface's value.
        worldDef.frictionCallback = (a, _, b, _) => a * b;
        worldDef.restitutionCallback = (a, _, b, _) => a * b;
        world = b2CreateWorld(in worldDef);

        B2BodyDef staticDef = b2DefaultBodyDef();
        B2BodyId statics = b2CreateBody(world, in staticDef);

        B2ShapeDef groundDef = b2DefaultShapeDef();
        groundDef.material.friction = GroundFriction;
        groundDef.material.restitution = GroundRestitution;
        groundDef.material.userMaterialId = GroundMaterial;
        B2Segment ground = new() { point1 = new B2Vec2(-100f * U, 0f), point2 = new B2Vec2(100f * U, 0f) };
        b2CreateSegmentShape(statics, in groundDef, in ground);

        B2ShapeDef glassDef = b2DefaultShapeDef();
        glassDef.material.friction = GlassFriction;
        glassDef.material.restitution = GlassRestitution;
        glassDef.material.userMaterialId = GlassMaterial;
        foreach (float glassX in new[] { 0f, CourtLength })
        {
            B2Segment glass = new() { point1 = new B2Vec2(glassX * U, 0f), point2 = new B2Vec2(glassX * U, GlassHeight * U) };
            b2CreateSegmentShape(statics, in glassDef, in glass);
        }

        B2ShapeDef netDef = b2DefaultShapeDef();
        netDef.material.friction = NetFriction;
        netDef.material.restitution = NetRestitution;
        netDef.material.userMaterialId = NetMaterial;
        B2Segment net = new() { point1 = new B2Vec2(NetX * U, 0f), point2 = new B2Vec2(NetX * U, NetHeight * U) };
        b2CreateSegmentShape(statics, in netDef, in net);

        B2BodyDef ballDef = b2DefaultBodyDef();
        ballDef.type = B2BodyType.b2_dynamicBody;
        ballDef.position = new B2Vec2(1f * U, 1f * U);
        ballDef.allowFastRotation = true;
        ballDef.isBullet = true;      // continuous collision against the moving rackets
        ballDef.enableSleep = false;  // a resting ball must still react when a racket touches it
        ball = b2CreateBody(world, in ballDef);

        B2ShapeDef ballShapeDef = b2DefaultShapeDef();
        ballShapeDef.material.friction = 1f;
        ballShapeDef.material.restitution = 1f;
        ballShapeDef.material.rollingResistance = BallRollingResistance;
        ballShapeDef.material.userMaterialId = BallMaterial;
        ballShapeDef.enableHitEvents = true;
        B2Circle circle = new() { center = new B2Vec2(0f, 0f), radius = BallRadius * U };
        b2CreateCircleShape(ball, in ballShapeDef, in circle);

        float r = BallRadius * U;
        b2Body_SetMassData(ball, new B2MassData
        {
            mass = BallMass,
            rotationalInertia = InertiaFactor * BallMass * r * r,
        });

        foreach (Racket racket in rackets)
        {
            B2BodyDef racketDef = b2DefaultBodyDef();
            racketDef.type = B2BodyType.b2_kinematicBody;
            racketDef.position = new B2Vec2(-50f * U, 0f);
            racket.Body = b2CreateBody(world, in racketDef);

            B2ShapeDef racketShapeDef = b2DefaultShapeDef();
            racketShapeDef.material.friction = RacketFriction;
            racketShapeDef.material.restitution = RacketApparentRestitution;
            racketShapeDef.material.userMaterialId = RacketMaterial;
            racketShapeDef.enableHitEvents = true;
            // Along the body's local x axis, so the body angle is the direction the head points.
            B2Capsule head = new()
            {
                center1 = new B2Vec2(-RacketHeadLength / 2f * U, 0f),
                center2 = new B2Vec2(RacketHeadLength / 2f * U, 0f),
                radius = RacketThickness / 2f * U,
            };
            racket.Shape = b2CreateCapsuleShape(racket.Body, in racketShapeDef, in head);
            b2Body_Disable(racket.Body);
        }
    }

    /// <summary>Rackets take part in the simulation only while enabled (play mode).</summary>
    public bool RacketsEnabled
    {
        get => racketsEnabled;
        set
        {
            racketsEnabled = value;
            foreach (Racket racket in rackets)
            {
                if (value) b2Body_Enable(racket.Body);
                else b2Body_Disable(racket.Body);
            }
        }
    }

    /// <summary>
    /// Moves racket <paramref name="side"/> (0 = left, 1 = right) straight to a pose: head centre in metres,
    /// angle in radians of the direction the head points from the handle (pi/2 = upright).
    /// </summary>
    public void PlaceRacket(int side, float x, float y, float angle)
    {
        Racket racket = rackets[side];
        b2Body_SetTransform(racket.Body, new B2Vec2(x * U, y * U), b2MakeRot(angle));
        b2Body_SetLinearVelocity(racket.Body, new B2Vec2(0f, 0f));
        b2Body_SetAngularVelocity(racket.Body, 0f);
        (racket.TargetX, racket.TargetY, racket.TargetAngle) = (x, y, angle);
    }

    /// <summary>
    /// Pose the racket moves towards during the following steps, at up to <paramref name="maxSpeed"/> m/s.
    /// Its speed is the remaining distance divided by <paramref name="followTime"/> (s): a longer time makes
    /// a heavier, laggier racket that needs a longer movement to reach full speed. With
    /// <paramref name="maxSpeedY"/> the cap depends on direction: <paramref name="maxSpeed"/> horizontally,
    /// <paramref name="maxSpeedY"/> vertically, and on an ellipse between them.
    /// </summary>
    public void SetRacketTarget(int side, float x, float y, float angle, float maxSpeed, float followTime = RacketFollowTime,
        float? maxSpeedY = null)
    {
        Racket racket = rackets[side];
        (racket.TargetX, racket.TargetY, racket.TargetAngle, racket.MaxSpeed, racket.FollowTime) = (x, y, angle, maxSpeed, followTime);
        racket.MaxSpeedY = maxSpeedY ?? maxSpeed;
    }

    /// <summary>A racket that isn't solid lets the ball pass through it.</summary>
    public void SetRacketSolid(int side, bool solid)
    {
        B2ShapeId shape = rackets[side].Shape;
        B2Filter filter = b2Shape_GetFilter(shape);
        ulong mask = solid ? ulong.MaxValue : 0UL;
        if (filter.maskBits != mask)
        {
            filter.maskBits = mask;
            b2Shape_SetFilter(shape, in filter);
        }
    }

    /// <summary>Head centre (m) and angle (rad) of racket <paramref name="side"/>.</summary>
    public (float X, float Y, float Angle) GetRacket(int side)
    {
        B2BodyId body = rackets[side].Body;
        B2Vec2 p = b2Body_GetPosition(body);
        B2Rot q = b2Body_GetRotation(body);
        return (p.X / U, p.Y / U, b2Rot_GetAngle(in q));
    }

    /// <summary>
    /// Gives racket <paramref name="side"/> a velocity (m/s) and a rotation (rad/s, counter-clockwise about the
    /// head centre), as if struck: it moves freely and both slow down exponentially with time constant
    /// <paramref name="decayTime"/> (s) until <see cref="EndStroke"/>. The ball gets whatever the collision gives it.
    /// </summary>
    public void StartStroke(int side, float vx, float vy, float angularVelocity, float decayTime)
    {
        Racket racket = rackets[side];
        (racket.Stroking, racket.StrokeVx, racket.StrokeVy, racket.StrokeW) = (true, vx, vy, angularVelocity);
        racket.StrokeDecay = MathF.Exp(-TimeStep / decayTime);
    }

    /// <summary>Ends a stroke: the racket holds its current pose and follows targets again.</summary>
    public void EndStroke(int side)
    {
        Racket racket = rackets[side];
        racket.Stroking = false;
        var (x, y, angle) = GetRacket(side);
        (racket.TargetX, racket.TargetY, racket.TargetAngle) = (x, y, angle);
    }

    public bool IsStroking(int side) => rackets[side].Stroking;

    /// <summary>
    /// Current speed of a stroke (m/s) at the fastest point of the head: the centre's speed plus the rotation's
    /// speed at the tip. 0 when the racket isn't stroking.
    /// </summary>
    public float StrokeSpeed(int side)
    {
        Racket racket = rackets[side];
        if (!racket.Stroking)
        {
            return 0f;
        }
        return MathF.Sqrt(racket.StrokeVx * racket.StrokeVx + racket.StrokeVy * racket.StrokeVy)
            + MathF.Abs(racket.StrokeW) * RacketHeadLength / 2f;
    }

    private void DriveRackets()
    {
        foreach (Racket racket in rackets)
        {
            if (racket.Stroking)
            {
                b2Body_SetLinearVelocity(racket.Body, new B2Vec2(racket.StrokeVx * U, racket.StrokeVy * U));
                b2Body_SetAngularVelocity(racket.Body, racket.StrokeW);
                racket.StrokeVx *= racket.StrokeDecay;
                racket.StrokeVy *= racket.StrokeDecay;
                racket.StrokeW *= racket.StrokeDecay;
                continue;
            }
            B2Vec2 p = b2Body_GetPosition(racket.Body);
            float vx = (racket.TargetX * U - p.X) / racket.FollowTime;
            float vy = (racket.TargetY * U - p.Y) / racket.FollowTime;
            // Elliptical cap: (vx / MaxSpeed)^2 + (vy / MaxSpeedY)^2 <= 1 (a circle when the two are equal).
            float maxX = Math.Max(racket.MaxSpeed, 1e-3f) * U, maxY = Math.Max(racket.MaxSpeedY, 1e-3f) * U;
            float load = MathF.Sqrt(vx / maxX * (vx / maxX) + vy / maxY * (vy / maxY));
            if (load > 1f)
            {
                vx /= load;
                vy /= load;
            }
            b2Body_SetLinearVelocity(racket.Body, new B2Vec2(vx, vy));

            B2Rot q = b2Body_GetRotation(racket.Body);
            float turn = MathF.IEEERemainder(racket.TargetAngle - b2Rot_GetAngle(in q), 2f * MathF.PI);
            b2Body_SetAngularVelocity(racket.Body, Math.Clamp(turn / RacketFollowTime, -MaxRacketTurnRate, MaxRacketTurnRate));
        }
    }

    /// <summary>
    /// Index of the racket that hit the ball in the last step, or -1. Uses hit events (reported after the
    /// impact is solved) rather than begin-touch events, which fire early on speculative contact.
    /// </summary>
    private int RacketHitInLastStep()
    {
        B2ContactEvents events = b2World_GetContactEvents(world);
        for (int i = 0; i < events.hitCount; i++)
        {
            B2ContactHitEvent e = events.hitEvents[i];
            for (int side = 0; side < rackets.Length; side++)
            {
                if (SameShape(e.shapeIdA, rackets[side].Shape) || SameShape(e.shapeIdB, rackets[side].Shape))
                {
                    return side;
                }
            }
        }
        return -1;
    }

    private static bool SameShape(B2ShapeId a, B2ShapeId b) =>
        a.index1 == b.index1 && a.world0 == b.world0 && a.generation == b.generation;

    public (float X, float Y) Position
    {
        get { B2Vec2 p = b2Body_GetPosition(ball); return (p.X / U, p.Y / U); }
    }

    public (float X, float Y) Velocity
    {
        get { B2Vec2 v = b2Body_GetLinearVelocity(ball); return (v.X / U, v.Y / U); }
    }

    /// <summary>Angle in radians, counter-clockwise positive.</summary>
    public float Angle
    {
        get { B2Rot q = b2Body_GetRotation(ball); return b2Rot_GetAngle(in q); }
    }

    /// <summary>Angular velocity in rad/s, counter-clockwise positive.</summary>
    public float AngularVelocity => b2Body_GetAngularVelocity(ball);

    /// <summary>True while the ball hangs still in the air waiting for a racket to hit it (see <see cref="Hold"/>).</summary>
    public bool IsHeld { get; private set; }

    /// <summary>Places the ball at rest in the air without gravity until a racket hits it (a waiting serve).</summary>
    public void Hold(float x, float y)
    {
        Launch(x, y, 0f, 0f, 0f);
        b2Body_SetGravityScale(ball, 0f);
        IsHeld = true;
    }

    public void Launch(float x, float y, float speed, float angleDegrees, float spinRadPerSec)
    {
        b2Body_SetGravityScale(ball, 1f);
        IsHeld = false;
        float a = angleDegrees * MathF.PI / 180f;
        b2Body_SetTransform(ball, new B2Vec2(x * U, y * U), b2Rot_identity);
        b2Body_SetLinearVelocity(ball, new B2Vec2(speed * MathF.Cos(a) * U, speed * MathF.Sin(a) * U));
        b2Body_SetAngularVelocity(ball, spinRadPerSec);
        bounces.Clear();
        accumulator = 0f;
    }

    /// <summary>
    /// Advances the simulation by <paramref name="dt"/> seconds using fixed steps.
    /// <paramref name="onStep"/> is called with the ball position after every step, so callers
    /// can record the full path rather than only one sample per rendered frame.
    /// Stepping stops as soon as <paramref name="maxBounces"/> contacts have happened, so the ball
    /// is left exactly at that contact; returns false once the limit is reached.
    /// </summary>
    public bool Advance(float dt, Action<float, float>? onStep = null, int maxBounces = int.MaxValue)
    {
        accumulator += Math.Min(dt, 0.1f);
        while (accumulator >= TimeStep)
        {
            if (bounces.Count >= maxBounces)
            {
                accumulator = 0f;
                return false;
            }
            accumulator -= TimeStep;
            var before = (Velocity, AngularVelocity);
            if (AirEffects)
            {
                ApplyAirForces();
            }
            if (racketsEnabled)
            {
                DriveRackets();
            }
            b2World_Step(world, TimeStep, SubSteps);
            int racketHit = racketsEnabled ? RacketHitInLastStep() : -1;
            if (racketHit >= 0)
            {
                if (IsHeld)
                {
                    b2Body_SetGravityScale(ball, 1f); // the serve is struck: let it fly
                    IsHeld = false;
                }
                // Recorded like a bounce; the contact point is the ball centre, Racket says whose racket it was.
                bounces.Add(new BounceInfo(Surface.Racket, Position, before.Velocity, before.AngularVelocity, Velocity, AngularVelocity, racketHit));
            }
            else
            {
                DetectBounce(before.Velocity, before.AngularVelocity);
            }
            if (onStep != null)
            {
                var (x, y) = Position;
                onStep(x, y);
            }
        }
        return bounces.Count < maxBounces;
    }

    /// <summary>
    /// Where the ball in flight would first reach the ground (m from the left glass), with gravity, drag and
    /// Magnus lift as in the simulation but nothing to hit: past either glass it carries on, so a value beyond
    /// 0 or <see cref="CourtLength"/> means the ball reaches that glass (or goes over it) before the ground.
    /// </summary>
    public float PredictLandingX()
    {
        var (x, y) = Position;
        var (vx, vy) = Velocity;
        return PredictFlight(x, y, vx, vy, AngularVelocity, AirEffects, probeX: float.NaN, 1f / 300f).LandX;
    }

    /// <summary>
    /// A free flight from (x, y) m at (vx, vy) m/s spinning at w rad/s, with the simulation's gravity, drag
    /// and Magnus lift but nothing to hit: where it first reaches the ground, and its height when it passes
    /// <paramref name="probeX"/> (NaN if it lands before getting there). <paramref name="dt"/> trades accuracy for speed.
    /// </summary>
    public static (float LandX, float YAtProbe) PredictFlight(
        float x, float y, float vx, float vy, float w, bool airEffects, float probeX, float dt)
    {
        const float maxTime = 4f;
        float yAtProbe = float.NaN;
        for (float t = 0f; t < maxTime && y > BallRadius; t += dt)
        {
            float ax = 0f, ay = -9.81f;
            if (airEffects)
            {
                var (fx, fy) = AirForce(vx, vy, w);
                ax += fx / BallMass;
                ay += fy / BallMass;
            }
            vx += ax * dt;
            vy += ay * dt;
            float nx = x + vx * dt, ny = y + vy * dt;
            if (float.IsNaN(yAtProbe) && (x - probeX) * (nx - probeX) <= 0f && nx != x)
            {
                yAtProbe = y + (ny - y) * (probeX - x) / (nx - x); // crossed the probe line this step
            }
            (x, y) = (nx, ny);
        }
        return (x, yAtProbe);
    }

    /// <summary>Drag plus Magnus force (N) on a ball moving at (vx, vy) m/s spinning at w rad/s.</summary>
    private static (float X, float Y) AirForce(float vx, float vy, float w)
    {
        float speed = MathF.Sqrt(vx * vx + vy * vy);
        if (speed < 0.01f)
        {
            return (0f, 0f);
        }
        float area = MathF.PI * BallRadius * BallRadius;
        float q = 0.5f * AirDensity * area * speed * speed; // dynamic pressure * area
        // Lift coefficient from spin ratio S = r|w|/v, a common fit for felt balls: CL = 1 / (2 + 1/S).
        float s = BallRadius * MathF.Abs(w) / speed;
        float cl = s > 1e-4f ? 1f / (2f + 1f / s) : 0f;
        // Drag opposes velocity; Magnus acts along w x v = w * (-vy, vx).
        float sign = MathF.Sign(w);
        return (-q * DragCoefficient * vx / speed + q * cl * sign * -vy / speed,
                -q * DragCoefficient * vy / speed + q * cl * sign * vx / speed);
    }

    /// <summary>Quadratic drag plus Magnus lift from spin (Box2D has no aerodynamics).</summary>
    private void ApplyAirForces()
    {
        var (vx, vy) = Velocity;
        var (fx, fy) = AirForce(vx, vy, AngularVelocity);
        if (fx != 0f || fy != 0f)
        {
            b2Body_ApplyForceToCenter(ball, new B2Vec2(fx * U, fy * U), true);
        }
    }

    private void DetectBounce((float X, float Y) vIn, float wIn)
    {
        var (x, y) = Position;
        var vOut = Velocity;
        float near = BallRadius * 1.5f;

        bool reversedX = MathF.Sign(vIn.X) != MathF.Sign(vOut.X) && vIn.X != 0f;
        BounceInfo? bounce = null;
        if (vIn.Y < 0f && vOut.Y > 0f && y < near)
        {
            bounce = new BounceInfo(Surface.Ground, (x, 0f), vIn, wIn, vOut, AngularVelocity);
        }
        else if (reversedX && y < GlassHeight + near && (x < near || x > CourtLength - near))
        {
            float glassX = x < NetX ? 0f : CourtLength;
            bounce = new BounceInfo(Surface.Glass, (glassX, Math.Min(y, GlassHeight)), vIn, wIn, vOut, AngularVelocity);
        }
        else if (reversedX && y < NetHeight + near && MathF.Abs(NetX - x) < near)
        {
            bounce = new BounceInfo(Surface.Net, (NetX, Math.Min(y, NetHeight)), vIn, wIn, vOut, AngularVelocity);
        }

        if (bounce != null)
        {
            bounces.Add(bounce);
        }
    }

    /// <summary>
    /// Makes this simulation a copy of <paramref name="other"/>: ball, rackets (pose, velocity, target, stroke,
    /// solidity), contacts and settings, so it can be run ahead to predict what will happen. Box2D's internal
    /// contact caches aren't copied, which can make tiny differences right at a contact.
    /// </summary>
    public void CopyStateFrom(BallSimulation other)
    {
        AirEffects = other.AirEffects;
        if (racketsEnabled != other.racketsEnabled)
        {
            RacketsEnabled = other.racketsEnabled;
        }
        CopyBody(other.ball, ball);
        b2Body_SetGravityScale(ball, b2Body_GetGravityScale(other.ball));
        IsHeld = other.IsHeld;
        for (int i = 0; i < rackets.Length; i++)
        {
            Racket from = other.rackets[i], to = rackets[i];
            CopyBody(from.Body, to.Body);
            (to.TargetX, to.TargetY, to.TargetAngle, to.MaxSpeed, to.FollowTime) =
                (from.TargetX, from.TargetY, from.TargetAngle, from.MaxSpeed, from.FollowTime);
            to.MaxSpeedY = from.MaxSpeedY;
            (to.Stroking, to.StrokeVx, to.StrokeVy, to.StrokeW, to.StrokeDecay) =
                (from.Stroking, from.StrokeVx, from.StrokeVy, from.StrokeW, from.StrokeDecay);
            B2Filter filter = b2Shape_GetFilter(from.Shape);
            b2Shape_SetFilter(to.Shape, in filter);
        }
        bounces.Clear();
        bounces.AddRange(other.bounces);
        accumulator = other.accumulator;
    }

    private static void CopyBody(B2BodyId from, B2BodyId to)
    {
        b2Body_SetTransform(to, b2Body_GetPosition(from), b2Body_GetRotation(from));
        b2Body_SetLinearVelocity(to, b2Body_GetLinearVelocity(from));
        b2Body_SetAngularVelocity(to, b2Body_GetAngularVelocity(from));
    }

    public void Dispose() => b2DestroyWorld(world);
}

public enum Surface { Ground, Glass, Net, Racket }

public sealed record BounceInfo(
    Surface Surface,
    (float X, float Y) ContactPoint,
    (float X, float Y) VelocityIn,
    float SpinIn,
    (float X, float Y) VelocityOut,
    float SpinOut,
    int Racket = -1); // for a racket contact: whose racket (0 = left, 1 = right)
