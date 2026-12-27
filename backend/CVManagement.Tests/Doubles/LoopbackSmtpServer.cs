using System.Net;
using System.Net.Sockets;
using System.Text;

namespace CVManagement.Tests.Doubles;

/// A test-owned SMTP listener bound to the loopback interface only. It speaks just enough RFC 5321
/// to take messages over any number of connections, one after another, and keeps what each of them
/// said. STARTTLS is never offered: serving TLS on this platform would need a key persisted outside
/// the process.
internal sealed class LoopbackSmtpServer : IAsyncDisposable
{
    /// As a reply: end the connection without a word, as a relay that went away does.
    public const string HangUp = "";

    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private readonly List<StringBuilder> _connections = [];
    private readonly List<TcpClient> _open = [];
    private readonly bool _authenticate;
    private readonly Task _accepting;

    public LoopbackSmtpServer(bool authenticate = false)
    {
        _authenticate = authenticate;
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _accepting = AcceptAsync();
    }

    public int Port { get; }

    /// Asked for each command (and the "." that ends a message) with the number of its connection,
    /// from 0. Null means the normal reply. A task that never ends is a relay that hangs.
    public Func<int, string, Task<string?>> Reply { get; set; } = (_, _) => Task.FromResult<string?>(null);

    /// What the client said, one entry per connection.
    public string[] Connections
    {
        get
        {
            lock (_connections)
            {
                return _connections.Select(c => { lock (c) { return c.ToString(); } }).ToArray();
            }
        }
    }

    /// Ends every open connection from the relay's side, first with the given line if there is one.
    public async Task CloseConnectionsAsync(string? farewell = null)
    {
        TcpClient[] open;
        lock (_connections)
        {
            open = [.. _open];
            _open.Clear();
        }

        foreach (var client in open)
        {
            if (farewell is not null)
            {
                await client.GetStream().WriteAsync(Encoding.ASCII.GetBytes(farewell + "\r\n"));
            }

            client.Close();
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        _listener.Stop();
        await CloseConnectionsAsync();
        await _accepting;
        _stop.Dispose();
    }

    private async Task AcceptAsync()
    {
        try
        {
            while (true)
            {
                var client = await _listener.AcceptTcpClientAsync(_stop.Token);
                var transcript = new StringBuilder();
                int number;
                lock (_connections)
                {
                    number = _connections.Count;
                    _connections.Add(transcript);
                    _open.Add(client);
                }

                _ = ServeAsync(client, number, transcript);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException)
        {
            // Disposed.
        }
    }

    private async Task ServeAsync(TcpClient client, int number, StringBuilder transcript)
    {
        try
        {
            using var _ = client;
            var stream = client.GetStream();
            using var reader = new StreamReader(stream, Encoding.ASCII);
            await WriteAsync(stream, "220 loopback ESMTP test");

            var (inData, awaitingCram) = (false, false);
            while (await reader.ReadLineAsync(_stop.Token) is { } line)
            {
                lock (transcript)
                {
                    transcript.AppendLine(line);
                }

                if (inData && line != ".")
                {
                    continue;
                }

                var reply = awaitingCram ? null : await Reply(number, line).WaitAsync(_stop.Token);
                if (reply == HangUp)
                {
                    return;
                }

                // The answer to the CRAM challenge; the secret itself is never inspected.
                reply ??= awaitingCram ? "235 Authentication succeeded" : NormalReply(line);
                awaitingCram = reply.StartsWith("334", StringComparison.Ordinal);
                inData = reply.StartsWith("354", StringComparison.Ordinal);
                await WriteAsync(stream, reply);

                if (line.Equals("QUIT", StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException or InvalidOperationException)
        {
            // One side ended the conversation; what was said so far is still the evidence.
        }
    }

    private string NormalReply(string line) => line.Split(' ')[0].ToUpperInvariant() switch
    {
        "EHLO" => "250-loopback\r\n" + (_authenticate ? "250-AUTH CRAM-MD5\r\n" : string.Empty) + "250 8BITMIME",
        "STARTTLS" => "454 TLS not available",
        "AUTH" => "334 " + Convert.ToBase64String(Encoding.ASCII.GetBytes("<12345.loopback>")),
        "DATA" => "354 Send the content",
        "QUIT" => "221 Bye",
        _ => "250 OK",
    };

    private static async Task WriteAsync(Stream stream, string reply)
        => await stream.WriteAsync(Encoding.ASCII.GetBytes(reply + "\r\n"));
}
