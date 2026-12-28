using System;
using System.IO;
using ComfyTray;
using Xunit;

namespace ComfyTray.Tests;

public sealed class BasaltLaunchTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("basalt-tests").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private string Install(string folder, bool withExe = true)
    {
        var bin = Directory.CreateDirectory(Path.Combine(_root, "app", folder, "bin")).FullName;
        var exe = Path.Combine(bin, "basalt.exe");
        if (withExe)
        {
            File.WriteAllText(exe, string.Empty);
        }

        return exe;
    }

    /// <summary>0.11 is newer than 0.9, which comparing the names as text would get wrong.</summary>
    [Fact]
    public void FindExecutable_PicksTheHighestVersion()
    {
        Install("basalt-v0.9.0-windows-x64");
        var newest = Install("basalt-v0.11.0-windows-x64");
        Install("basalt-v0.10.2-windows-x64");

        Assert.Equal(newest, BasaltLaunch.FindExecutable(_root));
    }

    [Fact]
    public void FindExecutable_SkipsAFolderWithoutTheExe()
    {
        var usable = Install("basalt-v0.11.0-windows-x64");
        Install("basalt-v0.12.0-windows-x64", withExe: false);

        Assert.Equal(usable, BasaltLaunch.FindExecutable(_root));
    }

    /// <summary>An upgrade keeps the new release's bin under another name until it is ready.</summary>
    [Fact]
    public void InstalledVersion_IgnoresAPendingUpgrade()
    {
        Assert.Null(BasaltLaunch.InstalledVersion(_root));

        Install("basalt-v0.10.0-windows-x64");
        var pending = Directory.CreateDirectory(
            Path.Combine(_root, "app", "basalt-v0.11.0-windows-x64", "bin.pending")).FullName;
        File.WriteAllText(Path.Combine(pending, "basalt.exe"), string.Empty);

        Assert.Equal(new Version(0, 10, 0), BasaltLaunch.InstalledVersion(_root));
    }

    [Fact]
    public void FindExecutable_ReturnsNullWhenThereIsNothingToFind()
    {
        Assert.Null(BasaltLaunch.FindExecutable(_root));
        Assert.Null(BasaltLaunch.FindExecutable(Path.Combine(_root, "missing")));
    }

    [Theory]
    [InlineData("basalt-v0.11.0-windows-x64", "0.11.0")]
    [InlineData("basalt-0.11.0-windows-x64", "0.11.0")]
    [InlineData("basalt-v0.12.0-rc1-windows-x64", "0.12.0")]
    [InlineData("basalt-windows-x64", null)]
    [InlineData("basalt-old-windows-x64", null)]
    [InlineData("something-else", null)]
    public void ParseVersion_ReadsReleaseFolderNames(string folder, string? expected)
    {
        ArgumentNullException.ThrowIfNull(folder);

        Assert.Equal(expected, BasaltLaunch.ParseVersion(folder)?.ToString());
    }

    /// <summary>Without an explicit host Basalt listens on loopback, where nothing else can reach it.</summary>
    [Fact]
    public void BuildArguments_DefaultConfigListensOnTheNetwork()
    {
        var config = new ComfyConfig();

        var args = BasaltLaunch.BuildArguments("dir", config.BasaltHost, config.BasaltPort, config.BasaltIdleUnloadMinutes);

        Assert.Equal(
            ["serve", "--config", Path.Combine("dir", "basalt_config.json"), "--host", "0.0.0.0", "--port", "8080",
                "--idle-unload", "300"],
            args);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void BuildArguments_KeepsTheModelLoadedWhenIdleUnloadIsOff(int minutes) =>
        Assert.DoesNotContain("--idle-unload", BasaltLaunch.BuildArguments("dir", "0.0.0.0", 8080, minutes));

    [Theory]
    [InlineData(503, """{"status":"starting","service":"basalt"}""", "starting")]
    [InlineData(200, """{"status":"ok","service":"basalt","loaded":false,"loading":true,"percent":null}""", "loading")]
    [InlineData(200, """{"status":"ok","service":"basalt","loaded":true,"loading":false}""", "running")]
    [InlineData(200, """{"status":"ok","service":"basalt","loaded":false,"loading":false}""", "idle")]
    [InlineData(200, """{"loaded":true}""", null)]
    [InlineData(500, """{"service":"basalt"}""", null)]
    [InlineData(200, "[]", null)]
    [InlineData(200, "<html>", null)]
    public void ParseHealth_ReadsHowFarBasaltHasGot(int status, string body, string? expected)
    {
        var state = BasaltLaunch.ParseHealth(status, body);

        Assert.Equal(expected, state is { } known ? BasaltLaunch.Describe(known) : null);
    }
}
