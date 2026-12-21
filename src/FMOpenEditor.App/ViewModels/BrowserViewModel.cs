using System.Collections.ObjectModel;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FMOpenEditor.App.Services;
using FMOpenEditor.Core.Editing;
using FMOpenEditor.Core.Model;
using FMOpenEditor.Core.Presets;
using FMOpenEditor.Core.Search;

namespace FMOpenEditor.App.ViewModels;

public sealed record PresetOpOption(PresetOp Op, string Label)
{
    public static readonly IReadOnlyList<PresetOpOption> All =
    [
        new(PresetOp.Set, "Set to"), new(PresetOp.Add, "Add"), new(PresetOp.Multiply, "Multiply by"),
        new(PresetOp.AtLeast, "Raise to at least"), new(PresetOp.AtMost, "Lower to at most"),
    ];

    public override string ToString() => Label;
}

/// <summary>An <see cref="ObservableCollection{T}"/> that replaces its contents with a single Reset event.</summary>
public sealed class BulkObservableCollection<T> : ObservableCollection<T>
{
    public void ReplaceAll(IReadOnlyList<T> items)
    {
        CheckReentrancy();
        Items.Clear();
        if (Items is List<T> list)
        {
            list.Capacity = Math.Max(list.Capacity, items.Count);
            list.AddRange(items);
        }
        else
        {
            foreach (var item in items) Items.Add(item);
        }
        OnPropertyChanged(new System.ComponentModel.PropertyChangedEventArgs(nameof(Count)));
        OnPropertyChanged(new System.ComponentModel.PropertyChangedEventArgs("Item[]"));
        OnCollectionChanged(new System.Collections.Specialized.NotifyCollectionChangedEventArgs(
            System.Collections.Specialized.NotifyCollectionChangedAction.Reset));
    }
}

/// <summary>One-click search chip that sets the quick Age/CA/PA range boxes without editing any game data.</summary>
public sealed partial class QuickSearchChipViewModel(
    string label, string tooltip,
    int? ageMin = null, int? ageMax = null,
    int? caMin = null, int? caMax = null,
    int? paMin = null, int? paMax = null) : ObservableObject
{
    public string Label { get; } = label;
    public string Tooltip { get; } = tooltip;
    public int? AgeMin { get; } = ageMin;
    public int? AgeMax { get; } = ageMax;
    public int? CaMin { get; } = caMin;
    public int? CaMax { get; } = caMax;
    public int? PaMin { get; } = paMin;
    public int? PaMax { get; } = paMax;

    [ObservableProperty] private bool _isActive;

    public bool Matches(int? ageMin, int? ageMax, int? caMin, int? caMax, int? paMin, int? paMax) =>
        AgeMin == ageMin && AgeMax == ageMax
        && CaMin == caMin && CaMax == caMax
        && PaMin == paMin && PaMax == paMax;
}

/// <summary>A list of one entity kind with search, presets, mass edit and the detail editor.</summary>
public sealed partial class BrowserViewModel : ObservableObject
{
    private readonly EditorSession _session;
    private readonly Action<string> _status;
    private readonly Action<Entity, Entity> _compare;
    private readonly Action<Entity> _navigate;
    private readonly RelationIndex? _relations;
    private readonly Action<Entity>? _transfer;
    private readonly Func<IReadOnlyList<Entity>>? _source;
    private readonly PresetLibrary _presets;
    private readonly Action? _shortlistsChanged;
    private List<EntityRow> _selection = [];
    private bool _refreshQueued;
    private bool _isActive = true;
    private bool _dirty;
    private bool _fullRefreshNeeded;
    private readonly HashSet<Entity> _dirtyEntities = [];
    private readonly DispatcherTimer _quickSearchTimer;
    private bool _suppressQuickSearch;
    private string? _sortKey;
    private bool _sortDescending;
    private bool _truncated;

    /// <summary>False while another page is showing, so edits don't re-read hidden 5,000-row tables.</summary>
    public bool IsActive
    {
        get => _isActive;
        set
        {
            if (_isActive == value) return;
            _isActive = value;
            if (value && _dirty) { _dirty = false; QueueRefresh(); }
        }
    }

    /// <summary>The column the rows are ordered by, and which way; the view marks its header.</summary>
    public string? SortKey => _sortKey;
    public bool SortDescending => _sortDescending;
    public event Action? SortChanged;

    public EntityKind Kind { get; }
    public string Title { get; }
    public IReadOnlyList<ColumnDef> Columns { get; }
    public BulkObservableCollection<EntityRow> Rows { get; } = [];
    public ObservableCollection<FilterRowViewModel> Filters { get; } = [];
    public IReadOnlyList<PropertyDef> FilterProperties { get; }
    public IReadOnlyList<PropertyDef> EditableProperties { get; }
    public IReadOnlyList<Preset> QuickPresets { get; }
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(HasOtherPresets))]
    private IReadOnlyList<Preset> _otherPresets;
    public bool HasOtherPresets => OtherPresets.Count > 0;
    public IReadOnlyList<PresetOpOption> MassOps => PresetOpOption.All;
    public IReadOnlyList<QuickSearchChipViewModel> QuickSearchChips { get; }
    public bool IsPeople => Kind is EntityKind.Player or EntityKind.Staff;
    public bool IsPlayers => Kind == EntityKind.Player;
    public bool CanFilterMenOnly => Kind == EntityKind.Player && _session.IsSupported(Kind, "IsFemale");

    [ObservableProperty] private string? _searchText;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(HasQuickFilters))] private bool _menOnly;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(HasQuickFilters))] private decimal? _ageMin;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(HasQuickFilters))] private decimal? _ageMax;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(HasQuickFilters))] private decimal? _caMin;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(HasQuickFilters))] private decimal? _caMax;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(HasQuickFilters))] private decimal? _paMin;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(HasQuickFilters))] private decimal? _paMax;
    public bool HasQuickFilters => MenOnly
                                   || AgeMin is not null || AgeMax is not null
                                   || CaMin is not null || CaMax is not null
                                   || PaMin is not null || PaMax is not null;
    [ObservableProperty] private string _summary = "";
    [ObservableProperty] private EntityEditorViewModel? _editor;
    [ObservableProperty] private bool _showFilters;
    [ObservableProperty] private bool _showMassEdit;
    [ObservableProperty] private int _selectedCount;
    [ObservableProperty] private bool _isEmpty;

    [ObservableProperty] private PropertyDef? _massProperty;
    [ObservableProperty] private PresetOpOption _massOp = PresetOpOption.All[0];
    [ObservableProperty] private string? _massValue;
    [ObservableProperty] private string _customPresetName = "";
    [ObservableProperty] private string _shortlistName = "Targets";

    public BrowserViewModel(EditorSession session, EntityKind kind, PresetLibrary presets,
        Action<string> status, Action<Entity, Entity> compare, Action<Entity>? navigate = null, RelationIndex? relations = null,
        Action<Entity>? transfer = null, Func<IReadOnlyList<Entity>>? source = null, string? title = null,
        Action? shortlistsChanged = null)
    {
        _transfer = transfer;
        _session = session;
        _status = status;
        _compare = compare;
        _navigate = navigate ?? Open;
        _relations = relations;
        _presets = presets;
        _shortlistsChanged = shortlistsChanged;
        Kind = kind;
        _source = source;
        Title = title ?? PropertyCatalog.Plural(kind);

        // The five original kinds have hand-picked columns; the rest show their first few mapped fields.
        var columns = DefaultColumns(kind).Where(c => session.IsSupported(kind, c.Key));
        Columns = (kind > EntityKind.Nation ? columns.Take(8) : columns).ToList();
        FilterProperties = PropertyCatalog.For(kind).Where(p => session.IsSupported(kind, p.Key)).ToList();
        EditableProperties = PropertyCatalog.For(kind).Where(p => session.CanEdit(kind, p.Key)).ToList();
        _massProperty = EditableProperties.FirstOrDefault();

        // Best first: people by current ability, clubs by bank balance.
        var defaultSort = kind switch
        {
            EntityKind.Player or EntityKind.Staff => "CurrentAbility",
            EntityKind.Club => "Finance.Balance",
            _ => null,
        };
        if (defaultSort is not null && Columns.Any(c => c.Key == defaultSort))
        {
            _sortKey = defaultSort;
            _sortDescending = true;
        }

        var forKind = presets.Presets.Where(p => p.Target == kind).ToList();
        QuickPresets = forKind.Where(p => p.Quick).ToList();
        _otherPresets = forKind.Where(p => !p.Quick).ToList();
        QuickSearchChips = BuildQuickSearchChips(kind);

        _quickSearchTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
        _quickSearchTimer.Tick += (_, _) =>
        {
            _quickSearchTimer.Stop();
            Search();
        };

        session.EntitiesChanged += OnEntitiesChanged;
        session.CopiedStatsChanged += () => Editor?.NotifyCopiedStats();
        ImageService.Instance.Changed += OnPicturesChanged;
        Search();
    }

    private static IReadOnlyList<QuickSearchChipViewModel> BuildQuickSearchChips(EntityKind kind)
    {
        if (kind is not (EntityKind.Player or EntityKind.Staff)) return [];
        var chips = new List<QuickSearchChipViewModel>
        {
            new("CA 150+", "Current ability 150 or higher", caMin: 150),
            new("CA 120+", "Current ability 120 or higher", caMin: 120),
            new("PA 160+", "Potential ability 160 or higher", paMin: 160),
        };
        if (kind == EntityKind.Player)
            chips.Add(new("Wonderkid", "Age 21 or under, PA 150+", ageMax: 21, paMin: 150));
        chips.Add(new("Under 21", "Age 21 or under", ageMax: 21));
        chips.Add(new("Veterans 33+", "Age 33 or older", ageMin: 33));
        return chips;
    }

    private static IEnumerable<ColumnDef> DefaultColumns(EntityKind kind) => kind switch
    {
        EntityKind.Player =>
        [
            new(PropertyCatalog.DisplayName, "Name", 180), new("Age", "Age", 50), new("Contract.Club", "Club", 150),
            new("Nation", "Nation", 110), new("CurrentAbility", "CA", 50), new("PotentialAbility", "PA", 50),
            new("Value", "Value", 78), new("Contract.Wage", "Wage", 72), new("Contract.Expiry", "Expires", 92),
        ],
        EntityKind.Staff =>
        [
            new(PropertyCatalog.DisplayName, "Name", 180), new("Age", "Age", 50), new("Role", "Role", 150),
            new("Contract.Club", "Club", 150), new("Nation", "Nation", 110),
            new("CurrentAbility", "CA", 50), new("PotentialAbility", "PA", 50),
        ],
        EntityKind.Club =>
        [
            new(PropertyCatalog.DisplayName, "Name", 180), new("League", "League", 150), new("Nation", "Nation", 110),
            new("Reputation", "Rep", 64), new("Finance.Balance", "Balance", 90), new("Finance.TransferBudget", "Transfer", 90),
            new("Standing.Position", "Pos", 48), new("Standing.Points", "Pts", 48),
        ],
        EntityKind.Competition =>
        [
            new(PropertyCatalog.DisplayName, "Name", 220), new("Nation", "Nation", 120),
            new("Reputation", "Rep", 64), new("PrizeMoney", "Prize money", 100),
        ],
        EntityKind.Nation =>
        [
            new(PropertyCatalog.DisplayName, "Name", 200), new("Continent", "Continent", 150),
            new("Reputation", "Rep", 64), new("Rules.EuFreeMovement", "EU free movement", 130),
        ],
        // No hand-picked list: lead with what identifies a record (links to other records, then
        // capacities and reputations), and leave dates and colour numbers to the editor.
        _ => PropertyCatalog.For(kind)
            .Where(p => p.Key != "Name")
            .OrderBy(p => p.Key == PropertyCatalog.DisplayName ? 0
                : p.Category == "Colours" ? 9
                : p.Kind == ValueKind.Reference ? 1
                : p.Label.Contains("capacity", StringComparison.OrdinalIgnoreCase) || p.Label.Contains("reputation", StringComparison.OrdinalIgnoreCase) ? 2
                : p.Kind is ValueKind.Choice or ValueKind.Text ? 3
                : p.Kind is ValueKind.Integer or ValueKind.Money ? 4
                : 6)
            .Select(p => new ColumnDef(p.Key, p.Key == PropertyCatalog.DisplayName ? "Name" : p.Label,
                p.Key == PropertyCatalog.DisplayName ? 220 : p.Kind is ValueKind.Text or ValueKind.Reference ? 150 : 110)),
    };

    public IReadOnlyList<Entity> SelectedEntities => _selection.Select(r => r.Entity).ToList();

    /// <summary>Called by the view when grid selection changes.</summary>
    public void SetSelection(IEnumerable<EntityRow> rows)
    {
        _selection = rows.ToList();
        SelectedCount = _selection.Count;
        var first = _selection.FirstOrDefault();
        if (first is null) return;
        if (Editor?.Entity != first.Entity) Editor = NewEditor(first.Entity);
    }

    private EntityEditorViewModel NewEditor(Entity entity) => new(_session, entity, _relations, _navigate, _transfer, _status);

    /// <summary>Players can be moved to another club from the row menu.</summary>
    public bool CanTransfer => _transfer is not null && Kind == EntityKind.Player && _session.Transfers.CanTransfer;

    /// <summary>Raised when <see cref="Open"/> wants the grid to select and show a row.</summary>
    public event Action<EntityRow>? RevealRequested;

    /// <summary>
    /// Shows <paramref name="entity"/> in the editor and selects its row, adding the row on top
    /// when the current search doesn't include it.
    /// </summary>
    public void Open(Entity entity)
    {
        if (entity.Kind != Kind) return;
        var row = Rows.FirstOrDefault(r => r.Entity == entity);
        if (row is null)
        {
            row = new EntityRow(entity);
            row.Refresh(_session, Columns);
            Rows.Insert(0, row);
            IsEmpty = false;
        }
        Editor = NewEditor(entity);
        RevealRequested?.Invoke(row);
    }

    /// <summary>The entity a reference cell points at (the player's club, the club's nation), if any.</summary>
    public Entity? ReferenceAt(EntityRow row, string key)
    {
        var def = PropertyCatalog.Get(Kind, key);
        if (def.Kind != ValueKind.Reference || def.RefKind is not { } refKind) return null;
        return _session.TryRead(row.Entity, key) is int id ? _session.Database.Find(refKind, id) : null;
    }

    /// <summary>Double-click on a reference cell: open what it points at in its own page.</summary>
    public void OpenReference(EntityRow row, string key)
    {
        if (ReferenceAt(row, key) is { } target) _navigate(target);
    }

    partial void OnSearchTextChanged(string? value)
    {
        if (_suppressQuickSearch) return;
        Search();
    }

    partial void OnMenOnlyChanged(bool value)
    {
        if (_suppressQuickSearch) return;
        Search();
    }

    partial void OnAgeMinChanged(decimal? value) => OnQuickRangeChanged();
    partial void OnAgeMaxChanged(decimal? value) => OnQuickRangeChanged();
    partial void OnCaMinChanged(decimal? value) => OnQuickRangeChanged();
    partial void OnCaMaxChanged(decimal? value) => OnQuickRangeChanged();
    partial void OnPaMinChanged(decimal? value) => OnQuickRangeChanged();
    partial void OnPaMaxChanged(decimal? value) => OnQuickRangeChanged();

    private void OnQuickRangeChanged()
    {
        UpdateQuickChipStates();
        if (_suppressQuickSearch) return;
        _quickSearchTimer.Stop();
        _quickSearchTimer.Start();
    }

    private void UpdateQuickChipStates()
    {
        var (aMin, aMax, cMin, cMax, pMin, pMax) =
            (ToInt(AgeMin), ToInt(AgeMax), ToInt(CaMin), ToInt(CaMax), ToInt(PaMin), ToInt(PaMax));
        foreach (var chip in QuickSearchChips)
            chip.IsActive = chip.Matches(aMin, aMax, cMin, cMax, pMin, pMax);
    }

    private static int? ToInt(decimal? value) => value is { } d ? (int)Math.Truncate(d) : null;

    private static void AddRangeFilter(List<Filter> filters, string key, decimal? rawMin, decimal? rawMax)
    {
        var min = ToInt(rawMin);
        var max = ToInt(rawMax);
        if (min is null && max is null) return;
        if (min is { } lo && max is { } hi)
        {
            if (lo > hi) (lo, hi) = (hi, lo);
            filters.Add(new Filter(key, FilterOp.Between, lo, hi));
        }
        else if (min is { } onlyMin)
            filters.Add(new Filter(key, FilterOp.AtLeast, onlyMin));
        else if (max is { } onlyMax)
            filters.Add(new Filter(key, FilterOp.AtMost, onlyMax));
    }

    [RelayCommand]
    private void ApplyQuickChip(QuickSearchChipViewModel chip)
    {
        _quickSearchTimer.Stop();
        _suppressQuickSearch = true;
        try
        {
            if (chip.IsActive)
            {
                AgeMin = AgeMax = CaMin = CaMax = PaMin = PaMax = null;
            }
            else
            {
                AgeMin = chip.AgeMin;
                AgeMax = chip.AgeMax;
                CaMin = chip.CaMin;
                CaMax = chip.CaMax;
                PaMin = chip.PaMin;
                PaMax = chip.PaMax;
            }
        }
        finally { _suppressQuickSearch = false; }
        Search();
    }

    [RelayCommand]
    private void ResetQuickFilters()
    {
        _quickSearchTimer.Stop();
        _suppressQuickSearch = true;
        try
        {
            MenOnly = false;
            AgeMin = AgeMax = CaMin = CaMax = PaMin = PaMax = null;
        }
        finally { _suppressQuickSearch = false; }
        Search();
    }

    [RelayCommand]
    private void Search()
    {
        _quickSearchTimer.Stop();
        List<Filter> filters;
        try
        {
            filters = Filters.Select(f => f.ToFilter()).OfType<Filter>().ToList();
        }
        catch (FormatException ex)
        {
            _status(ex.Message);
            return;
        }
        if (MenOnly && CanFilterMenOnly)
            filters.Add(new Filter("IsFemale", FilterOp.Equals, false));
        if (IsPeople)
        {
            AddRangeFilter(filters, "Age", AgeMin, AgeMax);
            AddRangeFilter(filters, "CurrentAbility", CaMin, CaMax);
            AddRangeFilter(filters, "PotentialAbility", PaMin, PaMax);
        }

        var source = _source?.Invoke();
        var query = new SearchQuery { Kind = Kind, Source = source, Text = SearchText, Filters = filters, SortKey = _sortKey, SortDescending = _sortDescending };
        var found = SearchEngine.Run(_session, query);
        _truncated = found.Count >= query.Limit;
        var pending = _session.Changes.Pending.Select(p => p.Entity).ToHashSet();
        var rows = new List<EntityRow>(found.Count);
        foreach (var e in found)
        {
            var r = new EntityRow(e);
            r.Refresh(_session, Columns, pending);
            rows.Add(r);
        }

        Rows.ReplaceAll(rows);
        IsEmpty = Rows.Count == 0;

        var total = source?.Count ?? _session.GetAll(Kind).Count;
        var plural = PropertyCatalog.Plural(Kind).ToLowerInvariant();
        Summary = found.Count >= query.Limit
            ? $"Showing first {found.Count:N0} of {total:N0} — narrow your search"
            : found.Count == total ? $"{total:N0} {plural}" : $"{found.Count:N0} of {total:N0} {plural}";
    }

    public void SortBy(string key)
    {
        _sortDescending = _sortKey == key ? !_sortDescending : PropertyCatalog.Get(Kind, key).IsNumeric;
        _sortKey = key;
        SortChanged?.Invoke();
        // A capped result list only holds the top of the old order: ask the search for the new top.
        if (_truncated)
        {
            Search();
            return;
        }
        var sorted = Sort(Rows, key, _sortDescending);
        Rows.ReplaceAll(sorted);
    }

    private static List<EntityRow> Sort(IEnumerable<EntityRow> rows, string key, bool descending)
    {
        var list = rows.ToList();
        list.Sort((a, b) => Values.Compare(a.Raw(key), b.Raw(key)) * (descending ? -1 : 1));
        return list;
    }

    private void OnEntitiesChanged(IReadOnlyCollection<Entity>? entities)
    {
        if (entities is null) _fullRefreshNeeded = true;
        else foreach (var e in entities) _dirtyEntities.Add(e);
        QueueRefresh();
    }

    private void QueueRefresh()
    {
        if (!_isActive) { _dirty = true; return; }
        if (_refreshQueued) return;
        _refreshQueued = true;
        Dispatcher.UIThread.Post(() =>
        {
            _refreshQueued = false;
            if (!_isActive) { _dirty = true; return; }
            var full = _fullRefreshNeeded;
            _fullRefreshNeeded = false;
            var targets = full ? null : _dirtyEntities.ToHashSet();
            _dirtyEntities.Clear();

            var pending = _session.Changes.Pending.Select(p => p.Entity).ToHashSet();
            if (targets is null)
            {
                foreach (var r in Rows) r.Refresh(_session, Columns, pending);
                Editor?.Reload();
            }
            else if (targets.Count > 0)
            {
                foreach (var r in Rows)
                    if (targets.Contains(r.Entity)) r.Refresh(_session, Columns, pending);
                if (Editor is { } ed && targets.Contains(ed.Entity)) ed.Reload();
            }
        }, DispatcherPriority.Background);
    }

    [RelayCommand]
    private void AddFilter()
    {
        Filters.Add(new FilterRowViewModel(_session, FilterProperties));
        ShowFilters = true;
    }

    [RelayCommand]
    private void RemoveFilter(FilterRowViewModel row)
    {
        Filters.Remove(row);
        Search();
    }

    [RelayCommand]
    private void ClearFilters()
    {
        _quickSearchTimer.Stop();
        Filters.Clear();
        _suppressQuickSearch = true;
        try
        {
            SearchText = null;
            MenOnly = false;
            AgeMin = AgeMax = CaMin = CaMax = PaMin = PaMax = null;
        }
        finally { _suppressQuickSearch = false; }
        Search();
    }

    [RelayCommand]
    private void ToggleFilters()
    {
        ShowFilters = !ShowFilters;
        if (ShowFilters && Filters.Count == 0) AddFilter();
    }

    [RelayCommand] private void ToggleMassEdit() => ShowMassEdit = !ShowMassEdit;

    [RelayCommand]
    private void ApplyPreset(Preset preset)
    {
        var targets = SelectedEntities;
        if (preset.Scope == PresetScope.Selection && targets.Count == 0)
        {
            _status($"Select at least one row to apply {preset.Name}.");
            return;
        }
        var r = PresetEngine.Apply(_session, preset, targets);
        _status(Describe(preset.Name, r));
    }

    [RelayCommand]
    private void ApplyMassEdit()
    {
        if (MassProperty is null) return;
        var targets = SelectedEntities;
        if (targets.Count == 0)
        {
            _status("Select the rows to change first (Ctrl+A selects all results).");
            return;
        }
        try
        {
            object? value = MassProperty.Kind == ValueKind.Money && MassOp.Op != PresetOp.Multiply && MassValue is not null
                ? ValueParser.ParseMoney(MassValue)
                : MassOp.Op is PresetOp.Add or PresetOp.Multiply
                    ? MassValue
                    : ValueParser.Parse(_session, MassProperty, MassValue);
            var r = PresetEngine.MassEdit(_session, targets, MassProperty.Key, MassOp.Op, value);
            _status(Describe($"Mass edit of {MassProperty.Label}", r));
        }
        catch (Exception ex) when (ex is FormatException or InvalidOperationException or NotSupportedException)
        {
            _status(ex.Message);
        }
    }

    [RelayCommand]
    private void SaveMassEditAsPreset()
    {
        if (MassProperty is null) { _status("Choose a property first."); return; }
        var name = string.IsNullOrWhiteSpace(CustomPresetName)
            ? $"{MassProperty.Label} {MassOp.Label.ToLowerInvariant()} {MassValue}".Trim()
            : CustomPresetName.Trim();
        try
        {
            object? value = MassProperty.Kind == ValueKind.Money && MassOp.Op != PresetOp.Multiply && MassValue is not null
                ? ValueParser.ParseMoney(MassValue)
                : MassOp.Op is PresetOp.Add or PresetOp.Multiply
                    ? MassValue
                    : ValueParser.Parse(_session, MassProperty, MassValue);
            var preset = new Preset
            {
                Name = name,
                Description = $"Custom preset: {MassProperty.Label} {MassOp.Label.ToLowerInvariant()} {MassValue}",
                Target = Kind,
                Scope = PresetScope.Selection,
                Quick = false,
                Actions = [new PresetAction { Property = MassProperty.Key, Op = MassOp.Op, Value = value }],
            };
            var path = _presets.SaveUserPreset(preset);
            OtherPresets = _presets.Presets.Where(p => p.Target == Kind && !p.Quick).ToList();
            CustomPresetName = "";
            _status($"Saved custom preset '{preset.Name}' to {path}");
        }
        catch (Exception ex) when (ex is FormatException or InvalidOperationException or NotSupportedException or IOException)
        {
            _status($"Couldn't save preset: {ex.Message}");
        }
    }

    [RelayCommand]
    private void AddToShortlist()
    {
        if (Kind != EntityKind.Player) return;
        var targets = SelectedEntities.Count > 0 ? SelectedEntities : Rows.Select(r => r.Entity).ToList();
        if (targets.Count == 0) { _status("No players to add to shortlist."); return; }
        var name = string.IsNullOrWhiteSpace(ShortlistName) ? "Targets" : ShortlistName.Trim();
        var settings = AppServices.Settings;
        if (!settings.Shortlists.TryGetValue(name, out var ids))
            settings.Shortlists[name] = ids = [];
        var existing = ids.ToHashSet();
        var added = 0;
        foreach (var e in targets)
        {
            if (existing.Add(e.Id)) { ids.Add(e.Id); added++; }
        }
        settings.Save();
        _shortlistsChanged?.Invoke();
        _status($"Shortlist '{name}': added {added} player(s) ({ids.Count} total).");
    }

    [RelayCommand]
    private void ExportCsv()
    {
        var targets = SelectedEntities.Count > 0 ? SelectedEntities : Rows.Select(r => r.Entity).ToList();
        if (targets.Count == 0) { _status("Nothing to export."); return; }
        var cols = ExportColumns();
        var path = ExportService.SaveFile(ExportService.ToCsv(_session, targets, cols), Title, "csv");
        _status($"Exported {targets.Count:N0} row(s) to {path}");
    }

    [RelayCommand]
    private void ExportJson()
    {
        var targets = SelectedEntities.Count > 0 ? SelectedEntities : Rows.Select(r => r.Entity).ToList();
        if (targets.Count == 0) { _status("Nothing to export."); return; }
        var cols = ExportColumns();
        var path = ExportService.SaveFile(ExportService.ToJson(_session, targets, cols), Title, "json");
        _status($"Exported {targets.Count:N0} row(s) to {path}");
    }

    private List<(string Key, string Header)> ExportColumns()
    {
        var cols = Columns.Select(c => (c.Key, c.Header)).ToList();
        if (Kind == EntityKind.Player)
        {
            foreach (var (k, h) in new[] { ("SecondNation", "Second Nation"), ("TrainedInNation", "Trained In Nation"), ("TrainedAtClub", "Trained At Club") })
                if (_session.IsSupported(Kind, k) && cols.All(c => c.Key != k)) cols.Add((k, h));
        }
        return cols;
    }

    [RelayCommand]
    private void Compare()
    {
        if (_selection.Count != 2)
        {
            _status("Select exactly two rows to compare.");
            return;
        }
        _compare(_selection[0].Entity, _selection[1].Entity);
    }

    [RelayCommand]
    private void Transfer()
    {
        if (_selection.Count != 1)
        {
            _status("Select one player to transfer.");
            return;
        }
        if (CanTransfer) _transfer!(_selection[0].Entity);
    }

    [RelayCommand]
    private void ReleaseOnFree()
    {
        var n = 0;
        var action = CustomActions.Find("ReleaseOnFree")!;
        foreach (var e in SelectedEntities) n += action.Apply(_session, e, null) > 0 ? 1 : 0;
        _status(n > 0 ? $"Released {n} on a free transfer. Save changes to apply in the game."
                      : "Nothing to release (free agents, or contracts not supported for this version).");
    }

    [RelayCommand] private void Freeze() => Watch(WatchMode.Freeze);
    [RelayCommand] private void OnlyUp() => Watch(WatchMode.OnlyUp);

    private void Watch(WatchMode mode)
    {
        var n = 0;
        foreach (var e in SelectedEntities) n += _session.Watcher.WatchAttributes(e, mode) > 0 ? 1 : 0;
        _status(mode == WatchMode.Freeze ? $"Froze the attributes of {n}." : $"{n} can now only improve.");
        Editor?.Reload();
    }

    [RelayCommand]
    private void Unwatch()
    {
        foreach (var e in SelectedEntities) _session.Watcher.Unwatch(e);
        _status("Watch removed.");
        Editor?.Reload();
    }

    private static string Describe(string what, PresetResult r)
    {
        var s = r.Changes == 0 ? $"{what}: nothing to change." : $"{what}: {r.Changes} change(s) to {r.Entities} — ready to save.";
        if (r.Skipped.Count > 0) s += $" Not supported in this version: {string.Join(", ", r.Skipped.Take(4))}{(r.Skipped.Count > 4 ? "…" : "")}.";
        return s;
    }

    /// <summary>
    /// The display currency changed: rows show the new amounts, and the editor is rebuilt because its
    /// money boxes hold amounts (and limits) in the old currency.
    /// </summary>
    public void CurrencyChanged()
    {
        foreach (var r in Rows) r.Refresh(_session, Columns);
        if (Editor is not { } old) return;
        var tab = old.SelectedGroup?.Name;
        var editor = NewEditor(old.Entity);
        editor.SelectedGroup = editor.Tabs.FirstOrDefault(t => t.Name == tab) ?? editor.SelectedGroup;
        Editor = editor;
    }

    /// <summary>The graphics index finished loading (or was switched off): re-ask for every picture.</summary>
    private void OnPicturesChanged()
    {
        foreach (var r in Rows) r.Images.Reset();
        Editor?.Picture.Reload();
    }

    public void Detach()
    {
        _quickSearchTimer.Stop();
        _session.EntitiesChanged -= OnEntitiesChanged;
        ImageService.Instance.Changed -= OnPicturesChanged;
    }
}
