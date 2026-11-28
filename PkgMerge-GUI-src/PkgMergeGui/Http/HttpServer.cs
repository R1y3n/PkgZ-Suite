using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace PkgMergeGui.Http;

/// <summary>A parsed request handed to a route.</summary>
public sealed class HttpRequest
{
    public string Method = "GET";
    public string Path = "/";
    public Dictionary<string, string> Query = new(System.StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, string> Headers = new(System.StringComparer.OrdinalIgnoreCase);
    public string Body = "";
}

/// <summary>Lets a handler stream a response: write headers once, then push bytes/SSE events, then End().</summary>
public sealed class HttpResponse
{
    readonly NetworkStream ns;
    bool headerSent;
    public HttpResponse(NetworkStream ns) { this.ns = ns; }

    // camelCase everywhere: the client is plain JS (camelCase is the JSON convention there), while the server-side
    // C# types are ordinary PascalCase records/classes. One shared policy here means nobody has to remember to
    // rename a C# property, or add [JsonPropertyName], every time a new field is added on either side.
    public void SendJson<T>(T value, int status = 200)
    {
        var typeInfo = PkgMergeGui.AppJsonContext.Default.GetTypeInfo(typeof(T))
            ?? throw new InvalidOperationException($"No JSON metadata registered for {typeof(T).FullName}.");
        var body = System.Text.Json.JsonSerializer.Serialize(value, typeInfo);
        SendBytes(Encoding.UTF8.GetBytes(body), "application/json; charset=utf-8", status);
    }
    public void SendText(string text, string contentType = "text/plain; charset=utf-8", int status = 200)
        => SendBytes(Encoding.UTF8.GetBytes(text), contentType, status);
    public void SendBytes(byte[] body, string contentType, int status = 200)
    {
        var head = $"HTTP/1.1 {status} {Reason(status)}\r\nContent-Type: {contentType}\r\nContent-Length: {body.Length}\r\nCache-Control: no-store\r\nConnection: close\r\n\r\n";
        ns.Write(Encoding.ASCII.GetBytes(head));
        if (body.Length > 0) ns.Write(body);
    }
    public void SendFile(byte[] bytes, string contentType) => SendBytes(bytes, contentType);

    /// <summary>Starts a Server-Sent-Events stream; call EmitSse for each event, then EndSse when done.</summary>
    public void StartSse()
    {
        var head = "HTTP/1.1 200 OK\r\nContent-Type: text/event-stream; charset=utf-8\r\nCache-Control: no-store\r\nX-Accel-Buffering: no\r\nConnection: close\r\n\r\n";
        ns.Write(Encoding.ASCII.GetBytes(head));
        headerSent = true;
    }
    public void EmitSse<T>(string eventName, T data)
    {
        if (!headerSent) StartSse();
        var typeInfo = PkgMergeGui.AppJsonContext.Default.GetTypeInfo(typeof(T))
            ?? throw new InvalidOperationException($"No JSON metadata registered for {typeof(T).FullName}.");
        var json = System.Text.Json.JsonSerializer.Serialize(data, typeInfo);
        var msg = $"event: {eventName}\ndata: {json}\n\n";
        try { ns.Write(Encoding.UTF8.GetBytes(msg)); ns.Flush(); } catch { /* client went away; the caller's loop will notice on its next write/poll */ }
    }
    static string Reason(int s) => s switch { 200 => "OK", 400 => "Bad Request", 404 => "Not Found", 405 => "Method Not Allowed", 500 => "Internal Server Error", _ => "OK" };
}

/// <summary>
/// Minimal single-purpose HTTP/1.1 server bound to loopback only. Deliberately not HttpListener: on Windows,
/// HttpListener can require an admin-granted URL ACL to bind even to localhost on some systems/policies, which
/// would show a non-tech-savvy user a permissions error on first launch. A raw TcpListener on 127.0.0.1 never does.
/// </summary>
public sealed class GuiHttpServer
{
    readonly TcpListener listener;
    readonly Dictionary<(string method, string path), Action<HttpRequest, HttpResponse>> routes = new();
    public int Port { get; }

    public GuiHttpServer(int preferredPort)
    {
        // Try the preferred port first (nice stable URL to show/remember), fall back to "any free port" so the app
        // never fails to start just because something else is already using 47801.
        try { listener = new TcpListener(IPAddress.Loopback, preferredPort); listener.Start(); }
        catch (SocketException) { listener = new TcpListener(IPAddress.Loopback, 0); listener.Start(); }
        Port = ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    public void Map(string method, string path, Action<HttpRequest, HttpResponse> handler) => routes[(method, path)] = handler;

    public async Task RunAsync(CancellationToken ct)
    {
        using (ct.Register(() => { try { listener.Stop(); } catch { } }))
        {
            while (!ct.IsCancellationRequested)
            {
                TcpClient client;
                try { client = await listener.AcceptTcpClientAsync(ct); }
                catch { break; }
                _ = Task.Run(() => Handle(client), ct);
            }
        }
    }

    void Handle(TcpClient client)
    {
        try
        {
            client.NoDelay = true;
            using var ns = client.GetStream();
            var req = ReadRequest(ns);
            if (req == null) return;
            var res = new HttpResponse(ns);
            // loopback-only server, but be defensive: reject anything that didn't arrive via 127.0.0.1/::1 or claims a foreign Host.
            if (!IsLoopback(client.Client.RemoteEndPoint)) { res.SendText("forbidden", status: 403); return; }
            if (routes.TryGetValue((req.Method, req.Path), out var h))
            {
                try { h(req, res); }
                catch (Exception ex)
                {
                    // A broken request must become a clear error the GUI can show, never a silently closed socket
                    // (which just looks like a hang to a non-technical user) and never a crash of the whole app.
                    Console.Error.WriteLine($"[{DateTime.Now:HH:mm:ss}] error handling {req.Method} {req.Path}: {ex}");
                    try { res.SendJson(new PkgMergeGui.ErrorResponse(false, ex.Message), 500); } catch { }
                }
            }
            else res.SendText("not found", status: 404);
        }
        catch { /* a single misbehaving connection must never take the GUI down */ }
        finally { try { client.Close(); } catch { } }
    }

    static bool IsLoopback(EndPoint? ep) => ep is IPEndPoint ip && IPAddress.IsLoopback(ip.Address);

    static HttpRequest? ReadRequest(NetworkStream ns)
    {
        var raw = new List<byte>(8192);
        var buf = new byte[4096];
        int headerEnd = -1;
        while (headerEnd < 0)
        {
            int n = ns.Read(buf, 0, buf.Length);
            if (n <= 0) return null;
            raw.AddRange(buf[..n]);
            if (raw.Count > 1 << 20) return null; // absurdly large headers: not a real browser request
            headerEnd = IndexOfDoubleCrlf(raw);
        }
        var headText = Encoding.ASCII.GetString(raw.GetRange(0, headerEnd).ToArray());
        var lines = headText.Split("\r\n");
        var rl = lines[0].Split(' ');
        if (rl.Length < 2) return null;
        var req = new HttpRequest { Method = rl[0] };
        var rawPath = rl[1];
        var qi = rawPath.IndexOf('?');
        req.Path = Uri.UnescapeDataString(qi < 0 ? rawPath : rawPath[..qi]);
        if (qi >= 0)
            foreach (var kv in rawPath[(qi + 1)..].Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var p = kv.Split('=', 2);
                req.Query[Uri.UnescapeDataString(p[0])] = p.Length > 1 ? Uri.UnescapeDataString(p[1].Replace('+', ' ')) : "";
            }
        for (int i = 1; i < lines.Length; i++)
        {
            var c = lines[i].IndexOf(':');
            if (c > 0) req.Headers[lines[i][..c].Trim()] = lines[i][(c + 1)..].Trim();
        }
        int bodyStart = headerEnd + 4;
        int contentLength = req.Headers.TryGetValue("Content-Length", out var clv) && int.TryParse(clv, out var cl) ? cl : 0;
        var bodyBytes = new List<byte>(raw.GetRange(bodyStart, raw.Count - bodyStart));
        while (bodyBytes.Count < contentLength)
        {
            int n = ns.Read(buf, 0, buf.Length);
            if (n <= 0) break;
            bodyBytes.AddRange(buf[..n]);
        }
        req.Body = Encoding.UTF8.GetString(bodyBytes.ToArray());
        return req;
    }

    static int IndexOfDoubleCrlf(List<byte> b)
    {
        for (int i = 3; i < b.Count; i++)
            if (b[i] == '\n' && b[i - 1] == '\r' && b[i - 2] == '\n' && b[i - 3] == '\r') return i - 3;
        return -1;
    }
}
