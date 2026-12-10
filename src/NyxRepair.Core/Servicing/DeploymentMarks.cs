namespace NyxRepair.Core.Servicing;

/// <summary>The identity in a deployment record's appid value.</summary>
public sealed record DeploymentIdentity(string Name, string Version, string Arch, string Culture)
{
    public string Key => $"{Name}|{Version}|{Arch}|{Culture}".ToLowerInvariant();

    public static string KeyOf(string name, string version, string arch, string culture) =>
        $"{name}|{version}|{arch}|{culture}".ToLowerInvariant();
}

/// <summary>
/// One mark on a deployment record. CSI keeps, per package update that holds a deployment,
/// a p! value (pinned) and an s! value (staged). Both carry the same name after the prefix
/// and the same data: the reference name's length as 8 bytes, then the name.
/// </summary>
public sealed record DeploymentMark(string ValueName, string Kind, string Suffix, string Reference, byte[] Data);

public sealed class DeploymentRecord
{
    public required string Key { get; init; }

    public DeploymentIdentity? Identity { get; init; }

    public string? CatalogThumbprint { get; init; }

    /// <summary>Marks by kind ("p!", "s!", "i!"), then by suffix.</summary>
    public Dictionary<string, Dictionary<string, DeploymentMark>> Marks { get; } = new(StringComparer.Ordinal);

    public IEnumerable<DeploymentMark> AllMarks => Marks.Values.SelectMany(m => m.Values);

    public DeploymentMark? Find(string kind, string reference) =>
        Marks.TryGetValue(kind, out var byKind) ? byKind.Values.FirstOrDefault(m => m.Reference == reference) : null;

    public DeploymentMark? FindBySuffix(string kind, string suffix) =>
        Marks.TryGetValue(kind, out var byKind) && byKind.TryGetValue(suffix, out var mark) ? mark : null;
}

public static class DeploymentMarks
{
    public static string? DecodeReference(byte[] data)
    {
        if (data.Length < 8)
        {
            return null;
        }

        var length = BitConverter.ToInt64(data, 0);
        if (length != data.Length - 8)
        {
            return null;
        }

        return Encoding.ASCII.GetString(data, 8, data.Length - 8);
    }

    /// <summary>Parses "Name, Culture=sv-SE, Version=10.0.26100.6, PublicKeyToken=..., ProcessorArchitecture=amd64, versionScope=NonSxS".</summary>
    public static DeploymentIdentity? ParseAppId(byte[] appid)
    {
        var text = Encoding.ASCII.GetString(appid).TrimEnd('\0');
        var parts = text.Split(',', StringSplitOptions.TrimEntries);
        if (parts.Length == 0 || parts[0].Length == 0)
        {
            return null;
        }

        var fields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var part in parts.Skip(1))
        {
            var split = part.Split('=', 2);
            if (split.Length == 2)
            {
                fields[split[0].Trim()] = split[1].Trim();
            }
        }

        return new DeploymentIdentity(
            parts[0],
            fields.GetValueOrDefault("Version", ""),
            fields.GetValueOrDefault("ProcessorArchitecture", ""),
            fields.GetValueOrDefault("Culture", "neutral"));
    }

    public static DeploymentRecord? Read(RegistryKey deployments, string keyName)
    {
        using var key = deployments.OpenSubKey(keyName);
        if (key is null)
        {
            return null;
        }

        DeploymentIdentity? identity = null;
        if (key.GetValue("appid") is byte[] appid)
        {
            identity = ParseAppId(appid);
        }

        var record = new DeploymentRecord
        {
            Key = keyName,
            Identity = identity,
            CatalogThumbprint = key.GetValue("CatalogThumbprint") as string,
        };

        foreach (var name in key.GetValueNames())
        {
            if (name.Length < 3 || name[1] != '!')
            {
                continue;
            }

            if (key.GetValue(name) is not byte[] data)
            {
                continue;
            }

            var reference = DecodeReference(data);
            if (reference is null)
            {
                continue;
            }

            var kind = name[..2];
            if (!record.Marks.TryGetValue(kind, out var byKind))
            {
                byKind = new Dictionary<string, DeploymentMark>(StringComparer.Ordinal);
                record.Marks[kind] = byKind;
            }

            byKind[name[2..]] = new DeploymentMark(name, kind, name[2..], reference, data);
        }

        return record;
    }

    /// <summary>
    /// Maps every deployment's identity to its record key. Keys are a shortened name plus a
    /// hash, so the appid identity is the only reliable way to find the one an operation means.
    /// </summary>
    public static Dictionary<string, string> IndexByIdentity(RegistryKey deployments, CancellationToken cancellationToken)
    {
        var index = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var name in deployments.GetSubKeyNames())
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var key = deployments.OpenSubKey(name);
            if (key?.GetValue("appid") is not byte[] appid)
            {
                continue;
            }

            var identity = ParseAppId(appid);
            if (identity is not null)
            {
                index[identity.Key] = name;
            }
        }

        return index;
    }
}
