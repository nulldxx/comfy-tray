using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.Json;

namespace ComfyTray;

/// <summary>Where Basalt has got to. It answers on its port well before its model is usable.</summary>
internal enum BasaltState
{
    Stopped,
    Starting,
    Loading,
    Running,

    /// <summary>Listening, with its model unloaded until the next request.</summary>
    Idle,
}

/// <summary>
/// The parts of driving Basalt that need no process: finding it, building its command line and
/// reading its health endpoint. Kept free of Windows APIs so the tests can cover them anywhere.
/// </summary>
internal static class BasaltLaunch
{
    private const string FolderPrefix = "basalt-";
    private const string FolderSuffix = "-windows-x64";

    /// <summary>
    /// Finds <c>app\basalt-v*-windows-x64\bin\basalt.exe</c> under <paramref name="directory"/>,
    /// taking the highest version. Each release unpacks to a folder named for its version, so this
    /// is what lets Basalt be upgraded without touching the tray's configuration.
    /// </summary>
    /// <returns>The path, or null when there is no usable installation.</returns>
    public static string? FindExecutable(string directory)
    {
        var app = Path.Combine(directory, "app");
        if (!Directory.Exists(app))
        {
            return null;
        }

        string? best = null;
        Version? bestVersion = null;
        foreach (var folder in Directory.EnumerateDirectories(app))
        {
            var version = ParseVersion(Path.GetFileName(folder));
            var exe = Path.Combine(folder, "bin", "basalt.exe");
            if (version is not null && (bestVersion is null || version > bestVersion) && File.Exists(exe))
            {
                best = exe;
                bestVersion = version;
            }
        }

        return best;
    }

    /// <summary>The version <see cref="FindExecutable"/> would launch, or null when there is none.</summary>
    public static Version? InstalledVersion(string directory)
    {
        // app\basalt-v0.11.0-windows-x64\bin\basalt.exe
        var release = Path.GetDirectoryName(Path.GetDirectoryName(FindExecutable(directory)));
        return release is null ? null : ParseVersion(Path.GetFileName(release));
    }

    /// <summary>Reads the version out of a release folder's name, or null if it is not one.</summary>
    internal static Version? ParseVersion(string folderName)
    {
        if (!folderName.StartsWith(FolderPrefix, StringComparison.OrdinalIgnoreCase) ||
            !folderName.EndsWith(FolderSuffix, StringComparison.OrdinalIgnoreCase) ||
            folderName.Length <= FolderPrefix.Length + FolderSuffix.Length)
        {
            return null;
        }

        // What is left is "v0.11.0", or "v0.12.0-rc1" for a pre-release.
        var text = folderName[FolderPrefix.Length..^FolderSuffix.Length].TrimStart('v', 'V');
        return Version.TryParse(text.Split('-')[0], out var version) ? version : null;
    }

    /// <summary>Basalt's own settings file: which model to load, and how.</summary>
    public static string ConfigFile(string directory) => Path.Combine(directory, "basalt_config.json");

    /// <summary>
    /// The arguments to serve with. The address is always passed: Basalt listens on loopback
    /// unless told otherwise, and its command line takes precedence over its settings file.
    /// </summary>
    /// <param name="directory">The folder Basalt was set up in.</param>
    /// <param name="host">Address to listen on.</param>
    /// <param name="port">Port to listen on.</param>
    /// <param name="idleUnloadMinutes">Unload the model after this long unused; zero or less never does.</param>
    public static IReadOnlyList<string> BuildArguments(
        string directory, string host, int port, int idleUnloadMinutes)
    {
        List<string> args =
        [
            "serve",
            "--config", ConfigFile(directory),
            "--host", host,
            "--port", port.ToString(CultureInfo.InvariantCulture),
        ];

        if (idleUnloadMinutes > 0)
        {
            args.Add("--idle-unload");
            args.Add((idleUnloadMinutes * 60L).ToString(CultureInfo.InvariantCulture));
        }

        return args;
    }

    /// <summary>
    /// Interprets a <c>/health</c> reply. A 200 alone does not mean ready — the server answers
    /// while the model is still loading, and after it has been unloaded for being idle — so
    /// <c>loaded</c> and <c>loading</c> decide.
    /// </summary>
    /// <returns>The state, or null when the reply did not come from Basalt.</returns>
    public static BasaltState? ParseHealth(int statusCode, string body)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("service", out var service) ||
                service.ValueKind != JsonValueKind.String ||
                service.GetString() != "basalt")
            {
                return null;
            }

            return statusCode switch
            {
                503 => BasaltState.Starting,
                200 when IsTrue(root, "loaded") => BasaltState.Running,
                200 when IsTrue(root, "loading") => BasaltState.Loading,
                200 => BasaltState.Idle,
                _ => null,
            };
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static bool IsTrue(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;

    /// <summary>The state as the REST API and the tray menu spell it.</summary>
    public static string Describe(BasaltState state) => state switch
    {
        BasaltState.Starting => "starting",
        BasaltState.Loading => "loading",
        BasaltState.Running => "running",
        BasaltState.Idle => "idle",
        _ => "stopped",
    };
}
