using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Reflection;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;

namespace ComfyTray;

[System.Diagnostics.CodeAnalysis.SuppressMessage("Performance", "CA1812:Avoid uninstantiated internal classes", Justification = "Instantiated by WPF XAML framework")]
[System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1001:TypesThatOwnDisposableFieldsShouldBeDisposable", Justification = "WPF Window lifetime is framework-managed; the server is disposed on Exit.")]
internal sealed partial class MainWindow : Window, IApiActions
{
    private static readonly BitmapImage RedIcon = LoadIcon("red");
    private static readonly BitmapImage ComfyIcon = LoadIcon("green-c");
    private static readonly BitmapImage OllamaIcon = LoadIcon("green-o");
    private static readonly BitmapImage BasaltIcon = LoadIcon("green-b");

    private readonly ComfyConfig _config;
    private readonly HookSettings _hooks = HookSettings.Load();
    private readonly ComfyServerManager _server = new();
    private readonly OllamaManager _ollama;
    private readonly BasaltManager _basalt;
    private readonly BasaltUpdater _basaltUpdater;

    /// <summary>Kept under the 15 seconds an API client may wait for a start.</summary>
    private static readonly TimeSpan ComfyUnloadLimit = TimeSpan.FromSeconds(8);

    /// <summary>Serialises engine starts. Never taken on the UI thread.</summary>
    private readonly object _swap = new();

    private GuardClient? _guard;
    private ApiServer? _api;
    private LogWindow? _logWindow;

    /// <summary>What the logon watch stopped, and so should start again when this session returns.</summary>
    private readonly SessionYield _yield = new();

    /// <summary>Drives <see cref="PollEngines"/>.</summary>
    private readonly DispatcherTimer _poll = new() { Interval = TimeSpan.FromSeconds(2) };

    /// <summary>True while a poll is under way. UI thread only.</summary>
    private bool _polling;

    /// <summary>Which of Ollama and Basalt were running at the last poll. UI thread only.</summary>
    private Engines _polled;

    /// <summary>Whether Basalt was up without a model at the last poll. UI thread only.</summary>
    private bool _basaltIdle;

    /// <summary>True while another session holds the physical console.</summary>
    private volatile bool _away;

    public MainWindow()
    {
        InitializeComponent();

        _config = ComfyConfig.Load(out var loadError);
        PurgeItem.IsChecked = _config.PurgeOutputsAndHistory;
        WatchLogonItem.IsChecked = _config.WatchForUserLogon;
        RefreshOutboundChecks();
        _server.Hooks = _hooks;
        _ollama = new OllamaManager(() => _config.ResolvedOllamaPath, _server.AppendExternalLog);
        _basalt = new BasaltManager(_config, _server.AppendExternalLog);
        _basaltUpdater = new BasaltUpdater(_config, _server.AppendExternalLog);

        // The guard's own log lines go through the same sink as everything else, so they appear
        // in the Logs window without any further plumbing.
        _guard = new GuardClient(_server.AppendExternalLog);
        _server.Guard = _guard;

        _server.StateChanged += OnServerStateChanged;
        SystemEvents.SessionSwitch += OnSessionSwitch;
        UpdateForState(_server.State);

        _poll.Tick += (_, _) => PollEngines();
        _poll.Start();
        PollEngines();

        StartApi();

        if (loadError != null)
        {
            Dispatcher.BeginInvoke(() => MessageBox.Show(
                loadError, "ComfyUI Tray", MessageBoxButton.OK, MessageBoxImage.Warning));
        }
    }

    private void Start_Click(object sender, RoutedEventArgs e) =>
        RunInBackground("Could not start ComfyUI", StartComfy);

    private void Stop_Click(object sender, RoutedEventArgs e) =>
        RunInBackground("Could not stop ComfyUI", () => StopByRequest(Engines.Comfy, StopComfy));

    private void Restart_Click(object sender, RoutedEventArgs e) =>
        RunInBackground("Could not restart ComfyUI", RestartComfy);

    /// <summary>
    /// Ollama and Basalt raise no events we could follow — either may have been started outside the
    /// tray — so their submenus are brought up to date each time the menu opens. Asking involves a
    /// loopback request, so it happens off the UI thread and the menu fills in a moment later.
    /// </summary>
    private async void ContextMenu_Opened(object sender, RoutedEventArgs e)
    {
        var (ollama, basalt) = await Task.Run(() => (_ollama.Status(), _basalt.Status())).ConfigureAwait(true);

        OllamaMenu.Header = $"Ollama ({ollama.State})";
        StartOllamaItem.IsEnabled = !ollama.Running;
        StopOllamaItem.IsEnabled = ollama.Running;
        RestartOllamaItem.IsEnabled = ollama.Running;

        BasaltMenu.Header = $"Basalt ({basalt.State})";
        StartBasaltItem.IsEnabled = !basalt.Running;
        StopBasaltItem.IsEnabled = basalt.Running;
        RestartBasaltItem.IsEnabled = basalt.Running;
        BasaltConsoleItem.IsEnabled = basalt.Running;
    }

    private void StartOllama_Click(object sender, RoutedEventArgs e) =>
        RunInBackground("Could not start Ollama", StartOllama);

    private void StopOllama_Click(object sender, RoutedEventArgs e) =>
        RunInBackground("Could not stop Ollama", () => StopByRequest(Engines.Ollama, _ollama.Stop));

    private void RestartOllama_Click(object sender, RoutedEventArgs e) =>
        RunInBackground("Could not restart Ollama", RestartOllama);

    private void StartBasalt_Click(object sender, RoutedEventArgs e) =>
        RunInBackground("Could not start Basalt", StartBasalt);

    private void StopBasalt_Click(object sender, RoutedEventArgs e) =>
        RunInBackground("Could not stop Basalt", () => StopByRequest(Engines.Basalt, _basalt.Stop));

    private void RestartBasalt_Click(object sender, RoutedEventArgs e) =>
        RunInBackground("Could not restart Basalt", RestartBasalt);

    /// <summary>Opens Basalt's own web page, which it serves on the same port as its API.</summary>
    private void BasaltConsole_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            using var process = Process.Start(
                new ProcessStartInfo($"http://127.0.0.1:{_config.BasaltPort}/") { UseShellExecute = true });
        }
        catch (Win32Exception ex)
        {
            MessageBox.Show(ex.Message, "Could not open the Basalt console",
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async void CheckBasalt_Click(object sender, RoutedEventArgs e) =>
        await RunUpdateAsync("Checking for updates...", async () =>
        {
            var update = await _basaltUpdater.CheckAsync().ConfigureAwait(false);
            return update.IsAvailable
                ? $"Basalt {update.Latest.Version} is available. You have {update.Installed}.\n\n" +
                  "Choose Upgrade Basalt from the tray menu to install it."
                : UpToDate(update);
        }).ConfigureAwait(true);

    private async void UpgradeBasalt_Click(object sender, RoutedEventArgs e) =>
        await RunUpdateAsync("Upgrading (see Logs)...", async () =>
        {
            var update = await _basaltUpdater.CheckAsync().ConfigureAwait(false);
            if (!update.IsAvailable)
            {
                return UpToDate(update);
            }

            await _basaltUpdater.PrepareAsync(update.Latest).ConfigureAwait(false);
            var restarted = SwitchBasalt(update.Latest);
            return $"Basalt was upgraded from {update.Installed} to {update.Latest.Version}" +
                (restarted ? " and restarted." : ".");
        }).ConfigureAwait(true);

    private static string UpToDate(BasaltUpdate update) => $"Basalt {update.Installed} is up to date.";

    /// <summary>
    /// Runs a check or an upgrade on a worker and shows how it went. Both items are disabled
    /// meanwhile, so only one can be under way; an upgrade takes minutes, so its item says so.
    /// </summary>
    private async Task RunUpdateAsync(string progress, Func<Task<string>> action)
    {
        var header = UpgradeBasaltItem.Header;
        CheckBasaltItem.IsEnabled = false;
        UpgradeBasaltItem.IsEnabled = false;
        UpgradeBasaltItem.Header = progress;

        string message;
        var icon = MessageBoxImage.Information;
        try
        {
            message = await Task.Run(action).ConfigureAwait(true);
        }
        catch (InvalidOperationException ex)
        {
            message = ex.Message;
            icon = MessageBoxImage.Error;
        }
        finally
        {
            UpgradeBasaltItem.Header = header;
            CheckBasaltItem.IsEnabled = true;
            UpgradeBasaltItem.IsEnabled = true;
        }

        MessageBox.Show(message, "Basalt", MessageBoxButton.OK, icon);
    }

    /// <summary>
    /// Runs an engine change on a worker, since stopping one can take several seconds, and shows a
    /// failure in a message box.
    /// </summary>
    private void RunInBackground(string failureTitle, Func<ApiStatus> action) =>
        _ = Task.Run(() =>
        {
            try
            {
                action();
            }
            catch (InvalidOperationException ex)
            {
                Dispatcher.BeginInvoke(() => MessageBox.Show(
                    ex.Message, failureTitle, MessageBoxButton.OK, MessageBoxImage.Error));
            }
        });

    // Basalt fills the GPU, so nothing else can have models loaded beside it. ComfyUI and Basalt can
    // both unload on request, so both stay running and starting one unloads the other. Ollama and
    // Basalt still stop each other. ComfyUI and Ollama coexist as they always have. Every start goes through the methods below, which hold _swap so that two starts cannot
    // interleave. They must be called from a worker, never the UI thread: they wait on the UI
    // thread to drive ComfyUI, so the UI thread waiting on _swap would deadlock.

    private ApiStatus StartComfy()
    {
        lock (_swap)
        {
            if (!_server.IsRunning)
            {
                _basalt.Unload();
            }

            var status = LaunchComfy(restart: false);
            _yield.Started(Engines.Comfy);
            return status;
        }
    }

    private ApiStatus RestartComfy()
    {
        lock (_swap)
        {
            _basalt.Unload();
            var status = LaunchComfy(restart: true);
            _yield.Started(Engines.Comfy);
            return status;
        }
    }

    private ApiStatus StartOllama()
    {
        lock (_swap)
        {
            if (!_ollama.IsRunning)
            {
                _ollama.EnsureLaunchable();
                _basalt.Stop();
            }

            var status = _ollama.Start();
            _yield.Started(Engines.Ollama);
            return status;
        }
    }

    private ApiStatus RestartOllama()
    {
        lock (_swap)
        {
            _ollama.EnsureLaunchable();
            _ollama.Stop();
            return RequireRestarted("Ollama", StartOllama());
        }
    }

    private ApiStatus StartBasalt()
    {
        lock (_swap)
        {
            if (!_basalt.IsRunning)
            {
                _basalt.EnsureLaunchable();
                UnloadComfy();
                _ollama.Stop();
            }

            var status = _basalt.Start();
            _yield.Started(Engines.Basalt);
            return status;
        }
    }

    /// <summary>
    /// Has ComfyUI give up the GPU, stopping it only if it will not. Basalt must not start before
    /// then: it loads a model straight away, and exits if that does not fit.
    /// </summary>
    private void UnloadComfy()
    {
        if (Dispatcher.Invoke(() => _server.ListenPort) is not { } port)
        {
            return;
        }

        if (ComfyMemory.Free(port, ComfyUnloadLimit))
        {
            _server.AppendExternalLog("[comfy-tray] ComfyUI's models are unloaded, making room for Basalt.");
            return;
        }

        _server.AppendExternalLog("[comfy-tray] ComfyUI did not free the GPU for Basalt, so it is being stopped.");
        StopComfy();
    }

    private ApiStatus RestartBasalt()
    {
        lock (_swap)
        {
            _basalt.EnsureLaunchable();
            _basalt.Stop();
            return RequireRestarted("Basalt", StartBasalt());
        }
    }

    /// <summary>
    /// Makes a prepared release the one in use, restarting Basalt if it was running. Holds
    /// <see cref="_swap"/> because the release's checks pass for a running Basalt.
    /// </summary>
    /// <returns>Whether Basalt was restarted.</returns>
    private bool SwitchBasalt(BasaltRelease release)
    {
        lock (_swap)
        {
            var running = _basalt.IsRunning;
            _basaltUpdater.Activate(release);
            if (!running)
            {
                return false;
            }

            try
            {
                RestartBasalt();
                return true;
            }
            catch (InvalidOperationException ex)
            {
                throw new InvalidOperationException(
                    $"Basalt {release.Version} was installed, but could not be restarted: {ex.Message}", ex);
            }
        }
    }

    /// <summary>
    /// A start that changed nothing means the old copy survived being stopped, which would
    /// otherwise look like a restart that worked.
    /// </summary>
    private static ApiStatus RequireRestarted(string engine, ApiStatus status) =>
        status.Changed
            ? status
            : throw new InvalidOperationException($"{engine} could not be stopped, so it was not restarted. See Logs.");

    /// <summary>Launches ComfyUI on the UI thread, where its state lives.</summary>
    private ApiStatus LaunchComfy(bool restart)
    {
        InvalidOperationException? failure = null;

        var status = Dispatcher.Invoke(() =>
        {
            if (_server.IsRunning && !restart)
            {
                return Snapshot(changed: false);
            }

            try
            {
                _server.Stop();
                _server.Start(_config);
            }
            catch (InvalidOperationException ex)
            {
                failure = ex;
                return Snapshot(changed: false);
            }

            return Snapshot(changed: true);
        });

        // Rethrown here rather than left to cross the dispatcher boundary, so callers reliably see
        // the exception type they turn into a message box or a 500.
        return failure is null ? status : throw failure;
    }

    private ApiStatus StopComfy() => Dispatcher.Invoke(() =>
    {
        if (!_server.IsRunning)
        {
            return Snapshot(changed: false);
        }

        _server.Stop();
        return Snapshot(changed: true);
    });

    /// <summary>
    /// Stops an engine because someone asked for it, as opposed to making room on the GPU, so it
    /// stays stopped even if the logon watch had meant to bring it back.
    /// </summary>
    private ApiStatus StopByRequest(Engines engine, Func<ApiStatus> stop)
    {
        lock (_swap)
        {
            var status = stop();
            _yield.Stopped(engine);
            return status;
        }
    }

    private void Purge_Click(object sender, RoutedEventArgs e)
    {
        var enabled = PurgeItem.IsChecked;
        _config.PurgeOutputsAndHistory = enabled;
        _config.TrySave(out _);
        _server.SetPurgeEnabled(enabled);
    }

    /// <summary>
    /// Ticks the mode the configuration currently holds. Cheap enough for the constructor,
    /// unlike <see cref="RefreshOutboundMenu"/>, which asks the guard how it is doing.
    /// </summary>
    private void RefreshOutboundChecks()
    {
        var mode = _config.Mode;
        OutboundAllowItem.IsChecked = mode == OutboundMode.None;
        OutboundEnvItem.IsChecked = mode == OutboundMode.EnvironmentOnly;
        OutboundFirewallItem.IsChecked = mode == OutboundMode.Firewall;
    }

    /// <summary>
    /// Brings the whole submenu up to date, including what the guard is actually doing. Driven
    /// from the submenu opening rather than a timer, so nothing is asked of the guard while
    /// nobody is looking.
    /// </summary>
    private void RefreshOutboundMenu()
    {
        RefreshOutboundChecks();

        var state = OutboundMenuState.For(
            _config.Mode,
            _guard?.Probe() ?? GuardAvailability.NotInstalled,
            _guard?.HasSession == true,
            _guard?.UnlockUntilUtc,
            DateTimeOffset.UtcNow,
            _guard?.Health);

        OutboundFirewallItem.IsEnabled = state.FirewallEnabled;
        UnlockItem.IsEnabled = state.UnlockEnabled;
        UnlockItem.Header = state.UnlockHeader;
        GuardStatusItem.Header = state.StatusHeader;
    }

    private void OutboundMenu_Opened(object sender, RoutedEventArgs e) => RefreshOutboundMenu();

    /// <summary>
    /// Chooses an outbound policy. The three items behave as a radio group, which WPF menus have
    /// no notion of, so the selection is rewritten from the configuration afterwards rather than
    /// left to the checkbox that was clicked.
    /// </summary>
    private void OutboundMode_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem item || item.Tag is not string tag ||
            !Enum.TryParse<OutboundMode>(tag, out var mode))
        {
            return;
        }

        _config.BlockOutboundNetwork = mode != OutboundMode.None;
        _config.EnforceWithFirewall = mode == OutboundMode.Firewall;
        _config.TrySave(out _);

        var restartNeeded = _server.SetOutboundMode(mode);
        RefreshOutboundMenu();

        if (mode == OutboundMode.Firewall &&
            _guard?.Availability is not GuardAvailability.Connected)
        {
            MessageBox.Show(
                "Firewall enforcement needs the ComfyTray Guard service, which is not " +
                $"available ({GuardStatusItem.Header}).\n\n" +
                "Run the ComfyTray installer again and tick the firewall guard. Until then " +
                "ComfyUI is launched with best-effort blocking: environment variables that " +
                "most Python libraries honour, but which a custom node using a raw socket " +
                "can ignore.",
                "ComfyUI Tray", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        if (restartNeeded && _server.State == ComfyState.Running)
        {
            MessageBox.Show(
                "The new setting is saved, but the environment ComfyUI was launched with " +
                "cannot be changed while it runs.\n\n" +
                "Restart ComfyUI from the tray menu to apply it fully.",
                "ComfyUI Tray", MessageBoxButton.OK, MessageBoxImage.Information);
        }
    }

    /// <summary>
    /// Lifts blocking for a while, or puts it back if it is already lifted. The same item does
    /// both, because while blocking is lifted the only thing anyone wants from it is to end that.
    /// </summary>
    private void Unlock_Click(object sender, RoutedEventArgs e)
    {
        if (_guard is null)
        {
            return;
        }

        if (_guard.UnlockUntilUtc is { } until && until > DateTimeOffset.UtcNow)
        {
            _guard.TryRearm();
        }
        else
        {
            _guard.TryUnlock(OutboundMenuState.UnlockDuration);
        }

        RefreshOutboundMenu();
    }

    private void WatchLogon_Click(object sender, RoutedEventArgs e)
    {
        var enabled = WatchLogonItem.IsChecked;
        _config.WatchForUserLogon = enabled;
        _config.TrySave(out _);
        if (!enabled)
        {
            // Don't let a reconnect later resurrect engines the watch is no longer minding.
            _yield.Clear();
        }
    }

    /// <summary>
    /// Yields the GPU to whoever takes the physical console, and takes it back afterwards. Fired on
    /// the SystemEvents hidden-window thread; stopping an engine can take seconds, so a worker does it.
    /// </summary>
    private void OnSessionSwitch(object sender, SessionSwitchEventArgs e)
    {
        switch (e.Reason)
        {
            case SessionSwitchReason.ConsoleDisconnect:
                _away = true;
                break;

            case SessionSwitchReason.ConsoleConnect:
                _away = false;
                break;

            default:
                return;
        }

        _ = Task.Run(FollowSession);
    }

    /// <summary>
    /// Brings the engines into line with who has the console. It goes by where things stand once it
    /// holds the lock, not by the event that queued it, so switching away and straight back cannot
    /// leave the engines in the wrong state whichever worker runs last.
    /// </summary>
    private void FollowSession()
    {
        lock (_swap)
        {
            if (!_config.WatchForUserLogon)
            {
                return;
            }

            if (_away)
            {
                YieldEngine(Engines.Comfy, StopComfy);
                YieldEngine(Engines.Ollama, _ollama.Stop);
                YieldEngine(Engines.Basalt, _basalt.Stop);
                return;
            }

            var engines = _yield.Take();
            ResumeEngine(engines, Engines.Comfy, StartComfy);
            ResumeEngine(engines, Engines.Ollama, StartOllama);
            ResumeEngine(engines, Engines.Basalt, StartBasalt);
        }
    }

    private void YieldEngine(Engines engine, Func<ApiStatus> stop)
    {
        if (stop().Changed)
        {
            _yield.Yielded(engine);
            _server.AppendExternalLog($"[comfy-tray] stopped {engine}: another user has the console.");
        }
    }

    private void ResumeEngine(Engines yielded, Engines engine, Func<ApiStatus> start)
    {
        if (!yielded.HasFlag(engine))
        {
            return;
        }

        try
        {
            start();
        }
        catch (InvalidOperationException ex)
        {
            // Logged only; don't pop a modal on return.
            _server.AppendExternalLog($"[comfy-tray] could not restart {engine}: {ex.Message}");
        }
    }

    /// <summary>
    /// Edits the before-start/after-stop hook commands. The dialog updates <see cref="_hooks"/>
    /// in place and persists it, so the server manager — which holds the same instance — picks
    /// up the change on its next start or stop.
    /// </summary>
    private void Configuration_Click(object sender, RoutedEventArgs e) =>
        _ = new ConfigWindow(_hooks).ShowDialog();

    private void Logs_Click(object sender, RoutedEventArgs e)
    {
        if (_logWindow != null)
        {
            _logWindow.Activate();
            return;
        }

        _logWindow = new LogWindow(_server);
        _logWindow.Closed += (_, _) => _logWindow = null;
        _logWindow.Show();
    }

    /// <summary>
    /// Brings the REST API up, unless the config has it switched off. Its address is logged rather
    /// than shown, since there is no configuration UI for it to appear in.
    /// </summary>
    private void StartApi()
    {
        if (!_config.ApiEnabled)
        {
            return;
        }

        var api = new ApiServer(_config.ApiHost, _config.ApiPort, this, _server.AppendExternalLog);
        if (!api.Start())
        {
            api.Dispose();
            return;
        }

        _api = api;
        _server.AppendExternalLog($"[comfy-tray] REST API listening on {api.Url}");
    }

    // The REST API drives the same code the menu items do, so an HTTP start is indistinguishable
    // from a click: the icon turns green, the menu items re-enable, and the hooks run. Each call
    // arrives on an API worker thread, and whatever touches ComfyUI is marshalled onto the UI
    // thread. That cannot deadlock — the UI thread never blocks waiting on the API or on _swap, and
    // ApiServer.Dispose does not join its workers.

    ApiStatus IApiActions.Start() => StartComfy();

    ApiStatus IApiActions.Stop() => StopByRequest(Engines.Comfy, StopComfy);

    ApiStatus IApiActions.Status() => Dispatcher.Invoke(() => Snapshot(changed: false));

    ApiStatus IApiActions.StartOllama() => StartOllama();

    ApiStatus IApiActions.StopOllama() => StopByRequest(Engines.Ollama, _ollama.Stop);

    ApiStatus IApiActions.OllamaStatus() => _ollama.Status();

    ApiStatus IApiActions.StartBasalt() => StartBasalt();

    ApiStatus IApiActions.StopBasalt() => StopByRequest(Engines.Basalt, _basalt.Stop);

    ApiStatus IApiActions.BasaltStatus() => _basalt.Status();

    private ApiStatus Snapshot(bool changed) => new()
    {
        Running = _server.IsRunning,
        Pid = _server.ProcessId,
        Port = _server.ListenPort,
        UptimeSeconds = _server.StartedUtc is { } started
            ? Math.Round((DateTimeOffset.UtcNow - started).TotalSeconds, 1)
            : null,
        Changed = changed,
    };

    private void OnServerStateChanged(object? sender, ComfyState state) =>
        Dispatcher.BeginInvoke(() => UpdateForState(state));

    private void UpdateForState(ComfyState state)
    {
        var running = state == ComfyState.Running;
        UpdateIcon();
        ComfyMenu.Header = running ? "ComfyUI (running)" : "ComfyUI (stopped)";
        StartItem.IsEnabled = !running;
        StopItem.IsEnabled = running;
        RestartItem.IsEnabled = running;
    }

    /// <summary>
    /// Keeps the icon in step with Ollama and Basalt, which can come and go without the tray's
    /// help. Off the UI thread, because looking can wait for an engine that is being stopped.
    /// </summary>
    private async void PollEngines()
    {
        if (_polling)
        {
            return;
        }

        _polling = true;
        try
        {
            var (ollama, basalt) = await Task.Run(() => (_ollama.IsRunning, _basalt.Status())).ConfigureAwait(true);
            _polled = (ollama ? Engines.Ollama : Engines.None) | (basalt.Running ? Engines.Basalt : Engines.None);
            _basaltIdle = basalt.State == BasaltLaunch.Describe(BasaltState.Idle);
            UpdateIcon();
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
        {
            // The process list could not be read. Leave the icon alone until the next poll.
        }
        finally
        {
            _polling = false;
        }
    }

    /// <summary>Shows what is running. Sets only what has changed, so polling does not redraw the icon.</summary>
    private void UpdateIcon()
    {
        var running = _polled | (_server.State == ComfyState.Running ? Engines.Comfy : Engines.None);

        var icon = TrayStatus.IconFor(running, _basaltIdle) switch
        {
            Engines.Comfy => ComfyIcon,
            Engines.Ollama => OllamaIcon,
            Engines.Basalt => BasaltIcon,
            _ => RedIcon,
        };
        if (TrayIcon.IconSource != icon)
        {
            TrayIcon.IconSource = icon;
        }

        var toolTip = TrayStatus.ToolTip(running);
        if (TrayIcon.ToolTipText != toolTip)
        {
            TrayIcon.ToolTipText = toolTip;
        }
    }

    private static BitmapImage LoadIcon(string name) => new(new Uri($"pack://application:,,,/icons/{name}.ico"));

    private void About_Click(object sender, RoutedEventArgs e)
    {
        var version = Assembly.GetExecutingAssembly()
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "dev";
        Dispatcher.BeginInvoke(() =>
            MessageBox.Show(
                $"ComfyUI Tray v{version}\n\n" +
                "Runs the ComfyUI server headless in the background.\n\n" +
                $"Config: {ComfyConfig.ConfigPath}\n\n" +
                (_api is null
                    ? "REST API: off (set \"ApiEnabled\" in the config file to turn it on).\n\n"
                    : $"REST API: {_api.Url} — /api/status, /api/start, /api/stop, " +
                      "and the same under /api/ollama/ and /api/basalt/.\n" +
                      "Reaching it from another machine needs an inbound firewall rule, which this " +
                      "per-user install cannot add. From an elevated prompt:\n\n" +
                      "netsh advfirewall firewall add rule name=\"ComfyTray API\" dir=in " +
                      "action=allow program=\"%LocalAppData%\\Programs\\ComfyTray\\ComfyTray.exe\" enable=yes\n\n") +
                $"Basalt: listens on {_config.BasaltHost}:{_config.BasaltPort} with no API key. It and ComfyUI " +
                "can both run, taking turns with the GPU; it and Ollama stop each other. To reach it from " +
                "another machine, from an elevated prompt:\n\n" +
                "netsh advfirewall firewall add rule name=\"Basalt API\" dir=in action=allow " +
                $"protocol=TCP localport={_config.BasaltPort} profile=private remoteip=localsubnet\n\n" +
                "Firewall enforcement uses the ComfyTray Guard service, which removes its rules " +
                "when ComfyUI stops. If rules are ever left behind — after a crash, say — clear " +
                "them from an elevated prompt with:\n\n" +
                "netsh advfirewall firewall delete rule group=\"ComfyTrayGuard\"",
                "About ComfyUI Tray",
                MessageBoxButton.OK,
                MessageBoxImage.Information));
    }

    private void Exit_Click(object sender, RoutedEventArgs e)
    {
        // SystemEvents holds a static event; unsubscribe so the window isn't leaked.
        SystemEvents.SessionSwitch -= OnSessionSwitch;

        _poll.Stop();

        // Before the server goes down, so a request arriving mid-shutdown cannot restart it.
        _api?.Dispose();
        _api = null;

        _server.Stop();
        _basalt.Dispose();

        // After Stop, which has already ended the session cleanly. This is the backstop for the
        // case where there was no server running but a session somehow survived.
        _guard?.Dispose();
        _guard = null;

        _server.Dispose();
        Application.Current.Shutdown();
    }

    private void TrayIcon_LeftClick(object sender, RoutedEventArgs e)
    {
        if (TrayIcon?.ContextMenu != null)
        {
            TrayIcon.ContextMenu.IsOpen = true;
        }
    }
}
