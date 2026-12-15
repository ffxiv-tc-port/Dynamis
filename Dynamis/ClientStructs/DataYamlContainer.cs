using System.Diagnostics;
using System.Net;
using System.Reflection;
using Dalamud.Plugin;
using Dynamis.Configuration;
using Dynamis.Interop;
using Dynamis.Interop.Win32;
using Dynamis.Messaging;
using Dynamis.Utility;
using Microsoft.Extensions.Logging;
using YamlDotNet.RepresentationModel;

namespace Dynamis.ClientStructs;

// data.yml addresses belong to one exact game build (its `version:` line). On any other build - every TC
// build, since the file tracks the global client - every address-keyed entry is wrong, so they are all
// withheld and virtual tables fall back to the ones ClientStructs resolved by signature for this build.
// Class names, parents and fields are not address-keyed and stay in use either way.
public sealed class DataYamlContainer : IMessageObserver<ConfigurationChangedMessage>, IMessageObserver<DataYamlPreloadMessage>
{
    private const string DownloadSourceUri =
        "https://raw.githubusercontent.com/aers/FFXIVClientStructs/refs/heads/main/ida/data.yml";

    private static readonly TimeSpan DownloadTimeout     = TimeSpan.FromSeconds(30);
    private const           int      MaxDownloadSize     = 32 << 20;

    private readonly nint                       _exeOffset;
    private readonly ConfigurationContainer     _configuration;
    private readonly ILogger<DataYamlContainer> _logger;
    private readonly IDalamudPluginInterface    _pi;
    private readonly HttpClient                 _httpClient;

    private readonly Lazy<string?>                       _gameVersion;
    private readonly Lazy<ClientStructsVirtualTables>    _clientStructsVtbls;

    private Lazy<DataYaml?>?                             _data;
    private Lazy<bool>?                                  _addressesApplicable;
    private int                                          _preloadQueued;
    private Lazy<Dictionary<string, Address>?>?          _globalsInverse;
    private Lazy<Dictionary<string, Address>?>?          _functionsInverse;
    private Lazy<Dictionary<nint, InstanceName>?>?       _classesByInstance;
    private Lazy<Dictionary<nint, InstanceName>?>?       _classesByInstancePtr;
    private Lazy<Dictionary<nint, string>?>?             _classesByVtbl;
    private Lazy<Dictionary<nint, MemberFunctionName>?>? _memberFunctions;
    private Lazy<Dictionary<nint, MemberFunctionName>?>? _virtualFunctions;

    private string AutoPath
        => Path.Combine(_pi.GetPluginConfigDirectory(), "data.yml");

    public DataYaml? Data
        => _data!.Value;

    /// <summary> Whether <see cref="Data"/> has been loaded; reading it before that blocks on the download. </summary>
    public bool IsLoaded
        => _data!.IsValueCreated;

    /// <summary> True only when data.yml is loaded and its version equals the running game's. </summary>
    public bool AddressesApplicable
        => _addressesApplicable!.Value;

    public string? GameVersion
        => _gameVersion.Value;

    /// <summary> Number of virtual tables known from ClientStructs signatures (used when data.yml does not apply). </summary>
    public int ClientStructsVirtualTableCount
        => _clientStructsVtbls.Value.ByAddress.Count;

    public Dictionary<string, Address>? GlobalsInverse
        => _globalsInverse!.Value;

    public Dictionary<string, Address>? FunctionsInverse
        => _functionsInverse!.Value;

    public Dictionary<nint, InstanceName>? ClassesByInstance
        => _classesByInstance!.Value;

    public Dictionary<nint, InstanceName>? ClassesByInstancePointer
        => _classesByInstancePtr!.Value;

    public Dictionary<nint, string>? ClassesByVtbl
        => _classesByVtbl!.Value;

    public Dictionary<nint, MemberFunctionName>? MemberFunctions
        => _memberFunctions!.Value;

    public Dictionary<nint, MemberFunctionName>? VirtualFunctions
        => _virtualFunctions!.Value;

    public DataYamlContainer(ConfigurationContainer configuration, ILogger<DataYamlContainer> logger,
        IDalamudPluginInterface pi, HttpClient httpClient)
    {
        _configuration = configuration;
        _logger = logger;
        _pi = pi;
        _httpClient = httpClient;
        _exeOffset = ModuleAddressResolver.ExeBaseAddress - ModuleAddressResolver.ExeOriginalBaseAddress;
        _gameVersion = new(ReadGameVersion);
        _clientStructsVtbls = new(() => ClientStructsVirtualTables.Build(_logger));
        Refresh();
    }

    /// <summary>
    /// A one-line, user-facing explanation when data.yml is loaded but does not match the game, otherwise null.
    /// Never blocks: returns null until the file has been loaded.
    /// </summary>
    public string? GetVersionMismatchMessage()
    {
        if (!IsLoaded || Data is not { } data || AddressesApplicable) {
            return null;
        }

        return "data.yml version mismatch (global client): file ?? / game ??. Address-based names are disabled; ?? virtual tables from ClientStructs are used instead."
           .Loc(data.Version ?? "?", GameVersion ?? "?", ClientStructsVirtualTableCount);
    }

    /// <summary> Virtual table address for a ClientStructs class name, from whichever source currently applies. </summary>
    public nint? GetVirtualTable(string className)
    {
        if (AddressesApplicable) {
            var vtbl = Data?.Classes?.GetValueOrDefault(className)?.Vtbls?.FirstOrDefault();
            return vtbl is not null ? GetLiveAddress(vtbl.Ea) : null;
        }

        return _clientStructsVtbls.Value.ByName.TryGetValue(className, out var address) ? address : null;
    }

    public nint GetLiveAddress(Address address)
        => address.Value + _exeOffset;

    public Address GetOriginalAddress(nint address)
        => new(address - _exeOffset);

    public unsafe AddressIdentification IdentifyAddress(nint address, AddressType typeHint = AddressType.All)
    {
        if (!AddressesApplicable) {
            if (typeHint.HasFlag(AddressType.VirtualTable)
             && (ClassesByVtbl?.TryGetValue(address, out var csClassName) ?? false)) {
                return new(AddressType.VirtualTable, csClassName, ClassIdentifier.VirtualTable(address), null);
            }

            return AddressIdentification.Default;
        }

        if (Data is null) {
            return AddressIdentification.Default;
        }

        if (typeHint.HasFlag(AddressType.Instance)
         && (ClassesByInstance?.TryGetValue(address, out var name) ?? false)) {
            return new(AddressType.Instance, name.ClassName, ClassIdentifier.WellKnownObject(address), name.Name);
        }

        if (typeHint.HasFlag(AddressType.VirtualTable)
         && (ClassesByVtbl?.TryGetValue(address, out var clsName) ?? false)) {
            return new(AddressType.VirtualTable, clsName, ClassIdentifier.VirtualTable(address), null);
        }

        if (typeHint.HasFlag(AddressType.Function)
         && (Data.Functions?.TryGetValue(GetOriginalAddress(address), out var fnName) ?? false)) {
            return new(AddressType.Function, string.Empty, ClassIdentifier.Function(address), fnName);
        }

        if (typeHint.HasFlag(AddressType.Function)
         && (MemberFunctions?.TryGetValue(address, out var mfName) ?? false)) {
            return new(AddressType.Function, mfName.ClassName, ClassIdentifier.Function(address), mfName.FunctionName);
        }

        if (typeHint.HasFlag(AddressType.Global)
         && (Data.Globals?.TryGetValue(GetOriginalAddress(address), out var gName) ?? false)) {
            return new(AddressType.Global, string.Empty, null, gName);
        }

        if (address != 0) {
            if (typeHint.HasFlag(AddressType.Instance) && ClassesByInstancePointer is not null) {
                foreach (var (pointer, name2) in ClassesByInstancePointer) {
                    if (VirtualMemory.GetProtection(pointer).CanRead() && *(nint*)pointer == address) {
                        return new(
                            AddressType.Instance, name2.ClassName,
                            ClassIdentifier.WellKnownObjectByPointer(pointer), name2.Name
                        );
                    }
                }
            }

            if (typeHint.HasFlag(AddressType.Function) && VirtualFunctions is not null) {
                foreach (var (pointer, vfName) in VirtualFunctions) {
                    if (VirtualMemory.GetProtection(pointer).CanRead() && *(nint*)pointer == address) {
                        return new(
                            AddressType.Function, vfName.ClassName, ClassIdentifier.Function(address),
                            vfName.FunctionName
                        );
                    }
                }
            }
        }

        return AddressIdentification.Default;
    }

    public unsafe (nint Address, ClassIdentifier? ClassIdentifierHint) Resolve(DataYaml.Instance instance)
    {
        if (!AddressesApplicable) {
            return (0, null);
        }

        var ea = GetLiveAddress(instance.Ea);
        if (!instance.Pointer) {
            return (ea, ClassIdentifier.WellKnownObject(ea));
        }

        if (!VirtualMemory.GetProtection(ea).CanRead()) {
            _logger.LogError("Cannot dereference ea pointer 0x{Ea:X}, returning nullptr", ea);
            return (0, null);
        }

        return (*(nint*)ea, ClassIdentifier.WellKnownObjectByPointer(ea));
    }

    public IEnumerable<KeyValuePair<nint, AddressIdentification>> GetWellKnownAddresses(AddressType types)
    {
        unsafe nint ReadVfuncAddress(nint vtbl, uint index)
        {
            var ptr = ((nint*)vtbl) + index;
            if (!VirtualMemory.GetProtection((nint)ptr).CanRead()) {
                _logger.LogError("Cannot dereference vfunc pointer 0x{Ea:X}, returning nullptr", (nint)ptr);
                return 0;
            }

            return *ptr;
        }

        if (!AddressesApplicable) {
            if (types.HasFlag(AddressType.VirtualTable)) {
                foreach (var (ea, className) in _clientStructsVtbls.Value.ByAddress) {
                    yield return new(
                        ea, new(AddressType.VirtualTable, className, ClassIdentifier.VirtualTable(ea), null)
                    );
                }
            }

            yield break;
        }

        if (Data is null) {
            yield break;
        }

        if (types.HasFlag(AddressType.Global) && Data.Globals is not null) {
            foreach (var (ea, name) in Data.Globals) {
                yield return new(GetLiveAddress(ea), new(AddressType.Global, string.Empty, null, name));
            }
        }

        if (types.HasFlag(AddressType.Function) && Data.Functions is not null) {
            foreach (var (ea, name) in Data.Functions) {
                yield return new(GetLiveAddress(ea), new(AddressType.Function, string.Empty, null, name));
            }
        }

        if (Data.Classes is null) {
            yield break;
        }

        foreach (var (className, @class) in Data.Classes) {
            if (types.HasFlag(AddressType.Instance) && @class.Instances is not null) {
                foreach (var instance in @class.Instances) {
                    var (ea, classIdHint) = Resolve(instance);
                    if (ea != 0) {
                        yield return new(ea, new(AddressType.Instance, className, classIdHint, instance.Name));
                    }
                }
            }

            if (types.HasFlag(AddressType.VirtualTable) && @class.Vtbls is not null) {
                foreach (var vtbl in @class.Vtbls) {
                    var ea = GetLiveAddress(vtbl.Ea);
                    yield return new(
                        ea, new(AddressType.VirtualTable, className, ClassIdentifier.VirtualTable(ea), null)
                    );
                }
            }

            if (types.HasFlag(AddressType.Function)) {
                if (@class.Funcs is not null) {
                    foreach (var (ea, name) in @class.Funcs) {
                        var liveEa = GetLiveAddress(ea);
                        yield return new(
                            liveEa, new(AddressType.Function, className, ClassIdentifier.Function(liveEa), name)
                        );
                    }
                }

                var vtbl0 = @class.Vtbls?[0];
                if (vtbl0 is not null && @class.Vfuncs is not null) {
                    foreach (var (index, name) in @class.Vfuncs) {
                        var ea = ReadVfuncAddress(GetLiveAddress(vtbl0.Ea), index);
                        if (ea != 0) {
                            yield return new(
                                ea, new(AddressType.Function, className, ClassIdentifier.Function(ea), name)
                            );
                        }
                    }
                }
            }
        }
    }

    private void Refresh()
    {
        _data = new(Load);
        Volatile.Write(ref _preloadQueued, 0);
        _addressesApplicable = new(CheckAddressesApplicable);
        _globalsInverse = new(() => MapAddressData(data => data.Globals?.Inverse()));
        _functionsInverse = new(() => MapAddressData(data => data.Functions?.Inverse()));
        _classesByInstance = new(() => MapAddressData(data => CalculateClassesByInstance(data,    false)));
        _classesByInstancePtr = new(() => MapAddressData(data => CalculateClassesByInstance(data, true)));
        _classesByVtbl = new(
            () => AddressesApplicable ? MapAddressData(CalculateClassesByVtbl) : _clientStructsVtbls.Value.ByAddress
        );
        _memberFunctions = new(() => MapAddressData(CalculateMemberFunctions));
        _virtualFunctions = new(() => MapAddressData(CalculateVirtualFunctions));
    }

    private bool CheckAddressesApplicable()
    {
        var data = Data;
        if (data is null) {
            return false;
        }

        var gameVersion = GameVersion;
        var applicable = gameVersion is not null && string.Equals(data.Version?.Trim(), gameVersion, StringComparison.Ordinal);
        if (!applicable) {
            _logger.LogInformation(
                "data.yml version {DataVersion} does not match game version {GameVersion}; address-based identification disabled, using {Count} ClientStructs virtual tables instead",
                data.Version ?? "?", gameVersion ?? "?", ClientStructsVirtualTableCount
            );
        }

        return applicable;
    }

    private static string? ReadGameVersion()
    {
        try {
            var directory = Path.GetDirectoryName(Environment.ProcessPath);
            if (directory is null) {
                return null;
            }

            var path = Path.Combine(directory, "ffxivgame.ver");
            return File.Exists(path) ? File.ReadAllText(path).Trim() : null;
        } catch (Exception) {
            return null;
        }
    }

    public static bool IsDataYamlConfigurationChanged(ConfigurationChangedMessage message)
        => message.IsPropertyChanged(nameof(Configuration.Configuration.AutomaticDataYaml))
        || message.IsPropertyChanged(nameof(Configuration.Configuration.DataYamlPath));

    public void HandleMessage(ConfigurationChangedMessage message)
    {
        if (IsDataYamlConfigurationChanged(message)) {
            Refresh();
        }
    }

    public void HandleMessage(DataYamlPreloadMessage _)
        => Preload();

    /// <summary> Starts loading on the thread pool; repeated calls before the next refresh queue nothing. </summary>
    public void Preload()
    {
        if (Interlocked.Exchange(ref _preloadQueued, 1) != 0) {
            return;
        }

        ThreadPool.QueueUserWorkItem(
            _ =>
            {
                try {
                    _ = AddressesApplicable;
                } catch (Exception e) {
                    _logger.LogError(e, "Failed to preload data.yml");
                }
            }
        );
    }

    private async Task Download(CancellationToken cancellationToken)
    {
        // HttpClient.Timeout stops at the response headers; the body needs its own bound in time and size.
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(DownloadTimeout);
        cancellationToken = timeout.Token;

        using var request = new HttpRequestMessage(HttpMethod.Get, DownloadSourceUri);
        var eTag = _configuration.Configuration.DataYamlETag;
        if (File.Exists(AutoPath) && !string.IsNullOrEmpty(eTag)) {
            request.Headers.Add("If-None-Match", eTag);
        }

        using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotModified) {
            _logger.LogInformation("No change to data.yml, keeping cached version");
            return;
        }

        response.EnsureSuccessStatusCode();

        eTag = response.Headers.TryGetValues("ETag", out var eTags)
            ? eTags.FirstOrDefault(string.Empty)
            : string.Empty;
        if (response.Content.Headers.ContentLength > MaxDownloadSize) {
            throw new InvalidDataException($"data.yml is larger than {MaxDownloadSize} bytes");
        }

        using var buffer = new MemoryStream();
        await using (var stream = await response.Content.ReadAsStreamAsync(cancellationToken)) {
            var chunk = new byte[81920];
            int read;
            while ((read = await stream.ReadAsync(chunk, cancellationToken)) > 0) {
                if (buffer.Length + read > MaxDownloadSize) {
                    throw new InvalidDataException($"data.yml is larger than {MaxDownloadSize} bytes");
                }

                buffer.Write(chunk, 0, read);
            }
        }

        var contents = buffer.ToArray();

        await File.WriteAllBytesAsync(AutoPath, contents, cancellationToken);
        _configuration.Configuration.DataYamlETag = eTag;
        _configuration.Save(nameof(_configuration.Configuration.DataYamlETag));
        _logger.LogInformation("Updated data.yml to ETag {ETag}", eTag);
    }

    private DataYaml? Load()
    {
        string path;
        if (_configuration.Configuration.AutomaticDataYaml) {
            try {
                Download(CancellationToken.None).Wait();
            } catch (Exception e) {
                _logger.LogError(e, "Failed to download data.yml from {Source}", DownloadSourceUri);
            }

            path = AutoPath;
        } else {
            path = _configuration.Configuration.DataYamlPath;
        }

        if (path.Length == 0) {
            return null;
        }

        if (!File.Exists(path)) {
            _logger.LogError("Provided data.yml path {Path} does not exist", path);
            return null;
        }

        try {
            using var reader = File.OpenText(path);
            var yamlStream = new YamlStream();
            yamlStream.Load(reader);
            return DataYaml.Parse(yamlStream.Documents[0].RootNode, _logger);
        } catch (Exception e) {
            _logger.LogError(e, "Could not parse {Path}", path);
            return null;
        }
    }

    private T? MapAddressData<T>(Func<DataYaml, T?> function) where T : class
    {
        var data = Data;
        return data is null || !AddressesApplicable ? null : function(data);
    }

    private Dictionary<nint, InstanceName> CalculateClassesByInstance(DataYaml data, bool pointer)
    {
        var classesByInstance = new Dictionary<nint, InstanceName>();
        if (data.Classes is not null) {
            foreach (var (className, @class) in data.Classes) {
                if (@class.Instances is null) {
                    continue;
                }

                foreach (var instance in @class.Instances) {
                    if (instance.Pointer == pointer) {
                        if (!classesByInstance.TryAdd(GetLiveAddress(instance.Ea), new(className, instance.Name))) {
                            var conflict = classesByInstance[GetLiveAddress(instance.Ea)];
                            _logger.LogWarning(
                                "Class instance address conflict between {Name2}.{InstanceName2} and {Name}.{InstanceName}",
                                className, instance.Name, conflict.ClassName, conflict.Name
                            );
                        }
                    }
                }
            }
        }

        return classesByInstance;
    }

    private Dictionary<nint, string> CalculateClassesByVtbl(DataYaml data)
    {
        var classesByVtbl = new Dictionary<nint, string>();
        if (data.Classes is not null) {
            foreach (var (name, @class) in data.Classes) {
                if (@class.Vtbls is null) {
                    continue;
                }

                foreach (var vtbl in @class.Vtbls) {
                    if (!classesByVtbl.TryAdd(GetLiveAddress(vtbl.Ea), name)) {
                        var conflict = classesByVtbl[GetLiveAddress(vtbl.Ea)];
                        _logger.LogWarning(
                            "Class virtual table address conflict between {Name2} and {Name}",
                            name, conflict
                        );
                    }
                }
            }
        }

        return classesByVtbl;
    }

    private Dictionary<nint, MemberFunctionName> CalculateMemberFunctions(DataYaml data)
    {
        var memberFunctions = new Dictionary<nint, MemberFunctionName>();
        if (data.Classes is not null) {
            foreach (var (name, @class) in data.Classes) {
                if (@class.Funcs is null) {
                    continue;
                }

                foreach (var (address, fName) in @class.Funcs) {
                    if (!memberFunctions.TryAdd(GetLiveAddress(address), new(name, fName))) {
                        var conflict = memberFunctions[GetLiveAddress(address)];
                        _logger.LogWarning(
                            "Member function address conflict between {Name2}.{FName2} and {Name}.{FName}",
                            name, fName, conflict.ClassName, conflict.FunctionName
                        );
                    }
                }
            }
        }

        return memberFunctions;
    }

    private unsafe Dictionary<nint, MemberFunctionName> CalculateVirtualFunctions(DataYaml data)
    {
        var virtualFunctions = new Dictionary<nint, MemberFunctionName>();
        if (data.Classes is not null) {
            foreach (var (name, @class) in data.Classes) {
                if (@class.Vfuncs is null) {
                    continue;
                }

                var vtbl = @class.Vtbls?.FirstOrDefault();
                if (vtbl is null) {
                    continue;
                }

                var vtblEa = GetLiveAddress(vtbl.Ea);
                foreach (var (index, fName) in @class.Vfuncs) {
                    if (!virtualFunctions.TryAdd(vtblEa + (nint)index * sizeof(nint), new(name, fName))) {
                        var conflict = virtualFunctions[vtblEa + (nint)index * sizeof(nint)];
                        _logger.LogWarning(
                            "Virtual function address conflict between {Name2}.{FName2} and {Name}.{FName}",
                            name, fName, conflict.ClassName, conflict.FunctionName
                        );
                    }
                }
            }
        }

        return virtualFunctions;
    }

    private sealed record ClientStructsVirtualTables(Dictionary<nint, string> ByAddress, Dictionary<string, nint> ByName)
    {
        public static unsafe ClientStructsVirtualTables Build(ILogger logger)
        {
            var byAddress = new Dictionary<nint, string>();
            var byName = new Dictionary<string, nint>();
            var imageStart = ModuleAddressResolver.ExeBaseAddress;
            var imageEnd = imageStart + Process.GetCurrentProcess().MainModule!.ModuleMemorySize;

            Type?[] types;
            try {
                types = typeof(FFXIVClientStructs.STD.StdString).Assembly.GetTypes();
            } catch (ReflectionTypeLoadException e) {
                types = e.Types;
            }

            foreach (var type in types) {
                if (type is not { IsValueType: true, }) {
                    continue;
                }

                var property = type.GetProperty(
                    "StaticVirtualTablePointer", BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly
                );
                if (property is not { PropertyType.IsPointer: true, }) {
                    continue;
                }

                nint vtbl;
                try {
                    vtbl = (nint)Pointer.Unbox(property.GetValue(null)!);
                } catch (Exception e) {
                    logger.LogDebug(e, "Cannot read the static virtual table of {Type}", type.FullName);
                    continue;
                }

                // Unresolved signatures read as 0; anything outside the executable image is not a vtable.
                if (vtbl < imageStart || vtbl >= imageEnd
                 || !ClassRegistry.TryGetClientStructsClassName(type, out var className)) {
                    continue;
                }

                if (byAddress.TryAdd(vtbl, className)) {
                    byName.TryAdd(className, vtbl);
                } else {
                    logger.LogDebug(
                        "ClientStructs virtual table 0x{Address:X} shared by {Name} and {Other}", vtbl, className,
                        byAddress[vtbl]
                    );
                }
            }

            logger.LogInformation("Resolved {Count} virtual tables from ClientStructs signatures", byAddress.Count);
            return new(byAddress, byName);
        }
    }

    public record struct InstanceName(string ClassName, string? Name);
    public record struct MemberFunctionName(string ClassName, string FunctionName);
}
