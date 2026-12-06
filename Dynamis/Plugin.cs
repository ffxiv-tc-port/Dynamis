using Dalamud.Game;
using Dalamud.Interface.ImGuiFileDialog;
using Dalamud.Plugin;
using Dalamud.Interface.Windowing;
using Dalamud.Plugin.Services;
using Dynamis.ClientStructs;
using Dynamis.Configuration;
using Dynamis.Interop;
using Dynamis.Interop.Ipfd;
using Dynamis.Interop.Win32;
using Dynamis.Logging;
using Dynamis.Messaging;
#if WITH_SMA
using Dynamis.PsHost;
#endif
using Dynamis.Resources;
using Dynamis.UI;
using Dynamis.UI.Components;
using Dynamis.UI.ObjectInspectors;
using Dynamis.UI.Windows;
using Dynamis.Utility;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Dynamis;

public sealed class Plugin : IDalamudPlugin
{
    private readonly CancellationTokenSource _pluginCts = new();
    private readonly Task                    _hostBuilderRunTask;

    public static IPluginLog? Log { get; private set; }

    // TC note: constructor-parameter injection is intentional here, not a stray revert of upstream's
    // "Simplify Dalamud service instantiation" commit: TC's Dalamud has no
    // IDalamudPluginInterface.GetRequiredService<T>(), and IDalamudPluginInterface.Create<T>() throws for Dalamud's own
    // service interfaces, which faults the whole host silently (RunAsync() is only observed in Dispose()),
    // so none of the IHostedServices - including the one registering /dynamis - would start.
    public Plugin(IDalamudPluginInterface pluginInterface, IPluginLog pluginLog,
        ITextureProvider textureProvider, ITextureReadbackProvider readbackProvider,
        ICommandManager commandManager, IChatGui chatGui, IDtrBar dtrBar, ISigScanner sigScanner,
        IGameInteropProvider gameInteropProvider, ITitleScreenMenu titleScreenMenu,
        INotificationManager notificationManager, IFramework framework, IObjectTable objectTable,
        IDataManager dataManager)
    {
        Log = pluginLog;
        Localization.Init(pluginInterface.AssemblyLocation.DirectoryName);

        _hostBuilderRunTask =
            new HostBuilder()
               .UseContentRoot(pluginInterface.ConfigDirectory.FullName)
               .ConfigureLogging(
                    lb =>
                    {
                        lb.ClearProviders();
                        lb.Services.TryAddSingleton<ILoggerProvider, DalamudLoggingProvider>();
                        lb.SetMinimumLevel(LogLevel.Trace);
                    }
                )
               .ConfigureServices(
                    collection =>
                    {
                        collection.AddSingleton(pluginInterface);
                        collection.AddSingleton(pluginLog);
                        collection.AddSingleton(textureProvider);
                        collection.AddSingleton(readbackProvider);
                        collection.AddSingleton(commandManager);
                        collection.AddSingleton(chatGui);
                        collection.AddSingleton(dtrBar);
                        collection.AddSingleton(sigScanner);
                        collection.AddSingleton(gameInteropProvider);
                        collection.AddSingleton(titleScreenMenu);
                        collection.AddSingleton(notificationManager);
                        collection.AddSingleton(framework);
                        collection.AddSingleton(objectTable);
                        collection.AddSingleton(dataManager);

                        collection.AddSingleton(pluginInterface.UiBuilder);

                        collection.AddSingleton(new Dalamud.Localization("Dynamis.Localization.", "", useEmbedded: true));
                        collection.AddSingleton(new WindowSystem("Dynamis"));

                        collection.AddSingleton(
                            new HttpClient()
                            {
                                Timeout = TimeSpan.FromSeconds(5),
                            }
                        );

                        collection.AddSingleton<FileDialogManager>();
                        collection.AddSingleton<MessageHub>();
                        collection.AddSingleton<ResourceProvider>();
                        collection.AddSingleton<ConfigurationContainer>();
                        collection.AddSingleton<DataYamlContainer>();
                        collection.AddSingleton<MemoryHeuristics>();
                        collection.AddSingleton<SymbolApi>();
                        collection.AddSingleton<ModuleAddressResolver>();
                        collection.AddSingleton<AddressIdentifier>();
                        collection.AddSingleton<NanoComProbe>();
                        collection.AddSingleton<ClassRegistry>();
                        collection.AddSingleton<ObjectInspector>();
                        collection.AddSingleton<TextureArraySlicer>();
                        collection.AddSingleton<TextureDumper>();
                        collection.AddSingleton<ImGuiComponents>();
                        collection.AddSingleton<PointerParser>();
                        collection.AddSingleton<PointerInputFactory>();
                        collection.AddSingleton<ContextMenu>();
#if WITH_SMA
                        collection.AddSingleton<BootHelper>();
#endif
                        collection.AddSingleton<DynamicBoxFactory>();
                        collection.AddSingleton<ShortLivedSingleCacheFactory>();

                        collection.AddSingleton<SnapshotViewerFactory>();

                        collection.AddSingleton<ObjectInspectorWindowFactory>();
                        collection.AddSingleton<BreakpointWindowFactory>();
#if WITH_SMA
                        collection.AddSingleton<HostedPsWindowFactory>();
#endif

                        collection.AddImplementationSingletons<IObjectInspector>(typeof(Plugin).Assembly);
                        collection.AddImplementationAliases<IObjectInspector>();
                        collection.AddSingleton<ObjectInspectorDispatcher>();

                        collection.AddImplementationSingletons<ISingletonWindow>(typeof(Plugin).Assembly);

                        collection.AddSingleton<Ipfd>();

                        collection.AddSingleton<Toolbox>();
                        collection.AddSingleton<CommandHandler>();
                        collection.AddSingleton<LaunchButton>();
                        collection.AddSingleton<DevMenuItem>();
                        collection.AddSingleton<WindowManager>();
                        // Hosted services start in registration order and a failed start never stops the ones
                        // already started, so the IPC endpoints go last: they only appear once everything else is up.
                        collection.AddSingleton<IpcProvider>();

                        collection.AddLazySingletonAlias<IDalamudLoggingConfiguration, ConfigurationContainer>();

                        collection.AddLazyImplementationAliases<Window>();
                        collection.AddLazyImplementationAliases<ISingletonWindow>();
                        collection.AddSingletonWindowOpeners();
                        collection.AddLazyImplementationAliases<IMessageObserver>();
                        collection.AddLazyImplementationAliases<ObjectInspectorDispatcher>();
                        collection.AddImplementationAliases<IHostedService>();
                    }
                )
               .Build()
               .RunAsync(_pluginCts.Token);
        _hostBuilderRunTask.ContinueWith(
            task => Log?.Error(task.Exception, "Dynamis host failed; commands, windows and IPC may be missing until reload"),
            TaskContinuationOptions.OnlyOnFaulted
        );
    }

    public void Dispose()
    {
        _pluginCts.Cancel();
        _pluginCts.Dispose();

        // The generic host already applies its own default ~5s shutdown timeout to well-behaved
        // IHostedService implementations, but that's only cooperative - a hosted service (e.g.
        // the PowerShell host under WITH_SMA) that ignores its cancellation token could still
        // hang here indefinitely. Back it with a hard bound so plugin unload can't freeze the
        // game outright.
        try {
            if (!_hostBuilderRunTask.Wait(TimeSpan.FromSeconds(10)))
                Log?.Warning("Timed out waiting for Dynamis host to shut down; continuing unload anyway");
        } catch (AggregateException) {
            // Already logged by the continuation in the constructor; unloading goes on regardless.
        }
    }
}
