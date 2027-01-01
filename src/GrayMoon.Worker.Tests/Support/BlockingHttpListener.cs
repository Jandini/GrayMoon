using System.Net;
using System.Net.Sockets;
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
    private volatile bool _isDisposed;

    /// <param name="received">Called with the path and the body before the request is answered.</param>
    public BlockingHttpListener(Action<string, string> received)
    {
        _received = received;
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
            try
            {
                using var connection = _socket.Accept();
                Answer(connection);
            }
            catch (ObjectDisposedException)
            {
                return;
            }
            catch (SocketException) when (_isDisposed)
            {
                return;
            }
            catch (IOException)
            {
                // The client went away. The test sees that its request is missing.
            }
        }
    }

    private void Answer(Socket connection)
    {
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

    public void Dispose()
    {
        _isDisposed = true;
        _socket.Dispose();
        _thread.Join();
    }
}
