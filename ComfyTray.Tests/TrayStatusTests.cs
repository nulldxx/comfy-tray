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
        Assert.Equal(icon, TrayStatus.IconFor(running));
        Assert.Equal(toolTip, TrayStatus.ToolTip(running));
    }
}
