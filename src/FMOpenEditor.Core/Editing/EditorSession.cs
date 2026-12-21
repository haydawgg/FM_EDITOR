using FMOpenEditor.Core.Data;
using FMOpenEditor.Core.Model;

namespace FMOpenEditor.Core.Editing;

/// <summary>
/// The editor's view of a database: staged edits layered over the source, derived properties,
/// and freeze / only-up watches. UI, presets, search and mass edit all go through this.
/// </summary>
public sealed class EditorSession : IDisposable
{
    private readonly Dictionary<(EntityKind, int), string> _names = [];
    private readonly Dictionary<Entity, string> _searchNames = [];

    public IGameDatabase Database { get; }
    public ChangeSet Changes { get; } = new();
    public AttributeWatcher Watcher { get; }
    public TransferService Transfers { get; }
    private readonly AbilityBalancer _ability;

    /// <summary>The stats last copied with Copy stats, ready to paste onto any player; null until then.</summary>
    public PlayerStats? CopiedStats
    {
        get => _copiedStats;
        set { _copiedStats = value; CopiedStatsChanged?.Invoke(); }
    }
    private PlayerStats? _copiedStats;

    public event Action? CopiedStatsChanged;

    /// <summary>
    /// When true (the default), editing a player's attributes moves current ability with them and keeps
    /// potential ability at or above it.
    /// </summary>
    public bool AutoAbility { get; set; } = true;

    /// <summary>When true, edits are written to the game immediately instead of being staged.</summary>
    public bool AutoSave { get; set; }

    /// <summary>Raised after any value changes (staged, saved, undone or written by a watch).</summary>
    public event Action? ValuesChanged;

    /// <summary>Raised with the specific (kind, key) fields that changed, or null when caches should clear entirely.</summary>
    public event Action<IReadOnlyCollection<(EntityKind Kind, string Key)>?>? FieldsChanged;

    /// <summary>Raised with the specific entities that changed, or null when every row should refresh.</summary>
    public event Action<IReadOnlyCollection<Entity>?>? EntitiesChanged;

    /// <summary>Raised when any display name may have changed (or after a full refresh).</summary>
    public event Action? NamesChanged;

    private static bool IsNameKey(string key) => key is "Name" or "FirstName" or "LastName" or "CommonName";

    public EditorSession(IGameDatabase database)
    {
        Database = database;
        Watcher = new AttributeWatcher(this);
        _ability = new AbilityBalancer(this);
        Transfers = new TransferService(this);
        Changes.Changed += () => ValuesChanged?.Invoke();
    }

    public DateOnly GameDate => Database.GameDate;

    public IReadOnlyList<Entity> GetAll(EntityKind kind) => Database.GetAll(kind);

    public bool IsSupported(EntityKind kind, string key)
    {
        var def = PropertyCatalog.Find(kind, key);
        if (def is null) return false;
        if (!def.IsDerived) return Database.Supports(kind, key);
        return key switch
        {
            "Age" => Database.Supports(kind, "DateOfBirth"),
            PropertyCatalog.DisplayName => Database.Supports(kind, "Name") || Database.Supports(kind, "LastName"),
            _ => false,
        };
    }

    public bool CanEdit(EntityKind kind, string key) =>
        PropertyCatalog.Find(kind, key) is { IsDerived: false } && Database.CanWrite(kind, key);

    public object? Read(Entity entity, string key)
    {
        if (Changes.TryGet(entity, key, out var staged)) return staged;
        var def = PropertyCatalog.Get(entity.Kind, key);
        if (def.IsDerived) return ReadDerived(entity, key);
        return Database.Supports(entity.Kind, key) ? Database.Read(entity, key) : null;
    }

    /// <summary>Reads, returning null instead of throwing when memory can't be read.</summary>
    public object? TryRead(Entity entity, string key)
    {
        try { return Read(entity, key); }
        catch (Exception) { return null; }
    }

    private object? ReadDerived(Entity e, string key)
    {
        switch (key)
        {
            case "Age":
                if (TryRead(e, "DateOfBirth") is not DateOnly dob) return null;
                var age = GameDate.Year - dob.Year;
                if (GameDate < dob.AddYears(age)) age--;
                return age;
            case PropertyCatalog.DisplayName:
                if (e.Kind is EntityKind.Player or EntityKind.Staff)
                {
                    if (e.Kind == EntityKind.Player && TryRead(e, "CommonName") is string { Length: > 0 } common) return common;
                    return $"{TryRead(e, "FirstName")} {TryRead(e, "LastName")}".Trim();
                }
                if (Database.Supports(e.Kind, "Name")) return TryRead(e, "Name") as string ?? "";
                // No name of its own (a team): borrow its club's.
                return PropertyCatalog.Find(e.Kind, "Club") is { RefKind: { } owner } && TryRead(e, "Club") is int clubId
                    ? NameOf(owner, clubId)
                    : "";
            default:
                return null;
        }
    }

    public string NameOf(EntityKind kind, int id)
    {
        if (_names.TryGetValue((kind, id), out var cached)) return cached;
        var e = Database.Find(kind, id);
        var name = e is null ? $"#{id}" : TryRead(e, PropertyCatalog.DisplayName) as string ?? $"#{id}";
        _names[(kind, id)] = name;
        return name;
    }

    /// <summary>
    /// The display name as search compares it (see <see cref="Search.SearchEngine.Normalize"/>), kept
    /// until the next edit, save or refresh, so typing doesn't re-read every name from the game.
    /// </summary>
    public string SearchNameOf(Entity entity)
    {
        if (_searchNames.TryGetValue(entity, out var cached)) return cached;
        return _searchNames[entity] = Search.SearchEngine.Normalize(TryRead(entity, PropertyCatalog.DisplayName) as string);
    }

    public string Format(Entity entity, string key)
    {
        var def = PropertyCatalog.Get(entity.Kind, key);
        return Values.Format(def, TryRead(entity, key), NameOf);
    }

    /// <summary>Sets a value: staged by default, or written straight away when <see cref="AutoSave"/> is on.</summary>
    public void Set(Entity entity, string key, object? value)
    {
        var watched = AutoAbility && _ability.Watches(entity, key);
        var before = watched ? TryRead(entity, key) : null;
        SetValue(entity, key, value);

        if (key == "CurrentAbility") _ability.Forget(entity);
        else if (key == "IsRetiredFromInternational" && value is false && CanEdit(entity.Kind, "InternationalRetirementDate"))
        {
            // Clearing international retirement also resets the stored retirement date so the player is active again.
            SetValue(entity, "InternationalRetirementDate", null);
        }
        else if (watched)
        {
            foreach (var (k, v) in _ability.OnAttributeSet(entity, key, before).ToList())
            {
                if (CanEdit(entity.Kind, k)) SetValue(entity, k, v);
            }
        }
    }

    private void SetValue(Entity entity, string key, object? value)
    {
        var def = PropertyCatalog.Get(entity.Kind, key);
        if (def.IsDerived) throw new InvalidOperationException($"{def.Label} is calculated and can't be edited.");
        if (!Database.Supports(entity.Kind, key))
            throw new NotSupportedException($"{def.Label} isn't supported for this game version yet.");

        var coerced = Values.Coerce(def, value);
        var isName = IsNameKey(key);
        if (isName)
        {
            _names.Remove((entity.Kind, entity.Id));
            _searchNames.Remove(entity);
        }

        if (AutoSave)
        {
            var original = Database.Read(entity, key);
            Changes.Stage(entity, key, original, coerced);
            Save();
        }
        else
        {
            var original = Changes.IsPending(entity, key) ? null : Database.Read(entity, key);
            Changes.Stage(entity, key, original, coerced);
            if (isName) NamesChanged?.Invoke();
            FieldsChanged?.Invoke([(entity.Kind, key)]);
            EntitiesChanged?.Invoke([entity]);
        }
        Watcher.OnEdited(entity, key, coerced);
    }

    public IReadOnlyList<(PendingChange Change, Exception Error)> Save()
    {
        var pending = Changes.Pending.ToList();
        var keys = pending.Select(c => (c.Entity.Kind, c.Key)).Distinct().ToList();
        var entities = pending.Select(c => c.Entity).Distinct().ToList();
        var nameChanged = keys.Any(k => IsNameKey(k.Key));
        var failed = Changes.Commit(Database);
        if (nameChanged)
        {
            _names.Clear();
            _searchNames.Clear();
            NamesChanged?.Invoke();
        }
        FieldsChanged?.Invoke(keys);
        EntitiesChanged?.Invoke(entities);
        return failed;
    }

    public int UndoLastSave()
    {
        var n = Changes.UndoLastCommit(Database);
        _names.Clear();
        _ability.Reset();
        _searchNames.Clear();
        NamesChanged?.Invoke();
        FieldsChanged?.Invoke(null);
        EntitiesChanged?.Invoke(null);
        return n;
    }

    public int UndoAll()
    {
        var n = Changes.UndoAll(Database);
        _names.Clear();
        _ability.Reset();
        _searchNames.Clear();
        NamesChanged?.Invoke();
        FieldsChanged?.Invoke(null);
        EntitiesChanged?.Invoke(null);
        return n;
    }

    public void Discard()
    {
        var pending = Changes.Pending.ToList();
        var keys = pending.Select(c => (c.Entity.Kind, c.Key)).Distinct().ToList();
        var entities = pending.Select(c => c.Entity).Distinct().ToList();
        var nameChanged = keys.Any(k => IsNameKey(k.Key));
        Changes.Discard();
        if (nameChanged)
        {
            _names.Clear();
            _searchNames.Clear();
            NamesChanged?.Invoke();
        }
        _ability.Reset();
        FieldsChanged?.Invoke(keys);
        EntitiesChanged?.Invoke(entities);
    }

    public void Refresh()
    {
        Database.Refresh();
        _names.Clear();
        _ability.Reset();
        _searchNames.Clear();
        NamesChanged?.Invoke();
        ValuesChanged?.Invoke();
        FieldsChanged?.Invoke(null);
        EntitiesChanged?.Invoke(null);
    }

    public void NotifyEntityChanged(Entity entity)
    {
        ValuesChanged?.Invoke();
        EntitiesChanged?.Invoke([entity]);
    }

    internal void RaiseValuesChanged()
    {
        ValuesChanged?.Invoke();
        EntitiesChanged?.Invoke(null);
    }

    public void Dispose() => Database.Dispose();
}
