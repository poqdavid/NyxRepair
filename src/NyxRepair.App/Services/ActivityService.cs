namespace NyxRepair.App.Services;

/// <summary>
/// The one long-running operation the app allows at a time, its status text and its
/// cancellation. Pages ask for an operation before they start work; while one runs the
/// others are refused, so a scan can't read the store while a fix writes it.
/// </summary>
public sealed partial class ActivityService : ObservableObject
{
    private CancellationTokenSource? _cancellation;

    [ObservableProperty]
    private bool _isBusy;

    [ObservableProperty]
    private bool _canCancel;

    [ObservableProperty]
    private string _statusText = Strings.Common.Ready;

    // Whether the status is the idle text, which a change of language redoes. The last
    // operation's own message is left as it was written.
    private bool _showsReady = true;

    public void OnLanguageChanged()
    {
        if (_showsReady)
        {
            StatusText = Strings.Common.Ready;
        }
    }

    /// <summary>Starts an operation, or returns null when one is running. Call on the UI thread.</summary>
    public Operation? TryBegin(string text, bool cancellable = true)
    {
        if (IsBusy)
        {
            return null;
        }

        _cancellation = new CancellationTokenSource();
        IsBusy = true;
        CanCancel = cancellable;
        StatusText = text;
        _showsReady = false;
        return new Operation(this, _cancellation.Token);
    }

    [RelayCommand]
    private void Cancel()
    {
        if (_cancellation is null || _cancellation.IsCancellationRequested)
        {
            return;
        }

        _cancellation.Cancel();
        CanCancel = false;
        StatusText = Strings.Common.Cancelling;
    }

    private void End(string? text)
    {
        IsBusy = false;
        CanCancel = false;
        _cancellation?.Dispose();
        _cancellation = null;
        StatusText = text ?? Strings.Common.Ready;
        _showsReady = text is null;
    }

    public sealed class Operation : IDisposable
    {
        private readonly ActivityService _owner;
        private bool _ended;

        internal Operation(ActivityService owner, CancellationToken token)
        {
            _owner = owner;
            Token = token;

            // Created on the UI thread, so reports from worker threads come back to it.
            Progress = new Progress<string>(text =>
            {
                if (!_ended)
                {
                    _owner.StatusText = text;
                }
            });
        }

        public CancellationToken Token { get; }

        public IProgress<string> Progress { get; }

        /// <summary>What the status bar says once this operation is over.</summary>
        public string? EndText { get; set; }

        public void Report(string text) => Progress.Report(text);

        public void Dispose()
        {
            if (_ended)
            {
                return;
            }

            _ended = true;
            _owner.End(EndText);
        }
    }
}
