using System.Text.Json;
using FMOpenEditor.Core.Model;

namespace FMOpenEditor.Core.Editing;

public sealed record PlayerSnapshotEntry(
    int Id,
    string Name,
    int? Age,
    int? Ca,
    int? Pa,
    long? Value,
    Dictionary<string, int> Attributes);

public sealed record PlayerSnapshot(
    string Name,
    DateOnly GameDate,
    DateTime SavedAtUtc,
    List<PlayerSnapshotEntry> Players);

public sealed record AttributeDelta(string Key, string Label, int Before, int After)
{
    public int Delta => After - Before;
    public string Text => Delta > 0 ? $"{Label} +{Delta}" : $"{Label} {Delta}";
}

public sealed record PlayerDiffRow(
    int Id,
    Entity? Entity,
    string Name,
    int? Age,
    int CaBefore,
    int CaAfter,
    int PaBefore,
    int PaAfter,
    int TotalAttrDelta,
    IReadOnlyList<AttributeDelta> TopChanges)
{
    public int CaDelta => CaAfter - CaBefore;
    public int PaDelta => PaAfter - PaBefore;
    public string CaDeltaText => CaDelta == 0 ? "0" : CaDelta > 0 ? $"+{CaDelta}" : $"{CaDelta}";
    public string PaDeltaText => PaDelta == 0 ? "0" : PaDelta > 0 ? $"+{PaDelta}" : $"{PaDelta}";
    public string TotalAttrDeltaText => TotalAttrDelta == 0 ? "0" : TotalAttrDelta > 0 ? $"+{TotalAttrDelta}" : $"{TotalAttrDelta}";
    public string ChangesSummary => TopChanges.Count == 0 ? "No change" : string.Join(", ", TopChanges.Take(5).Select(c => c.Text));
}

/// <summary>
/// Captures lightweight JSON snapshots of players (squad, favorites, shortlists) and diffs them
/// against live game state so players can track wonderkid development month-to-month or season-to-season.
/// </summary>
public static class SnapshotTracker
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public static string DefaultFolder =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FMOpenEditor", "snapshots");

    public static PlayerSnapshot Capture(EditorSession session, string name, IEnumerable<Entity> players)
    {
        var attrKeys = PropertyCatalog.For(EntityKind.Player)
            .Where(p => p.IsAttribute && session.IsSupported(EntityKind.Player, p.Key))
            .Select(p => p.Key)
            .ToList();

        var entries = new List<PlayerSnapshotEntry>();
        foreach (var e in players)
        {
            if (e.Kind != EntityKind.Player) continue;
            var attrs = new Dictionary<string, int>(attrKeys.Count);
            foreach (var k in attrKeys)
                if (session.TryRead(e, k) is int v) attrs[k] = v;
            entries.Add(new PlayerSnapshotEntry(
                e.Id,
                session.TryRead(e, PropertyCatalog.DisplayName) as string ?? $"#{e.Id}",
                session.TryRead(e, "Age") as int?,
                session.TryRead(e, "CurrentAbility") as int?,
                session.TryRead(e, "PotentialAbility") as int?,
                session.TryRead(e, "Value") is { } val ? (long)Values.ToDouble(val) : null,
                attrs));
        }

        return new PlayerSnapshot(name, session.GameDate, DateTime.UtcNow, entries);
    }

    public static string Save(PlayerSnapshot snapshot, string? folder = null)
    {
        var dir = folder ?? DefaultFolder;
        Directory.CreateDirectory(dir);
        var safe = string.Concat(snapshot.Name.Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' ? c : '_'));
        if (string.IsNullOrWhiteSpace(safe)) safe = "snapshot";
        var path = Path.Combine(dir, $"{safe}.json");
        File.WriteAllText(path, JsonSerializer.Serialize(snapshot, JsonOptions));
        return path;
    }

    public static List<PlayerSnapshot> LoadAll(string? folder = null)
    {
        var dir = folder ?? DefaultFolder;
        if (!Directory.Exists(dir)) return [];
        var list = new List<PlayerSnapshot>();
        foreach (var file in Directory.EnumerateFiles(dir, "*.json"))
        {
            try
            {
                if (JsonSerializer.Deserialize<PlayerSnapshot>(File.ReadAllText(file), JsonOptions) is { } snap)
                    list.Add(snap);
            }
            catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { }
        }
        return list.OrderByDescending(s => s.SavedAtUtc).ToList();
    }

    public static void Delete(PlayerSnapshot snapshot, string? folder = null)
    {
        var dir = folder ?? DefaultFolder;
        var safe = string.Concat(snapshot.Name.Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' ? c : '_'));
        var path = Path.Combine(dir, $"{safe}.json");
        if (File.Exists(path)) File.Delete(path);
    }

    public static List<PlayerDiffRow> Diff(PlayerSnapshot baseline, EditorSession session)
    {
        var rows = new List<PlayerDiffRow>(baseline.Players.Count);
        foreach (var old in baseline.Players)
        {
            var live = session.Database.Find(EntityKind.Player, old.Id);
            if (live is null) continue;
            var caAfter = session.TryRead(live, "CurrentAbility") as int? ?? old.Ca ?? 0;
            var paAfter = session.TryRead(live, "PotentialAbility") as int? ?? old.Pa ?? 0;
            var deltas = new List<AttributeDelta>();
            var total = 0;
            foreach (var (key, beforeVal) in old.Attributes)
            {
                if (session.TryRead(live, key) is not int afterVal || afterVal == beforeVal) continue;
                var label = PropertyCatalog.Find(EntityKind.Player, key)?.Label ?? key;
                deltas.Add(new AttributeDelta(key, label, beforeVal, afterVal));
                total += afterVal - beforeVal;
            }
            deltas.Sort((a, b) => Math.Abs(b.Delta).CompareTo(Math.Abs(a.Delta)));
            rows.Add(new PlayerDiffRow(
                old.Id,
                live,
                session.TryRead(live, PropertyCatalog.DisplayName) as string ?? old.Name,
                session.TryRead(live, "Age") as int? ?? old.Age,
                old.Ca ?? 0,
                caAfter,
                old.Pa ?? 0,
                paAfter,
                total,
                deltas));
        }
        rows.Sort((a, b) =>
        {
            var cmp = b.CaDelta.CompareTo(a.CaDelta);
            return cmp != 0 ? cmp : b.TotalAttrDelta.CompareTo(a.TotalAttrDelta);
        });
        return rows;
    }
}
