using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace ComfyTray;

/// <summary>
/// Finds and installs new Basalt releases.
///
/// <para>
/// A release goes into its own folder under <c>app</c>, beside the one in use, and
/// <see cref="BasaltLaunch.FindExecutable"/> picks the newest folder holding a
/// <c>bin\basalt.exe</c>. So the new release's <c>bin</c> is kept under another name until its
/// Python environment is built and it has passed Basalt's own checks: until then nothing can
/// launch it, and a failure at any point leaves the installed version in use. Old versions are
/// left in place, so deleting the new folder goes back to the previous one.
/// </para>
/// </summary>
internal sealed class BasaltUpdater
{
    private const string PendingBin = "bin.pending";

    private static readonly TimeSpan DownloadLimit = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan SyncLimit = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan CheckLimit = TimeSpan.FromMinutes(2);

    // The size limit applies to the manifest and signature; the archive is streamed.
    private static readonly HttpClient Http = new() { MaxResponseContentBufferSize = 1024 * 1024 };

    private readonly ComfyConfig _config;
    private readonly Action<string> _log;

    /// <param name="config">Read each time, for Basalt's folder and address.</param>
    /// <param name="log">Sink for the tray's log, shown in the Logs window.</param>
    public BasaltUpdater(ComfyConfig config, Action<string> log)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(log);
        _config = config;
        _log = log;
    }

    /// <summary>Compares what is installed with the latest release.</summary>
    /// <exception cref="InvalidOperationException">Basalt is not installed, or the release could not be read.</exception>
    public Task<BasaltUpdate> CheckAsync() => Guarded("Could not check for Basalt updates", async () =>
    {
        var directory = _config.ResolvedBasaltDirectory;
        var installed = BasaltLaunch.InstalledVersion(directory) ?? throw new InvalidOperationException(
            $"Basalt was not found under {directory}. Set \"BasaltDirectory\" in {ComfyConfig.ConfigPath}.");

        var manifest = await Http.GetByteArrayAsync(BasaltRelease.LatestManifestUrl).ConfigureAwait(false);
        var signature = await Http.GetStringAsync(BasaltRelease.LatestSignatureUrl).ConfigureAwait(false);
        var latest = BasaltRelease.Read(manifest, signature);

        _log($"[comfy-tray] Basalt {installed} is installed; the latest release is {latest.Version}.");
        return new BasaltUpdate(installed, latest);
    });

    /// <summary>
    /// Downloads and unpacks a release and builds its Python environment. The running copy is not
    /// disturbed. Follow with <see cref="Activate"/>.
    /// </summary>
    /// <exception cref="InvalidOperationException">Some step failed; nothing has been changed.</exception>
    public Task PrepareAsync(BasaltRelease release) => Guarded($"Could not prepare Basalt {release.Version}", async () =>
    {
        // Asked first, rather than after a hundred-megabyte download.
        var uv = FindUv();
        Run(uv, ["--version"], _config.ResolvedBasaltDirectory, CheckLimit);

        var target = TargetFolder(release);
        if (Directory.Exists(target))
        {
            // Only ever delete what an interrupted upgrade left.
            if (!Directory.Exists(Path.Combine(target, PendingBin)))
            {
                throw new InvalidOperationException($"{target} already exists but holds no usable Basalt. Remove it and try again.");
            }

            Directory.Delete(target, recursive: true);
        }

        var staging = Path.Combine(_config.ResolvedBasaltDirectory, "app", ".upgrade");
        DeleteIfPresent(staging);
        Directory.CreateDirectory(staging);
        try
        {
            var archive = Path.Combine(staging, release.ArchiveName);
            _log($"[comfy-tray] Downloading {release.ArchiveUrl} ({release.Size / 1_000_000} MB).");
            await DownloadAsync(release, archive).ConfigureAwait(false);

            await ZipFile.ExtractToDirectoryAsync(archive, staging).ConfigureAwait(false);
            var unpacked = Path.Combine(staging, release.FolderName);
            Move(Path.Combine(unpacked, "bin"), Path.Combine(unpacked, PendingBin));
            Move(unpacked, target);
        }
        finally
        {
            Discard(staging);
        }

        try
        {
            // In its final place, because a virtual environment does not survive being moved.
            _log("[comfy-tray] Building Basalt's Python environment.");
            Run(uv, ["sync"], target, SyncLimit);
        }
        catch
        {
            Discard(target);
            throw;
        }
    });

    /// <summary>
    /// Has the prepared release check this machine and Basalt's settings, then makes it the version
    /// that starts next. The checks run as <c>basalt.exe</c>, which looks like a running Basalt, so
    /// the caller must keep engines from being started or stopped meanwhile.
    /// </summary>
    /// <exception cref="InvalidOperationException">The release would not run here; the old one stays in use.</exception>
    public void Activate(BasaltRelease release)
    {
        var target = TargetFolder(release);
        try
        {
            var directory = _config.ResolvedBasaltDirectory;
            var pending = Path.Combine(target, PendingBin);
            var exe = Path.Combine(pending, "basalt.exe");

            _log($"[comfy-tray] Checking that Basalt {release.Version} will run here.");
            Run(exe, ["config", "check", BasaltLaunch.ConfigFile(directory)], directory, CheckLimit);

            // The doctor takes the arguments the server would be started with.
            var serve = BasaltLaunch.BuildArguments(
                directory, _config.BasaltHost, _config.BasaltPort, _config.BasaltIdleUnloadMinutes);
            Run(exe, ["doctor", .. serve.Skip(1)], directory, CheckLimit);

            Move(pending, Path.Combine(target, "bin"));
            _log($"[comfy-tray] Installed Basalt {release.Version} in {target}.");
        }
        catch (Exception ex) when (IsExpected(ex))
        {
            Discard(target);
            throw Failure($"Basalt {release.Version} was not installed", ex);
        }
    }

    private string TargetFolder(BasaltRelease release) =>
        Path.Combine(_config.ResolvedBasaltDirectory, "app", release.FolderName);

    private static async Task DownloadAsync(BasaltRelease release, string path)
    {
        using var limit = new CancellationTokenSource(DownloadLimit);
        using var response = await Http.GetAsync(
            release.ArchiveUrl, HttpCompletionOption.ResponseHeadersRead, limit.Token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        var file = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite);
        await using (file.ConfigureAwait(false))
        {
            await response.Content.CopyToAsync(file, limit.Token).ConfigureAwait(false);
            file.Position = 0;
            var hash = Convert.ToHexString(await SHA256.HashDataAsync(file, limit.Token).ConfigureAwait(false));
            if (!hash.Equals(release.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException("The download does not match the checksum in Basalt's release manifest.");
            }
        }
    }

    /// <summary>
    /// uv's own installer puts it in <c>.local\bin</c>, which a tray started at logon may not have
    /// on its PATH yet.
    /// </summary>
    private static string FindUv()
    {
        var installed = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "bin", "uv.exe");
        return File.Exists(installed) ? installed : "uv";
    }

    /// <summary>Runs a command to completion with its output in the log, and throws unless it succeeds.</summary>
    private void Run(string exe, IEnumerable<string> arguments, string workingDirectory, TimeSpan limit)
    {
        var psi = new ProcessStartInfo
        {
            FileName = exe,
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var argument in arguments)
        {
            psi.ArgumentList.Add(argument);
        }

        var name = Path.GetFileNameWithoutExtension(exe);
        var output = new List<string>();
        using var process = new Process { StartInfo = psi };
        process.OutputDataReceived += OnOutput;
        process.ErrorDataReceived += OnOutput;

        try
        {
            process.Start();
        }
        catch (Win32Exception ex)
        {
            throw new InvalidOperationException(
                name == "uv"
                    ? "uv, which Basalt needs to set up its Python environment, was not found. Install it from " +
                      "https://docs.astral.sh/uv/ and restart ComfyUI Tray."
                    : $"{exe} could not be run: {ex.Message}",
                ex);
        }

        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        if (!process.WaitForExit(limit))
        {
            process.Kill(entireProcessTree: true);
            throw new InvalidOperationException($"{name} did not finish within {limit.TotalMinutes:F0} minutes.");
        }

        // The overload with a limit can return before the last of the output has arrived.
        process.WaitForExit();
        if (process.ExitCode != 0)
        {
            // Basalt marks what is wrong with "error:"; failing that, the end is the likeliest place.
            var errors = output.Where(line => line.Contains("error:", StringComparison.OrdinalIgnoreCase)).ToList();
            var shown = errors.Count > 0 ? errors : output.TakeLast(5);
            throw new InvalidOperationException(
                $"{name} failed (exit code {process.ExitCode}).\n\n{string.Join('\n', shown)}".TrimEnd());
        }

        void OnOutput(object sender, DataReceivedEventArgs e)
        {
            if (string.IsNullOrWhiteSpace(e.Data))
            {
                return;
            }

            _log($"[{name}] {e.Data}");
            lock (output)
            {
                output.Add(e.Data);
            }
        }
    }

    /// <summary>Renames a folder, allowing for a virus scanner briefly holding what was just written to it.</summary>
    private static void Move(string from, string to)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                Directory.Move(from, to);
                return;
            }
            catch (Exception ex) when (attempt < 10 && ex is (IOException or UnauthorizedAccessException))
            {
                Thread.Sleep(TimeSpan.FromSeconds(1));
            }
        }
    }

    private static void DeleteIfPresent(string folder)
    {
        if (Directory.Exists(folder))
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    /// <summary>Clears up without hiding whatever went wrong first; the next upgrade clears what is left.</summary>
    private void Discard(string folder)
    {
        try
        {
            DeleteIfPresent(folder);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log($"[comfy-tray] Could not remove {folder}: {ex.Message}");
        }
    }

    private Task<bool> Guarded(string what, Func<Task> action) => Guarded(what, async () =>
    {
        await action().ConfigureAwait(false);
        return true;
    });

    /// <summary>Turns the many ways this can fail into the one exception the menu shows.</summary>
    private async Task<T> Guarded<T>(string what, Func<Task<T>> action)
    {
        try
        {
            return await action().ConfigureAwait(false);
        }
        catch (Exception ex) when (IsExpected(ex))
        {
            throw Failure(what, ex);
        }
    }

    private static bool IsExpected(Exception ex) =>
        ex is InvalidOperationException or HttpRequestException or IOException or InvalidDataException
            or UnauthorizedAccessException or OperationCanceledException;

    private InvalidOperationException Failure(string what, Exception inner)
    {
        var message = $"{what}: {inner.Message}";
        _log("[comfy-tray] " + message);
        return new InvalidOperationException(message, inner);
    }
}
