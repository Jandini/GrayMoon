using System.Text.RegularExpressions;
using GrayMoon.App.Tests.Conventions;

namespace GrayMoon.App.Tests.Activity;

/// <summary>The stars are the sign of AI in GrayMoon. A person who sees them on the map would expect AI there.</summary>
public sealed class BranchActivityIconConventionTests
{
    private const string Stars = "\\bbi-stars\\b";

    private static Dictionary<string, string> SourcesOf(string folder) =>
        ConventionSource.Files(Path.Combine(ConventionSource.AppDirectory, "Components", folder), ".razor", ".cs", ".js", ".css").ToDictionary(f => Path.GetFileName(f)!, File.ReadAllText);

    [Fact]
    public void No_component_of_the_map_has_the_icon_of_the_ai_controls()
    {
        var map = SourcesOf("BranchActivity");
        Assert.Contains("BranchActivityView.razor", map.Keys);
        Assert.Empty(map.Where(f => Regex.IsMatch(f.Value, Stars)).Select(f => f.Key));
        var page = SourcesOf("Changes");
        foreach (var name in new[] { "ChangesListPanel.razor", "ChangesNowHead.razor", "ChangesCommitHead.razor", "ChangesDetailsButton.razor", "ChangesViewButtons.razor" })
            Assert.DoesNotMatch(Stars, page[name]);
        Assert.Matches("\\bbi-film\\b", map["BranchActivityView.razor"]);
    }

    [Fact]
    public void The_ai_controls_keep_their_icon()
    {
        var ai = SourcesOf("Ai");
        foreach (var name in new[] { "AiMenuEmptyItem.razor", "AiProviderControl.razor", "AiSuggestionPanel.razor" })
            Assert.Matches(Stars, ai[name]);
    }
}
