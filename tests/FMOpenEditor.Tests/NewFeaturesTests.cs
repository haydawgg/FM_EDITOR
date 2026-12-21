using FMOpenEditor.Core.Data;
using FMOpenEditor.Core.Editing;
using FMOpenEditor.Core.Model;

namespace FMOpenEditor.Tests;

public class NewFeaturesTests
{
    [Fact]
    public void Personality_classifier_identifies_key_archetypes()
    {
        Assert.Equal("Model Citizen", PersonalityClassifier.Classify(15, 16, 15, 17, 16, 15, 5, 16));
        Assert.Equal("Model Professional", PersonalityClassifier.Classify(12, 10, 10, 20, 10, 12, 5, 10));
        Assert.Equal("Resolute", PersonalityClassifier.Classify(10, 10, 15, 18, 10, 12, 5, 16));
        Assert.Equal("Ambitious", PersonalityClassifier.Classify(18, 6, 10, 10, 10, 10, 5, 10));
        Assert.Equal("Slack", PersonalityClassifier.Classify(8, 10, 10, 3, 10, 10, 5, 8));
        Assert.Equal("Balanced", PersonalityClassifier.Classify(10, 10, 10, 10, 10, 10, 10, 10));
    }

    [Fact]
    public void Export_service_escapes_csv_and_formats_json()
    {
        using var session = new EditorSession(new DemoDatabase());
        var players = session.GetAll(EntityKind.Player).Take(3).ToList();
        var cols = new (string Key, string Header)[]
        {
            (PropertyCatalog.DisplayName, "Name"),
            ("CurrentAbility", "CA"),
            ("PotentialAbility", "PA"),
        };

        var csv = ExportService.ToCsv(session, players, cols);
        var lines = csv.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(4, lines.Length);
        Assert.StartsWith("Name,CA,PA", lines[0]);

        var json = ExportService.ToJson(session, players, cols);
        Assert.Contains("\"CA\"", json);
        Assert.Contains("\"PA\"", json);
    }

    [Fact]
    public void Snapshot_tracker_captures_saves_and_diffs_growth()
    {
        var tmp = Path.Combine(Path.GetTempPath(), $"fm-snap-{Guid.NewGuid():N}");
        try
        {
            using var session = new EditorSession(new DemoDatabase()) { AutoAbility = false };
            var player = session.GetAll(EntityKind.Player).First();
            var oldCa = (int)session.TryRead(player, "CurrentAbility")!;
            var oldFin = (int)session.TryRead(player, "Attr.Finishing")!;

            var snap = SnapshotTracker.Capture(session, "PreSeason", [player]);
            SnapshotTracker.Save(snap, tmp);
            var loaded = SnapshotTracker.LoadAll(tmp);
            Assert.Single(loaded);

            session.Set(player, "CurrentAbility", oldCa + 5);
            session.Set(player, "Attr.Finishing", Math.Min(20, oldFin + 2));
            session.Save();

            var diffs = SnapshotTracker.Diff(loaded[0], session);
            Assert.Single(diffs);
            Assert.Equal(5, diffs[0].CaDelta);
            Assert.Equal(Math.Min(20, oldFin + 2) - oldFin, diffs[0].TotalAttrDelta);
        }
        finally
        {
            if (Directory.Exists(tmp)) Directory.Delete(tmp, recursive: true);
        }
    }

    [Fact]
    public void Multi_level_undo_all_reverts_every_saved_batch()
    {
        using var session = new EditorSession(new DemoDatabase()) { AutoAbility = false };
        var player = session.GetAll(EntityKind.Player).First();
        var origCa = (int)session.TryRead(player, "CurrentAbility")!;
        var origPa = (int)session.TryRead(player, "PotentialAbility")!;

        session.Set(player, "CurrentAbility", Math.Min(200, origCa + 3));
        session.Save();
        session.Set(player, "PotentialAbility", Math.Min(200, origPa + 4));
        session.Save();

        Assert.Equal(2, session.Changes.UndoCount);
        var reverted = session.UndoAll();
        Assert.Equal(2, reverted);
        Assert.Equal(0, session.Changes.UndoCount);
        Assert.Equal(origCa, session.TryRead(player, "CurrentAbility"));
        Assert.Equal(origPa, session.TryRead(player, "PotentialAbility"));
    }
}
