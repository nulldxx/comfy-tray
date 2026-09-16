using System;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;

namespace ComfyTray;

/// <summary>
/// A very small HTTP/1.1 server exposing <see cref="ApiRoutes"/> over a plain TCP socket.
///
/// <para>
/// Hand-rolled rather than built on <see cref="HttpListener"/> on purpose. HttpListener goes
/// through http.sys, which refuses any prefix other than loopback unless an administrator has
/// added a URL ACL (<c>netsh http add urlacl</c>). ComfyTray is a per-user install with no
/// elevation, so it cannot create one — whereas binding a listening socket to any address needs
/// no privilege at all. The API is three routes with no request bodies, so what is given up by
/// not having http.sys parse for us is small.
/// </para>
///
/// <para>
/// Every worker is a background thread and <see cref="Dispose"/> never joins one. Requests are
/// serviced by marshalling onto the UI thread, and Dispose is itself called from the UI thread,
/// so waiting for an in-flight request there would deadlock.
/// </para>
/// </summary>
internal sealed class ApiServer : IDisposable
{
    /// <summary>Cap on the request line plus headers. Anything larger is a 400, not a buffer.</summary>
    private const int MaxHeaderBytes = 16 * 1024;

    /// <summary>How much of a request body is read and discarded before the connection is dropped.</summary>
    private const int MaxBodyBytes = 64 * 1024;

    private static readonly TimeSpan SocketTimeout = TimeSpan.FromSeconds(15);

    private readonly string _host;
    private readonly int _requestedPort;
    private readonly IApiActions _actions;
    private readonly Action<string> _log;

    private TcpListener? _listener;
    private volatile bool _disposed;

    public ApiServer(string host, int port, IApiActions actions, Action<string> log)
    {
        ArgumentNullException.ThrowIfNull(actions);
        ArgumentNullException.ThrowIfNull(log);

        _host = string.IsNullOrWhiteSpace(host) ? "0.0.0.0" : host;
        _requestedPort = port;
        _actions = actions;
        _log = log;
    }

    /// <summary>The port actually bound, which differs from the requested one when port 0 was asked for.</summary>
    public int Port { get; private set; }

    /// <summary>Where the API can be reached, for logs and the About box.</summary>
    public string Url => string.Create(CultureInfo.InvariantCulture, $"http://{_host}:{Port}/");

    /// <summary>
    /// Binds and starts accepting. A failure to bind — almost always the port being taken — is
    /// logged and swallowed: the tray must still come up with a working menu.
    /// </summary>
    /// <returns>True when the server is listening.</returns>
    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Design", "CA1031:DoNotCatchGeneralExceptionTypes",
        Justification = "Nothing about the REST API is worth failing the tray's startup over.")]
    public bool Start()
    {
        if (!IPAddress.TryParse(_host, out var address))
        {
            _log($"[comfy-tray] REST API: '{_host}' is not an IP address; falling back to loopback.");
            address = IPAddress.Loopback;
        }

        try
        {
            var listener = new TcpListener(address, _requestedPort);
            listener.Start();
            _listener = listener;
            Port = ((IPEndPoint)listener.LocalEndpoint).Port;
        }
        catch (Exception ex)
        {
            _log($"[comfy-tray] REST API not started: {ex.Message}");
            return false;
        }

        var thread = new Thread(AcceptLoop)
        {
            IsBackground = true,
            Name = "ComfyTray API",
        };
        thread.Start();
        return true;
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Design", "CA1031:DoNotCatchGeneralExceptionTypes",
        Justification = "The accept loop is the last thing on its thread; an escaping exception would take the process down.")]
    private void AcceptLoop()
    {
        var listener = _listener;
        while (!_disposed && listener != null)
        {
            TcpClient client;
            try
            {
                client = listener.AcceptTcpClient();
            }
            catch (Exception) when (_disposed)
            {
                // Dispose stopped the listener out from under us, which is how this loop ends.
                return;
            }
            catch (Exception ex)
            {
                _log($"[comfy-tray] REST API stopped accepting: {ex.Message}");
                return;
            }

            ThreadPool.QueueUserWorkItem(static state =>
            {
                var (server, connection) = ((ApiServer, TcpClient))state!;
                server.Serve(connection);
            }, (this, client));
        }
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Design", "CA1031:DoNotCatchGeneralExceptionTypes",
        Justification = "A malformed or abandoned request must never take the listener or the tray down.")]
    private void Serve(TcpClient client)
    {
        try
        {
            using (client)
            {
                client.ReceiveTimeout = (int)SocketTimeout.TotalMilliseconds;
                client.SendTimeout = (int)SocketTimeout.TotalMilliseconds;

                using var stream = client.GetStream();
                var request = ReadRequest(stream);
                var response = request is null
                    ? new ApiResponse(400, "text/plain; charset=utf-8", "Bad Request")
                    : ApiRoutes.Handle(request.Value.Method, request.Value.Target, _actions);

                var head = request?.Method.Equals("HEAD", StringComparison.OrdinalIgnoreCase) == true;
                Write(stream, response, includeBody: !head);
            }
        }
        catch (Exception ex)
        {
            _log($"[comfy-tray] REST API request failed: {ex.Message}");
        }
    }

    /// <summary>
    /// Reads the request line and headers, then reads and discards any body so the client sees a
    /// clean response rather than a reset. Returns null when the request is unusable.
    /// </summary>
    private static (string Method, string Target)? ReadRequest(Stream stream)
    {
        var buffer = new byte[MaxHeaderBytes];
        var count = 0;
        var end = -1;

        while (count < buffer.Length)
        {
            var read = stream.Read(buffer, count, buffer.Length - count);
            if (read <= 0)
            {
                break;
            }

            count += read;
            end = Find(buffer, count);
            if (end >= 0)
            {
                break;
            }
        }

        if (end < 0)
        {
            return null;
        }

        var header = Encoding.ASCII.GetString(buffer, 0, end);
        var lines = header.Split("\r\n", StringSplitOptions.None);
        var parts = lines[0].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2)
        {
            return null;
        }

        DiscardBody(stream, lines, alreadyRead: count - (end + 4));
        return (parts[0], parts[1]);

        // Offset of the blank line that ends the headers, or -1.
        static int Find(byte[] bytes, int length)
        {
            for (var i = 0; i + 3 < length; i++)
            {
                if (bytes[i] == '\r' && bytes[i + 1] == '\n' && bytes[i + 2] == '\r' && bytes[i + 3] == '\n')
                {
                    return i;
                }
            }

            return -1;
        }
    }

    /// <summary>
    /// Drains up to <see cref="MaxBodyBytes"/> of body. None of the routes take one, but a client
    /// that sent one gets its response instead of a connection reset mid-write.
    /// </summary>
    private static void DiscardBody(Stream stream, string[] headerLines, int alreadyRead)
    {
        var length = 0;
        foreach (var line in headerLines)
        {
            if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase) &&
                int.TryParse(line.AsSpan("Content-Length:".Length).Trim(), CultureInfo.InvariantCulture, out var parsed))
            {
                length = parsed;
                break;
            }
        }

        var remaining = Math.Min(length, MaxBodyBytes) - alreadyRead;
        var scratch = new byte[4096];
        while (remaining > 0)
        {
            var read = stream.Read(scratch, 0, Math.Min(scratch.Length, remaining));
            if (read <= 0)
            {
                return;
            }

            remaining -= read;
        }
    }

    private static void Write(Stream stream, ApiResponse response, bool includeBody)
    {
        var body = Encoding.UTF8.GetBytes(response.Body);

        var head = new StringBuilder()
            .Append(CultureInfo.InvariantCulture, $"HTTP/1.1 {response.Status} {ReasonPhrase(response.Status)}\r\n")
            .Append(CultureInfo.InvariantCulture, $"Content-Type: {response.ContentType}\r\n")
            .Append(CultureInfo.InvariantCulture, $"Content-Length: {body.Length}\r\n");

        if (response.Allow != null)
        {
            head.Append(CultureInfo.InvariantCulture, $"Allow: {response.Allow}\r\n");
        }

        head.Append("Connection: close\r\n\r\n");

        var headBytes = Encoding.ASCII.GetBytes(head.ToString());
        stream.Write(headBytes, 0, headBytes.Length);
        if (includeBody)
        {
            stream.Write(body, 0, body.Length);
        }

        stream.Flush();
    }

    private static string ReasonPhrase(int status) => status switch
    {
        200 => "OK",
        400 => "Bad Request",
        404 => "Not Found",
        405 => "Method Not Allowed",
        _ => "Internal Server Error",
    };

    /// <summary>
    /// Stops accepting. Deliberately does not wait for in-flight requests: see the class remarks.
    /// </summary>
    public void Dispose()
    {
        _disposed = true;

        // Disposing the listener closes the socket, which is what breaks the accept loop out of
        // its blocking AcceptTcpClient: it throws, sees _disposed, and returns.
        _listener?.Dispose();
        _listener = null;
    }
}
