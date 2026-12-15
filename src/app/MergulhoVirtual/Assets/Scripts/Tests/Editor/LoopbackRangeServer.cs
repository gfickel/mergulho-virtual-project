using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;

/// <summary>
/// A minimal HTTP/1.1 file server on 127.0.0.1 for the download tests: one thread,
/// one request per connection, nothing leaves the machine.
///
/// <para>It serves a default byte array (and any others registered by path with
/// <see cref="Add"/>), honours <c>Range: bytes=N-</c> with a 206 — and a 416 past
/// the end — unless told to ignore it, can answer every request with a canned
/// error status, and can cut one response off mid-body: the full
/// <c>Content-Length</c> promised, fewer bytes sent, socket closed. That last one
/// is what a dropped mobile connection looks like to the client.</para>
///
/// <para>Shared by <see cref="FileDownloadResumeTests"/> (the job against the
/// transport) and <see cref="ArticleMediaAdapterTests"/> (the feature end to end).
/// The upload tests keep their own responder in <see cref="JobUploadGuardTests"/>;
/// that one answers POSTs with canned JSON and knows nothing about ranges.</para>
/// </summary>
internal sealed class LoopbackRangeServer : IDisposable
{
    readonly TcpListener listener;
    readonly Thread thread;
    readonly object gate = new object();
    readonly byte[] defaultContent;
    readonly Dictionary<string, byte[]> byPath = new Dictionary<string, byte[]>(StringComparer.Ordinal);
    readonly List<string> ranges = new List<string>();
    readonly List<int> statuses = new List<int>();
    readonly List<string> paths = new List<string>();
    volatile bool stopped;
    int requests;
    long bodyBytesSent;
    int forcedStatus;
    int dropAfter = -1;

    public LoopbackRangeServer(byte[] content)
    {
        defaultContent = content ?? new byte[0];
        listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        Port = ((IPEndPoint)listener.LocalEndpoint).Port;
        thread = new Thread(Serve) { IsBackground = true, Name = "mv-test-range-http" };
        thread.Start();
    }

    public int Port { get; }

    /// <summary>False = answer every request with a 200 and the whole file,
    /// whatever <c>Range</c> it carried.</summary>
    public volatile bool HonourRange = true;

    /// <summary>"http://127.0.0.1:port/" — what a media table's base URL would be.</summary>
    public string BaseUrl => "http://127.0.0.1:" + Port + "/";

    public string Url(string path) => "http://127.0.0.1:" + Port + path;

    /// <summary>Serves <paramref name="content"/> at <paramref name="path"/>
    /// ("/images/a.jpg") instead of the default bytes.</summary>
    public void Add(string path, byte[] content)
    {
        lock (gate) byPath[path] = content;
    }

    public int Requests => Volatile.Read(ref requests);

    /// <summary>Body bytes written across every response.</summary>
    public long BodyBytesSent => Interlocked.Read(ref bodyBytesSent);

    /// <summary>The <c>Range</c> header of the Nth request, or null if it had none.</summary>
    public string RangeOf(int index)
    {
        lock (gate) return index < ranges.Count ? ranges[index] : null;
    }

    public int StatusOf(int index)
    {
        lock (gate) return index < statuses.Count ? statuses[index] : 0;
    }

    /// <summary>The request path of the Nth request.</summary>
    public string PathOf(int index)
    {
        lock (gate) return index < paths.Count ? paths[index] : null;
    }

    /// <summary>Non-zero = answer every request with this status and a short HTML
    /// body; 0 = back to serving files.</summary>
    public void ForceStatus(int status)
    {
        lock (gate) forcedStatus = status;
    }

    /// <summary>The NEXT response sends only this many body bytes and then closes
    /// the connection. One-shot.</summary>
    public void DropAfter(int bytes)
    {
        lock (gate) dropAfter = bytes;
    }

    public void Dispose()
    {
        stopped = true;
        try { listener.Stop(); } catch { }
        thread.Join(2000);
    }

    void Serve()
    {
        // Polls rather than blocking in Accept, so Dispose never depends on how the
        // runtime unblocks a pending accept.
        while (!stopped)
        {
            try
            {
                if (!listener.Pending()) { Thread.Sleep(2); continue; }
                using (TcpClient client = listener.AcceptTcpClient()) Handle(client);
            }
            catch (Exception)
            {
                // A client that went away mid-response, or the listener being
                // stopped under us: neither is this server's problem.
            }
        }
    }

    void Handle(TcpClient client)
    {
        client.ReceiveTimeout = 5000;
        client.SendTimeout = 5000;
        NetworkStream stream = client.GetStream();

        var received = new List<byte>();
        var buffer = new byte[16 * 1024];
        int headEnd = -1;
        while (headEnd < 0)
        {
            int n = stream.Read(buffer, 0, buffer.Length);
            if (n <= 0) return;
            for (int i = 0; i < n; i++) received.Add(buffer[i]);
            headEnd = IndexOfBlankLine(received);
        }
        string head = Encoding.ASCII.GetString(received.ToArray(), 0, headEnd);
        string range = HeaderValue(head, "Range");
        string path = RequestPath(head);

        int status;
        byte[] body;
        string extraHeader = "";
        int cut;
        lock (gate)
        {
            cut = dropAfter;
            dropAfter = -1;

            byte[] content = path != null && byPath.TryGetValue(path, out var registered)
                ? registered
                : defaultContent;

            if (forcedStatus != 0)
            {
                status = forcedStatus;
                body = Encoding.ASCII.GetBytes(
                    "<html><body>An error page from something in front of the bucket.</body></html>");
            }
            else if (range != null && HonourRange)
            {
                long from = RangeStart(range);
                if (from >= content.Length)
                {
                    status = 416;
                    body = Encoding.ASCII.GetBytes("Requested range not satisfiable");
                    extraHeader = "Content-Range: bytes */" + content.Length + "\r\n";
                }
                else
                {
                    status = 206;
                    body = new byte[content.Length - from];
                    Array.Copy(content, from, body, 0, body.Length);
                    extraHeader = "Content-Range: bytes " + from + "-" + (content.Length - 1) + "/" +
                                  content.Length + "\r\n";
                }
            }
            else
            {
                status = 200;
                body = content;
            }

            ranges.Add(range);
            statuses.Add(status);
            paths.Add(path);
        }
        Interlocked.Increment(ref requests);

        byte[] headBytes = Encoding.ASCII.GetBytes(
            "HTTP/1.1 " + status + " " + Reason(status) + "\r\n" +
            "Content-Type: application/octet-stream\r\n" +
            "Accept-Ranges: bytes\r\n" +
            extraHeader +
            "Content-Length: " + body.Length + "\r\n" +
            "Connection: close\r\n\r\n");
        stream.Write(headBytes, 0, headBytes.Length);

        int send = cut >= 0 ? Math.Min(cut, body.Length) : body.Length;
        stream.Write(body, 0, send);
        stream.Flush();
        Interlocked.Add(ref bodyBytesSent, send);
        // Returning closes the socket. With `send` short of Content-Length that is
        // a transfer cut off mid-body.
    }

    static string Reason(int status)
    {
        switch (status)
        {
            case 200: return "OK";
            case 206: return "Partial Content";
            case 404: return "Not Found";
            case 416: return "Range Not Satisfiable";
            case 503: return "Service Unavailable";
            default: return "Status";
        }
    }

    /// <summary>"/media/file.bin" out of "GET /media/file.bin HTTP/1.1".</summary>
    static string RequestPath(string head)
    {
        int lineEnd = head.IndexOf("\r\n", StringComparison.Ordinal);
        string line = lineEnd < 0 ? head : head.Substring(0, lineEnd);
        string[] parts = line.Split(' ');
        return parts.Length >= 2 ? parts[1] : null;
    }

    static long RangeStart(string range)
    {
        // "bytes=N-"
        int eq = range.IndexOf('=');
        int dash = range.IndexOf('-', eq + 1);
        string digits = dash > eq ? range.Substring(eq + 1, dash - eq - 1) : range.Substring(eq + 1);
        return long.TryParse(digits.Trim(), out long start) ? start : 0;
    }

    static string HeaderValue(string head, string name)
    {
        string key = "\r\n" + name + ":";
        int at = head.IndexOf(key, StringComparison.OrdinalIgnoreCase);
        if (at < 0) return null;
        int from = at + key.Length;
        int to = head.IndexOf("\r\n", from, StringComparison.Ordinal);
        string value = to < 0 ? head.Substring(from) : head.Substring(from, to - from);
        return value.Trim();
    }

    static int IndexOfBlankLine(List<byte> bytes)
    {
        for (int i = 0; i + 3 < bytes.Count; i++)
        {
            if (bytes[i] == '\r' && bytes[i + 1] == '\n' && bytes[i + 2] == '\r' && bytes[i + 3] == '\n')
                return i;
        }
        return -1;
    }
}
