namespace NyxRepair.App.Services;

/// <summary>Writes crashes to a file of their own, because by then the normal log may be gone.</summary>
public static class CrashLog
{
    public static RepairLog? Log { get; set; }

    public static string? Write(string what, Exception? exception)
    {
        try
        {
            Log?.Error(what, exception ?? new Exception("(no exception object)"));
        }
        catch (Exception)
        {
            // The file below is the fallback for exactly this.
        }

        foreach (var root in new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        })
        {
            try
            {
                var dir = Path.Combine(root, "NyxRepair", "logs");
                Directory.CreateDirectory(dir);
                var file = Path.Combine(dir, $"crash-{DateTime.Now:yyyyMMdd-HHmmss}.txt");
                File.AppendAllText(file, $"{DateTime.Now:O} {what}{Environment.NewLine}{exception}{Environment.NewLine}");
                return file;
            }
            catch (Exception)
            {
                // Try the next folder.
            }
        }

        return null;
    }
}
