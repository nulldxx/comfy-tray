using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using ComfyTray;
using Xunit;

namespace ComfyTray.Tests;

/// <summary>
/// End-to-end cover for the hand-rolled transport. The HTTP parsing is ours rather than
/// http.sys's, so it is worth driving with a real client — and worth proving that the rubbish a
/// port scanner or a stray browser sends cannot take the listener, and with it the tray, down.
/// </summary>
public class ApiServerTests
{
    private static ApiServer Listening(FakeApiActions actions, out List<string> log)
    {
        var lines = new List<string>();
        log = lines;
        var server = new ApiServer("127.0.0.1", 0, actions, line =>
        {
            lock (lines)
            {
                lines.Add(line);
            }
        });

        Assert.True(server.Start());
        return server;
    }

    private static HttpClient Client(ApiServer server) => new()
    {
        BaseAddress = new Uri(string.Create(CultureInfo.InvariantCulture, $"http://127.0.0.1:{server.Port}/")),
        Timeout = TimeSpan.FromSeconds(20),
    };

    [Fact]
    public async Task ServesStatusOverHttp()
    {
        var actions = new FakeApiActions { Running = true };
        using var server = Listening(actions, out _);
        using var client = Client(server);

        using var response = await client.GetAsync(new Uri("/api/status", UriKind.Relative));
        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;

        Assert.Equal(System.Net.HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);
        Assert.True(body.GetProperty("running").GetBoolean());
    }

    /// <summary>A POST arrives with a Content-Length of zero; the body handling must not stall on it.</summary>
    [Fact]
    public async Task StartAndStopDriveTheActions()
    {
        var actions = new FakeApiActions();
        using var server = Listening(actions, out _);
        using var client = Client(server);

        using (var started = await client.PostAsync(new Uri("/api/start", UriKind.Relative), null))
        {
            Assert.Equal(System.Net.HttpStatusCode.OK, started.StatusCode);
        }

        Assert.True(actions.Running);

        using (var stopped = await client.PostAsync(new Uri("/api/stop", UriKind.Relative), null))
        {
            Assert.Equal(System.Net.HttpStatusCode.OK, stopped.StatusCode);
        }

        Assert.False(actions.Running);
        Assert.Equal(1, actions.StartCalls);
        Assert.Equal(1, actions.StopCalls);
    }

    /// <summary>A body nobody asked for is read and discarded rather than left to reset the socket.</summary>
    [Fact]
    public async Task RequestWithABodyStillGetsAResponse()
    {
        using var server = Listening(new FakeApiActions(), out _);
        using var client = Client(server);
        using var content = new StringContent("{\"ignored\":true}", Encoding.UTF8, "application/json");

        using var response = await client.PostAsync(new Uri("/api/start", UriKind.Relative), content);

        Assert.Equal(System.Net.HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task UnknownPathIsFourOhFourAndTheServerKeepsServing()
    {
        using var server = Listening(new FakeApiActions(), out _);
        using var client = Client(server);

        using (var missing = await client.GetAsync(new Uri("/nope", UriKind.Relative)))
        {
            Assert.Equal(System.Net.HttpStatusCode.NotFound, missing.StatusCode);
        }

        using var ok = await client.GetAsync(new Uri("/api/status", UriKind.Relative));
        Assert.Equal(System.Net.HttpStatusCode.OK, ok.StatusCode);
    }

    [Fact]
    public async Task MethodNotAllowedCarriesTheAllowHeader()
    {
        using var server = Listening(new FakeApiActions(), out _);
        using var client = Client(server);

        using var response = await client.DeleteAsync(new Uri("/api/start", UriKind.Relative));

        Assert.Equal(System.Net.HttpStatusCode.MethodNotAllowed, response.StatusCode);
        Assert.Contains("POST", response.Content.Headers.Allow, StringComparer.Ordinal);
    }

    [Theory]
    [InlineData("garbage\r\n\r\n")]
    [InlineData("\r\n\r\n")]
    public async Task MalformedRequestDoesNotStopTheListener(string raw)
    {
        var actions = new FakeApiActions();
        using var server = Listening(actions, out _);

        using (var socket = new TcpClient("127.0.0.1", server.Port))
        {
            var bytes = Encoding.ASCII.GetBytes(raw);
            await socket.GetStream().WriteAsync(bytes);
            await socket.GetStream().FlushAsync();
        }

        using var client = Client(server);
        using var response = await client.GetAsync(new Uri("/api/status", UriKind.Relative));
        Assert.Equal(System.Net.HttpStatusCode.OK, response.StatusCode);
    }

    /// <summary>
    /// A request whose headers never end must not let one caller wedge the listener, nor grow a
    /// buffer without limit. The connection is dropped; everyone else carries on.
    /// </summary>
    [Fact]
    public async Task OversizedHeadersDoNotStopTheListener()
    {
        using var server = Listening(new FakeApiActions(), out _);

        using (var socket = new TcpClient("127.0.0.1", server.Port))
        {
            var flood = Encoding.ASCII.GetBytes("GET /api/status HTTP/1.1\r\nX-Pad: " + new string('a', 64 * 1024));
            try
            {
                await socket.GetStream().WriteAsync(flood);
            }
            catch (System.IO.IOException)
            {
                // The server may well have dropped us mid-write, which is the point.
            }
        }

        using var client = Client(server);
        using var response = await client.GetAsync(new Uri("/api/status", UriKind.Relative));
        Assert.Equal(System.Net.HttpStatusCode.OK, response.StatusCode);
    }

    /// <summary>Exit must hand the port back, or a restart of the tray would fail to bind.</summary>
    [Fact]
    public void DisposeReleasesThePort()
    {
        var actions = new FakeApiActions();
        var server = Listening(actions, out _);
        var port = server.Port;
        server.Dispose();

        using var replacement = new ApiServer("127.0.0.1", port, actions, _ => { });
        Assert.True(replacement.Start());
    }

    /// <summary>A port already in use is logged and shrugged off; the tray still starts.</summary>
    [Fact]
    public void FailureToBindIsReportedRatherThanThrown()
    {
        var actions = new FakeApiActions();
        using var holder = Listening(actions, out _);

        var lines = new List<string>();
        using var clash = new ApiServer("127.0.0.1", holder.Port, actions, lines.Add);

        Assert.False(clash.Start());
        Assert.Contains(lines, line => line.Contains("REST API not started", StringComparison.Ordinal));
    }

    /// <summary>A host that isn't an address falls back to loopback rather than opening up wider.</summary>
    [Fact]
    public void UnparseableHostFallsBackToLoopback()
    {
        var lines = new List<string>();
        using var server = new ApiServer("not-an-address", 0, new FakeApiActions(), lines.Add);

        Assert.True(server.Start());
        Assert.Contains(lines, line => line.Contains("falling back to loopback", StringComparison.Ordinal));
    }
}
