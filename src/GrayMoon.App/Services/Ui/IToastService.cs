namespace GrayMoon.App.Services.Ui;

/// <summary>One toast in the bottom-right corner. It closes by itself after <see cref="DurationMs"/>.</summary>
public sealed record ToastItem(long Id, string Message, MessageSeverity Severity, int DurationMs);

/// <summary>Service for showing brief toast notifications in the bottom-right message corner.</summary>
public interface IToastService
{
    /// <summary>Show a toast message. Subscribers are notified so the UI can update.</summary>
    void Show(string message);

    /// <summary>Show an error toast message with distinct error styling.</summary>
    void ShowError(string message);

    /// <summary>Show a warning toast: the work finished, but something needs attention. Amber styling, shown as long as an error.</summary>
    void ShowWarning(string message);

    /// <summary>Fired when a toast is shown or closed so the UI can re-render.</summary>
    event Action? OnShow;

    /// <summary>The toasts still showing, oldest first.</summary>
    IReadOnlyList<ToastItem> Toasts { get; }

    /// <summary>Current (newest) message, or null if no toast is visible.</summary>
    string? Message { get; }

    /// <summary>Whether a toast is currently visible.</summary>
    bool IsVisible { get; }

    /// <summary>Whether the newest toast represents an error.</summary>
    bool IsError { get; }

    /// <summary>Whether the newest toast is a warning.</summary>
    bool IsWarning { get; }

    /// <summary>
    /// Id of the toast last passed to <see cref="Show"/>, <see cref="ShowWarning"/> or <see cref="ShowError"/>.
    /// Each show gets a new id, including when the text is unchanged.
    /// <see cref="Hide"/> leaves the id in place. Zero before the first show.
    /// </summary>
    long ShownId { get; }

    /// <summary>Close one toast (its time ran out, or the user closed it).</summary>
    void Dismiss(long id);

    /// <summary>Hide every toast.</summary>
    void Hide();
}
