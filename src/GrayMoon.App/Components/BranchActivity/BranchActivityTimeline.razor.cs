using System.Globalization;
using Microsoft.AspNetCore.Components;

namespace GrayMoon.App.Components.BranchActivity;

/// <summary>
/// The playback controls of Branch Activity. The state of the playback is in the browser (<c>activity-playback.js</c>); this component shows the last
/// <see cref="Status"/> of it and raises one event for each command. It starts no script and holds nothing to dispose: whoever runs the playback calls
/// <c>mount</c> of <c>BranchActivityTimeline.razor.js</c> with <see cref="Element"/>, and <c>dispose</c> of what it returns. The progress of loading and a
/// load that failed belong to the view around it: the playback begins with complete data.
/// </summary>
public sealed partial class BranchActivityTimeline
{
    /// <summary>The same values as <c>activity.playback.SPEEDS</c>.</summary>
    internal static readonly IReadOnlyList<double> Speeds = [0.5, 1, 2, 4, 8];

    [Parameter, EditorRequired] public BranchActivityTimelineStatus Status { get; set; } = new();

    /// <summary>There is no playback yet. The controls are there and grey, and what is pressed is not kept for later.</summary>
    [Parameter] public bool IsWaiting { get; set; }
    [Parameter] public EventCallback OnPlay { get; set; }
    [Parameter] public EventCallback OnPause { get; set; }
    [Parameter] public EventCallback OnFirst { get; set; }
    [Parameter] public EventCallback OnLast { get; set; }
    [Parameter] public EventCallback OnPrevious { get; set; }
    [Parameter] public EventCallback OnNext { get; set; }
    [Parameter] public EventCallback OnReplay { get; set; }
    [Parameter] public EventCallback OnGoLive { get; set; }

    /// <summary>One of <see cref="Speeds"/>.</summary>
    [Parameter] public EventCallback<double> OnSpeedChanged { get; set; }

    /// <summary>The person chose to hear the replay.</summary>
    [Parameter] public bool IsSoundOn { get; set; }

    /// <summary>Why nothing is heard although it is on, or empty.</summary>
    [Parameter] public string SoundProblem { get; set; } = "";

    /// <summary>One of <see cref="BranchActivitySound.Themes"/>.</summary>
    [Parameter] public string SoundTheme { get; set; } = "";

    [Parameter] public EventCallback OnSound { get; set; }
    [Parameter] public EventCallback<string> OnSoundThemeChanged { get; set; }

    /// <summary>The element the script needs.</summary>
    public ElementReference Element { get; private set; }

    private readonly string _noteId = "branch-activity-timeline-note-" + Guid.NewGuid().ToString("N");

    private bool IsEmpty => Status.StepCount == 0;

    private bool IsLive => Status.State == BranchActivityPlaybackState.Live;

    /// <summary>Everything was played, and the next commit appears by itself.</summary>
    private bool IsUpToDate => IsLive && Status.AtEnd;

    private bool IsMoving => Status.IsPlaying && !IsUpToDate;

    /// <summary>A button that is disabled loses the focus, and one that works in a moment must not.</summary>
    private bool IsDisabled => IsEmpty && !IsWaiting;

    private Task RaiseAsync(EventCallback command) => IsWaiting ? Task.CompletedTask : command.InvokeAsync();

    private async Task ChangeSpeedAsync(ChangeEventArgs e)
    {
        if (double.TryParse(e.Value as string, NumberStyles.Float, CultureInfo.InvariantCulture, out var speed) && Speeds.Contains(speed))
            await OnSpeedChanged.InvokeAsync(speed);
    }

    private static string Invariant(double value) => value.ToString(CultureInfo.InvariantCulture);

    /// <summary>ARIA states need the word; Blazor leaves out an attribute that is false.</summary>
    private static string AriaBool(bool value) => value ? "true" : "false";
}
