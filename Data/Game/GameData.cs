using CS2GameHelper.Core.Data;
using CS2GameHelper.Data.Entity;
using CS2GameHelper.Utils;

namespace CS2GameHelper.Data.Game;

public class GameData : ThreadedServiceBase
{
    #region properties

    protected override string ThreadName => nameof(GameData);

    private GameProcess? GameProcess { get; set; }

    public Player? Player { get; private set; }

    public Entity.Entity[]? Entities { get; private set; }

    /// <summary>
    /// Per-condition tally of the entity alive filter so a log line shows
    /// directly which check rejects the list (controller, pawn, lifeState,
    /// health, team, dormancy).
    /// </summary>
    public string AliveDiagnostics { get; private set; } = string.Empty;

    private DateTime _lastDiagnosticsUtc = DateTime.MinValue;

    #endregion

    #region methods

    /// <inheritdoc />
    public GameData(GameProcess gameProcess)
    {
        GameProcess = gameProcess;
        Player = new Player();
        Entities = Enumerable.Range(0, 64).Select(index => new Entity.Entity(index)).ToArray();
    }

    public override void Dispose()
    {
        base.Dispose();

        Entities = null;
        Player = null;
        GameProcess = null;
    }

    protected override void FrameAction()
    {
        if (GameProcess == null || !GameProcess.IsValid) return;
        if (Player != null) Player.Update(GameProcess);

        if (Entities != null)
            foreach (var entity in Entities)
                entity.Update(GameProcess);

        LogDiagnostics();
    }

    private void LogDiagnostics()
    {
        var now = DateTime.UtcNow;
        if ((now - _lastDiagnosticsUtc).TotalMilliseconds < 2000) return;
        _lastDiagnosticsUtc = now;

        if (Entities == null)
        {
            AliveDiagnostics = string.Empty;
            return;
        }

        var controller = Entities.Count(e => e.HasController);
        var pawn = Entities.Count(e => e.HasAddress);
        var lifeState = Entities.Count(e => e.LifeStateOk);
        var health = Entities.Count(e => e.Health > 0);
        var team = Entities.Count(e => e.Team is Team.Terrorists or Team.CounterTerrorists);
        var awake = Entities.Count(e => !e.IsDormant);
        var alive = Entities.Count(e => e.IsAlive());

        AliveDiagnostics =
            $"entities={Entities.Length} controller={controller} pawn={pawn} lifeState={lifeState} health={health} team={team} awake={awake} alive={alive}";
        Console.WriteLine($"[Data] {AliveDiagnostics}");
    }

    #endregion
}