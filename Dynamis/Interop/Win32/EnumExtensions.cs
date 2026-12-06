using Dalamud.Memory;

namespace Dynamis.Interop.Win32;

public static class EnumExtensions
{
    // A guard page reports its base protection plus Guard; touching it raises STATUS_GUARD_PAGE_VIOLATION
    // on the reading thread and strips the guard, so it never counts as accessible.
    private static bool IsInaccessible(MemoryProtection protection)
        => 0 != (protection & (MemoryProtection.Guard | MemoryProtection.NoAccess));

    public static bool CanRead(this MemoryProtection protection)
        => !IsInaccessible(protection)
        && 0 != (protection & (MemoryProtection.ReadOnly | MemoryProtection.ReadWrite | MemoryProtection.WriteCopy
                             | MemoryProtection.ExecuteRead | MemoryProtection.ExecuteReadWrite
                             | MemoryProtection.ExecuteWriteCopy));

    public static bool CanWrite(this MemoryProtection protection)
        => !IsInaccessible(protection)
        && 0 != (protection & (MemoryProtection.ReadWrite | MemoryProtection.WriteCopy
                                                          | MemoryProtection.ExecuteReadWrite
                                                          | MemoryProtection.ExecuteWriteCopy));

    public static bool CanExecute(this MemoryProtection protection)
        => !IsInaccessible(protection)
        && 0 != (protection & (MemoryProtection.Execute | MemoryProtection.ExecuteRead
                                                        | MemoryProtection.ExecuteReadWrite
                                                        | MemoryProtection.ExecuteWriteCopy));
}
