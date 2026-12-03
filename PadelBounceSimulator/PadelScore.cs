namespace PadelBounceSimulator;

/// <summary>
/// Padel scoring for two sides (0 = you, 1 = AI): points 0/15/30/40 with a golden point at 40-40 (the next
/// point wins the game), games to 6 with a 2-game lead, and a tiebreak at 6-6 (first to 7 points, by 2) that
/// wins the set 7-6.
/// </summary>
public sealed class PadelScore
{
    private static readonly string[] PointNames = ["0", "15", "30", "40"];

    private readonly int[] points = new int[2];
    private readonly int[] games = new int[2];
    private readonly int[] sets = new int[2];

    public bool Tiebreak { get; private set; }

    /// <summary>What the last point decided beyond itself: "" (just the point), "game" or "set".</summary>
    public string LastEvent { get; private set; } = "";

    public int Games(int side) => games[side];
    public int Sets(int side) => sets[side];

    /// <summary>The side's points in the current game: 0/15/30/40, or the tiebreak count.</summary>
    public string Points(int side) => Tiebreak ? points[side].ToString() : PointNames[points[side]];

    /// <summary>True at 40-40: the next point wins the game.</summary>
    public bool GoldenPoint => !Tiebreak && points[0] == 3 && points[1] == 3;

    public void Reset()
    {
        Array.Clear(points);
        Array.Clear(games);
        Array.Clear(sets);
        Tiebreak = false;
        LastEvent = "";
    }

    public void PointWon(int side)
    {
        LastEvent = "";
        if (Tiebreak)
        {
            points[side]++;
            if (points[side] >= 7 && points[side] - points[1 - side] >= 2)
            {
                GameWon(side);
            }
            return;
        }
        if (points[side] == 3)
        {
            GameWon(side); // from 40: game (at 40-40 this is the golden point)
        }
        else
        {
            points[side]++;
        }
    }

    private void GameWon(int side)
    {
        Array.Clear(points);
        games[side]++;
        LastEvent = "game";
        bool setWon = Tiebreak || (games[side] >= 6 && games[side] - games[1 - side] >= 2);
        if (setWon)
        {
            sets[side]++;
            Array.Clear(games);
            Tiebreak = false;
            LastEvent = "set";
        }
        else if (games[0] == 6 && games[1] == 6)
        {
            Tiebreak = true;
        }
    }

    public void CopyFrom(PadelScore other)
    {
        other.points.CopyTo(points, 0);
        other.games.CopyTo(games, 0);
        other.sets.CopyTo(sets, 0);
        (Tiebreak, LastEvent) = (other.Tiebreak, other.LastEvent);
    }
}
