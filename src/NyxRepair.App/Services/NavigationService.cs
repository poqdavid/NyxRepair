namespace NyxRepair.App.Services;

/// <summary>Lets a page switch to another without knowing about the main window.</summary>
public sealed class NavigationService
{
    public event Action<Type>? Requested;

    public void GoTo<T>()
        where T : PageViewModel => Requested?.Invoke(typeof(T));
}
