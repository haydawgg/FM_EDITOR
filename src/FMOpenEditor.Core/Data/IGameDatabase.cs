using FMOpenEditor.Core.Model;

namespace FMOpenEditor.Core.Data;

/// <summary>
/// The game's data, as seen by the editor. Values are typed per <see cref="ValueKind"/>
/// (see <see cref="Values.Coerce"/>). Derived properties are not handled here; see
/// <see cref="Editing.EditorSession"/>.
/// </summary>
public interface IGameDatabase : IDisposable
{
    string DisplayName { get; }

    /// <summary>True when values come from (and go to) a running game.</summary>
    bool IsLive { get; }

    /// <summary>The in-game date, used for ages and contract filters.</summary>
    DateOnly GameDate { get; }

    IReadOnlyList<Entity> GetAll(EntityKind kind);
    Entity? Find(EntityKind kind, int id);

    /// <summary>The managers the people playing this save control (none when the game version doesn't say).</summary>
    IReadOnlyList<Entity> HumanManagers => [];

    /// <summary>The currency id the game itself shows amounts in, when known.</summary>
    int? GameCurrencyId => null;

    /// <summary>Whether this source can read and write <paramref name="key"/> for <paramref name="kind"/>.</summary>
    bool Supports(EntityKind kind, string key);

    /// <summary>Whether <paramref name="key"/> may be written, not just read (some links are display-only).</summary>
    bool CanWrite(EntityKind kind, string key) => Supports(kind, key);

    /// <summary>
    /// Why writing <paramref name="value"/> to <paramref name="key"/> can't work right now, checked cheaply
    /// before anything is staged; null when nothing stands in the way that can be known in advance.
    /// </summary>
    string? WriteProblem(Entity entity, string key, object? value) => null;

    /// <summary>The game's per-position ability weights (see <see cref="Definitions.GameDefinition.AbilityWeights"/>), or null.</summary>
    IReadOnlyDictionary<string, Definitions.AbilityWeightsDef>? AbilityWeights => null;

    /// <summary>
    /// Where a write goes in a save that writes several values: lower first, equal ones in the order
    /// they were made. A write that removes an entry other writes find by position goes last.
    /// </summary>
    int WriteOrder(Entity entity, string key, object? value) => 0;

    object? Read(Entity entity, string key);
    void Write(Entity entity, string key, object? value);

    /// <summary>
    /// Reads one property for many entities at once (used by search sorting to avoid tens of
    /// thousands of tiny cross-process syscalls on live games).
    /// </summary>
    IReadOnlyList<object?> ReadMany(IReadOnlyList<Entity> entities, string key)
    {
        var result = new object?[entities.Count];
        for (var i = 0; i < entities.Count; i++) result[i] = Read(entities[i], key);
        return result;
    }

    /// <summary>Re-reads entity lists (players move, regens are created while the game runs).</summary>
    void Refresh();
}
