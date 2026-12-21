using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FMOpenEditor.App.Services;
using FMOpenEditor.Core.Editing;
using FMOpenEditor.Core.Model;

namespace FMOpenEditor.App.ViewModels;

/// <summary>Season tracker page: capture squad/favorites snapshots and diff CA/PA/attributes over time.</summary>
public sealed partial class SnapshotTrackerViewModel : ObservableObject
{
    private readonly EditorSession _session;
    private readonly Func<IReadOnlyList<Entity>> _mySquad;
    private readonly Action<Entity> _open;
    private readonly Action<string> _status;

    public ObservableCollection<PlayerSnapshot> Snapshots { get; } = [];
    public BulkObservableCollection<PlayerDiffRow> Diffs { get; } = [];

    [ObservableProperty] private string _newSnapshotName = "";
    [ObservableProperty] private PlayerSnapshot? _selectedSnapshot;
    [ObservableProperty] private string _summary = "Take a snapshot before advancing a month or season, then compare growth here.";
    [ObservableProperty] private bool _isEmpty = true;

    public SnapshotTrackerViewModel(EditorSession session, Func<IReadOnlyList<Entity>> mySquad,
        Action<Entity> open, Action<string> status)
    {
        _session = session;
        _mySquad = mySquad;
        _open = open;
        _status = status;
        _newSnapshotName = $"Squad {session.GameDate:yyyy-MM-dd}";
        LoadSnapshots();
    }

    private void LoadSnapshots()
    {
        var all = SnapshotTracker.LoadAll();
        Snapshots.Clear();
        foreach (var s in all) Snapshots.Add(s);
        SelectedSnapshot = Snapshots.FirstOrDefault();
    }

    partial void OnSelectedSnapshotChanged(PlayerSnapshot? value) => RefreshDiff();

    [RelayCommand]
    private void SnapshotSquad() => TakeSnapshot(_mySquad(), "squad");

    [RelayCommand]
    private void SnapshotFavorites()
    {
        var favs = AppServices.Settings.FavoritePlayers
            .Select(id => _session.Database.Find(EntityKind.Player, id))
            .OfType<Entity>()
            .ToList();
        if (favs.Count == 0) { _status("No favorite players starred yet."); return; }
        TakeSnapshot(favs, "favorites");
    }

    private void TakeSnapshot(IReadOnlyList<Entity> players, string fallback)
    {
        if (players.Count == 0) { _status($"No {fallback} players to snapshot."); return; }
        var name = string.IsNullOrWhiteSpace(NewSnapshotName) ? $"{fallback} {_session.GameDate:yyyy-MM-dd}" : NewSnapshotName.Trim();
        var snap = SnapshotTracker.Capture(_session, name, players);
        var path = SnapshotTracker.Save(snap);
        LoadSnapshots();
        SelectedSnapshot = Snapshots.FirstOrDefault(s => s.Name == snap.Name);
        _status($"Saved snapshot '{snap.Name}' ({snap.Players.Count} players) to {path}");
    }

    [RelayCommand]
    private void DeleteSnapshot()
    {
        if (SelectedSnapshot is not { } snap) return;
        SnapshotTracker.Delete(snap);
        LoadSnapshots();
        _status($"Deleted snapshot '{snap.Name}'.");
    }

    [RelayCommand]
    private void RefreshDiff()
    {
        if (SelectedSnapshot is not { } snap)
        {
            Diffs.ReplaceAll([]);
            IsEmpty = true;
            Summary = "Take a snapshot before advancing a month or season, then compare growth here.";
            return;
        }
        var rows = SnapshotTracker.Diff(snap, _session);
        Diffs.ReplaceAll(rows);
        IsEmpty = rows.Count == 0;
        var risers = rows.Count(r => r.CaDelta > 0 || r.TotalAttrDelta > 0);
        Summary = $"Comparing live game ({_session.GameDate:yyyy-MM-dd}) vs '{snap.Name}' ({snap.GameDate:yyyy-MM-dd}) · {risers} rising, {rows.Count} tracked";
    }

    [RelayCommand]
    private void OpenPlayer(PlayerDiffRow? row)
    {
        if (row?.Entity is { } e) _open(e);
    }
}
