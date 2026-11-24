using System.Runtime.InteropServices.JavaScript;
using System.Runtime.Versioning;

namespace PadelBounceSimulator;

/// <summary>
/// JavaScript-facing wrapper around <see cref="BallSimulation"/>. Values cross the boundary as
/// numbers and flat double arrays to keep the interop cheap.
/// </summary>
[SupportedOSPlatform("browser")]
public static partial class SimulationExports
{
    private static readonly BallSimulation Sim = new();
    private static readonly List<double> StepPositions = [];

    [JSExport]
    public static void Launch(double x, double y, double speed, double angleDegrees, double spinRadPerSec) =>
        Sim.Launch((float)x, (float)y, (float)speed, (float)angleDegrees, (float)spinRadPerSec);

    /// <summary>
    /// Advances the simulation. Returns [running (1/0), x0, y0, x1, y1, ...]: whether the bounce limit
    /// is still not reached, followed by the ball position after every physics step.
    /// </summary>
    [JSExport]
    public static double[] Advance(double dt, int maxBounces)
    {
        StepPositions.Clear();
        StepPositions.Add(0);
        bool running = Sim.Advance((float)dt, (x, y) => { StepPositions.Add(x); StepPositions.Add(y); }, maxBounces);
        StepPositions[0] = running ? 1 : 0;
        return [.. StepPositions];
    }

    /// <summary>[x, y, vx, vy, angle, angularVelocity] in metres, m/s, radians and rad/s.</summary>
    [JSExport]
    public static double[] GetState()
    {
        var (x, y) = Sim.Position;
        var (vx, vy) = Sim.Velocity;
        return [x, y, vx, vy, Sim.Angle, Sim.AngularVelocity];
    }

    /// <summary>
    /// All contacts since the last launch, 9 numbers each:
    /// surface (0 ground, 1 glass, 2 net), contact x, y, velocity in x, y, spin in, velocity out x, y, spin out.
    /// </summary>
    [JSExport]
    public static double[] GetBounces()
    {
        var result = new double[Sim.Bounces.Count * 9];
        int i = 0;
        foreach (BounceInfo b in Sim.Bounces)
        {
            result[i++] = (int)b.Surface;
            result[i++] = b.ContactPoint.X;
            result[i++] = b.ContactPoint.Y;
            result[i++] = b.VelocityIn.X;
            result[i++] = b.VelocityIn.Y;
            result[i++] = b.SpinIn;
            result[i++] = b.VelocityOut.X;
            result[i++] = b.VelocityOut.Y;
            result[i++] = b.SpinOut;
        }
        return result;
    }

    [JSExport]
    public static void SetAirEffects(bool on) => Sim.AirEffects = on;

    /// <summary>[court length, net x, net height, glass height, ball radius] in metres.</summary>
    [JSExport]
    public static double[] GetCourt() =>
    [
        BallSimulation.CourtLength, BallSimulation.NetX, BallSimulation.NetHeight,
        BallSimulation.GlassHeight, BallSimulation.BallRadius,
    ];
}
