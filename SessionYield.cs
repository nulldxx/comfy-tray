using System;

namespace ComfyTray;

/// <summary>The engines the tray runs, all of which want the GPU.</summary>
[Flags]
internal enum Engines
{
    None = 0,
    Comfy = 1,
    Ollama = 2,
    Basalt = 4,
}

/// <summary>
/// Remembers which engines the logon watch stopped for another user, and so which to start again
/// afterwards. Anything asked for in the meantime wins over what would have been restored. Safe to
/// call from any thread.
/// </summary>
internal sealed class SessionYield
{
    private readonly object _gate = new();
    private Engines _pending;

    /// <summary>The watch stopped this engine, so it is owed a restart.</summary>
    public void Yielded(Engines engine)
    {
        lock (_gate)
        {
            _pending |= engine;
        }
    }

    /// <summary>
    /// This engine was started, so it needs no restoring, and neither does anything it cannot run
    /// beside: restoring that would stop it again.
    /// </summary>
    public void Started(Engines engine)
    {
        var conflicts = engine switch
        {
            Engines.Basalt => Engines.Ollama,
            Engines.Ollama => Engines.Basalt,
            _ => Engines.None,
        };
        lock (_gate)
        {
            _pending &= ~(engine | conflicts);
        }
    }

    /// <summary>Someone asked for this engine to stop, so it should stay stopped.</summary>
    public void Stopped(Engines engine)
    {
        lock (_gate)
        {
            _pending &= ~engine;
        }
    }

    /// <summary>Forgets everything.</summary>
    public void Clear() => Take();

    /// <summary>Returns the engines to start again, and forgets them.</summary>
    public Engines Take()
    {
        lock (_gate)
        {
            var pending = _pending;
            _pending = Engines.None;
            return pending;
        }
    }
}
