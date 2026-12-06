using System.Diagnostics;
using System.Runtime.InteropServices;
using Dynamis.Interop.Win32;
using Microsoft.Extensions.Logging;

namespace Dynamis.Interop;

public sealed class ModuleAddressResolver(
    SymbolApi symbolApi,
    ILogger<ModuleAddressResolver> logger)
{
    public static readonly nint ExeBaseAddress         = Process.GetCurrentProcess().MainModule!.BaseAddress;
    public static readonly nint ExeOriginalBaseAddress = unchecked((nint)0x140000000);

    // Replaced wholesale, never mutated: Resolve runs on the draw thread, thread pool workers and IPC callers.
    private volatile ModuleInfo[] _moduleCache        = [];
    private          long         _moduleCacheBuiltAt = 0;

    private const long ModuleCacheMaxAge = 5000L;

    public ModuleAddress? Resolve(nint address)
    {
        if (!VirtualMemory.TryQuery(address, out var basicInfo) || basicInfo.Type != MemoryType.Image) {
            return null;
        }

        // An image mapping's AllocationBase is its module base, so an exact match also bounds the address
        // to that module instead of attributing it to whichever module happens to load below it.
        var moduleCache = GetModuleCache();
        var i = Array.BinarySearch(moduleCache, new(null!, basicInfo.AllocationBase, 0));
        if (i < 0) {
            return null;
        }

        var module = moduleCache[i];
        var originalAddress = module.OriginalBaseAddress != 0
            ? address + module.OriginalBaseAddress - module.BaseAddress
            : 0;

        try {
            if (symbolApi.SymFromAddr(ProcessThreadApi.GetCurrentProcess(), address) is
                {
                } symbol) {
                return new(module.ModuleName.Value, symbol.Name, symbol.Displacement, originalAddress);
            }
        } catch (Exception e) {
            logger.LogError(
                e, "Failed to resolve symbol information for address {Module}+{Displacement}",
                module.ModuleName.Value, address - module.BaseAddress
            );
        }

        return new(module.ModuleName.Value, null, address - module.BaseAddress, originalAddress);
    }

    public nint? GetAddress(ModuleAddress address)
    {
        if (address.SymbolName is not null) {
            try {
                if (symbolApi.SymFromName(ProcessThreadApi.GetCurrentProcess(), address.SymbolName) is
                    {
                    } symbol) {
                    return unchecked((nint)symbol.Address + address.Displacement);
                }
            } catch (Exception e) {
                logger.LogError(
                    e, "Failed to resolve information for symbol {Symbol}",
                    address.SymbolName
                );
            }

            return null;
        }

        foreach (var entry in GetModuleCache()) {
            if (string.Equals(entry.ModuleName.Value, address.ModuleName, StringComparison.OrdinalIgnoreCase)) {
                return entry.BaseAddress + address.Displacement;
            }
        }

        return null;
    }

    private ModuleInfo[] GetModuleCache()
    {
        if (unchecked(Environment.TickCount64 - Interlocked.Read(ref _moduleCacheBuiltAt)) <= ModuleCacheMaxAge) {
            return _moduleCache;
        }

        var modules = ProcessThreadApi.EnumProcessModules(ProcessThreadApi.GetCurrentProcess());
        Array.Sort(modules);
        var moduleCache = (
            from module in modules
            where module is not 0
            select new ModuleInfo(
                new(() => Path.GetFileName(ProcessThreadApi.GetModuleFileName(module))), module,
                GetOriginalBaseAddress(module)
            )
        ).ToArray();
        _moduleCache = moduleCache;
        Interlocked.Exchange(ref _moduleCacheBuiltAt, Environment.TickCount64);
        return moduleCache;
    }

    public static unsafe nint GetOriginalBaseAddress(nint baseAddress)
    {
        if (baseAddress == ExeBaseAddress) {
            // HACK
            return ExeOriginalBaseAddress;
        }

        if (!VirtualMemory.GetProtection(baseAddress).CanRead()) {
            return 0;
        }

        var dosHeader = (ImageDosHeader*)baseAddress;
        var ntHeaders = (ImageNtHeaders*)(baseAddress + dosHeader->LfaNew);
        return ntHeaders->SizeOfOptionalHeader >= 0x20 && ntHeaders->OptionalHeaderMagic == 0x020B
            ? ntHeaders->OriginalBaseAddress
            : 0;
    }

    private readonly record struct ModuleInfo(Lazy<string> ModuleName, nint BaseAddress, nint OriginalBaseAddress)
        : IComparable<ModuleInfo>
    {
        public int CompareTo(ModuleInfo other)
            => BaseAddress.CompareTo(other.BaseAddress);
    }

    [StructLayout(LayoutKind.Explicit, Size = 0x40)]
    private struct ImageDosHeader
    {
        [FieldOffset(0x3C)] public uint LfaNew;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct ImageNtHeaders
    {
        [FieldOffset(0x14)] public ushort SizeOfOptionalHeader;
        [FieldOffset(0x18)] public ushort OptionalHeaderMagic;
        [FieldOffset(0x30)] public nint   OriginalBaseAddress;
    }
}
