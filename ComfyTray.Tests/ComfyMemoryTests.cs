using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading.Tasks;
using ComfyTray;
using Xunit;

namespace ComfyTray.Tests;

public class ComfyMemoryTests
{
    private const string Loaded = """{"devices":[{"vram_total":16,"vram_free":2,"torch_vram_total":0}]}""";
    private const string Unloaded = """{"devices":[{"vram_total":16,"vram_free":15,"torch_vram_total":0}]}""";

    [Theory]
    [InlineData(Unloaded, true)]
    [InlineData(Loaded, false)]
    [InlineData("""{"devices":[]}""", false)]
    [InlineData("""{"devices":[{"vram_free":15}]}""", false)]
    [InlineData("[]", false)]
    [InlineData("<html>", false)]
    public void IsFree_GoesByTheWholeCard(string stats, bool expected) =>
        Assert.Equal(expected, ComfyMemory.IsFree(stats));

    [Fact]
    public void Free_AsksThenWaitsForTheMemory()
    {
        using var comfy = new FakeComfy(Loaded, "", Loaded, Unloaded);

        Assert.True(ComfyMemory.Free(comfy.Port, TimeSpan.FromSeconds(10)));
        Assert.Equal(["GET /system_stats", "POST /free", "GET /system_stats", "GET /system_stats"], comfy.Asked);
    }

    [Fact]
    public void Free_AsksNothingOfAnUnloadedComfy()
    {
        using var comfy = new FakeComfy(Unloaded);

        Assert.True(ComfyMemory.Free(comfy.Port, TimeSpan.FromSeconds(10)));
        Assert.Equal(["GET /system_stats"], comfy.Asked);
    }

    [Fact]
    public void Free_GivesUpAtTheLimit()
    {
        using var comfy = new FakeComfy(Loaded, "", Loaded);

        Assert.False(ComfyMemory.Free(comfy.Port, TimeSpan.FromMilliseconds(100)));
    }

    [Fact]
    public void Free_CountsAComfyThatIsNotListeningYet()
    {
        int port;
        using (var comfy = new FakeComfy())
        {
            port = comfy.Port;
        }

        Assert.True(ComfyMemory.Free(port, TimeSpan.FromSeconds(10)));
    }

    /// <summary>Gives each connection the next answer, and notes what it asked.</summary>
    private sealed class FakeComfy : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);

        public FakeComfy(params string[] answers)
        {
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _ = ServeAsync(answers);
        }

        public int Port { get; }

        public System.Collections.Generic.List<string> Asked { get; } = [];

        public void Dispose() => _listener.Dispose();

        private async Task ServeAsync(string[] answers)
        {
            foreach (var answer in answers)
            {
                using var client = await _listener.AcceptTcpClientAsync().ConfigureAwait(false);
                using var stream = client.GetStream();
                using var reader = new StreamReader(stream);
                var request = await reader.ReadLineAsync().ConfigureAwait(false) ?? string.Empty;
                var length = 0;
                while (await reader.ReadLineAsync().ConfigureAwait(false) is { Length: > 0 } header)
                {
                    if (header.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                    {
                        length = int.Parse(header["Content-Length:".Length..], System.Globalization.CultureInfo.InvariantCulture);
                    }
                }

                // Reading nothing would still wait for something to arrive.
                if (length > 0)
                {
                    await reader.ReadBlockAsync(new char[length]).ConfigureAwait(false);
                }

                Asked.Add(request.Replace(" HTTP/1.1", string.Empty, StringComparison.Ordinal));
                await stream.WriteAsync(System.Text.Encoding.UTF8.GetBytes(
                    $"HTTP/1.1 200 OK\r\nContent-Length: {answer.Length}\r\nConnection: close\r\n\r\n{answer}")).ConfigureAwait(false);
            }
        }
    }
}
