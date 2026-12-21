using System.Text.Json.Serialization;
using FMOpenEditor.Core.Editing;
using FMOpenEditor.Core.Model;

namespace FMOpenEditor.Core.Search;

/// <summary><see cref="OneOf"/> takes a '|'-separated list, e.g. "England|Scotland".</summary>
public enum FilterOp { Equals, NotEquals, AtLeast, AtMost, Between, Contains, IsEmpty, IsNotEmpty, OneOf }

/// <summary>One condition on one property, e.g. Age AtMost 21 or Contract.Expiry AtMost 2027-06-30.</summary>
public sealed record Filter(string Property, FilterOp Op, object? Value = null, object? Value2 = null)
{
    [JsonIgnore] public string Description => Op switch
    {
        FilterOp.Between => $"{Property} between {Value} and {Value2}",
        FilterOp.IsEmpty or FilterOp.IsNotEmpty => $"{Property} {Op}",
        _ => $"{Property} {Op} {Value}",
    };
}

public sealed class SearchQuery
{
    public EntityKind Kind { get; init; }

    /// <summary>The records to search, when not all of <see cref="Kind"/> (e.g. one club's players).</summary>
    public IEnumerable<Entity>? Source { get; init; }

    /// <summary>Free text matched against the display name (accent- and case-insensitive).</summary>
    public string? Text { get; init; }
    public List<Filter> Filters { get; init; } = [];
    public int Limit { get; init; } = 5000;

    /// <summary>
    /// Orders every match before <see cref="Limit"/> is applied, so "top 5,000 by CA" really is the
    /// top of the whole database rather than the first 5,000 read.
    /// </summary>
    public string? SortKey { get; init; }
    public bool SortDescending { get; init; }
}

public static class SearchEngine
{
    public static List<Entity> Run(EditorSession session, SearchQuery query)
    {
        var text = Normalize(query.Text);
        var filters = query.Filters
            .Select(f => (Filter: f, Def: PropertyCatalog.Get(query.Kind, f.Property)))
            .Where(t => session.IsSupported(query.Kind, t.Filter.Property))
            .Select(t => (t.Filter, t.Def, A: CoerceOrNull(t.Def, t.Filter.Value), B: CoerceOrNull(t.Def, t.Filter.Value2)))
            .ToList();

        var sortKey = query.SortKey is { } k && session.IsSupported(query.Kind, k) ? k : null;
        var sourceList = query.Source as IReadOnlyList<Entity> ?? (query.Source ?? session.GetAll(query.Kind)).ToList();

        // Fast batch pre-filtering for Age/CA/PA/IsFemale on large live databases (~15 ms vs 200k+ sequential syscalls).
        IReadOnlyList<Entity> candidates = sourceList;
        var remainingFilters = filters;
        if (sourceList.Count >= 256 && filters.Count > 0)
        {
            var fastFilters = filters.Where(f => f.Filter.Property is "Age" or "CurrentAbility" or "PotentialAbility" or "IsFemale").ToList();
            if (fastFilters.Count > 0)
            {
                var readCache = new Dictionary<string, IReadOnlyList<object?>>();
                foreach (var f in fastFilters)
                {
                    var key = f.Filter.Property == "Age" ? "DateOfBirth" : f.Filter.Property;
                    if (!readCache.ContainsKey(key))
                        readCache[key] = session.Database.ReadMany(sourceList, key);
                }
                var hasStaged = session.Changes.Count > 0;
                var gameDate = session.GameDate;
                var kept = new List<Entity>(sourceList.Count / 4 + 16);
                for (var i = 0; i < sourceList.Count; i++)
                {
                    var e = sourceList[i];
                    var ok = true;
                    foreach (var f in fastFilters)
                    {
                        var key = f.Filter.Property;
                        object? val;
                        if (key == "Age")
                        {
                            var dobObj = hasStaged && session.Changes.TryGet(e, "DateOfBirth", out var sd) ? sd : readCache["DateOfBirth"][i];
                            if (dobObj is not DateOnly dob) { val = null; }
                            else
                            {
                                var age = gameDate.Year - dob.Year;
                                if (gameDate < dob.AddYears(age)) age--;
                                val = age;
                            }
                        }
                        else
                        {
                            val = hasStaged && session.Changes.TryGet(e, key, out var sv) ? sv : readCache[key][i];
                        }
                        if (!Matches(val, f.Filter.Op, f.A, f.B)) { ok = false; break; }
                    }
                    if (ok) kept.Add(e);
                }
                candidates = kept;
                remainingFilters = filters.Where(f => f.Filter.Property is not ("Age" or "CurrentAbility" or "PotentialAbility" or "IsFemale")).ToList();
            }
        }

        var results = new List<Entity>();
        foreach (var e in candidates)
        {
            if (text.Length > 0 && !session.SearchNameOf(e).Contains(text, StringComparison.Ordinal)) continue;
            if (remainingFilters.Count > 0 && !remainingFilters.All(f => Matches(session.TryRead(e, f.Filter.Property), f.Filter.Op, f.A, f.B))) continue;
            results.Add(e);
            if (sortKey is null && results.Count >= query.Limit) break;
        }
        if (sortKey is null) return results;

        var sortDef = PropertyCatalog.Get(query.Kind, sortKey);
        IReadOnlyList<object?> sortRaw;
        if (!sortDef.IsDerived)
        {
            sortRaw = session.Database.ReadMany(results, sortKey);
        }
        else
        {
            var arr = new object?[results.Count];
            for (var i = 0; i < results.Count; i++) arr[i] = session.TryRead(results[i], sortKey);
            sortRaw = arr;
        }

        var hasChanges = session.Changes.Count > 0 && !sortDef.IsDerived;
        var keyed = new List<(Entity Entity, object? Key)>(results.Count);
        for (var i = 0; i < results.Count; i++)
        {
            var e = results[i];
            var v = hasChanges && session.Changes.TryGet(e, sortKey, out var staged) ? staged : sortRaw[i];
            if (sortDef.Kind == ValueKind.Reference && v is int id && sortDef.RefKind is { } rk)
                v = session.NameOf(rk, id);
            keyed.Add((e, v));
        }
        var sign = query.SortDescending ? -1 : 1;
        keyed.Sort((a, b) => Values.Compare(a.Key, b.Key) * sign);
        return keyed.Take(query.Limit).Select(t => t.Entity).ToList();
    }

    /// <summary>The value a column sorts by: references sort by the name they show, not their id.</summary>
    public static object? SortValue(EditorSession session, Entity e, string key)
    {
        var def = PropertyCatalog.Get(e.Kind, key);
        var v = session.TryRead(e, key);
        return def.Kind == ValueKind.Reference && v is int id && def.RefKind is { } k ? session.NameOf(k, id) : v;
    }

    public static bool Matches(PropertyDef def, object? value, Filter filter) =>
        Matches(value, filter.Op, CoerceOrNull(def, filter.Value), CoerceOrNull(def, filter.Value2));

    private static bool Matches(object? v, FilterOp op, object? a, object? b) => op switch
    {
        FilterOp.IsEmpty => v is null or "",
        FilterOp.IsNotEmpty => v is not (null or ""),
        FilterOp.Contains => v is string s && a is string t && Normalize(s).Contains(Normalize(t)),
        _ when v is null => false,
        FilterOp.OneOf => a is string list && list.Split('|').Any(x => Normalize(x) == Normalize(Convert.ToString(v))),
        FilterOp.Equals => Values.AreEqual(v, a),
        FilterOp.NotEquals => !Values.AreEqual(v, a),
        FilterOp.AtLeast => Values.Compare(v, a) >= 0,
        FilterOp.AtMost => Values.Compare(v, a) <= 0,
        FilterOp.Between => Values.Compare(v, a) >= 0 && Values.Compare(v, b) <= 0,
        _ => false,
    };

    private static object? CoerceOrNull(PropertyDef def, object? raw)
    {
        if (raw is null) return null;
        if (raw is System.Text.Json.JsonElement { ValueKind: System.Text.Json.JsonValueKind.String } js) raw = js.GetString() ?? "";
        // Text filters compare as entered.
        if (def.Kind == ValueKind.Text || raw is string s && s.Contains('|')) return raw!.ToString();
        try { return Values.Coerce(def with { Min = double.MinValue, Max = double.MaxValue }, raw); }
        catch (FormatException) { return null; }
    }

    /// <summary>Lower-case and strip accents so "fernandez" finds "Fernández".</summary>
    public static string Normalize(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return "";
        var trimmed = s.Trim();
        var ascii = true;
        for (var i = 0; i < trimmed.Length; i++)
        {
            if (trimmed[i] >= 128) { ascii = false; break; }
        }
        if (ascii) return trimmed.ToLowerInvariant();
        var decomposed = trimmed.ToLowerInvariant().Normalize(System.Text.NormalizationForm.FormD);
        return new string(decomposed.Where(c =>
            System.Globalization.CharUnicodeInfo.GetUnicodeCategory(c) != System.Globalization.UnicodeCategory.NonSpacingMark).ToArray());
    }
}
