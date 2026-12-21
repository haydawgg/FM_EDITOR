using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using FMOpenEditor.App.ViewModels;
using FMOpenEditor.App.Views;
using FMOpenEditor.Core.Data;
using FMOpenEditor.Core.Editing;
using FMOpenEditor.Core.Model;
using FMOpenEditor.Core.Presets;
using FMOpenEditor.Core.Search;

namespace FMOpenEditor.UiTests;

public class QuickSearchTests
{
    private static void Pump()
    {
        for (var i = 0; i < 3; i++)
        {
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        }
        Dispatcher.UIThread.RunJobs();
    }

    [AvaloniaFact]
    public void Quick_ranges_filter_players_swap_inverted_bounds_and_clear()
    {
        var vm = new MainWindowViewModel();
        var w = new MainWindow { DataContext = vm, Width = 1440, Height = 880 };
        w.Show();
        vm.OpenDemoCommand.Execute(null);
        Pump();

        var browser = Assert.IsType<BrowserViewModel>(vm.CurrentPage);
        Assert.True(browser.IsPeople);
        var total = browser.Rows.Count;
        Assert.True(total > 100);

        // Quick filter bar and chip row are visible on Players.
        Assert.True(w.GetVisualDescendants().OfType<WrapPanel>().Single(p => p.Name == "QuickFilterBar").IsVisible);
        Assert.True(w.GetVisualDescendants().OfType<WrapPanel>().Single(p => p.Name == "QuickSearchRow").IsVisible);

        browser.CaMin = 150;
        browser.AgeMax = 25;
        Assert.True(browser.HasQuickFilters);
        browser.SearchCommand.Execute(null);
        Pump();
        Assert.NotEmpty(browser.Rows);
        Assert.True(browser.Rows.Count < total);
        Assert.All(browser.Rows, r =>
        {
            Assert.True(int.Parse(r["CurrentAbility"]) >= 150);
            Assert.True(int.Parse(r["Age"]) <= 25);
        });

        // Inverted min/max swaps cleanly instead of throwing or returning empty.
        browser.AgeMin = 24;
        browser.AgeMax = 18;
        browser.SearchCommand.Execute(null);
        Pump();
        Assert.All(browser.Rows, r =>
        {
            var age = int.Parse(r["Age"]);
            Assert.InRange(age, 18, 24);
        });

        // Reset clears all quick boxes.
        browser.ResetQuickFiltersCommand.Execute(null);
        Pump();
        Assert.False(browser.HasQuickFilters);
        Assert.Null(browser.CaMin);
        Assert.Null(browser.AgeMin);
        Assert.Null(browser.AgeMax);
        Assert.Equal(total, browser.Rows.Count);

        // ClearFilters also clears quick boxes.
        browser.PaMin = 160;
        browser.SearchCommand.Execute(null);
        browser.ClearFiltersCommand.Execute(null);
        Pump();
        Assert.False(browser.HasQuickFilters);
        Assert.Null(browser.PaMin);
        Assert.Equal(total, browser.Rows.Count);

        // Non-people tabs hide quick bar and chips.
        vm.SelectedNav = vm.Nav.Single(n => n.Title == "Clubs");
        Pump();
        var clubs = Assert.IsType<BrowserViewModel>(vm.CurrentPage);
        Assert.False(clubs.IsPeople);
        Assert.Empty(clubs.QuickSearchChips);
        Assert.False(w.GetVisualDescendants().OfType<WrapPanel>().Single(p => p.Name == "QuickFilterBar").IsVisible);

        w.Close();
    }

    [AvaloniaFact]
    public void Quick_search_chips_fill_boxes_toggle_off_and_wonderkid_is_player_only()
    {
        using var session = new EditorSession(new DemoDatabase());
        var emptyDir = Path.Combine(Path.GetTempPath(), $"fm-presets-test-{Guid.NewGuid():N}");
        var presets = new PresetLibrary(emptyDir, emptyDir);

        var players = new BrowserViewModel(session, EntityKind.Player, presets, _ => { }, (_, _) => { });
        var staff = new BrowserViewModel(session, EntityKind.Staff, presets, _ => { }, (_, _) => { });

        var wonderkid = players.QuickSearchChips.Single(c => c.Label == "Wonderkid");
        Assert.DoesNotContain(staff.QuickSearchChips, c => c.Label == "Wonderkid");

        // Pre-fill CA to verify applying Wonderkid resets unspecified boxes.
        players.CaMin = 120;
        players.ApplyQuickChipCommand.Execute(wonderkid);
        Assert.Null(players.CaMin);
        Assert.Equal(21m, players.AgeMax);
        Assert.Equal(150m, players.PaMin);
        Assert.True(wonderkid.IsActive);
        Assert.All(players.Rows, r =>
        {
            Assert.True(int.Parse(r["Age"]) <= 21);
            Assert.True(int.Parse(r["PotentialAbility"]) >= 150);
        });

        // Manually editing a box deactivates the chip.
        players.PaMin = 151;
        Assert.False(wonderkid.IsActive);
        players.PaMin = 150;
        Assert.True(wonderkid.IsActive);

        // Clicking an active chip toggles it off.
        players.ApplyQuickChipCommand.Execute(wonderkid);
        Assert.False(wonderkid.IsActive);
        Assert.False(players.HasQuickFilters);

        players.Detach();
        staff.Detach();
    }

    [Fact]
    public void SearchEngine_fast_path_respects_staged_edits_and_matches_naive_filter()
    {
        using var session = new EditorSession(new DemoDatabase());
        var all = session.GetAll(EntityKind.Player);
        Assert.True(all.Count >= 256);

        // Stage a CA boost and DOB change on a player so the batch fast path must overlay Changes.
        var target = all.First(p => (int?)session.TryRead(p, "CurrentAbility") < 120);
        session.Set(target, "CurrentAbility", 199);
        session.Set(target, "DateOfBirth", session.GameDate.AddYears(-17));

        var filters = new List<Filter>
        {
            new("Age", FilterOp.AtMost, 19),
            new("CurrentAbility", FilterOp.AtLeast, 180),
        };
        var fast = SearchEngine.Run(session, new SearchQuery { Kind = EntityKind.Player, Filters = filters });
        Assert.Contains(target, fast);

        var expected = all.Where(e =>
            SearchEngine.Matches(PropertyCatalog.Get(EntityKind.Player, "Age"), session.TryRead(e, "Age"), filters[0]) &&
            SearchEngine.Matches(PropertyCatalog.Get(EntityKind.Player, "CurrentAbility"), session.TryRead(e, "CurrentAbility"), filters[1]))
            .ToHashSet();

        Assert.Equal(expected, fast.ToHashSet());
    }

    [AvaloniaFact]
    public void Men_only_toggle_filters_players_combines_with_chips_and_resets()
    {
        using var session = new EditorSession(new DemoDatabase());
        var emptyDir = Path.Combine(Path.GetTempPath(), $"fm-presets-test-{Guid.NewGuid():N}");
        var presets = new PresetLibrary(emptyDir, emptyDir);

        var all = session.GetAll(EntityKind.Player);
        // Mark two high-PA young players as female so Men only must exclude them.
        var markedFemale = all.Take(2).ToList();
        foreach (var p in markedFemale)
        {
            session.Set(p, "IsFemale", true);
            session.Set(p, "PotentialAbility", 190);
            session.Set(p, "DateOfBirth", session.GameDate.AddYears(-19));
        }

        var players = new BrowserViewModel(session, EntityKind.Player, presets, _ => { }, (_, _) => { });
        var staff = new BrowserViewModel(session, EntityKind.Staff, presets, _ => { }, (_, _) => { });

        Assert.True(players.CanFilterMenOnly);
        Assert.False(staff.CanFilterMenOnly);
        Assert.Equal(all.Count, players.Rows.Count);

        players.MenOnly = true;
        Assert.True(players.HasQuickFilters);
        Assert.Equal(all.Count - 2, players.Rows.Count);
        Assert.All(markedFemale, f => Assert.DoesNotContain(players.Rows, r => r.Entity == f));

        // Combines with range chips without resetting MenOnly.
        var wonderkid = players.QuickSearchChips.Single(c => c.Label == "Wonderkid");
        players.ApplyQuickChipCommand.Execute(wonderkid);
        Assert.True(players.MenOnly);
        Assert.All(markedFemale, f => Assert.DoesNotContain(players.Rows, r => r.Entity == f));
        Assert.All(players.Rows, r =>
        {
            Assert.True(int.Parse(r["Age"]) <= 21);
            Assert.True(int.Parse(r["PotentialAbility"]) >= 150);
        });

        // Reset clears MenOnly too.
        players.ResetQuickFiltersCommand.Execute(null);
        Assert.False(players.MenOnly);
        Assert.False(players.HasQuickFilters);
        Assert.Equal(all.Count, players.Rows.Count);

        // ClearFilters clears MenOnly too.
        players.MenOnly = true;
        Assert.Equal(all.Count - 2, players.Rows.Count);
        players.ClearFiltersCommand.Execute(null);
        Assert.False(players.MenOnly);
        Assert.Equal(all.Count, players.Rows.Count);

        players.Detach();
        staff.Detach();
    }
}
