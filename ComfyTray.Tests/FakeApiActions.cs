using System;
using ComfyTray;

namespace ComfyTray.Tests;

/// <summary>
/// Stands in for the tray window behind the REST API. Records what was asked of it and lets a
/// test dictate the state that comes back, so the routing and transport can be pinned without a
/// ComfyUI process or a WPF dispatcher anywhere in sight.
/// </summary>
internal sealed class FakeApiActions : IApiActions
{
    public int StartCalls { get; private set; }

    public int StopCalls { get; private set; }

    public int StatusCalls { get; private set; }

    public bool Running { get; set; }

    /// <summary>When set, <see cref="Start"/> throws it — the shape of a launch that failed.</summary>
    public InvalidOperationException? StartFailure { get; set; }

    public ApiStatus Start()
    {
        StartCalls++;
        if (StartFailure != null)
        {
            throw StartFailure;
        }

        var changed = !Running;
        Running = true;
        return Snapshot(changed);
    }

    public ApiStatus Stop()
    {
        StopCalls++;
        var changed = Running;
        Running = false;
        return Snapshot(changed);
    }

    public ApiStatus Status()
    {
        StatusCalls++;
        return Snapshot(changed: false);
    }

    public bool OllamaRunning { get; set; }

    public int OllamaStartCalls { get; private set; }

    public int OllamaStopCalls { get; private set; }

    public InvalidOperationException? OllamaStartFailure { get; set; }

    public ApiStatus StartOllama()
    {
        OllamaStartCalls++;
        if (OllamaStartFailure != null)
        {
            throw OllamaStartFailure;
        }

        var changed = !OllamaRunning;
        OllamaRunning = true;
        return OllamaSnapshot(changed);
    }

    public ApiStatus StopOllama()
    {
        OllamaStopCalls++;
        var changed = OllamaRunning;
        OllamaRunning = false;
        return OllamaSnapshot(changed);
    }

    public ApiStatus OllamaStatus() => OllamaSnapshot(changed: false);

    private ApiStatus OllamaSnapshot(bool changed) => new()
    {
        Running = OllamaRunning,
        Pid = OllamaRunning ? 9876 : null,
        UptimeSeconds = OllamaRunning ? 3.0 : null,
        Changed = changed,
    };

    private ApiStatus Snapshot(bool changed) => new()
    {
        Running = Running,
        Pid = Running ? 4321 : null,
        Port = Running ? 8000 : null,
        UptimeSeconds = Running ? 12.5 : null,
        Changed = changed,
    };
}
