using System;
using System.Text.Json;
using ComfyTray;
using Xunit;

namespace ComfyTray.Tests;

/// <summary>
/// The routing table is the whole contract the API offers, and it is what scripts and home
/// automation will be written against, so its shape is pinned here rather than left to whatever
/// the handler happens to do.
/// </summary>
public class ApiRoutesTests
{
    private static JsonElement Body(ApiResponse response) =>
        JsonElement.Parse(response.Body);

    [Fact]
    public void Status_ReportsStoppedWithoutRunDetails()
    {
        var actions = new FakeApiActions();

        var response = ApiRoutes.Handle("GET", "/api/status", actions);

        Assert.Equal(200, response.Status);
        Assert.Equal("application/json", response.ContentType);
        var body = Body(response);
        Assert.False(body.GetProperty("running").GetBoolean());
        Assert.Equal("stopped", body.GetProperty("state").GetString());
        Assert.Equal(JsonValueKind.Null, body.GetProperty("pid").ValueKind);
        Assert.Equal(JsonValueKind.Null, body.GetProperty("port").ValueKind);
        Assert.Equal(JsonValueKind.Null, body.GetProperty("uptimeSeconds").ValueKind);
        Assert.Equal(1, actions.StatusCalls);
    }

    [Fact]
    public void Status_ReportsRunDetailsWhileRunning()
    {
        var actions = new FakeApiActions { Running = true };

        var body = Body(ApiRoutes.Handle("GET", "/api/status", actions));

        Assert.True(body.GetProperty("running").GetBoolean());
        Assert.Equal("running", body.GetProperty("state").GetString());
        Assert.Equal(4321, body.GetProperty("pid").GetInt32());
        Assert.Equal(8000, body.GetProperty("port").GetInt32());
        Assert.Equal(12.5, body.GetProperty("uptimeSeconds").GetDouble());
    }

    /// <summary>
    /// A start against an already-running server is a success, not an error. Anything else would
    /// force every caller to special-case the state it was trying to reach.
    /// </summary>
    [Fact]
    public void Start_IsIdempotentAndSaysWhetherItChangedAnything()
    {
        var actions = new FakeApiActions();

        var first = Body(ApiRoutes.Handle("POST", "/api/start", actions));
        var second = Body(ApiRoutes.Handle("POST", "/api/start", actions));

        Assert.True(first.GetProperty("changed").GetBoolean());
        Assert.False(second.GetProperty("changed").GetBoolean());
        Assert.True(second.GetProperty("running").GetBoolean());
        Assert.Equal(2, actions.StartCalls);
    }

    [Fact]
    public void Stop_IsIdempotentAndSaysWhetherItChangedAnything()
    {
        var actions = new FakeApiActions { Running = true };

        var first = Body(ApiRoutes.Handle("POST", "/api/stop", actions));
        var second = Body(ApiRoutes.Handle("POST", "/api/stop", actions));

        Assert.True(first.GetProperty("changed").GetBoolean());
        Assert.False(second.GetProperty("changed").GetBoolean());
        Assert.False(second.GetProperty("running").GetBoolean());
    }

    /// <summary>
    /// GET is accepted on the state-changing routes so they work from a browser bookmark. There is
    /// no authentication by design, so this gives away nothing POST did not.
    /// </summary>
    [Theory]
    [InlineData("/api/start")]
    [InlineData("/api/stop")]
    public void StateChangingRoutes_AcceptGetAsWellAsPost(string path)
    {
        Assert.Equal(200, ApiRoutes.Handle("GET", path, new FakeApiActions()).Status);
        Assert.Equal(200, ApiRoutes.Handle("POST", path, new FakeApiActions()).Status);
    }

    [Fact]
    public void Status_RejectsPostWithAnAllowHeader()
    {
        var response = ApiRoutes.Handle("POST", "/api/status", new FakeApiActions());

        Assert.Equal(405, response.Status);
        Assert.Equal("GET", response.Allow);
    }

    [Fact]
    public void StartRoute_RejectsDeleteWithAnAllowHeader()
    {
        var response = ApiRoutes.Handle("DELETE", "/api/start", new FakeApiActions());

        Assert.Equal(405, response.Status);
        Assert.Equal("POST, GET", response.Allow);
    }

    /// <summary>A launch that failed must come back as a readable reason, not a bare 500.</summary>
    [Fact]
    public void Start_ReportsALaunchFailureAsFiveHundredCarryingTheMessage()
    {
        var actions = new FakeApiActions
        {
            StartFailure = new InvalidOperationException("python.exe not found"),
        };

        var response = ApiRoutes.Handle("POST", "/api/start", actions);

        Assert.Equal(500, response.Status);
        Assert.Equal("python.exe not found", Body(response).GetProperty("error").GetString());
    }

    [Fact]
    public void Root_ServesTheEndpointListing()
    {
        var response = ApiRoutes.Handle("GET", "/", new FakeApiActions());

        Assert.Equal(200, response.Status);
        Assert.StartsWith("text/plain", response.ContentType, StringComparison.Ordinal);
        Assert.Contains("/api/status", response.Body, StringComparison.Ordinal);
    }

    [Fact]
    public void UnknownPath_IsFourOhFour()
    {
        var response = ApiRoutes.Handle("GET", "/api/nope", new FakeApiActions());

        Assert.Equal(404, response.Status);
        Assert.Contains("/api/nope", Body(response).GetProperty("error").GetString()!, StringComparison.Ordinal);
    }

    /// <summary>
    /// Query strings, trailing slashes and casing are all things a caller will get wrong at some
    /// point, and none of them change which endpoint was meant.
    /// </summary>
    [Theory]
    [InlineData("/api/status?pretty=1")]
    [InlineData("/api/status/")]
    [InlineData("/API/Status")]
    [InlineData("http://tray.local:8765/api/status")]
    public void PathsAreNormalizedBeforeRouting(string target)
    {
        Assert.Equal(200, ApiRoutes.Handle("GET", target, new FakeApiActions()).Status);
    }

    /// <summary>
    /// The Ollama routes go to Ollama and only Ollama: a script stopping one service must never
    /// take the other down with it.
    /// </summary>
    [Fact]
    public void OllamaRoutes_DriveOllamaAndLeaveComfyAlone()
    {
        var actions = new FakeApiActions { Running = true };

        var started = Body(ApiRoutes.Handle("POST", "/api/ollama/start", actions));
        var status = Body(ApiRoutes.Handle("GET", "/api/ollama/status", actions));
        var stopped = Body(ApiRoutes.Handle("POST", "/api/ollama/stop", actions));

        Assert.True(started.GetProperty("changed").GetBoolean());
        Assert.True(status.GetProperty("running").GetBoolean());
        Assert.Equal(9876, status.GetProperty("pid").GetInt32());
        Assert.True(stopped.GetProperty("changed").GetBoolean());
        Assert.False(stopped.GetProperty("running").GetBoolean());
        Assert.Equal(1, actions.OllamaStartCalls);
        Assert.Equal(1, actions.OllamaStopCalls);
        Assert.Equal(0, actions.StartCalls);
        Assert.Equal(0, actions.StopCalls);
        Assert.True(actions.Running);
    }

    [Fact]
    public void OllamaStart_IsIdempotent()
    {
        var actions = new FakeApiActions { OllamaRunning = true };

        var body = Body(ApiRoutes.Handle("GET", "/api/ollama/start", actions));

        Assert.Equal(200, ApiRoutes.Handle("GET", "/api/ollama/start", actions).Status);
        Assert.False(body.GetProperty("changed").GetBoolean());
        Assert.True(body.GetProperty("running").GetBoolean());
    }

    [Fact]
    public void OllamaStart_ReportsALaunchFailureAsFiveHundred()
    {
        var actions = new FakeApiActions
        {
            OllamaStartFailure = new InvalidOperationException("Ollama was not found"),
        };

        var response = ApiRoutes.Handle("POST", "/api/ollama/start", actions);

        Assert.Equal(500, response.Status);
        Assert.Equal("Ollama was not found", Body(response).GetProperty("error").GetString());
    }

    [Fact]
    public void OllamaStatus_RejectsPost()
    {
        var response = ApiRoutes.Handle("POST", "/api/ollama/status", new FakeApiActions());

        Assert.Equal(405, response.Status);
        Assert.Equal("GET", response.Allow);
    }

    [Fact]
    public void Root_ListsTheOllamaEndpoints()
    {
        var response = ApiRoutes.Handle("GET", "/", new FakeApiActions());

        Assert.Contains("/api/ollama/start", response.Body, StringComparison.Ordinal);
    }

    [Fact]
    public void BasaltRoutes_DriveBasaltAndReportItsProgress()
    {
        var actions = new FakeApiActions();

        var started = Body(ApiRoutes.Handle("POST", "/api/basalt/start", actions));
        actions.BasaltState = "running";
        var status = Body(ApiRoutes.Handle("GET", "/api/basalt/status", actions));
        var stopped = Body(ApiRoutes.Handle("POST", "/api/basalt/stop", actions));

        Assert.True(started.GetProperty("changed").GetBoolean());
        Assert.True(started.GetProperty("running").GetBoolean());
        Assert.Equal("loading", started.GetProperty("state").GetString());
        Assert.Equal("running", status.GetProperty("state").GetString());
        Assert.Equal(8080, status.GetProperty("port").GetInt32());
        Assert.Equal("stopped", stopped.GetProperty("state").GetString());
        Assert.Equal(1, actions.BasaltStartCalls);
        Assert.Equal(1, actions.BasaltStopCalls);
        Assert.Equal(0, actions.StartCalls);
        Assert.Equal(0, actions.OllamaStartCalls);
    }

    [Fact]
    public void BasaltStart_ReportsALaunchFailureAsFiveHundred()
    {
        var actions = new FakeApiActions
        {
            BasaltStartFailure = new InvalidOperationException("Basalt was not found"),
        };

        var response = ApiRoutes.Handle("POST", "/api/basalt/start", actions);

        Assert.Equal(500, response.Status);
        Assert.Equal("Basalt was not found", Body(response).GetProperty("error").GetString());
    }

    [Fact]
    public void BasaltStatus_RejectsPost()
    {
        var response = ApiRoutes.Handle("POST", "/api/basalt/status", new FakeApiActions());

        Assert.Equal(405, response.Status);
        Assert.Equal("GET", response.Allow);
    }

    [Fact]
    public void Root_ListsTheBasaltEndpoints()
    {
        var response = ApiRoutes.Handle("GET", "/", new FakeApiActions());

        Assert.Contains("/api/basalt/start", response.Body, StringComparison.Ordinal);
    }
}
