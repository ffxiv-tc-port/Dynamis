using System.Runtime.InteropServices;
using Dalamud.Memory;

namespace Dynamis.Interop.Win32;

public static unsafe partial class VirtualMemory
{
    public static MemoryProtection GetProtection(nint address)
        => TryQuery(address, out var info) && info.State.HasFlag(MemoryState.Commit) ? info.Protect : 0;

    /// <summary>
    /// Length of the run of committed, readable (non-guard) memory starting at <paramref name="address"/>,
    /// capped at <paramref name="maxLength"/>. Walks whole regions, so the cost is one query per region.
    /// </summary>
    public static nint GetReadableLength(nint address, nint maxLength)
    {
        nint length = 0;
        while (length < maxLength) {
            if (!TryQuery(unchecked(address + length), out var info) || !info.State.HasFlag(MemoryState.Commit)
             || !info.Protect.CanRead()) {
                break;
            }

            var regionEnd = unchecked(info.BaseAddress + info.RegionSize);
            if (regionEnd <= unchecked(address + length)) {
                break;
            }

            length = regionEnd - address;
        }

        return Math.Min(length, maxLength);
    }

    public static bool IsReadable(nint address, nint length)
        => length <= 0 || GetReadableLength(address, length) >= length;

    public static MemoryBasicInformation Query(nint address)
    {
        if (!TryQuery(address, out var info)) {
            Marshal.ThrowExceptionForHR(Marshal.GetHRForLastWin32Error());
        }

        return info;
    }

    public static bool TryQuery(nint address, out MemoryBasicInformation info)
    {
        fixed (MemoryBasicInformation* pInfo = &info) {
            return 0 != VirtualQuery(address, pInfo, sizeof(MemoryBasicInformation));
        }
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial nint VirtualQuery(nint lpAddress, MemoryBasicInformation* lpBuffer, int dwLength);
}
