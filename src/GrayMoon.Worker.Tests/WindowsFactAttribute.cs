namespace GrayMoon.Worker.Tests;

/// <summary>For what only Windows does: elsewhere the test is reported as skipped.</summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class WindowsFactAttribute : FactAttribute
{
    public const string Reason = "Only Windows does this.";

    public WindowsFactAttribute()
    {
        if (!OperatingSystem.IsWindows())
            Skip = Reason;
    }
}

/// <inheritdoc cref="WindowsFactAttribute"/>
[AttributeUsage(AttributeTargets.Method)]
public sealed class WindowsTheoryAttribute : TheoryAttribute
{
    public WindowsTheoryAttribute()
    {
        if (!OperatingSystem.IsWindows())
            Skip = WindowsFactAttribute.Reason;
    }
}
