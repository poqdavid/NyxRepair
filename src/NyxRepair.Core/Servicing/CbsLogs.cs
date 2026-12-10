namespace NyxRepair.Core.Servicing;

/// <summary>Finds and reads CBS.log and the CbsPersist logs it rolls over into.</summary>
public sealed class CbsLogs(RepairPaths paths, ProcessRunner processes)
{
    private readonly SemaphoreSlim _expandGate = new(1, 1);

    /// <summary>
    /// CBS.log first, then the newest CbsPersist logs, newest first. CBS compresses rolled
    /// over logs into .cab files soon after, and a failed install often rolls CBS.log over
    /// before anyone looks, so the .cab ones are expanded (once) into the work folder.
    /// </summary>
    public async Task<IReadOnlyList<string>> ResolveAsync(int persisted, CancellationToken cancellationToken)
    {
        var dir = paths.CbsLogDirectory;
        var list = new List<string>();
        var current = Path.Combine(dir, "CBS.log");
        if (File.Exists(current))
        {
            list.Add(current);
        }

        if (!Directory.Exists(dir) || persisted <= 0)
        {
            return list;
        }

        var rolled = new DirectoryInfo(dir)
            .EnumerateFiles("CbsPersist_*.*")
            .Where(f => f.Extension.Equals(".log", StringComparison.OrdinalIgnoreCase) || f.Extension.Equals(".cab", StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(f => f.LastWriteTimeUtc)
            .Take(persisted)
            .ToList();

        foreach (var file in rolled)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (file.Extension.Equals(".log", StringComparison.OrdinalIgnoreCase))
            {
                list.Add(file.FullName);
                continue;
            }

            var expanded = await ExpandAsync(file, cancellationToken).ConfigureAwait(false);
            if (expanded is not null)
            {
                list.Add(expanded);
            }
        }

        return list;
    }

    private async Task<string?> ExpandAsync(FileInfo cab, CancellationToken cancellationToken)
    {
        var target = Path.Combine(paths.Work, "cbs-logs", Path.GetFileNameWithoutExtension(cab.Name));
        await _expandGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var existing = Directory.Exists(target) ? Directory.GetFiles(target, "*.log").FirstOrDefault() : null;
            if (existing is not null && new FileInfo(existing).Length > 0)
            {
                return existing;
            }

            Directory.CreateDirectory(target);
            var result = await processes.RunAsync(paths.SystemTool("expand.exe"), ["-F:*", cab.FullName, target], null, cancellationToken).ConfigureAwait(false);
            return result.Succeeded ? Directory.GetFiles(target, "*.log").FirstOrDefault() : null;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            // A log that can't be expanded is skipped; the others still say plenty.
            return null;
        }
        finally
        {
            _expandGate.Release();
        }
    }

    /// <summary>
    /// Streams a log line by line. TrustedInstaller keeps CBS.log open for writing, so a plain
    /// read-share open fails on it; this shares everything.
    /// </summary>
    public static IEnumerable<string> ReadLines(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16);
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        while (reader.ReadLine() is { } line)
        {
            yield return line;
        }
    }

    /// <summary>The "2026-12-01 02:29:23" time at the start of a CBS line, if it has one.</summary>
    public static DateTime? LineTime(string line)
    {
        if (line.Length >= 19 && DateTime.TryParseExact(line.AsSpan(0, 19), "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var time))
        {
            return time;
        }

        return null;
    }
}
