namespace GrayMoon.App.Services.Jobs;

/// <summary>The failures a running job told in words for the person. Several repositories report at once.</summary>
internal sealed class ReportedFailure
{
    private readonly Lock _lock = new();
    private string? _text;

    public string? Text
    {
        get
        {
            lock (_lock)
                return _text;
        }
    }

    public void Add(string text)
    {
        lock (_lock)
            _text = _text is null ? text : $"{_text} {text}";
    }
}
