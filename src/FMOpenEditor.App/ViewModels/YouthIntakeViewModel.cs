using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FMOpenEditor.Core.Editing;
using FMOpenEditor.Core.Model;

namespace FMOpenEditor.App.ViewModels;

public sealed class YouthIntakeRow(
    Entity entity,
    string name,
    int age,
    int pa,
    int ca,
    string club,
    string nation,
    string secondNation,
    int? prof,
    int? amb,
    int? det,
    int? cons,
    int? imp,
    int? inj,
    string personality,
    Action<Entity> open)
{
    public Entity Entity { get; } = entity;
    public string Name { get; } = name;
    public int Age { get; } = age;
    public int Pa { get; } = pa;
    public int Ca { get; } = ca;
    public int Headroom => Pa - Ca;
    public string Club { get; } = club;
    public string Nation { get; } = nation;
    public string SecondNation { get; } = secondNation;
    public string Prof { get; } = prof?.ToString() ?? "—";
    public string Amb { get; } = amb?.ToString() ?? "—";
    public string Det { get; } = det?.ToString() ?? "—";
    public string Cons { get; } = cons?.ToString() ?? "—";
    public string Imp { get; } = imp?.ToString() ?? "—";
    public string Inj { get; } = inj?.ToString() ?? "—";
    public string Personality { get; } = personality;
    public bool IsElitePersonality => Personality is "Model Citizen" or "Model Professional" or "Resolute" or "Perfectionist" or "Driven" or "Professional" or "Spirited";
    public bool IsRiskyPersonality => Personality is "Slack" or "Unambitious" or "Temperamental" or "Fickle";

    public IRelayCommand OpenCommand => new RelayCommand(() => open(Entity));
}

/// <summary>Dedicated Youth Intake / Wonderkid scanner surfacing PA headroom, hidden attributes, and personality archetype.</summary>
public sealed partial class YouthIntakeViewModel : ObservableObject
{
    private readonly EditorSession _session;
    private readonly Action<Entity> _open;
    private readonly Action<string> _status;

    public BulkObservableCollection<YouthIntakeRow> Rows { get; } = [];

    [ObservableProperty] private int _maxAge = 17;
    [ObservableProperty] private int _minPa = 140;
    [ObservableProperty] private string? _searchText;
    [ObservableProperty] private string _summary = "";
    [ObservableProperty] private bool _isEmpty;

    public YouthIntakeViewModel(EditorSession session, Action<Entity> open, Action<string> status)
    {
        _session = session;
        _open = open;
        _status = status;
        Scan();
    }

    [RelayCommand]
    private void Scan()
    {
        var all = _session.GetAll(EntityKind.Player);
        var needle = Core.Search.SearchEngine.Normalize(SearchText);
        var matches = new List<(Entity E, int Age, int Pa, int Ca)>();

        // Batch-read PotentialAbility and CurrentAbility via ReadMany (fast sliding window!).
        var paList = _session.Database.ReadMany(all, "PotentialAbility");
        var caList = _session.Database.ReadMany(all, "CurrentAbility");
        var dobList = _session.Database.ReadMany(all, "DateOfBirth");
        var gameDate = _session.GameDate;

        for (var i = 0; i < all.Count; i++)
        {
            if (paList[i] is not int pa || pa < MinPa) continue;
            if (dobList[i] is not DateOnly dob) continue;
            var age = gameDate.Year - dob.Year;
            if (gameDate < dob.AddYears(age)) age--;
            if (age < 13 || age > MaxAge) continue;
            var e = all[i];
            if (needle.Length > 0 && !_session.SearchNameOf(e).Contains(needle, StringComparison.Ordinal)) continue;
            var ca = caList[i] is int c ? c : 0;
            matches.Add((e, age, pa, ca));
        }

        matches.Sort((a, b) =>
        {
            var cmp = b.Pa.CompareTo(a.Pa);
            return cmp != 0 ? cmp : (b.Pa - b.Ca).CompareTo(a.Pa - a.Ca);
        });

        var built = new List<YouthIntakeRow>(Math.Min(matches.Count, 500));
        foreach (var (e, age, pa, ca) in matches.Take(500))
        {
            built.Add(new YouthIntakeRow(
                e,
                _session.TryRead(e, PropertyCatalog.DisplayName) as string ?? e.ToString(),
                age,
                pa,
                ca,
                _session.Format(e, "Contract.Club"),
                _session.Format(e, "Nation"),
                _session.IsSupported(EntityKind.Player, "SecondNation") ? _session.Format(e, "SecondNation") : "—",
                _session.TryRead(e, "Personality.Professionalism") as int?,
                _session.TryRead(e, "Personality.Ambition") as int?,
                _session.TryRead(e, "Attr.Determination") as int?,
                _session.TryRead(e, "Hidden.Consistency") as int?,
                _session.TryRead(e, "Hidden.ImportantMatches") as int?,
                _session.TryRead(e, "Hidden.InjuryProneness") as int?,
                PersonalityClassifier.Classify(_session, e),
                _open));
        }

        Rows.ReplaceAll(built);
        IsEmpty = built.Count == 0;
        Summary = matches.Count > 500
            ? $"Showing top 500 of {matches.Count:N0} youngsters (age ≤ {MaxAge}, PA ≥ {MinPa})"
            : $"{matches.Count:N0} youngster(s) (age ≤ {MaxAge}, PA ≥ {MinPa})";
    }

    [RelayCommand]
    private void ExportCsv()
    {
        var cols = new (string Key, string Header)[]
        {
            (PropertyCatalog.DisplayName, "Name"), ("Age", "Age"), ("PotentialAbility", "PA"), ("CurrentAbility", "CA"),
            ("Contract.Club", "Club"), ("Nation", "Nation"), ("SecondNation", "Second Nation"),
            ("Personality.Professionalism", "Prof"), ("Personality.Ambition", "Amb"), ("Attr.Determination", "Det"),
            ("Hidden.Consistency", "Cons"), ("Hidden.ImportantMatches", "ImpMatches"), ("Hidden.InjuryProneness", "InjProne"),
        };
        var path = ExportService.SaveFile(ExportService.ToCsv(_session, Rows.Select(r => r.Entity).ToList(), cols), "youth-intake", "csv");
        _status($"Exported {Rows.Count} youngsters to {path}");
    }
}
