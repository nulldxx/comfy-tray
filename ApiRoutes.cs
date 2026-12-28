using System;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ComfyTray;

/// <summary>
/// A managed service (ComfyUI, Ollama or Basalt) as the REST API reports it. <see cref="Pid"/>, <see cref="Port"/> and
/// <see cref="UptimeSeconds"/> are null while the server is stopped.
/// </summary>
internal sealed record ApiStatus
{
    private readonly string? _state;

    public bool Running { get; init; }

    /// <summary>
    /// Follows <see cref="Running"/> unless set. Basalt sets it, being up without always
    /// having its model loaded: "starting", "loading" and "idle" all count as running.
    /// </summary>
    public string State
    {
        get => _state ?? (Running ? "running" : "stopped");
        init => _state = value;
    }

    public int? Pid { get; init; }

    /// <summary>
    /// The service's own listening port — not the port this API is served on. Always null for
    /// Ollama, whose port is set by its own configuration.
    /// </summary>
    public int? Port { get; init; }

    public double? UptimeSeconds { get; init; }

    /// <summary>
    /// True when the call that produced this snapshot is what changed the state. Start and stop
    /// are idempotent, so a script can tell "I started it" from "it was already running" without
    /// having to treat the second case as an error.
    /// </summary>
    public bool Changed { get; init; }
}

/// <summary>Body of a failed request.</summary>
internal sealed record ApiError(string Error);

/// <summary>
/// What the API is allowed to do to the tray. Implemented by the window that owns the server, so
/// an HTTP call goes down exactly the same path as a click on the tray menu.
/// </summary>
internal interface IApiActions
{
    /// <summary>Starts ComfyUI if it is stopped. Throws <see cref="InvalidOperationException"/> if the launch fails.</summary>
    ApiStatus Start();

    /// <summary>Stops ComfyUI if it is running.</summary>
    ApiStatus Stop();

    /// <summary>Reports the current state without changing it.</summary>
    ApiStatus Status();

    /// <summary>Starts Ollama if it is stopped. Throws <see cref="InvalidOperationException"/> if the launch fails.</summary>
    ApiStatus StartOllama();

    /// <summary>Stops Ollama if it is running.</summary>
    ApiStatus StopOllama();

    /// <summary>Reports whether Ollama is running without changing it.</summary>
    ApiStatus OllamaStatus();

    /// <summary>
    /// Starts Basalt if it is stopped, without waiting for its model to load. Throws
    /// <see cref="InvalidOperationException"/> if the launch fails.
    /// </summary>
    ApiStatus StartBasalt();

    /// <summary>Stops Basalt if it is running.</summary>
    ApiStatus StopBasalt();

    /// <summary>Reports how far Basalt has got without changing it.</summary>
    ApiStatus BasaltStatus();
}

/// <summary>A response to write back, already rendered.</summary>
internal sealed record ApiResponse(int Status, string ContentType, string Body, string? Allow = null);

/// <summary>
/// Source-generated serialisation for the REST API, for the same reasons as
/// <see cref="GuardJsonContext"/>: it keeps the trim and AOT analyzers quiet under the
/// repository's <c>AnalysisLevel=latest-All</c>.
/// </summary>
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(ApiStatus))]
[JsonSerializable(typeof(ApiError))]
internal sealed partial class ApiJsonContext : JsonSerializerContext;

/// <summary>
/// The whole routing table for the tray's REST API. Deliberately free of sockets so the behaviour
/// can be pinned by unit tests without a listener; <see cref="ApiServer"/> supplies the transport.
/// </summary>
internal static class ApiRoutes
{
    private const string Json = "application/json";
    private const string Text = "text/plain; charset=utf-8";

    /// <summary>Human-readable index, served at the root so a browser hitting the port learns something.</summary>
    internal const string Index =
        "ComfyTray REST API\n\n" +
        "  GET  /api/status   is ComfyUI running?\n" +
        "  POST /api/start    start ComfyUI (GET also accepted)\n" +
        "  POST /api/stop     stop ComfyUI (GET also accepted)\n" +
        "\n" +
        "  GET  /api/ollama/status   is Ollama running?\n" +
        "  POST /api/ollama/start    start Ollama (GET also accepted)\n" +
        "  POST /api/ollama/stop     stop Ollama (GET also accepted)\n" +
        "\n" +
        "  GET  /api/basalt/status   is Basalt starting, loading, running or idle?\n" +
        "  POST /api/basalt/start    start Basalt (GET also accepted)\n" +
        "  POST /api/basalt/stop     stop Basalt (GET also accepted)\n" +
        "\n" +
        "Only one of ComfyUI and Basalt can have models loaded. Both can run: starting one has\n" +
        "the other unload. Basalt and Ollama stop each other. When idle Basalt's model is\n" +
        "unloaded, and the next request to Basalt loads it again.\n";

    /// <summary>
    /// Maps a request onto a response. GET is accepted alongside POST on the two state-changing
    /// routes so they can be driven from a browser bookmark or a bare <c>curl</c>; there is no
    /// authentication by design, so GET exposes nothing POST did not already.
    /// </summary>
    public static ApiResponse Handle(string method, string target, IApiActions actions)
    {
        ArgumentNullException.ThrowIfNull(actions);

        var verb = (method ?? string.Empty).ToUpperInvariant();
        var path = NormalizePath(target);

        if (Matches(path, "/"))
        {
            return verb is "GET" or "HEAD"
                ? new ApiResponse(200, Text, Index)
                : MethodNotAllowed("GET");
        }

        if (Matches(path, "/api/status"))
        {
            return verb is "GET" or "HEAD"
                ? Ok(actions.Status())
                : MethodNotAllowed("GET");
        }

        if (Matches(path, "/api/start"))
        {
            return verb is "POST" or "GET"
                ? Run(actions.Start)
                : MethodNotAllowed("POST, GET");
        }

        if (Matches(path, "/api/stop"))
        {
            return verb is "POST" or "GET"
                ? Run(actions.Stop)
                : MethodNotAllowed("POST, GET");
        }

        if (Matches(path, "/api/ollama/status"))
        {
            return verb is "GET" or "HEAD"
                ? Ok(actions.OllamaStatus())
                : MethodNotAllowed("GET");
        }

        if (Matches(path, "/api/ollama/start"))
        {
            return verb is "POST" or "GET"
                ? Run(actions.StartOllama)
                : MethodNotAllowed("POST, GET");
        }

        if (Matches(path, "/api/ollama/stop"))
        {
            return verb is "POST" or "GET"
                ? Run(actions.StopOllama)
                : MethodNotAllowed("POST, GET");
        }

        if (Matches(path, "/api/basalt/status"))
        {
            return verb is "GET" or "HEAD"
                ? Ok(actions.BasaltStatus())
                : MethodNotAllowed("GET");
        }

        if (Matches(path, "/api/basalt/start"))
        {
            return verb is "POST" or "GET"
                ? Run(actions.StartBasalt)
                : MethodNotAllowed("POST, GET");
        }

        if (Matches(path, "/api/basalt/stop"))
        {
            return verb is "POST" or "GET"
                ? Run(actions.StopBasalt)
                : MethodNotAllowed("POST, GET");
        }

        return Error(404, $"No such endpoint: {path}");
    }

    /// <summary>
    /// Paths are matched case-insensitively — the routes are few and fixed, and a caller typing
    /// <c>/API/Status</c> meant the same thing.
    /// </summary>
    private static bool Matches(string path, string route) =>
        string.Equals(path, route, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Strips the query string and any trailing slash. Absolute-form targets ("http://host/path",
    /// which proxies send) are reduced to their path, so they route like the origin form.
    /// </summary>
    private static string NormalizePath(string? target)
    {
        var path = target ?? "/";

        var query = path.IndexOf('?', StringComparison.Ordinal);
        if (query >= 0)
        {
            path = path[..query];
        }

        if (Uri.TryCreate(path, UriKind.Absolute, out var absolute))
        {
            path = absolute.AbsolutePath;
        }

        path = path.TrimEnd('/');
        return path.Length == 0 ? "/" : path;
    }

    /// <summary>
    /// Invokes a state change, turning the one exception the server manager raises into a 500 the
    /// caller can read. Everything else is a bug and is left to propagate.
    /// </summary>
    private static ApiResponse Run(Func<ApiStatus> action)
    {
        try
        {
            return Ok(action());
        }
        catch (InvalidOperationException ex)
        {
            return Error(500, ex.Message);
        }
    }

    private static ApiResponse Ok(ApiStatus status) =>
        new(200, Json, JsonSerializer.Serialize(status, ApiJsonContext.Default.ApiStatus));

    private static ApiResponse Error(int code, string message) =>
        new(code, Json, JsonSerializer.Serialize(new ApiError(message), ApiJsonContext.Default.ApiError));

    private static ApiResponse MethodNotAllowed(string allow) =>
        Error(405, "Method not allowed; use " + allow + ".") with { Allow = allow };
}
