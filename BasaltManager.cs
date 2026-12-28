using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace ComfyTray;

/// <summary>
/// Starts and stops Basalt, a console-only LLM server with no tray app or service of its own.
///
/// <para>
/// The tray owns the copy it starts: hidden, its output in the Logs window, and held in a job
/// object so that it goes when the tray does. That matters because the process holding the GPU is
/// a great-grandchild (basalt → python → python → basalt), easily orphaned. A copy started some
/// other way, by <c>start-basalt.cmd</c> say, is still seen and can still be stopped.
/// </para>
///
/// <para>
/// Safe to call from any thread, but <see cref="Status"/> makes a loopback request and
/// <see cref="Stop"/> waits for processes to exit, so neither belongs on the UI thread.
/// </para>
/// </summary>
internal sealed class BasaltManager : IDisposable
{
    private const string ProcessName = "basalt";

    private static readonly TimeSpan ExitWait = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(1);

    private static readonly HttpClient Http =
        new(new SocketsHttpHandler { UseProxy = false }) { Timeout = TimeSpan.FromSeconds(2) };

    private static readonly TimeSpan UnloadLimit = TimeSpan.FromSeconds(10);

    /// <summary>Unloading answers only once it is done, so it is limited by <see cref="UnloadLimit"/> instead.</summary>
    private static readonly HttpClient UnloadHttp =
        new(new SocketsHttpHandler { UseProxy = false }) { Timeout = Timeout.InfiniteTimeSpan };

    private readonly object _gate = new();
    private readonly ComfyConfig _config;
    private readonly Action<string> _log;

    private Process? _process;
    private JobObject? _job;
    private int _port;

    /// <summary>Counts launches, so a readiness check can tell its own run from a later one.</summary>
    private int _run;

    /// <param name="config">Read on each start, for the folder and address.</param>
    /// <param name="log">Sink for the tray's log, shown in the Logs window.</param>
    public BasaltManager(ComfyConfig config, Action<string> log)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(log);
        _config = config;
        _log = log;
    }

    /// <summary>True when any Basalt process is up, whether or not its model has loaded.</summary>
    public bool IsRunning
    {
        get
        {
            lock (_gate)
            {
                return FindPrimaryLocked() is not null;
            }
        }
    }

    /// <summary>Reports the current state, asking Basalt itself how far it has got.</summary>
    public ApiStatus Status()
    {
        (int Pid, double? Uptime)? primary;
        int port;
        lock (_gate)
        {
            primary = FindPrimaryLocked();
            port = _process is null ? _config.BasaltPort : _port;
        }

        if (primary is not { } found)
        {
            return Describe(BasaltState.Stopped, null, null, null, changed: false);
        }

        // A process that is not answering yet is still on its way up.
        var state = Probe(port) ?? BasaltState.Starting;
        return Describe(state, found.Pid, port, found.Uptime, changed: false);
    }

    /// <summary>
    /// Checks that there is something to launch, so a caller can find out before it stops
    /// anything else to make room.
    /// </summary>
    /// <returns>The path to <c>basalt.exe</c>.</returns>
    /// <exception cref="InvalidOperationException">Basalt or its settings file is missing.</exception>
    public string EnsureLaunchable()
    {
        var directory = _config.ResolvedBasaltDirectory;
        var exe = BasaltLaunch.FindExecutable(directory);
        if (exe is null)
        {
            throw Failure(
                $"Basalt was not found under {directory}. Set \"BasaltDirectory\" in {ComfyConfig.ConfigPath}.");
        }

        var settings = BasaltLaunch.ConfigFile(directory);
        return File.Exists(settings) ? exe : throw Failure($"Basalt's settings file is missing: {settings}");
    }

    /// <summary>
    /// Launches Basalt unless it is already running. Returns as soon as the process exists; the
    /// model takes a while longer, which <see cref="Status"/> reports.
    /// </summary>
    /// <exception cref="InvalidOperationException">Basalt is missing or would not launch.</exception>
    public ApiStatus Start()
    {
        lock (_gate)
        {
            if (FindPrimaryLocked() is null)
            {
                return LaunchLocked();
            }

            if (_process is null)
            {
                _log(
                    "[comfy-tray] Basalt is already running but was not started by the tray, so it may " +
                    "not be listening on the network. Stop and start it from the tray to be sure.");
            }
        }

        return Status();
    }

    private ApiStatus LaunchLocked()
    {
        var exe = EnsureLaunchable();
        var directory = _config.ResolvedBasaltDirectory;
        var port = _config.BasaltPort;

        var psi = new ProcessStartInfo
        {
            FileName = exe,
            WorkingDirectory = directory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };

        foreach (var argument in BasaltLaunch.BuildArguments(
            directory, _config.BasaltHost, port, _config.BasaltIdleUnloadMinutes))
        {
            psi.ArgumentList.Add(argument);
        }

        var process = new Process { StartInfo = psi, EnableRaisingEvents = true };
        process.OutputDataReceived += OnOutput;
        process.ErrorDataReceived += OnOutput;
        process.Exited += OnExited;

        try
        {
            process.Start();
        }
        catch (Win32Exception ex)
        {
            process.Dispose();
            throw Failure($"Could not start Basalt: {ex.Message}", ex);
        }

        // The gate is held, so an immediate exit cannot be handled before these are set.
        _process = process;
        _port = port;
        _job = Contain(process);
        var run = ++_run;
        var pid = process.Id;

        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        _log($"[comfy-tray] Started Basalt ({exe}) on {_config.BasaltHost}:{port}; loading its model.");
        _ = Task.Run(() => ReportWhenReadyAsync(run, port));
        return Describe(BasaltState.Starting, pid, port, 0, changed: true);
    }

    /// <summary>
    /// Has Basalt free the GPU while staying up; its next request loads a model again. Best effort:
    /// one that is answering a request keeps its model, and unloads when idle.
    /// </summary>
    public void Unload()
    {
        var before = Status();
        if (before.Port is not { } port || before.State == BasaltLaunch.Describe(BasaltState.Idle))
        {
            return;
        }

        try
        {
            using var limit = new CancellationTokenSource(UnloadLimit);
            using var request = new HttpRequestMessage(HttpMethod.Post, new Uri($"http://127.0.0.1:{port}/v1/unload"))
            {
                Content = new StringContent("{}", Encoding.UTF8, "application/json"),
            };
            using var response = UnloadHttp.Send(request, limit.Token);
            _log(response.IsSuccessStatusCode
                ? "[comfy-tray] Unloaded Basalt's model, making room for ComfyUI."
                : $"[comfy-tray] Basalt kept its model (HTTP {(int)response.StatusCode}); it may be answering a request.");
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException)
        {
            _log($"[comfy-tray] Could not unload Basalt's model: {ex.Message}");
        }
    }

    /// <summary>Stops every Basalt process, whoever started it.</summary>
    public ApiStatus Stop()
    {
        lock (_gate)
        {
            if (FindPrimaryLocked() is null)
            {
                return Describe(BasaltState.Stopped, null, null, null, changed: false);
            }

            StopOwnedLocked();
            foreach (var process in Process.GetProcessesByName(ProcessName))
            {
                using (process)
                {
                    KillTree(process);
                }
            }

            if (FindPrimaryLocked() is { } survivor)
            {
                _log($"[comfy-tray] Basalt is still running (pid {survivor.Pid}).");
                return Describe(BasaltState.Running, survivor.Pid, _config.BasaltPort, survivor.Uptime, changed: false);
            }

            _log("[comfy-tray] Stopped Basalt.");
            return Describe(BasaltState.Stopped, null, null, null, changed: true);
        }
    }

    /// <summary>Stops the copy the tray started, leaving any other alone.</summary>
    public void Dispose()
    {
        lock (_gate)
        {
            StopOwnedLocked();
        }
    }

    private void StopOwnedLocked()
    {
        var process = _process;
        var job = _job;

        // Cleared first, so OnExited knows this exit was asked for.
        _process = null;
        _job = null;

        if (process is not null)
        {
            KillTree(process);
            process.Dispose();
        }

        // Kill-on-close: takes anything the tree kill missed.
        job?.Dispose();
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Design", "CA1031:DoNotCatchGeneralExceptionTypes",
        Justification = "A process that exits, or belongs to another user, between enumeration and kill is not an error.")]
    private void KillTree(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                process.WaitForExit(ExitWait);
            }
        }
        catch (Exception ex)
        {
            _log($"[comfy-tray] Could not end a Basalt process: {ex.Message}");
        }
    }

    /// <summary>
    /// Ties the process tree to the tray's lifetime. Losing this is survivable — Stop still kills
    /// the tree — so it is logged rather than failing the launch.
    /// </summary>
    private JobObject? Contain(Process process)
    {
        JobObject? job = null;
        try
        {
            job = new JobObject(killOnClose: true);
            job.Assign(process);
            return job;
        }
        catch (InvalidOperationException ex)
        {
            job?.Dispose();
            _log($"[comfy-tray] Basalt may outlive the tray if the tray crashes: {ex.Message}");
            return null;
        }
    }

    private void OnOutput(object sender, DataReceivedEventArgs e)
    {
        if (e.Data != null)
        {
            _log("[basalt] " + e.Data);
        }
    }

    private void OnExited(object? sender, EventArgs e)
    {
        lock (_gate)
        {
            // Not ours any more: Stop() has dealt with it, or a newer run has replaced it.
            if (_process is null || !ReferenceEquals(sender, _process))
            {
                return;
            }

            _log($"[comfy-tray] Basalt exited unexpectedly (exit code {_process.ExitCode}).");
            _process.Dispose();
            _process = null;
            _job?.Dispose();
            _job = null;
        }
    }

    /// <summary>Follows a launch until the model has loaded, or that run is over.</summary>
    private async Task ReportWhenReadyAsync(int run, int port)
    {
        var elapsed = Stopwatch.StartNew();
        while (true)
        {
            await Task.Delay(PollInterval).ConfigureAwait(false);

            lock (_gate)
            {
                if (_process is null || run != _run)
                {
                    return;
                }
            }

            if (Probe(port) == BasaltState.Running)
            {
                _log($"[comfy-tray] Basalt is ready after {elapsed.Elapsed.TotalSeconds:F0}s.");
                return;
            }
        }
    }

    /// <summary>Asks Basalt how it is doing, or null if nothing that looks like Basalt answered.</summary>
    private static BasaltState? Probe(int port)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri($"http://127.0.0.1:{port}/health"));
            using var response = Http.Send(request);
            using var reader = new StreamReader(response.Content.ReadAsStream());
            return BasaltLaunch.ParseHealth((int)response.StatusCode, reader.ReadToEnd());
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException)
        {
            return null;
        }
    }

    /// <summary>The process that stands for the whole: ours if we started it, otherwise any there is.</summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Design", "CA1031:DoNotCatchGeneralExceptionTypes",
        Justification = "HasExited and StartTime throw for processes we may not query; uptime is optional.")]
    private (int Pid, double? Uptime)? FindPrimaryLocked()
    {
        if (_process is { HasExited: false } own)
        {
            return (own.Id, Uptime(own));
        }

        var processes = Process.GetProcessesByName(ProcessName);
        try
        {
            var other = processes.FirstOrDefault(p => !HasExited(p));
            return other is null ? null : (other.Id, Uptime(other));
        }
        finally
        {
            foreach (var process in processes)
            {
                process.Dispose();
            }
        }

        static bool HasExited(Process process)
        {
            try
            {
                return process.HasExited;
            }
            catch (Exception)
            {
                return false;
            }
        }

        static double? Uptime(Process process)
        {
            try
            {
                return Math.Round((DateTime.Now - process.StartTime).TotalSeconds, 1);
            }
            catch (Exception)
            {
                return null;
            }
        }
    }

    private InvalidOperationException Failure(string message, Exception? inner = null)
    {
        _log("[comfy-tray] " + message);
        return new InvalidOperationException(message, inner);
    }

    private static ApiStatus Describe(BasaltState state, int? pid, int? port, double? uptime, bool changed) => new()
    {
        Running = state != BasaltState.Stopped,
        State = BasaltLaunch.Describe(state),
        Pid = pid,
        Port = port,
        UptimeSeconds = uptime,
        Changed = changed,
    };
}
