using CommunityToolkit.Mvvm.ComponentModel;
using FMOpenEditor.Core.Editing;
using FMOpenEditor.Core.Model;

namespace FMOpenEditor.App.ViewModels;

/// <summary>One row in the detail editor. Subclasses pick the control via DataTemplates.</summary>
public abstract partial class PropertyEditorViewModel(EditorSession session, Entity entity, PropertyDef def) : ObservableObject
{
    protected EditorSession Session { get; } = session;
    public Entity Entity { get; } = entity;
    public PropertyDef Def { get; } = def;

    // An award bonus is labelled with its award's name, read from the record it points at.
    public string Label => Def.LabelFrom is { } from && Session.TryRead(Entity, from) is int id
        && PropertyCatalog.Find(Entity.Kind, from)?.RefKind is { } kind ? WithoutCompetition(kind, id) : Def.Label;

    // "Hana Bank K League 1 Player of the Year" → "Player of the Year": the competition is the player's own league.
    private string WithoutCompetition(EntityKind kind, int id)
    {
        var name = Session.NameOf(kind, id);
        if (Session.Database.Find(kind, id) is not { } record
            || !Session.IsSupported(kind, "Competition") || Session.TryRead(record, "Competition") is not int comp) return name;
        var prefix = Session.NameOf(EntityKind.Competition, comp);
        return prefix.Length > 0 && name.Length > prefix.Length && name.StartsWith(prefix + " ", StringComparison.Ordinal)
            ? name[(prefix.Length + 1)..] : name;
    }
    public string? Tooltip => Def.LabelFrom is null ? Def.Description ?? Def.Key : Label;
    public bool IsEditable => Session.CanEdit(Entity.Kind, Def.Key);

    // Attributes sit two to a row, so they get a narrower label and spinner.
    public double LabelWidth => Def.IsAttribute ? 96 : 250;
    // The arrows take about 90 px; 150 leaves room for "$ 1,500" next to them, or "$ 1,500,000,000"
    // in a box without arrows (big money, see ShowSpinner). Attributes are 1-20 and need less.
    public double EditorWidth => Def.IsAttribute ? 108 : 150;

    [ObservableProperty] private bool _isPending;
    [ObservableProperty] private string? _error;

    private bool _loading;

    public static PropertyEditorViewModel Create(EditorSession s, Entity e, PropertyDef d, Action<Entity>? open = null) => d switch
    {
        { IsDerived: true } => new ReadOnlyEditorViewModel(s, e, d),
        { Kind: ValueKind.Integer or ValueKind.Money or ValueKind.Decimal } => new NumberEditorViewModel(s, e, d),
        { Kind: ValueKind.Boolean } => new BoolEditorViewModel(s, e, d),
        { Kind: ValueKind.Date } => new DateEditorViewModel(s, e, d),
        { Kind: ValueKind.Choice } => new ChoiceEditorViewModel(s, e, d),
        { Kind: ValueKind.Reference } => new ReferenceEditorViewModel(s, e, d, open),
        _ => new TextEditorViewModel(s, e, d),
    };

    public void Load()
    {
        _loading = true;
        try
        {
            LoadValue(Session.TryRead(Entity, Def.Key));
            IsPending = Session.Changes.IsPending(Entity, Def.Key);
        }
        finally { _loading = false; }
    }

    protected abstract void LoadValue(object? value);

    protected void Commit(object? value)
    {
        if (_loading || !IsEditable) return;
        try
        {
            Session.Set(Entity, Def.Key, value);
            Error = null;
            IsPending = Session.Changes.IsPending(Entity, Def.Key);
        }
        catch (Exception ex)
        {
            Error = ex.Message;
        }
    }
}

public sealed partial class NumberEditorViewModel : PropertyEditorViewModel
{
    public NumberEditorViewModel(EditorSession s, Entity e, PropertyDef d) : base(s, e, d)
    {
        // Money is edited in the currency chosen in Settings and stored in pounds.
        var rate = IsMoney ? Money.Current.Rate : 1;
        _minimum = (decimal)Math.Max(d.Min * rate, -1e24);
        _maximum = (decimal)Math.Min(d.Max * rate, 1e24);
        Increment = d.Kind == ValueKind.Money && d.Max > 1_000_000 ? 100_000 : d.Kind == ValueKind.Money ? 10 : d.Max >= 1000 ? 100 : 1;
        FormatString = d.Kind == ValueKind.Decimal ? "0.##" : "N0";
        Load();
    }

    // The range widens to take in whatever the game holds, so a value outside the catalog's range is
    // shown as it is instead of the spinner clipping it (and that clipped value being saved).
    [ObservableProperty] private decimal _minimum;
    [ObservableProperty] private decimal _maximum;
    public decimal Increment { get; }
    public string FormatString { get; }
    public bool IsMoney => Def.Kind == ValueKind.Money;
    public string CurrencySymbol => Money.Current.Symbol;
    // Wages, values and release clauses are typed, not stepped.
    public bool ShowSpinner => !(IsMoney && Def.Max > 1_000_000);

    [ObservableProperty] private decimal? _value;

    private decimal? _loaded;

    protected override void LoadValue(object? v)
    {
        decimal? shown = v is null ? null
            : IsMoney ? (decimal)Math.Round(Money.ToDisplay(Values.ToDouble(v)))
            : (decimal)Values.ToDouble(v);
        if (shown is { } n)
        {
            if (n < Minimum) Minimum = n;
            if (n > Maximum) Maximum = n;
        }
        _loaded = shown;
        Value = shown;
    }

    partial void OnValueChanged(decimal? value)
    {
        // Only the user's own changes are written; showing a value never changes it.
        if (value is { } shown && shown != _loaded)
        {
            _loaded = shown;
            Commit(IsMoney ? Money.ToBase((double)shown) : shown);
        }
        OnPropertyChanged(nameof(MoneyText));
    }

    // The short form (€1.5M) helps read big numbers; for small ones it would only repeat the box.
    public string MoneyText => Value is { } v && IsMoney && Math.Abs(v) >= 10_000 ? Values.FormatMoney(Money.ToBase((double)v)) : "";
}

public sealed partial class BoolEditorViewModel : PropertyEditorViewModel
{
    public BoolEditorViewModel(EditorSession s, Entity e, PropertyDef d) : base(s, e, d) => Load();

    [ObservableProperty] private bool _isChecked;

    protected override void LoadValue(object? v) => IsChecked = v is true;
    partial void OnIsCheckedChanged(bool value) => Commit(value);
}

public sealed partial class TextEditorViewModel : PropertyEditorViewModel
{
    public TextEditorViewModel(EditorSession s, Entity e, PropertyDef d) : base(s, e, d) => Load();

    [ObservableProperty] private string? _text;

    protected override void LoadValue(object? v) => Text = v as string ?? "";
    partial void OnTextChanged(string? value) => Commit(value ?? "");
}

public sealed partial class DateEditorViewModel : PropertyEditorViewModel
{
    public DateEditorViewModel(EditorSession s, Entity e, PropertyDef d) : base(s, e, d) => Load();

    [ObservableProperty] private DateTime? _date;

    protected override void LoadValue(object? v) => Date = v is DateOnly d ? d.ToDateTime(TimeOnly.MinValue) : null;
    partial void OnDateChanged(DateTime? value) => Commit(value is { } dt ? DateOnly.FromDateTime(dt) : null);
}

public sealed partial class ChoiceEditorViewModel : PropertyEditorViewModel
{
    public ChoiceEditorViewModel(EditorSession s, Entity e, PropertyDef d) : base(s, e, d) => Load();

    public IReadOnlyList<string> Choices => Def.Choices ?? [];

    [ObservableProperty] private int _selectedIndex = -1;

    protected override void LoadValue(object? v) => SelectedIndex = v is int i ? i : -1;
    partial void OnSelectedIndexChanged(int value)
    {
        if (value >= 0) Commit(value);
    }
}

public sealed record RefOption(int? Id, string Name)
{
    public override string ToString() => Name;
}

public sealed class RefOptionCache
{
    private readonly EditorSession _session;
    private readonly Dictionary<EntityKind, IReadOnlyList<RefOption>> _byKind = [];

    public RefOptionCache(EditorSession session)
    {
        _session = session;
        session.NamesChanged += _byKind.Clear;
    }

    public IReadOnlyList<RefOption> Get(EntityKind kind)
    {
        if (_byKind.TryGetValue(kind, out var cached)) return cached;
        var list = new List<RefOption>(_session.GetAll(kind).Count + 1)
        {
            new(null, "— none —"),
        };
        list.AddRange(_session.GetAll(kind)
            .Select(x => new RefOption(x.Id, _session.NameOf(kind, x.Id)))
            .OrderBy(o => o.Name, StringComparer.CurrentCultureIgnoreCase));
        return _byKind[kind] = list;
    }
}

public sealed partial class ReferenceEditorViewModel : PropertyEditorViewModel
{
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<EditorSession, RefOptionCache> Caches = new();
    private static readonly RefOption NoneOption = new(null, "— none —");

    private readonly Action<Entity>? _open;
    private bool _optionsLoaded;
    private bool _swappingOptions;

    public ReferenceEditorViewModel(EditorSession s, Entity e, PropertyDef d, Action<Entity>? open = null) : base(s, e, d)
    {
        _open = open;
        Load();
    }

    [ObservableProperty] private IReadOnlyList<RefOption> _options = [NoneOption];

    [ObservableProperty] [NotifyPropertyChangedFor(nameof(CanOpen), nameof(OpenTip))] [NotifyCanExecuteChangedFor(nameof(OpenCommand))]
    private RefOption? _selected;

    /// <summary>Whether there is something to jump to (a value, and a page to show it in).</summary>
    public bool CanOpen => _open is not null && Selected?.Id is not null;
    public bool ShowOpen => _open is not null;
    public string OpenTip => Selected?.Id is null ? "" : $"Open {Selected.Name}";

    /// <summary>
    /// Populates the full sorted list for this reference kind on demand (when the dropdown opens),
    /// using a shared per-session cache so opening a club doesn't read 250k+ names upfront.
    /// </summary>
    public void EnsureOptions()
    {
        if (_optionsLoaded) return;
        var currentId = Selected?.Id;
        var full = Caches.GetValue(Session, static s => new RefOptionCache(s)).Get(Def.RefKind!.Value);
        _swappingOptions = true;
        try
        {
            Options = full;
            Selected = currentId is null ? full[0] : full.FirstOrDefault(o => o.Id == currentId) ?? full[0];
            _optionsLoaded = true;
        }
        finally { _swappingOptions = false; }
    }

    protected override void LoadValue(object? v)
    {
        var id = v as int?;
        if (_optionsLoaded)
        {
            Selected = id is null ? Options[0] : Options.FirstOrDefault(o => o.Id == id) ?? Options[0];
            return;
        }
        // Fast path: only resolve the single currently referenced record's name.
        if (id is null)
        {
            _swappingOptions = true;
            try
            {
                Options = [NoneOption];
                Selected = NoneOption;
            }
            finally { _swappingOptions = false; }
            return;
        }
        var current = new RefOption(id, Session.NameOf(Def.RefKind!.Value, id.Value));
        _swappingOptions = true;
        try
        {
            Options = [NoneOption, current];
            Selected = current;
        }
        finally { _swappingOptions = false; }
    }

    partial void OnSelectedChanged(RefOption? value)
    {
        if (!_swappingOptions && value is not null) Commit(value.Id);
    }

    [CommunityToolkit.Mvvm.Input.RelayCommand(CanExecute = nameof(CanOpen))]
    private void Open()
    {
        if (Selected?.Id is { } id && Session.Database.Find(Def.RefKind!.Value, id) is { } target) _open?.Invoke(target);
    }
}

public sealed partial class ReadOnlyEditorViewModel : PropertyEditorViewModel
{
    public ReadOnlyEditorViewModel(EditorSession s, Entity e, PropertyDef d) : base(s, e, d) => Load();

    [ObservableProperty] private string _display = "";

    protected override void LoadValue(object? v) => Display = Values.Format(Def, v, Session.NameOf);
}
