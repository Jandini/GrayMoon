using System.Text.Json.Serialization;

namespace GrayMoon.App.Components.BranchActivity;

/// <summary>The states of <c>activity-playback.js</c>, which describes them.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<BranchActivityPlaybackState>))]
public enum BranchActivityPlaybackState
{
    Idle,
    Playing,
    Paused,
    Live,
}

/// <summary>
/// What <c>activity.playback.status()</c> returns in the browser: what the controls show except the position and the number of new commits, which the
/// browser writes itself. It changes with a command, with new data and at both ends of the playback, not with every step, and at most once with a drag.
/// </summary>
public sealed record BranchActivityTimelineStatus
{
    public BranchActivityPlaybackState State { get; init; }

    /// <summary>The newest commits are shown or on their way, and nothing stopped that. A branch without commits is there too.</summary>
    public bool IsNow { get; init; } = true;

    /// <summary>New commits are followed.</summary>
    public bool Live { get; init; } = true;

    /// <summary>Goes on by itself, playing or live: Space pauses it.</summary>
    public bool IsPlaying { get; init; }

    public int StepCount { get; init; }
    public bool AtStart { get; init; } = true;
    public bool AtEnd { get; init; } = true;
    public double Speed { get; init; } = 1;
}
