using System.Collections.Specialized;
using Avalonia.Controls;

namespace NyxRepair.App.Views;

public partial class LogView : UserControl
{
    private LogViewModel? _model;

    public LogView()
    {
        InitializeComponent();
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_model is not null)
        {
            _model.Entries.CollectionChanged -= OnEntriesChanged;
        }

        _model = DataContext as LogViewModel;
        if (_model is not null)
        {
            _model.Entries.CollectionChanged += OnEntriesChanged;
        }
    }

    // Keeps the newest line in view, which is what anyone watching a fix run wants to see.
    private void OnEntriesChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action == NotifyCollectionChangedAction.Add && _model is { Entries.Count: > 0 } model)
        {
            LogList.ScrollIntoView(model.Entries[^1]);
        }
    }
}
