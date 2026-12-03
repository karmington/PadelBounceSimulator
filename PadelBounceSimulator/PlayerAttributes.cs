using System.Text.Json;
using System.Text.Json.Serialization;

namespace PadelBounceSimulator;

/// <summary>
/// What a player's racket can do. The same units for the player and the AI, though each uses them its own way
/// (see <see cref="Rally"/>).
/// </summary>
public class PlayerAttributes
{
    /// <summary>Top speed (m/s) of the racket head centre while moving it around: following the mouse, or the AI getting into position.</summary>
    public float MoveSpeed { get; set; }

    /// <summary>
    /// Top swing speed (m/s): the player's stroke speed cap, the AI's swing speed cap. The AI also plays faster
    /// returns with more power (its fastest return leaves at 0.65 x this).
    /// </summary>
    public float Power { get; set; }

    /// <summary>
    /// Top racket rotation (rpm): the player's stroke rotation cap. The AI brushes up the back of the ball for
    /// topspin, its face sliding as fast as the tip of a racket turning at this rate.
    /// </summary>
    public float Spin { get; set; }

    /// <summary>
    /// Directional control scheme only (<see cref="Rally.DirectionalSwing"/>): the racket's vertical top speed
    /// as a fraction of <see cref="MoveSpeed"/>, so upward swings (lobs) are gentler than forward ones.
    /// </summary>
    public float VerticalSwing { get; set; } = 0.6f;

    public static PlayerAttributes DefaultPlayer() => new() { MoveSpeed = 12f, Power = 25f, Spin = 300f, VerticalSwing = 0.6f };

    public void CopyFrom(PlayerAttributes other) =>
        (MoveSpeed, Power, Spin, VerticalSwing) = (other.MoveSpeed, other.Power, other.Spin, other.VerticalSwing);

    /// <summary>Keeps values usable: hand-edited files can hold anything.</summary>
    public virtual void Clamp()
    {
        MoveSpeed = Math.Clamp(MoveSpeed, 0.5f, 50f);
        Power = Math.Clamp(Power, 1f, 50f);
        Spin = Math.Clamp(Spin, 0f, 1000f);
        VerticalSwing = Math.Clamp(VerticalSwing, 0.2f, 1f);
    }
}

public sealed class AiAttributes : PlayerAttributes
{
    /// <summary>Seconds (game time) the racket holds still after each touch of the player's racket on the ball.</summary>
    public float ReactionDelay { get; set; }

    /// <summary>
    /// 1 = every return goes where the AI aims it; lower spreads the aim: up to (1 - accuracy) x 10 degrees
    /// off in direction and (1 - accuracy) x 20% off in pace.
    /// </summary>
    public float Accuracy { get; set; }

    /// <summary>
    /// How well the AI reads your shots. On each of your hits it predicts where the ball would land and lets
    /// it go (no volley) if that is past its back glass: 1 = always right; lower misjudges the landing spot by
    /// up to (1 - predictionAccuracy) x 3 m either way, so it volleys some balls that were going out and
    /// lets some deep good ones bounce first.
    /// </summary>
    public float PredictionAccuracy { get; set; }

    /// <summary>
    /// Flat shots (the default) are aimed to cross the net within this window (m): from the top of the net up
    /// to this far above it, aiming at the middle. The fastest such shot that still lands in is played.
    /// </summary>
    public float NetWindow { get; set; }

    /// <summary>Chance (0-1) of a lob, over you and deep, instead of a flat shot when you are at the net.</summary>
    public float LobChance { get; set; }

    /// <summary>
    /// Chance (0-1) of a dipping pass when you are at the net: low over the net and below your waist when it
    /// reaches you, so it can't be put away from high. At most 1 - <see cref="LobChance"/>; the rest are flat.
    /// </summary>
    public float PassChance { get; set; }

    /// <summary>
    /// How fast the AI improves: skill gained per rally (point played), from 1 (these stats) up to
    /// <see cref="MaxSkill"/>. 0.1 reaches 200% after 10 rallies. See <see cref="AtSkill"/>.
    /// </summary>
    public float LearnRate { get; set; }

    /// <summary>The AI's top skill: 2 = 200% of its stats.</summary>
    public const float MaxSkill = 2f;

    public static AiAttributes DefaultAi() => new()
    {
        MoveSpeed = 9f, Power = 20f, Spin = 100f, ReactionDelay = 0.25f, Accuracy = 0.8f, PredictionAccuracy = 0.8f,
        NetWindow = 0.5f, LobChance = 0.35f, PassChance = 0.4f, LearnRate = 0.1f,
    };

    public void CopyFrom(AiAttributes other)
    {
        base.CopyFrom(other);
        (ReactionDelay, Accuracy, PredictionAccuracy) = (other.ReactionDelay, other.Accuracy, other.PredictionAccuracy);
        (NetWindow, LobChance, PassChance, LearnRate) = (other.NetWindow, other.LobChance, other.PassChance, other.LearnRate);
    }

    /// <summary>
    /// The AI's stats at <paramref name="skill"/> (1 = <paramref name="full"/>, 2 = 200%), each scaled by the
    /// skill in the direction that is better: move speed, power, spin and the lob and pass chances times the
    /// skill (the two chances scaled down together if they would add up to more than 1); reaction time divided
    /// by it; accuracy and reading with their error (1 - value) divided by it, so they near 1 but never pass it.
    /// The net window (how safe its flat shots are) stays the same.
    /// </summary>
    public static AiAttributes AtSkill(AiAttributes full, float skill)
    {
        float s = Math.Clamp(skill, 1f, MaxSkill);
        var at = new AiAttributes();
        at.CopyFrom(full);
        at.MoveSpeed = full.MoveSpeed * s;
        at.Power = full.Power * s;
        at.Spin = full.Spin * s;
        at.ReactionDelay = full.ReactionDelay / s;
        at.Accuracy = 1f - (1f - full.Accuracy) / s;
        at.PredictionAccuracy = 1f - (1f - full.PredictionAccuracy) / s;
        at.LobChance = full.LobChance * s;
        at.PassChance = full.PassChance * s;
        float tactics = at.LobChance + at.PassChance;
        if (tactics > 1f)
        {
            at.LobChance /= tactics;
            at.PassChance /= tactics;
        }
        return at;
    }

    public override void Clamp()
    {
        base.Clamp();
        ReactionDelay = Math.Clamp(ReactionDelay, 0f, 5f);
        Accuracy = Math.Clamp(Accuracy, 0f, 1f);
        PredictionAccuracy = Math.Clamp(PredictionAccuracy, 0f, 1f);
        NetWindow = Math.Clamp(NetWindow, 0.05f, 3f);
        LobChance = Math.Clamp(LobChance, 0f, 1f);
        PassChance = Math.Clamp(PassChance, 0f, 1f - LobChance);
        LearnRate = Math.Clamp(LearnRate, 0f, 1f);
    }
}

/// <summary>
/// Both players' attributes, kept in <c>%LOCALAPPDATA%\PadelBounceSimulator\attributes.json</c> so they can be
/// edited without rebuilding. A missing file is written with the defaults; missing fields keep their defaults.
/// </summary>
public sealed class AttributesFile
{
    public PlayerAttributes Player { get; set; } = PlayerAttributes.DefaultPlayer();
    public AiAttributes Ai { get; set; } = AiAttributes.DefaultAi();

    public static readonly string FilePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "PadelBounceSimulator", "attributes.json");

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        // A nested object replaces only the fields it has, so the defaults fill in the rest.
        PreferredObjectCreationHandling = JsonObjectCreationHandling.Populate,
    };

    /// <summary>Loads the file, or the defaults (writing them out) if it is missing; a broken file falls back to the defaults.</summary>
    public static AttributesFile Load()
    {
        var file = new AttributesFile();
        try
        {
            if (File.Exists(FilePath))
            {
                file = JsonSerializer.Deserialize<AttributesFile>(File.ReadAllText(FilePath), JsonOptions) ?? new();
            }
            else
            {
                Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
                File.WriteAllText(FilePath, JsonSerializer.Serialize(file, JsonOptions));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            file = new(); // play on with the defaults
        }
        file.Player.Clamp();
        file.Ai.Clamp();
        return file;
    }
}
