using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FMOpenEditor.Core.Data;
using FMOpenEditor.Core.Editing;
using FMOpenEditor.Core.Model;

namespace FMOpenEditor.App.ViewModels;

public sealed class PersonRelationRow(
    PersonRelationEntry entry,
    string targetName,
    Action<Entity>? open,
    Action<PersonRelationEntry> remove)
{
    public PersonRelationEntry Entry { get; } = entry;
    public string KindLabel => Entry.Label;
    public string TargetName => targetName;
    public bool CanOpen => open is not null && Entry.Target is not null;

    public IRelayCommand OpenCommand => new RelayCommand(() => { if (Entry.Target is { } t) open?.Invoke(t); });
    public IRelayCommand RemoveCommand => new RelayCommand(() => remove(Entry));
}

public sealed partial class PersonLanguageRow : ObservableObject
{
    private readonly LiveDatabase _live;
    private readonly Action<string>? _status;
    private readonly nint _entryAddress;
    private readonly bool _loading;

    public string Name { get; }
    [ObservableProperty] private int _proficiency;

    public PersonLanguageRow(LiveDatabase live, PersonLanguageEntry entry, string name, Action<string>? status)
    {
        _live = live;
        _entryAddress = entry.EntryAddress;
        _status = status;
        Name = name;
        _loading = true;
        _proficiency = Math.Clamp(entry.Proficiency, 1, 10);
        _loading = false;
    }

    partial void OnProficiencyChanged(int value)
    {
        if (_loading) return;
        try
        {
            _live.SetLanguageProficiency(_entryAddress, value);
            _status?.Invoke($"Updated {Name} fluency to {value}/10.");
        }
        catch (Exception ex)
        {
            _status?.Invoke($"Couldn't update {Name}: {ex.Message}");
        }
    }
}

public sealed record RelationKindOption(PersonRelationKind Kind, string Label)
{
    public override string ToString() => Label;
}

/// <summary>
/// Full editor tab for a person's live relations (person+0x78: 2nd/3rd nationalities, trained-in
/// nation/club, favoured/disliked clubs &amp; personnel) and spoken languages (person+0xF0).
/// </summary>
public sealed partial class PersonRelationsTabViewModel : EditorTabViewModel
{
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<EditorSession, RefOptionCache> Caches = new();

    private readonly EditorSession _session;
    private readonly LiveDatabase _live;
    private readonly Entity _person;
    private readonly Action<Entity>? _open;
    private readonly Action<string>? _status;

    public IReadOnlyList<RelationKindOption> KindOptions { get; } =
    [
        new(PersonRelationKind.ExtraNationality, "Second / Extra Nationality"),
        new(PersonRelationKind.TrainedInNation, "Trained in Nation"),
        new(PersonRelationKind.TrainedAtClub, "Trained at Club"),
        new(PersonRelationKind.FavouredClub, "Favoured Club"),
        new(PersonRelationKind.DislikedClub, "Disliked Club"),
        new(PersonRelationKind.FavouredPerson, "Favoured Personnel"),
        new(PersonRelationKind.DislikedPerson, "Disliked Personnel"),
    ];

    public ObservableCollection<PersonRelationRow> Relations { get; } = [];
    public ObservableCollection<PersonLanguageRow> Languages { get; } = [];

    [ObservableProperty] private RelationKindOption _selectedKind;
    [ObservableProperty] private IReadOnlyList<RefOption> _targetOptions = [];
    [ObservableProperty] private RefOption? _selectedTarget;
    [ObservableProperty] private string _summary = "";
    [ObservableProperty] private string? _message;

    public bool HasLanguages => Languages.Count > 0;
    public bool HasNoRelations => Relations.Count == 0;

    public PersonRelationsTabViewModel(EditorSession session, LiveDatabase live, Entity person,
        Action<Entity>? open, Action<string>? status) : base("Relations")
    {
        _session = session;
        _live = live;
        _person = person;
        _open = open;
        _status = status;
        _selectedKind = KindOptions[0];
        Refresh();
    }

    partial void OnSelectedKindChanged(RelationKindOption value)
    {
        // Reset lazy target list when the kind changes.
        TargetOptions = [];
        SelectedTarget = null;
    }

    public void EnsureTargets()
    {
        if (TargetOptions.Count > 1) return;
        var targetKind = PersonRelationEntry.TargetKindFor(SelectedKind.Kind);
        var full = Caches.GetValue(_session, static s => new RefOptionCache(s)).Get(targetKind);
        TargetOptions = full.Where(o => o.Id is not null).ToList();
        SelectedTarget = TargetOptions.FirstOrDefault();
    }

    [RelayCommand]
    private void AddRelation()
    {
        EnsureTargets();
        if (SelectedTarget?.Id is not { } id)
        {
            Message = "Pick a target first.";
            return;
        }
        var targetKind = PersonRelationEntry.TargetKindFor(SelectedKind.Kind);
        var target = _session.Database.Find(targetKind, id);
        if (target is null)
        {
            Message = "Target record was not found.";
            return;
        }
        try
        {
            _live.AddPersonRelation(_person, SelectedKind.Kind, target);
            Message = null;
            _status?.Invoke($"Added {SelectedKind.Label}: {SelectedTarget.Name}.");
            Refresh();
            _session.NotifyEntityChanged(_person);
        }
        catch (Exception ex)
        {
            Message = ex.Message;
            _status?.Invoke($"Couldn't add relation: {ex.Message}");
        }
    }

    private void RemoveRelation(PersonRelationEntry entry)
    {
        try
        {
            _live.RemovePersonRelation(_person, entry.Index);
            Message = null;
            _status?.Invoke($"Removed {entry.Label}.");
            Refresh();
            _session.NotifyEntityChanged(_person);
        }
        catch (Exception ex)
        {
            Message = ex.Message;
            _status?.Invoke($"Couldn't remove relation: {ex.Message}");
        }
    }

    public void Refresh()
    {
        Relations.Clear();
        foreach (var entry in _live.ReadPersonRelations(_person))
        {
            var name = entry.Target is { } t ? _session.NameOf(t.Kind, t.Id) : $"0x{entry.RawTargetPtr:X}";
            Relations.Add(new PersonRelationRow(entry, name, _open, RemoveRelation));
        }

        Languages.Clear();
        foreach (var lang in _live.ReadPersonLanguages(_person))
        {
            var name = lang.Language is { } l ? _session.NameOf(l.Kind, l.Id) : "Unknown";
            Languages.Add(new PersonLanguageRow(_live, lang, name, _status));
        }

        OnPropertyChanged(nameof(HasLanguages));
        OnPropertyChanged(nameof(HasNoRelations));
        Summary = $"{Relations.Count} relation(s) · {Languages.Count} language(s)";
    }
}
