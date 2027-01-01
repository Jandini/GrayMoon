using System.Net;
using System.Net.Sockets;
using System.Runtime.ExceptionServices;
using System.Text;

namespace GrayMoon.Worker.Tests;

/// <summary>
/// Answers each HTTP request on loopback with 202, one after the other, on a thread of its own and without the thread pool. For a test
/// that blocks its thread until the request is answered: the tests run on threads of the pool, and when each of them waits for a process, a
/// listener that needs one too answers only after the pool has grown, which can take longer than the 2 seconds that a Git hook waits.
/// An <see cref="HttpListener"/> is no help on a thread of its own, because on Linux it also goes on in the pool.
/// </summary>
internal sealed class BlockingHttpListener : IDisposable
{
    private readonly Socket _socket = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
    private readonly Thread _thread;
    private readonly Action<string, string> _received;
    private readonly TimeSpan _receiveTimeout;
    private volatile bool _isDisposed;
    private ExceptionDispatchInfo? _failure;

    /// <param name="received">Called with the path and the body before the request is answered. What it throws comes out of <see cref="Dispose"/>.</param>
    /// <param name="receiveTimeout">How long a client may be silent before it is given up; 5 seconds when left out.</param>
    public BlockingHttpListener(Action<string, string> received, TimeSpan? receiveTimeout = null)
    {
        _received = received;
        _receiveTimeout = receiveTimeout ?? TimeSpan.FromSeconds(5);
        _socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        _socket.Listen();
        Port = ((IPEndPoint)_socket.LocalEndPoint!).Port;
        _thread = new Thread(Listen) { IsBackground = true, Name = nameof(BlockingHttpListener) };
        _thread.Start();
    }

    public int Port { get; }

    private void Listen()
    {
        while (true)
        {
            Socket connection;
            try
            {
                connection = _socket.Accept();
            }
            catch (Exception ex)
            {
                if (!_isDisposed)
                    Keep(ex);
                return;
            }

            try
            {
                using (connection)
                    Answer(connection);
            }
            catch (IOException)
            {
                // The client went away or sent too little. The test sees that its request is missing.
            }
            catch (Exception ex)
            {
                Keep(ex);
            }
        }
    }

    /// <summary>An exception that leaves the thread ends the whole test process. The first one is the cause.</summary>
    private void Keep(Exception ex) => _failure ??= ExceptionDispatchInfo.Capture(ex);

    private void Answer(Socket connection)
    {
        connection.ReceiveTimeout = (int)_receiveTimeout.TotalMilliseconds;
        using var stream = new NetworkStream(connection);
        using var reader = new StreamReader(stream, Encoding.Latin1);
        var path = reader.ReadLine()?.Split(' ') is [_, var target, ..] ? target : throw new IOException("No request line.");
        var length = 0;
        while (reader.ReadLine() is { Length: > 0 } header)
        {
            if (header.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                length = int.Parse(header["Content-Length:".Length..]);
        }

        // Latin-1 has one character for each byte, so the length counts for both.
        var body = new char[length];
        if (reader.ReadBlock(body) < length)
            throw new IOException("The body is not complete.");
        _received(path, Encoding.UTF8.GetString(Encoding.Latin1.GetBytes(body)));
        stream.Write("HTTP/1.1 202 Accepted\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"u8);
    }

    /// <summary>Ends the thread, and throws what went wrong on it, once.</summary>
    public void Dispose()
    {
        _isDisposed = true;
        _socket.Dispose();
        _thread.Join();
        var failure = _failure;
        _failure = null;
        failure?.Throw();
    }
}
