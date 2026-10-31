using System.Runtime.InteropServices;

namespace UsageTrackerNative;

/// <summary>
/// Matches an audio-session process with the foreground application, including
/// renderer/player descendants used by multi-process media applications.
/// </summary>
internal static class ProcessTreeMatcher
{
    private const uint SnapshotProcess = 0x00000002;
    private static readonly TimeSpan CacheLifetime = TimeSpan.FromSeconds(1);
    private static readonly object CacheGate = new();
    private static Dictionary<uint, uint> _parentByProcessId = new();
    private static DateTime _cacheAt;

    public static bool IsSameOrDescendant(uint candidateProcessId, uint ancestorProcessId)
    {
        if (candidateProcessId == 0 || ancestorProcessId == 0)
        {
            return false;
        }
        if (candidateProcessId == ancestorProcessId)
        {
            return true;
        }

        var parentByProcessId = GetParentMap();
        var current = candidateProcessId;
        var visited = new HashSet<uint>();
        for (var depth = 0; depth < 64 && visited.Add(current); depth++)
        {
            if (!parentByProcessId.TryGetValue(current, out var parentProcessId) || parentProcessId == 0)
            {
                return false;
            }
            if (parentProcessId == ancestorProcessId)
            {
                return true;
            }
            current = parentProcessId;
        }

        return false;
    }

    private static Dictionary<uint, uint> GetParentMap()
    {
        lock (CacheGate)
        {
            if (DateTime.UtcNow - _cacheAt < CacheLifetime)
            {
                return _parentByProcessId;
            }

            var snapshot = CreateToolhelp32Snapshot(SnapshotProcess, 0);
            if (snapshot == InvalidHandleValue)
            {
                _parentByProcessId = new Dictionary<uint, uint>();
                _cacheAt = DateTime.UtcNow;
                return _parentByProcessId;
            }

            try
            {
                var map = new Dictionary<uint, uint>();
                var entry = new ProcessEntry32
                {
                    Size = (uint)Marshal.SizeOf<ProcessEntry32>()
                };
                if (Process32First(snapshot, ref entry))
                {
                    do
                    {
                        map[entry.ProcessId] = entry.ParentProcessId;
                    }
                    while (Process32Next(snapshot, ref entry));
                }

                _parentByProcessId = map;
                _cacheAt = DateTime.UtcNow;
                return _parentByProcessId;
            }
            finally
            {
                CloseHandle(snapshot);
            }
        }
    }

    private static readonly nint InvalidHandleValue = new(-1);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ProcessEntry32
    {
        public uint Size;
        public uint Usage;
        public uint ProcessId;
        public nint DefaultHeapId;
        public uint ModuleId;
        public uint Threads;
        public uint ParentProcessId;
        public int BasePriority;
        public uint Flags;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string ExecutableFile;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint CreateToolhelp32Snapshot(uint flags, uint processId);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Process32First(nint snapshot, ref ProcessEntry32 entry);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Process32Next(nint snapshot, ref ProcessEntry32 entry);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(nint handle);
}
