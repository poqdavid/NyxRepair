namespace NyxRepair.App.Services;

public interface IDialogService
{
    /// <summary>Asks a question. The buttons say OK and Cancel unless told otherwise; an empty cancel text hides that button.</summary>
    Task<bool> ConfirmAsync(string title, string message, string? details = null, string? confirmText = null, string? cancelText = null);

    Task ShowAsync(string title, string message, string? details = null);
}

/// <summary>
/// An in-window dialog the main window draws over its content. It is its own singleton so
/// the pages can depend on it without depending on the main window.
/// </summary>
public sealed partial class DialogViewModel : ObservableObject, IDialogService
{
    private TaskCompletionSource<bool>? _pending;

    [ObservableProperty]
    private bool _isOpen;

    [ObservableProperty]
    private string _title = "";

    [ObservableProperty]
    private string _message = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasDetails))]
    private string? _details;

    [ObservableProperty]
    private string _confirmText = "";

    [ObservableProperty]
    private string _cancelText = "";

    [ObservableProperty]
    private bool _showCancel;

    public bool HasDetails => !string.IsNullOrWhiteSpace(Details);

    public Task<bool> ConfirmAsync(string title, string message, string? details = null, string? confirmText = null, string? cancelText = null)
    {
        // Looked up per question rather than as parameter defaults, so the buttons follow the
        // language chosen while the app is open.
        confirmText ??= Strings.Common.Ok;
        cancelText ??= Strings.Common.Cancel;

        // A new question answers an open one with "no" rather than leaving it waiting forever.
        _pending?.TrySetResult(false);
        _pending = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Title = title;
        Message = message;
        Details = details;
        ConfirmText = confirmText;
        CancelText = cancelText;
        ShowCancel = cancelText.Length > 0;
        IsOpen = true;
        return _pending.Task;
    }

    public Task ShowAsync(string title, string message, string? details = null) =>
        ConfirmAsync(title, message, details, Strings.Common.Close, "");

    [RelayCommand]
    private void Confirm() => Close(true);

    [RelayCommand]
    private void Dismiss() => Close(false);

    private void Close(bool result)
    {
        IsOpen = false;
        var pending = _pending;
        _pending = null;
        pending?.TrySetResult(result);
    }
}
