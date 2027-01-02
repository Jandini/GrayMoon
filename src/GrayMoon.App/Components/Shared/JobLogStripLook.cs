namespace GrayMoon.App.Components.Shared;

/// <summary>What <see cref="JobLogStrip"/> lies over.</summary>
public enum JobLogStripLook
{
    /// <summary>See-through. The map below it stays usable.</summary>
    Map,

    /// <summary>At the same place and as high, but nothing of the file below it is seen through it.</summary>
    Viewer,
}
