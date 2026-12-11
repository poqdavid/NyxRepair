using System.Diagnostics;
using Avalonia.Controls;
using Avalonia.Platform.Storage;

namespace NyxRepair.App.Services;

/// <summary>File and folder pickers, kept out of the view models so they stay free of windows.</summary>
public sealed class StorageService
{
    private TopLevel? _topLevel;

    public void Attach(TopLevel topLevel) => _topLevel = topLevel;

    public async Task<string?> PickFolderAsync(string title)
    {
        if (_topLevel is null)
        {
            return null;
        }

        var folders = await _topLevel.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = title, AllowMultiple = false });
        return folders.Count > 0 ? folders[0].TryGetLocalPath() : null;
    }

    public async Task<IReadOnlyList<string>> PickFilesAsync(string title, string typeName, IReadOnlyList<string> patterns)
    {
        if (_topLevel is null)
        {
            return Array.Empty<string>();
        }

        var files = await _topLevel.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = title,
            AllowMultiple = true,
            FileTypeFilter = [new FilePickerFileType(typeName) { Patterns = patterns }],
        });
        return files.Select(f => f.TryGetLocalPath()).OfType<string>().ToList();
    }

    public async Task<string?> SaveFileAsync(string title, string suggestedName)
    {
        if (_topLevel is null)
        {
            return null;
        }

        var file = await _topLevel.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = title,
            SuggestedFileName = suggestedName,
            DefaultExtension = "txt",
            FileTypeChoices = [new FilePickerFileType(Strings.Common.TextFiles) { Patterns = ["*.txt"] }],
        });
        return file?.TryGetLocalPath();
    }

    public static void OpenFolder(string path)
    {
        try
        {
            Directory.CreateDirectory(path);
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{path}\"") { UseShellExecute = true });
        }
        catch (Exception)
        {
            // Opening Explorer is a convenience; failing to is not worth an error.
        }
    }
}
