using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;

namespace GrayMoon.App.Components.Shared;

/// <summary>A part of a page that is also rendered on its own. What changes often and is shown only here then costs one render of the part, and not of the page.</summary>
public sealed class RenderPart : ComponentBase
{
    /// <summary>It reads the state of the page each time it is rendered, so it takes nothing from the render around it that can change.</summary>
    [Parameter] public RenderFragment? ChildContent { get; set; }

    public void Renew() => StateHasChanged();

    protected override void BuildRenderTree(RenderTreeBuilder builder) => builder.AddContent(0, ChildContent);
}
