using System.Net;
using System.Net.Sockets;
using System.Text;

namespace IncrementalUpdate.Tests;

/// <summary>Only used by the verification program: a tiny loopback HTTP server with Range support.</summary>
public sealed class TestHttpServer : IDisposable {
    private readonly TcpListener _listener;
    private readonly Thread _thread;
    private readonly Dictionary<string, Route> _routes = new();
    private readonly object _gate = new();
    private volatile bool _stopped;

    private sealed class Route {
        public byte[] Data;
        public bool SupportsRange;
        public bool FlakyRange;
        public int Requests;
    }

    public TestHttpServer() {
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        BaseUrl = "http://127.0.0.1:" + ((IPEndPoint)_listener.LocalEndpoint).Port;
        _thread = new Thread(AcceptLoop) { IsBackground = true, Name = "TestHttpServer" };
        _thread.Start();
    }

    public string BaseUrl { get; }
    public int RangeRequests;
    public int FullRequests;
    public int NotFoundRequests;

    public void AddRoute(string path, byte[] data, bool supportsRange, bool flakyRange = false) {
        lock (_gate) _routes[path] = new Route { Data = data, SupportsRange = supportsRange, FlakyRange = flakyRange };
    }

    public void ResetCounts() {
        Interlocked.Exchange(ref RangeRequests, 0);
        Interlocked.Exchange(ref FullRequests, 0);
        Interlocked.Exchange(ref NotFoundRequests, 0);
    }

    private void AcceptLoop() {
        while (!_stopped) {
            TcpClient client;
            try { client = _listener.AcceptTcpClient(); }
            catch { break; }
            ThreadPool.QueueUserWorkItem(_ => Handle(client));
        }
    }

    private void Handle(TcpClient client) {
        try {
            using (client) {
                client.ReceiveTimeout = 5000;
                client.SendTimeout = 5000;
                NetworkStream stream = client.GetStream();
                byte[] header = ReadHeader(stream);
                if (header == null) return;
                string text = Encoding.ASCII.GetString(header);
                string[] lines = text.Split(new[] { "\r\n" }, StringSplitOptions.None);
                string[] first = lines[0].Split(' ');
                if (first.Length < 2 || first[0] != "GET") { Write(stream, 405, "Method Not Allowed", Array.Empty<byte>(), null); return; }
                string path = first[1].Split('?')[0];
                string rangeHeader = null;
                foreach (string line in lines.Skip(1)) {
                    int colon = line.IndexOf(':');
                    if (colon > 0 && line.Substring(0, colon).Trim().Equals("Range", StringComparison.OrdinalIgnoreCase))
                        rangeHeader = line.Substring(colon + 1).Trim();
                }
                Route route = null;
                lock (_gate) _routes.TryGetValue(path, out route);
                if (route == null) {
                    Interlocked.Increment(ref NotFoundRequests);
                    Write(stream, 404, "Not Found", Array.Empty<byte>(), null);
                    return;
                 }
                 byte[] data = route.Data;
                 if (route.FlakyRange && Interlocked.Increment(ref route.Requests) > 1) {
                     Write(stream, 500, "Flaky Range Source", Array.Empty<byte>(), null);
                     return;
                 }
                 if (rangeHeader != null && route.SupportsRange) {
                    Interlocked.Increment(ref RangeRequests);
                    if (!TryParseRange(rangeHeader, data.Length, out int start, out int end)) {
                        Write(stream, 416, "Range Not Satisfiable", Array.Empty<byte>(), "bytes */" + data.Length);
                        return;
                    }
                    byte[] slice = new byte[end - start + 1];
                    Array.Copy(data, start, slice, 0, slice.Length);
                    Write(stream, 206, "Partial Content", slice, $"bytes {start}-{end}/{data.Length}");
                } else {
                    if (rangeHeader == null) Interlocked.Increment(ref FullRequests);
                    else Interlocked.Increment(ref FullRequests);
                    Write(stream, 200, "OK", data, null);
                }
            }
        } catch { }
    }

    private static byte[] ReadHeader(NetworkStream stream) {
        using MemoryStream buffer = new();
        byte[] one = new byte[1];
        while (buffer.Length < 65536) {
            int n = stream.Read(one, 0, 1);
            if (n <= 0) return null;
            buffer.WriteByte(one[0]);
            byte[] data = buffer.GetBuffer();
            int len = (int)buffer.Length;
            if (len >= 4 && data[len - 4] == '\r' && data[len - 3] == '\n' && data[len - 2] == '\r' && data[len - 1] == '\n')
                return buffer.ToArray();
        }
        return null;
    }

    private static bool TryParseRange(string header, int length, out int start, out int end) {
        start = 0; end = length - 1;
        if (!header.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase)) return false;
        string spec = header.Substring(6).Split(',')[0].Trim();
        int dash = spec.IndexOf('-');
        if (dash < 0 || length == 0) return false;
        string left = spec.Substring(0, dash);
        string right = spec.Substring(dash + 1);
        if (!int.TryParse(left, out start)) return false;
        if (right.Length == 0) end = length - 1;
        else if (!int.TryParse(right, out end)) return false;
        if (start < 0 || end < start || start >= length) return false;
        if (end >= length) end = length - 1;
        return true;
    }

    private static void Write(NetworkStream stream, int status, string reason, byte[] body, string contentRange) {
        StringBuilder headers = new();
        headers.Append("HTTP/1.1 ").Append(status).Append(' ').Append(reason).Append("\r\n");
        headers.Append("Content-Length: ").Append(body.Length).Append("\r\n");
        headers.Append("Accept-Ranges: bytes\r\n");
        headers.Append("Content-Type: application/octet-stream\r\n");
        if (contentRange != null) headers.Append("Content-Range: ").Append(contentRange).Append("\r\n");
        headers.Append("Connection: close\r\n\r\n");
        byte[] head = Encoding.ASCII.GetBytes(headers.ToString());
        stream.Write(head, 0, head.Length);
        if (body.Length > 0) stream.Write(body, 0, body.Length);
        stream.Flush();
    }

    public void Dispose() {
        _stopped = true;
        try { _listener.Stop(); } catch { }
        try { _thread.Join(2000); } catch { }
    }
}
