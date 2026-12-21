using FMOpenEditor.App.ViewModels;
using FMOpenEditor.Core.Data;
using FMOpenEditor.Core.Editing;
using FMOpenEditor.Core.Model;
using FMOpenEditor.Core.Search;

namespace FMOpenEditor.UiTests;

public class FilterRowTests
{
    [Fact]
    public void Position_row_finds_players_rated_2_or_more()
    {
        using var s = new EditorSession(new DemoDatabase());
        var props = PropertyCatalog.For(EntityKind.Player);
        var row = new FilterRowViewModel(s, props) { SelectedProperty = props.First(p => p.Key == "Pos.ST") };

        Assert.False(row.HasOp);
        Assert.False(row.NeedsValue);
        Assert.Equal(new Filter("Pos.ST", FilterOp.AtLeast, 2), row.ToFilter());

        // Or a number test on the rating, like any other number.
        row.PositionOp = OpOption.ForPosition.Single(o => o.Label == "between");
        Assert.True(row.NeedsValue);
        Assert.True(row.NeedsSecondValue);
        row.Value = "10";
        row.Value2 = "15";
        Assert.Equal("Pos.ST between 10 and 15", row.ToFilter()!.Description);
        row.PositionOp = OpOption.ForPosition.Single(o => o.Label == "is");
        Assert.False(row.NeedsSecondValue);
        Assert.Equal("Pos.ST Equals 10", row.ToFilter()!.Description);

        row.SelectedProperty = props.First(p => p.Key == "Age");
        Assert.True(row.HasOp);
        Assert.True(row.NeedsValue);
    }

    [Fact]
    public void Field_picker_matches_label_and_category_and_keeps_selection_on_null()
    {
        using var s = new EditorSession(new DemoDatabase());
        var row = new FilterRowViewModel(s, PropertyCatalog.For(EntityKind.Player));
        Assert.Equal("Age", row.SelectedProperty!.Key);

        var pot = row.Properties.First(p => p.Key == "PotentialAbility");
        var finishing = row.Properties.First(p => p.Key == "Attr.Finishing");

        Assert.True(FilterRowViewModel.MatchesProperty(null, pot));
        Assert.True(FilterRowViewModel.MatchesProperty("  ", pot));
        Assert.True(FilterRowViewModel.MatchesProperty("pot", pot));
        Assert.True(FilterRowViewModel.MatchesProperty("technical", finishing));
        Assert.False(FilterRowViewModel.MatchesProperty("goalkeeping", finishing));
        Assert.False(FilterRowViewModel.MatchesProperty("age", "not-a-property"));

        row.SelectedProperty = pot;
        Assert.Equal(pot, row.SelectedProperty);
        // Free-typed text that doesn't resolve to a PropertyDef passes null; keep the previous selection.
        row.SelectedProperty = null;
        Assert.Equal(pot, row.SelectedProperty);
    }

    [Fact]
    public void Yes_no_rows_pick_yes_or_no()
    {
        using var s = new EditorSession(new DemoDatabase());
        var props = PropertyCatalog.For(EntityKind.Player);
        var row = new FilterRowViewModel(s, props) { SelectedProperty = props.First(p => p.Key == "IsInjured") };

        Assert.False(row.HasOp);
        Assert.False(row.NeedsValue);
        Assert.Equal(["Yes", "No"], row.ValueChoices);
        Assert.Equal(new Filter("IsInjured", FilterOp.Equals, true), row.ToFilter());
        row.SelectedValueChoice = "No";
        Assert.Equal(new Filter("IsInjured", FilterOp.Equals, false), row.ToFilter());
    }

    [Fact]
    public void List_rows_pick_from_the_games_list()
    {
        using var s = new EditorSession(new DemoDatabase());
        var props = PropertyCatalog.For(EntityKind.Player);
        var status = props.First(p => p.Key == "Contract.SquadStatus");
        var row = new FilterRowViewModel(s, props) { SelectedProperty = status };

        Assert.True(row.IsChoice);
        Assert.False(row.NeedsValue);
        Assert.Equal(status.Choices, row.ValueChoices);
        row.SelectedValueChoice = "Star Player";
        row.ChoiceOp = OpOption.ForChoice[1];
        var f = row.ToFilter()!;
        Assert.Equal(FilterOp.NotEquals, f.Op);
        Assert.Equal(status.Choices!.ToList().IndexOf("Star Player"), f.Value);

        // The search engine agrees: "is not Star Player" never returns a Star Player.
        var hits = SearchEngine.Run(s, new SearchQuery { Kind = EntityKind.Player, Filters = [f] });
        Assert.All(hits, e => Assert.NotEqual(f.Value, s.TryRead(e, "Contract.SquadStatus")));
    }
}
