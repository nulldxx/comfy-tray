using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;

namespace ComfyTray;

/// <summary>
/// Starts and stops Ollama by way of its own tray app (<c>ollama app.exe</c>), which in turn runs
/// the <c>ollama.exe serve</c> server and its model runners.
///
/// <para>
/// Unlike ComfyUI, Ollama is not a child of the tray: it may already be running because Windows
/// started it at logon, or because the user launched it themselves. So its state is read from the
/// process table every time rather than tracked, and stopping it means finding its processes by
/// name rather than killing a handle we hold. Safe to call from any thread.
/// </para>
/// </summary>
internal sealed class OllamaManager
{
    /// <summary>The tray app's process name — the exe name without its extension.</summary>
    private const string AppProcessName = "ollama app";

    /// <summary>The server and its model runners, which the tray app spawns.</summary>
    private const string ServerProcessName = "ollama";

    private static readonly TimeSpan ExitWait = TimeSpan.FromSeconds(5);

    private readonly object _gate = new();
    private readonly Func<string> _appPath;
    private readonly Action<string> _log;

    /// <param name="appPath">Path to <c>ollama app.exe</c>, read on each start so a config edit takes effect.</param>
    /// <param name="log">Sink for the tray's log, shown in the Logs window.</param>
    public OllamaManager(Func<string> appPath, Action<string> log)
    {
        ArgumentNullException.ThrowIfNull(appPath);
        ArgumentNullException.ThrowIfNull(log);
        _appPath = appPath;
        _log = log;
    }

    /// <summary>
    /// True when either the tray app or the server is up. The server alone counts: started from a
    /// terminal with <c>ollama serve</c>, it is still Ollama answering on its port.
    /// </summary>
    public bool IsRunning => Status().Running;

    /// <summary>Reports the current state without changing it.</summary>
    public ApiStatus Status()
    {
        lock (_gate)
        {
            return Snapshot(changed: false);
        }
    }

    /// <summary>
    /// Checks that there is something to launch, so a caller can find out before it stops
    /// anything else to make room.
    /// </summary>
    /// <returns>The path to the app.</returns>
    /// <exception cref="InvalidOperationException">The app is missing.</exception>
    public string EnsureLaunchable()
    {
        var path = _appPath();
        if (File.Exists(path))
        {
            return path;
        }

        var missing = $"Ollama was not found at {path}. Set \"OllamaPath\" in {ComfyConfig.ConfigPath}.";
        _log("[comfy-tray] " + missing);
        throw new InvalidOperationException(missing);
    }

    /// <summary>Launches the Ollama tray app unless Ollama is already running.</summary>
    /// <exception cref="InvalidOperationException">The app is missing or would not launch.</exception>
    public ApiStatus Start()
    {
        lock (_gate)
        {
            if (Snapshot(changed: false).Running)
            {
                return Snapshot(changed: false);
            }

            var path = EnsureLaunchable();

            try
            {
                // Shell-executed and not redirected: Ollama's tray app is a GUI program with a
                // life of its own, and should outlive ComfyTray rather than be tied to it.
                // "--hide" is Ollama's own start-hidden switch (app/cmd/app/app.go): it comes up
                // in the notification area only, without opening its window.
                using var process = Process.Start(new ProcessStartInfo(path, "--hide")
                {
                    UseShellExecute = true,
                    WorkingDirectory = Path.GetDirectoryName(path) ?? string.Empty,
                });
            }
            catch (Win32Exception ex)
            {
                var failed = $"Could not start Ollama: {ex.Message}";
                _log("[comfy-tray] " + failed);
                throw new InvalidOperationException(failed, ex);
            }

            _log($"[comfy-tray] Started Ollama ({path}).");
            return Snapshot(changed: true);
        }
    }

    /// <summary>
    /// Stops the tray app first, so it cannot respawn the server, then the server and any model
    /// runners still alive. Ollama has no polite shutdown request, so this is a kill — the same
    /// thing "Quit Ollama" from its own tray menu amounts to.
    /// </summary>
    public ApiStatus Stop()
    {
        lock (_gate)
        {
            if (!Snapshot(changed: false).Running)
            {
                return Snapshot(changed: false);
            }

            var killed = KillAll(AppProcessName) + KillAll(ServerProcessName);
            _log($"[comfy-tray] Stopped Ollama ({killed} process(es) ended).");
            return Snapshot(changed: true);
        }
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Design", "CA1031:DoNotCatchGeneralExceptionTypes",
        Justification = "A process that exits, or belongs to another user, between enumeration and kill is not an error.")]
    private int KillAll(string name)
    {
        var count = 0;
        foreach (var process in Process.GetProcessesByName(name))
        {
            using (process)
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                    process.WaitForExit(ExitWait);
                    count++;
                }
                catch (Exception ex)
                {
                    _log($"[comfy-tray] Could not end {name} (pid {process.Id}): {ex.Message}");
                }
            }
        }

        return count;
    }

    /// <summary>
    /// Describes whichever Ollama process best stands for the whole: the tray app if there is one,
    /// otherwise the server. Port is left null — Ollama's is set by its own <c>OLLAMA_HOST</c>,
    /// which the tray has no reliable view of.
    /// </summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Design", "CA1031:DoNotCatchGeneralExceptionTypes",
        Justification = "StartTime throws for processes we may not query; uptime is optional.")]
    private static ApiStatus Snapshot(bool changed)
    {
        var processes = Process.GetProcessesByName(AppProcessName)
            .Concat(Process.GetProcessesByName(ServerProcessName))
            .ToList();
        try
        {
            var primary = processes.FirstOrDefault(p => !HasExited(p));
            if (primary is null)
            {
                return new ApiStatus { Changed = changed };
            }

            double? uptime = null;
            try
            {
                uptime = Math.Round((DateTime.Now - primary.StartTime).TotalSeconds, 1);
            }
            catch (Exception)
            {
                // Leave uptime null.
            }

            return new ApiStatus
            {
                Running = true,
                Pid = primary.Id,
                UptimeSeconds = uptime,
                Changed = changed,
            };
        }
        finally
        {
            foreach (var process in processes)
            {
                process.Dispose();
            }
        }
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Design", "CA1031:DoNotCatchGeneralExceptionTypes",
        Justification = "A process we cannot open is still a process that exists.")]
    private static bool HasExited(Process process)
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
}
