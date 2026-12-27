using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;

namespace GrayMoon.App.Components.Pages;

/// <summary>
/// The "Branch Activity" section of Settings: how the map sounds. The choice belongs to the browser, and the scripts of the map keep it and know the
/// themes (<c>activity-host.js</c>); nothing of it is stored here.
/// </summary>
public sealed partial class Settings
{
    /// <summary>What <c>grayMoonActivity.host.soundThemes</c> answers. Without <paramref name="CanRead"/> nobody knows the choice, and the map uses <paramref name="Chosen"/>.</summary>
    private sealed record SoundThemes(IReadOnlyList<string> Names, string Chosen, bool CanRead);

    /// <summary>Null until the browser has answered.</summary>
    private SoundThemes? soundThemes;
    private string? soundThemeError;
    private int soundThemeAttempt;

    private async Task LoadSoundThemesAsync()
    {
        try
        {
            soundThemes = await JSRuntime.InvokeAsync<SoundThemes?>("grayMoonActivity.host.soundThemes");
            if (soundThemes is { CanRead: false })
                soundThemeError = $"This browser does not let GrayMoon read the sound theme, so the map uses {soundThemes.Chosen}.";
        }
        catch (Exception ex) when (ex is not (OperationCanceledException or JSDisconnectedException))
        {
            Logger.LogWarning(ex, "Reading the sound theme failed.");
            soundThemeError = "Could not read the sound theme. Reload the page to try again.";
        }
    }

    private async Task OnSoundThemeChanged(ChangeEventArgs e)
    {
        soundThemeError = null;
        try
        {
            if (e.Value is string name && soundThemes is not null && await JSRuntime.InvokeAsync<bool>("grayMoonActivity.host.keepSoundTheme", name))
            {
                soundThemes = soundThemes with { Chosen = name };
                return;
            }

            soundThemeError = "This browser did not store the sound theme. Allow it to store data for GrayMoon and try again.";
        }
        catch (Exception ex) when (ex is not (OperationCanceledException or JSDisconnectedException))
        {
            Logger.LogWarning(ex, "Saving the sound theme failed.");
            soundThemeError = "Could not save the sound theme. Reload the page to try again.";
        }

        soundThemeAttempt++;
    }
}
