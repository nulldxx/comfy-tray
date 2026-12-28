using Xunit;

namespace ComfyTray.Tests;

public class TrayStatusTests
{
    [Theory]
    [InlineData(Engines.None, Engines.None, "Nothing running")]
    [InlineData(Engines.Comfy, Engines.Comfy, "Running: ComfyUI")]
    [InlineData(Engines.Ollama, Engines.Ollama, "Running: Ollama")]
    [InlineData(Engines.Basalt, Engines.Basalt, "Running: Basalt")]
    [InlineData(Engines.Comfy | Engines.Ollama, Engines.Comfy, "Running: ComfyUI, Ollama")]
    [InlineData(Engines.Basalt | Engines.Ollama, Engines.Basalt, "Running: Ollama, Basalt")]
    internal void ShowsOneEngine_AndNamesThemAll(Engines running, Engines icon, string toolTip)
    {
        Assert.Equal(icon, TrayStatus.IconFor(running, basaltIdle: false));
        Assert.Equal(toolTip, TrayStatus.ToolTip(running));
    }

    [Theory]
    [InlineData(Engines.Comfy | Engines.Basalt, false, Engines.Basalt)]
    [InlineData(Engines.Comfy | Engines.Basalt, true, Engines.Comfy)]
    [InlineData(Engines.Basalt, true, Engines.Basalt)]
    internal void AnIdleBasalt_GivesWayToComfy(Engines running, bool basaltIdle, Engines icon) =>
        Assert.Equal(icon, TrayStatus.IconFor(running, basaltIdle));
}
