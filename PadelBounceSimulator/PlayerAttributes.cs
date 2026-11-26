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

    public static PlayerAttributes DefaultPlayer() => new() { MoveSpeed = 12f, Power = 25f, Spin = 300f };

    public void CopyFrom(PlayerAttributes other) => (MoveSpeed, Power, Spin) = (other.MoveSpeed, other.Power, other.Spin);

    /// <summary>Keeps values usable: hand-edited files can hold anything.</summary>
    public virtual void Clamp()
    {
        MoveSpeed = Math.Clamp(MoveSpeed, 0.5f, 50f);
        Power = Math.Clamp(Power, 1f, 50f);
        Spin = Math.Clamp(Spin, 0f, 1000f);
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

    public static AiAttributes DefaultAi() =>
        new() { MoveSpeed = 9f, Power = 20f, Spin = 100f, ReactionDelay = 0.25f, Accuracy = 0.8f };

    public void CopyFrom(AiAttributes other)
    {
        base.CopyFrom(other);
        (ReactionDelay, Accuracy) = (other.ReactionDelay, other.Accuracy);
    }

    public override void Clamp()
    {
        base.Clamp();
        ReactionDelay = Math.Clamp(ReactionDelay, 0f, 5f);
        Accuracy = Math.Clamp(Accuracy, 0f, 1f);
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
