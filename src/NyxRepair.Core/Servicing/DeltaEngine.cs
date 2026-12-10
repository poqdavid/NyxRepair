using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Serilog;

namespace NyxRepair.Core.Servicing;

public sealed record DeltaApplyResult(byte[] Bytes, string Engine, bool Hashed);

/// <summary>
/// Applies the PA30/PA31 deltas Windows ships updates as, using Windows' own delta engines
/// (UpdateCompression.dll for the newer format, msdelta.dll as fallback). A delta that carries
/// a target hash is checked by the engine itself, so a successful apply proves the result.
/// </summary>
public sealed class DeltaEngine
{
    private readonly List<Engine> _engines;

    private DeltaEngine(List<Engine> engines)
    {
        _engines = engines;
    }

    public IReadOnlyList<string> LoadedPaths => _engines.Select(e => e.Path).ToList();

    public bool IsAvailable => _engines.Count > 0;

    public static DeltaEngine Load(RepairPaths paths, ILogger log)
    {
        var candidates = new List<string> { Path.Combine(paths.System32, "UpdateCompression.dll") };

        // The servicing stack carries the newest engine, which can read deltas a System32 copy
        // from an older build can't. Only a copy built for this process's architecture loads.
        try
        {
            var newest = new DirectoryInfo(paths.WinSxS)
                .EnumerateDirectories($"{ComponentNames.ProcessArch}_microsoft-windows-servicingstack_*")
                .Select(d => Path.Combine(d.FullName, "UpdateCompression.dll"))
                .Where(p => File.Exists(p))
                .OrderByDescending(p => File.GetLastWriteTimeUtc(p))
                .FirstOrDefault();
            if (newest is not null)
            {
                candidates.Add(newest);
            }
        }
        catch (Exception ex)
        {
            log.ForContext<DeltaEngine>().Debug(ex, "Could not look for the servicing stack's delta engine");
        }

        candidates.Add(Path.Combine(paths.System32, "msdelta.dll"));

        var engines = new List<Engine>();
        foreach (var path in candidates.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (File.Exists(path) && Engine.TryLoad(path) is { } engine)
            {
                engines.Add(engine);
            }
        }

        return new DeltaEngine(engines);
    }

    /// <summary>Applies a delta with the first engine that accepts it.</summary>
    public DeltaApplyResult? ApplyChecked(byte[] source, byte[] delta)
    {
        foreach (var engine in _engines)
        {
            var hashed = engine.HasTargetHash(delta);
            var output = engine.Apply(source, delta);
            if (output is not null)
            {
                return new DeltaApplyResult(output, Path.GetFileName(engine.Path), hashed);
            }
        }

        return null;
    }

    /// <summary>
    /// Entries pulled straight out of a package are often wrapped once more, as a delta from
    /// nothing. Applied to an empty buffer that gives the file the way WinSxS keeps it, CRC
    /// prefix and all. A real forward delta needs its base file, fails that apply, and comes
    /// back unchanged.
    /// </summary>
    public byte[]? Unwrap(byte[]? raw)
    {
        if (raw is null)
        {
            return null;
        }

        if (HasCrcPrefix(raw))
        {
            return raw;
        }

        if (IsDelta(raw))
        {
            var result = ApplyChecked([], raw);
            if (result is not null && HasCrcPrefix(result.Bytes))
            {
                return result.Bytes;
            }
        }

        return raw;
    }

    /// <summary>The delta itself, without the CRC32 that store files carry in front of it.</summary>
    public static byte[]? DeltaBody(byte[] bytes)
    {
        if (HasCrcPrefix(bytes))
        {
            return bytes[4..];
        }

        return IsDelta(bytes) ? bytes : null;
    }

    /// <summary>What goes into WinSxS gets the CRC32 prefix the store's own delta files have.</summary>
    public static byte[] StoreForm(byte[] raw)
    {
        if (HasCrcPrefix(raw))
        {
            return raw;
        }

        var output = new byte[raw.Length + 4];
        BitConverter.GetBytes(Crc32.Compute(raw)).CopyTo(output, 0);
        raw.CopyTo(output, 4);
        return output;
    }

    public static bool HasCrcPrefix(byte[] bytes) =>
        bytes.Length > 8 && BitConverter.ToUInt32(bytes, 0) == Crc32.Compute(bytes.AsSpan(4));

    public static bool IsDelta(byte[] bytes) =>
        bytes.Length > 4 && bytes[0] == (byte)'P' && bytes[1] == (byte)'A' && bytes[2] == (byte)'3';

    public static string Sha256(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    [StructLayout(LayoutKind.Sequential)]
    private struct DeltaInput
    {
        public IntPtr Start;
        public UIntPtr Size;
        public int Editable;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DeltaOutput
    {
        public IntPtr Start;
        public UIntPtr Size;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DeltaHash
    {
        public uint HashSize;

        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 32)]
        public byte[] HashValue;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DeltaHeaderInfo
    {
        public long FileTypeSet;
        public long FileType;
        public long Flags;
        public UIntPtr TargetSize;
        public uint TimeLow;
        public uint TimeHigh;
        public uint TargetHashAlgId;
        public DeltaHash TargetHash;
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private delegate bool ApplyDeltaB(long flags, DeltaInput source, DeltaInput delta, out DeltaOutput target);

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private delegate bool GetDeltaInfoB(DeltaInput delta, out DeltaHeaderInfo info);

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private delegate bool DeltaFree(IntPtr memory);

    private sealed class Engine
    {
        private readonly ApplyDeltaB _apply;
        private readonly GetDeltaInfoB? _info;
        private readonly DeltaFree _free;

        private Engine(string path, ApplyDeltaB apply, GetDeltaInfoB? info, DeltaFree free)
        {
            Path = path;
            _apply = apply;
            _info = info;
            _free = free;
        }

        public string Path { get; }

        public static Engine? TryLoad(string path)
        {
            if (!NativeLibrary.TryLoad(path, out var handle))
            {
                return null;
            }

            if (!NativeLibrary.TryGetExport(handle, "ApplyDeltaB", out var apply) || !NativeLibrary.TryGetExport(handle, "DeltaFree", out var free))
            {
                return null;
            }

            GetDeltaInfoB? info = null;
            if (NativeLibrary.TryGetExport(handle, "GetDeltaInfoB", out var infoPtr))
            {
                info = Marshal.GetDelegateForFunctionPointer<GetDeltaInfoB>(infoPtr);
            }

            return new Engine(
                path,
                Marshal.GetDelegateForFunctionPointer<ApplyDeltaB>(apply),
                info,
                Marshal.GetDelegateForFunctionPointer<DeltaFree>(free));
        }

        public byte[]? Apply(byte[] source, byte[] delta)
        {
            var hs = GCHandle.Alloc(source, GCHandleType.Pinned);
            var hd = GCHandle.Alloc(delta, GCHandleType.Pinned);
            try
            {
                if (!_apply(0, Input(hs, source.Length), Input(hd, delta.Length), out var output))
                {
                    return null;
                }

                try
                {
                    var bytes = new byte[(long)(ulong)output.Size];
                    if (bytes.Length > 0)
                    {
                        Marshal.Copy(output.Start, bytes, 0, bytes.Length);
                    }

                    return bytes;
                }
                finally
                {
                    _free(output.Start);
                }
            }
            catch (Exception)
            {
                // A malformed delta can make the engine throw rather than return false.
                return null;
            }
            finally
            {
                hs.Free();
                hd.Free();
            }
        }

        /// <summary>Only a delta with a target hash proves its result; the engine checks it while applying.</summary>
        public bool HasTargetHash(byte[] delta)
        {
            if (_info is null)
            {
                return false;
            }

            var hd = GCHandle.Alloc(delta, GCHandleType.Pinned);
            try
            {
                return _info(Input(hd, delta.Length), out var info) && info.TargetHashAlgId != 0;
            }
            catch (Exception)
            {
                return false;
            }
            finally
            {
                hd.Free();
            }
        }

        private static DeltaInput Input(GCHandle handle, int length) => new()
        {
            Start = length == 0 ? IntPtr.Zero : handle.AddrOfPinnedObject(),
            Size = (UIntPtr)(ulong)length,
            Editable = 0,
        };
    }
}
