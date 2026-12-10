namespace NyxRepair.App.Services;

/// <summary>
/// Writes crashes to the log and to a file of their own, because by then the logger may be
/// gone, or may never have been set up.
/// </summary>
public static class CrashLog
{
    public static string? Write(string what, Exception? exception)
    {
        try
        {
            // Serilog's static logger, which App points at the shared one. Before that it is
            // silent, and the file below is all there is.
            Serilog.Log.Error(exception, "{What}", what);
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
