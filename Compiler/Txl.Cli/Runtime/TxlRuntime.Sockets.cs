#nullable enable
using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading.Channels;

namespace TxlRuntime;

internal sealed class TxlTcpConnection : IDisposable
{
    public const int MaxMessageBytes = 1024 * 1024;
    private readonly byte[] data = new byte[MaxMessageBytes + 64 * 1024];
    private int length;
    private readonly SemaphoreSlim readGate = new(1, 1);
    private readonly SemaphoreSlim writeGate = new(1, 1);
    private readonly Decoder decoder = Encoding.UTF8.GetDecoder();
    private volatile bool closed;

    public TxlTcpConnection(string id, TcpClient client, Stream? stream = null, bool secure = false)
    {
        Id = id; Client = client; Stream = stream ?? client.GetStream(); Secure = secure;
        Remote = client.Client.RemoteEndPoint?.ToString() ?? "";
    }

    public string Id { get; }
    public string Remote { get; }
    public TcpClient Client { get; }
    public Stream Stream { get; }
    public bool Secure { get; }
    public bool IsOpen => !closed && Client.Connected;

    public async Task SendAsync(string text, CancellationToken ct)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        if (bytes.Length > MaxMessageBytes) throw new InvalidOperationException($"A single TCP message can be at most {MaxMessageBytes / 1024} KiB.");
        await writeGate.WaitAsync(ct).ConfigureAwait(false);
        try { await Stream.WriteAsync(bytes, ct).ConfigureAwait(false); }
        catch (Exception e) when (e is IOException or ObjectDisposedException or SocketException) { closed = true; throw new TxlConnectionClosedException("The TCP connection was closed."); }
        finally { writeGate.Release(); }
    }

    public async Task<string> ReadChunkAsync(CancellationToken ct)
    {
        await readGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (length > 0) { var pending = Decode(length); length = 0; return pending; }
            int n;
            try { n = await Stream.ReadAsync(data.AsMemory(0, 64 * 1024), ct).ConfigureAwait(false); }
            catch (Exception e) when (e is IOException or ObjectDisposedException or SocketException) { closed = true; throw new TxlConnectionClosedException("The TCP connection was closed."); }
            if (n == 0) { closed = true; throw new TxlConnectionClosedException("The remote host closed the TCP connection."); }
            return Decode(n);
        }
        finally { readGate.Release(); }
    }

    public async Task<string> ReadLineAsync(CancellationToken ct)
    {
        await readGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            while (true)
            {
                var newline = Array.IndexOf(data, (byte)'\n', 0, length);
                if (newline >= 0)
                {
                    var end = newline > 0 && data[newline - 1] == (byte)'\r' ? newline - 1 : newline;
                    if (end > MaxMessageBytes) throw new InvalidOperationException($"A TCP line can be at most {MaxMessageBytes / 1024} KiB.");
                    var line = Encoding.UTF8.GetString(data, 0, end);
                    Buffer.BlockCopy(data, newline + 1, data, 0, length - newline - 1);
                    length -= newline + 1;
                    return line;
                }
                if (length >= MaxMessageBytes) throw new InvalidOperationException($"A TCP line can be at most {MaxMessageBytes / 1024} KiB without a newline.");
                int n;
                try { n = await Stream.ReadAsync(data.AsMemory(length, data.Length - length), ct).ConfigureAwait(false); }
                catch (Exception e) when (e is IOException or ObjectDisposedException or SocketException) { closed = true; throw new TxlConnectionClosedException("The TCP connection was closed."); }
                if (n == 0)
                {
                    closed = true;
                    if (length == 0) throw new TxlConnectionClosedException("The remote host closed the TCP connection.");
                    var rest = Encoding.UTF8.GetString(data, 0, length); length = 0; return rest;
                }
                length += n;
            }
        }
        finally { readGate.Release(); }
    }

    private string Decode(int count)
    {
        var chars = new char[Encoding.UTF8.GetMaxCharCount(count)];
        var produced = decoder.GetChars(data, 0, count, chars, 0, false);
        return new string(chars, 0, produced);
    }

    public void Dispose() { closed = true; try { Stream.Dispose(); } catch { } try { Client.Dispose(); } catch { } }
}

internal sealed class TxlTcpServer : IDisposable
{
    public string Id { get; init; } = "";
    public TcpListener Listener { get; init; } = null!;
    public CancellationTokenSource Cts { get; init; } = new();
    public Channel<string> Accepted { get; } = Channel.CreateBounded<string>(new BoundedChannelOptions(64) { FullMode = BoundedChannelFullMode.DropOldest });
    public X509Certificate2? Certificate { get; init; }
    public int Port => ((IPEndPoint)Listener.LocalEndpoint).Port;
    public void Dispose() { Cts.Cancel(); try { Listener.Stop(); } catch { } Certificate?.Dispose(); }
}

internal sealed class TxlUdpSocket : IDisposable
{
    public string Id { get; init; } = "";
    public UdpClient Client { get; init; } = null!;
    public CancellationTokenSource Cts { get; init; } = new();
    public string? Handler { get; init; }
    public Channel<(string Text, string From)> Queue { get; } = Channel.CreateBounded<(string, string)>(new BoundedChannelOptions(256) { FullMode = BoundedChannelFullMode.DropOldest });
    public void Dispose() { Cts.Cancel(); try { Client.Dispose(); } catch { } }
}

public sealed partial class TxlEngine
{
    public const int MaxSocketHandles = 64;
    private readonly ConcurrentDictionary<string, TxlTcpConnection> tcpConnections = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, TxlTcpServer> tcpServers = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, TxlUdpSocket> udpSockets = new(StringComparer.OrdinalIgnoreCase);

    private int pendingAccepts;
    private static bool Dispose(IDisposable d) { try { d.Dispose(); } catch { } return false; }

    private void EnsureHandleRoom(string id)
    {
        if (tcpConnections.ContainsKey(id) || tcpServers.ContainsKey(id) || udpSockets.ContainsKey(id))
            throw new InvalidOperationException($"A socket named '{id}' already exists. Close it first or choose another name.");
        if (tcpConnections.Count + tcpServers.Count + udpSockets.Count + Volatile.Read(ref pendingAccepts) >= MaxSocketHandles)
            throw new InvalidOperationException($"At most {MaxSocketHandles} sockets can be open at once.");
    }

    private string IdArg(IReadOnlyList<string> args, int index = 0)
    {
        var id = host.ResolveValue(Arg(args, index)).Trim();
        if (id.Length == 0) throw new InvalidOperationException("A socket name is required.");
        return id;
    }

    private int PortArg(IReadOnlyList<string> args, int index, bool allowZero)
        => IntArg(args, index, "port", allowZero ? 0 : 1, 65535);

    private TxlTcpConnection Connection(string id) => tcpConnections.TryGetValue(id, out var c) ? c : throw new InvalidOperationException($"Unknown or closed TCP connection '{id}'.");

    private static CancellationTokenSource Limit(CancellationToken ct, int timeoutMs)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (timeoutMs > 0) cts.CancelAfter(timeoutMs);
        return cts;
    }

    private static async Task<T> Timed<T>(Func<CancellationToken, Task<T>> work, CancellationToken ct, int timeoutMs, string what)
    {
        using var limit = Limit(ct, timeoutMs);
        try { return await work(limit.Token).ConfigureAwait(true); }
        catch (OperationCanceledException) when (timeoutMs > 0 && limit.IsCancellationRequested && !ct.IsCancellationRequested)
        { throw new TimeoutException($"{what} timed out after {timeoutMs} ms."); }
    }

    private void StartHandler(string routine, IReadOnlyList<string> args)
    {
        var count = routines.TryGetValue(routine, out var r) ? r.Parameters.Count : 0;
        var passed = args.Take(count).ToList();
        _ = Task.Run(async () =>
        {
            try { await CallRoutineAsync(routine, passed, appCts.Token).ConfigureAwait(false); }
            catch (Exception e) when (e is not OperationCanceledException) { ReportError("handler " + routine, e); }
        });
    }

    private void RequireHandler(string routine, int maxParameters, string what)
    {
        if (!routines.TryGetValue(routine, out var r)) throw new InvalidOperationException($"{what} handler '{routine}' is not an async routine.");
        if (r.Parameters.Count > maxParameters) throw new InvalidOperationException($"{what} handler '{routine}' can declare at most {maxParameters} parameter(s).");
    }

    private static string? HandlerName(string value)
    {
        value = value.Trim();
        if (value.EndsWith("()", StringComparison.Ordinal)) value = value[..^2].Trim();
        return value.Length == 0 ? null : value;
    }

    private static IPAddress BindAddress(string? scope)
        => string.Equals(scope, "lan", StringComparison.OrdinalIgnoreCase) ? IPAddress.Any : IPAddress.Loopback;

    private static bool IsScope(string value) => value.Equals("local", StringComparison.OrdinalIgnoreCase) || value.Equals("lan", StringComparison.OrdinalIgnoreCase);

    // ----- TCP ----------------------------------------------------------------------------------------------------

    /// <summary>tcpConnect = id,host,port[,timeoutMs]</summary>
    private async Task TcpConnectAsync(IReadOnlyList<string> args, CancellationToken ct)
    {
        var id = IdArg(args);
        var hostName = host.ResolveValue(Arg(args, 1)).Trim();
        if (hostName.Length == 0) throw new InvalidOperationException("tcpConnect needs a host name.");
        var port = PortArg(args, 2, false);
        var timeout = OptionalIntArg(args, 3, "tcpConnect timeout", 10_000, 1, 120_000);
        EnsureHandleRoom(id);
        var client = new TcpClient { NoDelay = true };
        try { await Timed<bool>(async token => { await client.ConnectAsync(hostName, port, token).ConfigureAwait(false); return true; }, ct, timeout, $"Connecting to {hostName}:{port}").ConfigureAwait(true); }
        catch { client.Dispose(); throw; }
        var connection = new TxlTcpConnection(id, client);
        if (!tcpConnections.TryAdd(id, connection)) { connection.Dispose(); throw new InvalidOperationException($"A socket named '{id}' already exists."); }
    }

    private async Task TcpSendAsync(IReadOnlyList<string> args, bool line, CancellationToken ct)
    {
        var connection = Connection(IdArg(args));
        var text = host.ResolveValue(Arg(args, 1));
        await connection.SendAsync(line ? text + "\n" : text, ct).ConfigureAwait(true);
    }

    /// <summary>tcpReceive / tcpReadLine = id,resultState[,timeoutMs]</summary>
    private async Task TcpReceiveAsync(IReadOnlyList<string> args, bool line, CancellationToken ct)
    {
        var id = IdArg(args);
        var connection = Connection(id);
        var timeout = OptionalIntArg(args, 2, "receive timeout", 0, 0, 86_400_000);
        string text;
        try { text = await Timed(token => line ? connection.ReadLineAsync(token) : connection.ReadChunkAsync(token), ct, timeout, line ? "tcpReadLine" : "tcpReceive").ConfigureAwait(true); }
        catch (TxlConnectionClosedException) { tcpConnections.TryRemove(id, out var gone); gone?.Dispose(); throw; }
        SetOut(Arg(args, 1), text);
    }

    private void TcpClose(IReadOnlyList<string> args)
    {
        var id = IdArg(args);
        if (tcpConnections.TryRemove(id, out var connection)) connection.Dispose();
        else if (tcpServers.TryRemove(id, out var server)) server.Dispose();
        else if (udpSockets.TryRemove(id, out var udp)) udp.Dispose();
    }

    /// <summary>tcpListen = id,port[,handlerRoutine][,local|lan]. Handler receives (connectionId, remoteEndpoint).</summary>
    private void TcpListen(IReadOnlyList<string> args)
    {
        var id = IdArg(args);
        var port = PortArg(args, 1, true);
        var third = Arg(args, 2); var fourth = Arg(args, 3);
        string? handler = null; string? scope = null;
        if (third.Length > 0 && IsScope(third)) scope = third;
        else { handler = HandlerName(third); if (fourth.Length > 0) scope = fourth; }
        StartTcpServer(id, port, handler, scope, null);
    }

    /// <summary>tlsListen = id,port,certificateFile[,password][,handlerRoutine][,local|lan] — an encrypted tcpListen (certificate is a .pfx file).</summary>
    private void TlsListen(IReadOnlyList<string> args)
    {
        var id = IdArg(args);
        var port = PortArg(args, 1, true);
        var file = host.ResolveValue(Arg(args, 2)).Trim();
        if (file.Length == 0) throw new InvalidOperationException("tlsListen needs a certificate file (.pfx): tlsListen = id, 8443, server.pfx, password, handler.");
        var path = host is ITxlSystemHost system ? system.ResolveDataFile(file) : Path.GetFullPath(file);
        if (!File.Exists(path)) throw new FileNotFoundException($"Certificate file '{file}' was not found.", path);
        string? password = null, handler = null, scope = null;
        for (var i = 3; i < args.Count; i++)
        {
            var value = args[i];
            if (value.Length == 0) continue;
            if (IsScope(value)) scope = value;
            else if (i == 3 && !routines.ContainsKey(HandlerName(value) ?? "")) password = host.ResolveValue(value);
            else handler = HandlerName(value);
        }
        X509Certificate2 certificate;
        try { certificate = X509CertificateLoader.LoadPkcs12FromFile(path, password); }
        catch (Exception e) when (e is System.Security.Cryptography.CryptographicException or IOException)
        { throw new InvalidOperationException($"Could not open the certificate '{file}': {e.Message} (check the password)."); }
        try { StartTcpServer(id, port, handler, scope, certificate); }
        catch { certificate.Dispose(); throw; }
    }

    private void StartTcpServer(string id, int port, string? handler, string? scope, X509Certificate2? certificate)
    {
        if (scope is not null && !IsScope(scope)) throw new InvalidOperationException("The listener scope must be local (default, this PC only) or lan (all network interfaces).");
        if (handler is not null) RequireHandler(handler, 2, certificate is null ? "tcpListen" : "tlsListen");
        EnsureHandleRoom(id);
        var listener = new TcpListener(BindAddress(scope), port);
        try { listener.Start(64); }
        catch { listener.Stop(); throw; }
        var server = new TxlTcpServer { Id = id, Listener = listener, Cts = CancellationTokenSource.CreateLinkedTokenSource(appCts.Token), Certificate = certificate };
        if (!tcpServers.TryAdd(id, server)) { server.Cts.Cancel(); listener.Stop(); throw new InvalidOperationException($"A socket named '{id}' already exists."); }
        _ = Task.Run(async () =>
        {
            var counter = 0;
            try
            {
                while (!server.Cts.IsCancellationRequested)
                {
                    var client = await listener.AcceptTcpClientAsync(server.Cts.Token).ConfigureAwait(false);
                    client.NoDelay = true;
                    var connId = id + "-" + (++counter).ToString(CultureInfo.InvariantCulture);
                    // Reserve the slot before the (possibly slow) TLS handshake.
                    if (Interlocked.Increment(ref pendingAccepts) + tcpConnections.Count + tcpServers.Count + udpSockets.Count > MaxSocketHandles)
                    { Interlocked.Decrement(ref pendingAccepts); client.Dispose(); continue; }
                    _ = Task.Run(async () =>
                    {
                        TxlTcpConnection connection;
                        SslStream? pending = null;
                        try
                        {
                            if (certificate is null) connection = new TxlTcpConnection(connId, client);
                            else
                            {
                                var ssl = pending = new SslStream(client.GetStream(), false);
                                using var handshake = CancellationTokenSource.CreateLinkedTokenSource(server.Cts.Token); handshake.CancelAfter(10_000);
                                await ssl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = certificate, EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13 }, handshake.Token).ConfigureAwait(false);
                                connection = new TxlTcpConnection(connId, client, ssl, true);
                            }
                        }
                        catch (Exception) { pending?.Dispose(); client.Dispose(); Interlocked.Decrement(ref pendingAccepts); return; } // failed handshakes are dropped quietly
                        var added = tcpConnections.TryAdd(connId, connection);
                        Interlocked.Decrement(ref pendingAccepts);
                        if (!added) { connection.Dispose(); return; }
                        if (handler is not null) StartHandler(handler, new[] { connId, connection.Remote });
                        else server.Accepted.Writer.TryWrite(connId);
                    });
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception e) when (e is ObjectDisposedException or SocketException) { }
        });
    }

    /// <summary>tlsConnect = id,host,port[,timeoutMs][,insecure] — an encrypted tcpConnect. The server certificate is validated unless `insecure` is given (for self-signed test servers only).</summary>
    private async Task TlsConnectAsync(IReadOnlyList<string> args, CancellationToken ct)
    {
        var id = IdArg(args);
        var hostName = host.ResolveValue(Arg(args, 1)).Trim();
        if (hostName.Length == 0) throw new InvalidOperationException("tlsConnect needs a host name.");
        var port = PortArg(args, 2, false);
        var insecure = args.Skip(3).Any(a => host.ResolveValue(a).Equals("insecure", StringComparison.OrdinalIgnoreCase));
        var timeout = int.TryParse(host.ResolveValue(Arg(args, 3)), NumberStyles.Integer, CultureInfo.InvariantCulture, out var t) ? Math.Clamp(t, 1, 120_000) : 10_000;
        EnsureHandleRoom(id);
        var client = new TcpClient { NoDelay = true };
        try
        {
            await Timed<bool>(async token =>
            {
                await client.ConnectAsync(hostName, port, token).ConfigureAwait(false);
                var ssl = new SslStream(client.GetStream(), false, insecure ? (_, _, _, _) => true : null);
                var owned = false;
                try
                {
                try { await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = hostName, EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13 }, token).ConfigureAwait(false); }
                catch (AuthenticationException e) { throw new InvalidOperationException($"TLS handshake with {hostName}:{port} failed: {e.Message}" + (insecure ? "" : " For a self-signed test server add `insecure` as the last argument.")); }
                var connection = new TxlTcpConnection(id, client, ssl, true);
                if (!tcpConnections.TryAdd(id, connection)) { connection.Dispose(); throw new InvalidOperationException($"A socket named '{id}' already exists."); }
                owned = true;
                return true;
                }
                finally { if (!owned) ssl.Dispose(); }
            }, ct, timeout, $"Connecting to {hostName}:{port}").ConfigureAwait(true);
        }
        catch { client.Dispose(); throw; }
    }

    /// <summary>tcpAccept = serverId,connectionIdState[,timeoutMs] — for listeners without a handler.</summary>
    private async Task TcpAcceptAsync(IReadOnlyList<string> args, CancellationToken ct)
    {
        var id = IdArg(args);
        if (!tcpServers.TryGetValue(id, out var server)) throw new InvalidOperationException($"Unknown TCP listener '{id}'.");
        var timeout = OptionalIntArg(args, 2, "tcpAccept timeout", 0, 0, 86_400_000);
        var connId = await Timed(token => server.Accepted.Reader.ReadAsync(token).AsTask(), ct, timeout, "tcpAccept").ConfigureAwait(true);
        SetOut(Arg(args, 1), connId);
    }

    private void TcpStop(IReadOnlyList<string> args)
    {
        var id = IdArg(args);
        if (tcpServers.TryRemove(id, out var server)) server.Dispose();
    }

    private int TcpPort(IReadOnlyList<string> args)
    {
        var id = IdArg(args);
        if (tcpServers.TryGetValue(id, out var server)) return server.Port;
        if (udpSockets.TryGetValue(id, out var udp)) return ((IPEndPoint)udp.Client.Client.LocalEndPoint!).Port;
        throw new InvalidOperationException($"Unknown TCP listener or UDP socket '{id}'.");
    }

    private string TcpStatus(string id)
    {
        id = id.Trim();
        if (tcpServers.ContainsKey(id)) return "listening";
        if (udpSockets.ContainsKey(id)) return "open";
        return tcpConnections.TryGetValue(id, out var c) ? (c.IsOpen ? "open" : "closed") : "unknown";
    }

    // ----- UDP ----------------------------------------------------------------------------------------------------

    private TxlUdpSocket StartUdp(string id, UdpClient client, string? handler)
    {
        var socket = new TxlUdpSocket { Id = id, Client = client, Handler = handler, Cts = CancellationTokenSource.CreateLinkedTokenSource(appCts.Token) };
        if (!udpSockets.TryAdd(id, socket)) { socket.Dispose(); throw new InvalidOperationException($"A socket named '{id}' already exists."); }
        _ = Task.Run(async () =>
        {
            try
            {
                while (!socket.Cts.IsCancellationRequested)
                {
                    var result = await client.ReceiveAsync(socket.Cts.Token).ConfigureAwait(false);
                    var text = Encoding.UTF8.GetString(result.Buffer);
                    var from = result.RemoteEndPoint.ToString();
                    if (handler is not null) StartHandler(handler, new[] { id, text, from });
                    else socket.Queue.Writer.TryWrite((text, from));
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception e) when (e is ObjectDisposedException or SocketException) { }
        });
        return socket;
    }

    /// <summary>udpBind = id,port[,handlerRoutine][,local|lan]. Handler receives (id, text, from).</summary>
    private void UdpBind(IReadOnlyList<string> args)
    {
        var id = IdArg(args);
        var port = PortArg(args, 1, true);
        var third = Arg(args, 2); var fourth = Arg(args, 3);
        string? handler = null; string? scope = null;
        if (third.Length > 0 && IsScope(third)) scope = third;
        else { handler = HandlerName(third); if (fourth.Length > 0) scope = fourth; }
        if (scope is not null && !IsScope(scope)) throw new InvalidOperationException("udpBind scope must be local (default) or lan.");
        if (handler is not null) RequireHandler(handler, 3, "udpBind");
        EnsureHandleRoom(id);
        StartUdp(id, new UdpClient(new IPEndPoint(BindAddress(scope), port)), handler);
    }

    /// <summary>udpSend = id,host,port,text — the socket is created on first use (unbound, ephemeral port) when the id is new.</summary>
    private async Task UdpSendAsync(IReadOnlyList<string> args, CancellationToken ct)
    {
        var id = IdArg(args);
        var hostName = host.ResolveValue(Arg(args, 1)).Trim();
        var port = PortArg(args, 2, false);
        var bytes = Encoding.UTF8.GetBytes(host.ResolveValue(Arg(args, 3)));
        if (bytes.Length > 65_507) throw new InvalidOperationException("A UDP datagram can carry at most 65507 bytes.");
        // Resolve first: a bad destination must not leave a socket behind.
        if (!IPAddress.TryParse(hostName, out var address))
        {
            var found = await Dns.GetHostAddressesAsync(hostName, ct).ConfigureAwait(true);
            address = found.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork) ?? throw new InvalidOperationException($"No IPv4 address found for '{hostName}'.");
        }
        if (address.AddressFamily != AddressFamily.InterNetwork) throw new InvalidOperationException("TXL UDP supports IPv4 addresses.");
        if (!udpSockets.TryGetValue(id, out var socket))
        {
            EnsureHandleRoom(id);
            // Talking to this PC only must not open a port on the network.
            socket = StartUdp(id, new UdpClient(new IPEndPoint(IPAddress.IsLoopback(address) ? IPAddress.Loopback : IPAddress.Any, 0)), null);
        }
        await socket.Client.SendAsync(bytes, bytes.Length, new IPEndPoint(address, port)).ConfigureAwait(true);
    }

    /// <summary>udpReceive = id,textState[,fromState[,timeoutMs]]</summary>
    private async Task UdpReceiveAsync(IReadOnlyList<string> args, CancellationToken ct)
    {
        var id = IdArg(args);
        if (!udpSockets.TryGetValue(id, out var socket)) throw new InvalidOperationException($"Unknown UDP socket '{id}'.");
        if (socket.Handler is not null) throw new InvalidOperationException($"UDP socket '{id}' delivers datagrams to its handler routine, so udpReceive cannot be used on it.");
        var timeout = OptionalIntArg(args, 3, "udpReceive timeout", 0, 0, 86_400_000);
        var (text, from) = await Timed(token => socket.Queue.Reader.ReadAsync(token).AsTask(), ct, timeout, "udpReceive").ConfigureAwait(true);
        SetOut(Arg(args, 1), text);
        if (args.Count > 2) SetOut(args[2], from);
    }

    private void UdpClose(IReadOnlyList<string> args)
    {
        var id = IdArg(args);
        if (udpSockets.TryRemove(id, out var socket)) socket.Dispose();
    }

    private void DisposeNetwork()
    {
        foreach (var c in tcpConnections.Values) c.Dispose();
        foreach (var s in tcpServers.Values) s.Dispose();
        foreach (var u in udpSockets.Values) u.Dispose();
        tcpConnections.Clear(); tcpServers.Clear(); udpSockets.Clear();
    }
}
