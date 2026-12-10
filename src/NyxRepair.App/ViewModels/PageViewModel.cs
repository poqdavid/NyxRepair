namespace NyxRepair.App.ViewModels;

public abstract class PageViewModel : ObservableObject
{
    public abstract string Title { get; }

    /// <summary>A Segoe Fluent Icons / MDL2 Assets glyph for the sidebar.</summary>
    public abstract string Glyph { get; }

    /// <summary>Called each time the page is selected, on the UI thread.</summary>
    public virtual void OnShown()
    {
    }
}
