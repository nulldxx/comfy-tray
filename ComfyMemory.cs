using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;

namespace ComfyTray;

/// <summary>Has a running ComfyUI unload its models, so that another engine can have the GPU.</summary>
internal static class ComfyMemory
{
    /// <summary>
    /// How much of the card must be free for ComfyUI to count as unloaded. An idle ComfyUI and the
    /// desktop keep a little of it.
    /// </summary>
    private const double FreeFraction = 0.8;

    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(250);

    private static readonly HttpClient Http =
        new(new SocketsHttpHandler { UseProxy = false }) { Timeout = TimeSpan.FromSeconds(3) };

    /// <summary>
    /// Asks ComfyUI to unload and waits for the memory to come back. It answers the request before
    /// doing the work, and does nothing until a render in progress has finished.
    /// </summary>
    /// <returns>
    /// Whether the GPU is free. A ComfyUI that is not listening yet has loaded nothing, so it counts.
    /// </returns>
    public static bool Free(int port, TimeSpan limit)
    {
        var elapsed = Stopwatch.StartNew();
        try
        {
            if (IsFree(Send(HttpMethod.Get, port, "system_stats")))
            {
                return true;
            }

            Send(HttpMethod.Post, port, "free", """{"unload_models":true,"free_memory":true}""");
            while (elapsed.Elapsed < limit)
            {
                Thread.Sleep(PollInterval);
                if (IsFree(Send(HttpMethod.Get, port, "system_stats")))
                {
                    return true;
                }
            }

            return false;
        }
        catch (HttpRequestException ex) when (ex.HttpRequestError == HttpRequestError.ConnectionError)
        {
            return true;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException)
        {
            return false;
        }
    }

    /// <summary>
    /// Reads a <c>/system_stats</c> reply. The <c>torch_*</c> figures in it are no use here: they
    /// miss the models ComfyUI holds in dynamic VRAM.
    /// </summary>
    public static bool IsFree(string systemStats)
    {
        try
        {
            using var document = JsonDocument.Parse(systemStats);
            var device = document.RootElement.GetProperty("devices").EnumerateArray().First();
            return device.GetProperty("vram_free").GetDouble() >=
                FreeFraction * device.GetProperty("vram_total").GetDouble();
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or System.Collections.Generic.KeyNotFoundException)
        {
            return false;
        }
    }

    private static string Send(HttpMethod method, int port, string path, string? json = null)
    {
        using var request = new HttpRequestMessage(method, new Uri($"http://127.0.0.1:{port}/{path}"));
        if (json is not null)
        {
            request.Content = new StringContent(json, Encoding.UTF8, "application/json");
        }

        using var response = Http.Send(request);
        response.EnsureSuccessStatusCode();
        using var reader = new StreamReader(response.Content.ReadAsStream());
        return reader.ReadToEnd();
    }
}
