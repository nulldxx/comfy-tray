using Xunit;

namespace ComfyTray.Tests;

public class SessionYieldTests
{
    private readonly SessionYield _yield = new();

    [Fact]
    public void NothingYielded_RestoresNothing() => Assert.Equal(Engines.None, _yield.Take());

    [Fact]
    public void RestoresOnlyWhatWasYielded_AndOnlyOnce()
    {
        _yield.Yielded(Engines.Comfy);
        _yield.Yielded(Engines.Ollama);

        Assert.Equal(Engines.Comfy | Engines.Ollama, _yield.Take());
        Assert.Equal(Engines.None, _yield.Take());
    }

    [Fact]
    public void YieldingTwice_KeepsTheFirst()
    {
        _yield.Yielded(Engines.Basalt);
        _yield.Yielded(Engines.Basalt);

        Assert.Equal(Engines.Basalt, _yield.Take());
    }

    [Fact]
    public void RequestedStop_KeepsThatEngineStopped()
    {
        _yield.Yielded(Engines.Comfy);
        _yield.Yielded(Engines.Ollama);
        _yield.Stopped(Engines.Comfy);

        Assert.Equal(Engines.Ollama, _yield.Take());
    }

    [Fact]
    public void OllamaAndBasalt_DropEachOther()
    {
        _yield.Yielded(Engines.Ollama);
        _yield.Started(Engines.Basalt);
        Assert.Equal(Engines.None, _yield.Take());

        _yield.Yielded(Engines.Basalt);
        _yield.Started(Engines.Ollama);
        Assert.Equal(Engines.None, _yield.Take());
    }

    [Fact]
    public void ComfyAndBasalt_DoNotDisplaceEachOther()
    {
        _yield.Yielded(Engines.Comfy);
        _yield.Yielded(Engines.Basalt);
        _yield.Started(Engines.Basalt);
        Assert.Equal(Engines.Comfy, _yield.Take());

        _yield.Yielded(Engines.Basalt);
        _yield.Started(Engines.Comfy);
        Assert.Equal(Engines.Basalt, _yield.Take());
    }

    [Fact]
    public void ComfyAndOllama_DoNotDisplaceEachOther()
    {
        _yield.Yielded(Engines.Comfy);
        _yield.Yielded(Engines.Ollama);
        _yield.Started(Engines.Comfy);

        Assert.Equal(Engines.Ollama, _yield.Take());
    }

    [Fact]
    public void Clear_ForgetsEverything()
    {
        _yield.Yielded(Engines.Basalt);
        _yield.Clear();

        Assert.Equal(Engines.None, _yield.Take());
    }
}
