namespace GrayMoon.App.Services.Ui;

/// <summary>
/// In-memory overlay appearance (backdrop transparency). Persisted via <see cref="Repositories.AppSettingRepository"/>; load on circuit start and when Settings saves.
/// </summary>
public sealed class LoadingOverlayUiSettingsService
{
    private bool _transparentBackdrop = true;

    /// <summary>When true, the loading overlay dim layer is lighter and more of the app shows through.</summary>
    public bool TransparentBackdrop
    {
        get => _transparentBackdrop;
        set
        {
            if (_transparentBackdrop == value) return;
            _transparentBackdrop = value;
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }

    public event EventHandler? Changed;

    /// <summary>Sets values without raising <see cref="Changed"/> (e.g. circuit startup before any overlay exists).</summary>
    public void LoadSilently(bool transparentBackdrop)
    {
        _transparentBackdrop = transparentBackdrop;
    }
}
