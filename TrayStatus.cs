using System.Linq;

namespace ComfyTray;

/// <summary>What the tray icon says about the engines: which one to show, and the tooltip.</summary>
internal static class TrayStatus
{
    /// <summary>
    /// The engine whose initial goes on the icon, or none for the red one. There is room for only
    /// one letter, and engines can run together. Ollama gives way, because its app often sits idle
    /// in the background. Between ComfyUI and Basalt it is whichever can have the GPU: Basalt
    /// unless it has no model loaded. The tooltip names everything.
    /// </summary>
    public static Engines IconFor(Engines running, bool basaltIdle) =>
        running.HasFlag(Engines.Basalt) && !(basaltIdle && running.HasFlag(Engines.Comfy)) ? Engines.Basalt
        : running.HasFlag(Engines.Comfy) ? Engines.Comfy
        : running & Engines.Ollama;

    /// <summary>Names every running engine.</summary>
    public static string ToolTip(Engines running)
    {
        var names = new[]
        {
            (Engine: Engines.Comfy, Name: "ComfyUI"),
            (Engine: Engines.Ollama, Name: "Ollama"),
            (Engine: Engines.Basalt, Name: "Basalt"),
        }.Where(e => running.HasFlag(e.Engine)).Select(e => e.Name).ToList();

        return names.Count == 0 ? "Nothing running" : $"Running: {string.Join(", ", names)}";
    }
}
