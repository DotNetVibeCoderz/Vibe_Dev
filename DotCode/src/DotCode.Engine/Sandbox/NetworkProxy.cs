using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace DotCode.Engine.Sandbox;

/// <summary>Loopback HTTP proxy that enforces <c>sandbox.allowedDomains</c> for sandboxed shell commands. Handles
/// <c>CONNECT host:port</c> (HTTPS and other TLS tunnels) and plain <c>http://</c> requests in absolute form;
/// anything else is refused. Sandboxed shells reach it through HTTP(S)_PROXY / ALL_PROXY. One proxy per distinct
/// allowlist, alive for the process.</summary>
public sealed class NetworkProxy : IDisposable
{
    private static readonly ConcurrentDictionary<string, NetworkProxy> Proxies = new(StringComparer.Ordinal);

    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    private readonly string[] _allowed;

    public int Port { get; }
    public string Url => $"http://127.0.0.1:{Port}";
    public IReadOnlyList<string> AllowedDomains => _allowed;

    /// <summary>Hosts refused so far (most recent last, capped), for diagnostics and failure hints.</summary>
    public ConcurrentQueue<string> Denied { get; } = new();

    private long _deniedCount;
    /// <summary>Total refusals since start (a command records it before running to find its own refusals).</summary>
    public long DeniedCount => Interlocked.Read(ref _deniedCount);

    /// <summary>Hosts refused after <paramref name="mark"/> (a value of <see cref="DeniedCount"/>).</summary>
    public IReadOnlyList<string> DeniedSince(long mark)
    {
        var n = (int)Math.Min(DeniedCount - mark, 50);
        return n <= 0 ? [] : Denied.ToArray().TakeLast(n).Distinct(StringComparer.Ordinal).ToList();
    }

    private NetworkProxy(IEnumerable<string> allowed)
    {
        _allowed = allowed.Select(d => d.Trim().TrimEnd('.').ToLowerInvariant()).Where(d => d.Length > 0).Distinct().ToArray();
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _ = AcceptLoopAsync();
    }

    /// <summary>The shared proxy for this allowlist (started on first use).</summary>
    public static NetworkProxy For(IReadOnlyList<string> allowedDomains)
    {
        var key = string.Join(",", allowedDomains.Select(d => d.Trim().ToLowerInvariant()).Order(StringComparer.Ordinal));
        return Proxies.GetOrAdd(key, _ => new NetworkProxy(allowedDomains));
    }

    /// <summary><c>example.com</c> matches only that host; <c>*.example.com</c> matches its subdomains (not the apex);
    /// <c>*</c> matches everything. Case-insensitive, ports ignored.</summary>
    public static bool Matches(IEnumerable<string> allowed, string host)
    {
        host = host.Trim().TrimEnd('.').ToLowerInvariant();
        if (host.StartsWith('[') && host.EndsWith(']')) host = host[1..^1];
        foreach (var raw in allowed)
        {
            var d = raw.Trim().TrimEnd('.').ToLowerInvariant();
            if (d == "*" || d == host) return true;
            if (d.StartsWith("*.", StringComparison.Ordinal) && host.EndsWith(d[1..], StringComparison.Ordinal) && host.Length > d.Length - 1) return true;
        }
        return false;
    }

    public bool IsAllowed(string host) => Matches(_allowed, host);

    private async Task AcceptLoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await _listener.AcceptTcpClientAsync(_cts.Token).ConfigureAwait(false); }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException) { return; }
            _ = Task.Run(() => HandleAsync(client));
        }
    }

    private async Task HandleAsync(TcpClient client)
    {
        using var _ = client;
        try
        {
            var stream = client.GetStream();
            var (head, extra) = await ReadHeadAsync(stream).ConfigureAwait(false);
            if (head is null) return;
            var firstLine = head[..head.IndexOf("\r\n", StringComparison.Ordinal)];
            var parts = firstLine.Split(' ');
            if (parts.Length < 3) { await RefuseAsync(stream, 400, "Bad Request", "Malformed request").ConfigureAwait(false); return; }
            var (method, target, version) = (parts[0], parts[1], parts[2]);

            string host;
            int port;
            string? forwardHead = null;
            if (method.Equals("CONNECT", StringComparison.OrdinalIgnoreCase))
            {
                if (!TrySplitHostPort(target, 443, out host, out port)) { await RefuseAsync(stream, 400, "Bad Request", "Bad CONNECT target").ConfigureAwait(false); return; }
            }
            else if (Uri.TryCreate(target, UriKind.Absolute, out var uri) && uri.Scheme == "http")
            {
                host = uri.IdnHost;
                port = uri.Port;
                // Origin-form request line; drop proxy-only headers.
                var lines = head.Split("\r\n").Skip(1).Where(l => !l.StartsWith("Proxy-", StringComparison.OrdinalIgnoreCase));
                forwardHead = $"{method} {uri.PathAndQuery} {version}\r\n" + string.Join("\r\n", lines);
            }
            else
            {
                await RefuseAsync(stream, 400, "Bad Request", "Only CONNECT and absolute http:// requests are proxied").ConfigureAwait(false);
                return;
            }

            if (!IsAllowed(host))
            {
                Denied.Enqueue(host);
                Interlocked.Increment(ref _deniedCount);
                while (Denied.Count > 50) Denied.TryDequeue(out var _);
                await RefuseAsync(stream, 403, "Forbidden", $"DotCode sandbox: {host} is not in sandbox.allowedDomains").ConfigureAwait(false);
                return;
            }

            using var upstream = new TcpClient();
            try { await upstream.ConnectAsync(host, port, _cts.Token).ConfigureAwait(false); }
            catch (SocketException ex)
            {
                await RefuseAsync(stream, 502, "Bad Gateway", $"DotCode sandbox proxy could not reach {host}:{port}: {ex.SocketErrorCode}").ConfigureAwait(false);
                return;
            }
            var up = upstream.GetStream();
            if (forwardHead is null)
                await stream.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 200 Connection established\r\n\r\n"), _cts.Token).ConfigureAwait(false);
            else
                await up.WriteAsync(Encoding.Latin1.GetBytes(forwardHead), _cts.Token).ConfigureAwait(false);
            if (extra.Length > 0) await up.WriteAsync(extra, _cts.Token).ConfigureAwait(false);

            using var done = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
            var a = PumpAsync(stream, up, done.Token);
            var b = PumpAsync(up, stream, done.Token);
            await Task.WhenAny(a, b).ConfigureAwait(false);
            await done.CancelAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or ObjectDisposedException) { }
    }

    private static async Task PumpAsync(Stream from, Stream to, CancellationToken ct)
    {
        var buffer = new byte[16 * 1024];
        try
        {
            int n;
            while ((n = await from.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
                await to.WriteAsync(buffer.AsMemory(0, n), ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or ObjectDisposedException) { }
    }

    /// <summary>Reads up to the end of the request head (max 64 KB); returns the head (with the final CRLFCRLF
    /// stripped to one CRLF) and any body bytes already read.</summary>
    private static async Task<(string? Head, byte[] Extra)> ReadHeadAsync(NetworkStream stream)
    {
        var buffer = new byte[64 * 1024];
        var count = 0;
        while (count < buffer.Length)
        {
            var n = await stream.ReadAsync(buffer.AsMemory(count)).ConfigureAwait(false);
            if (n == 0) return (null, []);
            count += n;
            var end = buffer.AsSpan(0, count).IndexOf("\r\n\r\n"u8);
            if (end >= 0)
                return (Encoding.Latin1.GetString(buffer, 0, end + 2) + "\r\n", buffer[(end + 4)..count]);
        }
        return (null, []);
    }

    private static bool TrySplitHostPort(string target, int defaultPort, out string host, out int port)
    {
        port = defaultPort;
        host = target;
        var colon = target.LastIndexOf(':');
        if (colon > 0 && !target.EndsWith(']'))
        {
            host = target[..colon];
            if (!int.TryParse(target[(colon + 1)..], out port) || port is <= 0 or > 65535) return false;
        }
        return host.Length > 0;
    }

    private static async Task RefuseAsync(NetworkStream stream, int code, string reason, string message)
    {
        var body = Encoding.UTF8.GetBytes(message + "\n");
        var head = $"HTTP/1.1 {code} {reason}\r\nContent-Type: text/plain; charset=utf-8\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n";
        try
        {
            await stream.WriteAsync(Encoding.ASCII.GetBytes(head)).ConfigureAwait(false);
            await stream.WriteAsync(body).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or SocketException) { }
    }

    public void Dispose()
    {
        _cts.Cancel();
        _listener.Stop();
        _cts.Dispose();
    }
}
