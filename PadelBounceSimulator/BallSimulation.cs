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

    private const ulong GroundMaterial = 1, GlassMaterial = 2, BallMaterial = 3, NetMaterial = 4;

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
        ball = b2CreateBody(world, in ballDef);

        B2ShapeDef ballShapeDef = b2DefaultShapeDef();
        ballShapeDef.material.friction = 1f;
        ballShapeDef.material.restitution = 1f;
        ballShapeDef.material.rollingResistance = BallRollingResistance;
        ballShapeDef.material.userMaterialId = BallMaterial;
        B2Circle circle = new() { center = new B2Vec2(0f, 0f), radius = BallRadius * U };
        b2CreateCircleShape(ball, in ballShapeDef, in circle);

        float r = BallRadius * U;
        b2Body_SetMassData(ball, new B2MassData
        {
            mass = BallMass,
            rotationalInertia = InertiaFactor * BallMass * r * r,
        });
    }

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

    public void Launch(float x, float y, float speed, float angleDegrees, float spinRadPerSec)
    {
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
            b2World_Step(world, TimeStep, SubSteps);
            DetectBounce(before.Velocity, before.AngularVelocity);
            if (onStep != null)
            {
                var (x, y) = Position;
                onStep(x, y);
            }
        }
        return bounces.Count < maxBounces;
    }

    /// <summary>Quadratic drag plus Magnus lift from spin (Box2D has no aerodynamics).</summary>
    private void ApplyAirForces()
    {
        var (vx, vy) = Velocity;
        float speed = MathF.Sqrt(vx * vx + vy * vy);
        if (speed < 0.01f)
        {
            return;
        }

        float w = AngularVelocity;
        float area = MathF.PI * BallRadius * BallRadius;
        float q = 0.5f * AirDensity * area * speed * speed; // dynamic pressure * area

        // Lift coefficient from spin ratio S = r|w|/v, a common fit for felt balls: CL = 1 / (2 + 1/S).
        float s = BallRadius * MathF.Abs(w) / speed;
        float cl = s > 1e-4f ? 1f / (2f + 1f / s) : 0f;

        // Drag opposes velocity; Magnus acts along w x v = w * (-vy, vx).
        float fx = -q * DragCoefficient * vx / speed;
        float fy = -q * DragCoefficient * vy / speed;
        float sign = MathF.Sign(w);
        fx += q * cl * sign * -vy / speed;
        fy += q * cl * sign * vx / speed;

        b2Body_ApplyForceToCenter(ball, new B2Vec2(fx * U, fy * U), true);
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

    public void Dispose() => b2DestroyWorld(world);
}

public enum Surface { Ground, Glass, Net }

public sealed record BounceInfo(
    Surface Surface,
    (float X, float Y) ContactPoint,
    (float X, float Y) VelocityIn,
    float SpinIn,
    (float X, float Y) VelocityOut,
    float SpinOut);
