using GrayMoon.App.Components.Features;
using GrayMoon.Application.Features;

namespace GrayMoon.App.Tests.Features;

/// <summary>C3: Feature selector label and selectable mapping.</summary>
public sealed class FeatureSelectorPresentationTests
{
    [Theory]
    [InlineData("Creating", false, false, "Setting up...")]
    [InlineData("CreatingScoped", false, true, "Setting up...")]
    [InlineData("CreatingScoped", false, false, "Not created")]
    [InlineData("Removing", false, false, "Removing...")]
    [InlineData("NeedsRepair", false, false, "Needs attention")]
    [InlineData("NeedsRepair", true, false, "Removal incomplete")]
    [InlineData("Ready", false, false, null)]
    [InlineData(null, false, false, null)]
    public void FriendlyLabel_maps_lifecycle(string? state, bool removeIncomplete, bool isStructurallyBusy, string? expected)
    {
        Assert.Equal(expected, FeatureSelectorPresentation.FriendlyLabel(state, removeIncomplete, isStructurallyBusy));
    }

    [Fact]
    public void CanSelect_allows_Ready_and_NeedsRepair_only()
    {
        Assert.True(FeatureSelectorPresentation.CanSelect(Info("Ready")));
        Assert.True(FeatureSelectorPresentation.CanSelect(Info("NeedsRepair")));
        Assert.False(FeatureSelectorPresentation.CanSelect(Info("Creating")));
        Assert.False(FeatureSelectorPresentation.CanSelect(Info("CreatingScoped")));
        Assert.False(FeatureSelectorPresentation.CanSelect(Info("Removing")));
        Assert.True(FeatureSelectorPresentation.CanSelect(new WorkspaceFeatureContextInfo
        {
            ContextId = new WorkspaceFeatureContextId(1),
            WorkspaceId = 1,
            IsSpecialWorkspace = true,
            LifecycleState = null,
        }));
    }

    [Fact]
    public void ShowRemoveAction_hides_for_Removing_only()
    {
        Assert.True(FeatureSelectorPresentation.ShowRemoveAction(Info("Ready")));
        Assert.True(FeatureSelectorPresentation.ShowRemoveAction(Info("NeedsRepair")));
        // "Creating" is not selectable (CanSelect is false), but Remove must still work from the
        // selector so a Feature stuck at "Creating" forever (aborted/crashed create) is not a dead end.
        Assert.True(FeatureSelectorPresentation.ShowRemoveAction(Info("Creating")));
        Assert.True(FeatureSelectorPresentation.ShowRemoveAction(Info("CreatingScoped")));
        Assert.False(FeatureSelectorPresentation.ShowRemoveAction(Info("Removing")));
    }

    [Theory]
    [InlineData(true, 2)]
    [InlineData(false, 1)]
    public void Trailing_dividers_separate_edit_from_open_in(bool openInShown, int dividerCount)
    {
        var dividers = FeatureSelectorPresentation.TrailingDividers(openInShown);
        Assert.Equal(openInShown, dividers.BeforeOpenIn);
        Assert.True(dividers.BeforeEdit);
        Assert.Equal(dividerCount, dividers.Count);
    }

    [Fact]
    public void IsReadOnlyContext_true_only_for_NeedsRepair_Features()
    {
        Assert.True(FeatureSelectorPresentation.IsReadOnlyContext(Info("NeedsRepair")));
        Assert.False(FeatureSelectorPresentation.IsReadOnlyContext(Info("Ready")));
        Assert.False(FeatureSelectorPresentation.IsReadOnlyContext(new WorkspaceFeatureContextInfo
        {
            ContextId = new WorkspaceFeatureContextId(1),
            WorkspaceId = 1,
            IsSpecialWorkspace = true,
            LifecycleState = "NeedsRepair",
        }));
    }

    private static WorkspaceFeatureContextInfo Info(string state) => new()
    {
        ContextId = new WorkspaceFeatureContextId(9),
        WorkspaceId = 1,
        IsSpecialWorkspace = false,
        FeatureName = "f",
        LifecycleState = state,
    };
}
