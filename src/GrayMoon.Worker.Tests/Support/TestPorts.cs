using System.Net;
using System.Net.Sockets;

namespace GrayMoon.Worker.Tests;

/// <summary>
/// A port that refuses connections, for the App-unreachable case. The socket is bound and never listens, so until it is disposed
/// the system gives the port to nobody else. A port that was only looked up and released can be the next one a parallel test gets.
/// </summary>
internal sealed class ClosedPort : IDisposable
{
    private readonly Socket _bound = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);

    public ClosedPort() => _bound.Bind(new IPEndPoint(IPAddress.Loopback, 0));

    public string Url => $"http://127.0.0.1:{((IPEndPoint)_bound.LocalEndPoint!).Port}";

    public void Dispose() => _bound.Dispose();
}

/// <summary>
/// A port for an <see cref="HttpListener"/>, which cannot ask for "any port" (port 0 is refused) and on Windows cannot bind a port
/// that a socket of the test holds. So the port comes from below the range from which Linux and Windows give out ports, and the
/// UDP port of the same number, which nothing here uses, says to every test process that it is taken until this is disposed.
/// </summary>
internal sealed class ReservedPort : IDisposable
{
    private const int First = 20000;

    /// <summary>Linux gives out ports from 32768 on, Windows from 49152 on.</summary>
    private const int Count = 32768 - First;

    /// <summary>Each process starts somewhere else and takes each number once.</summary>
    private static int _taken = Environment.ProcessId % Count;

    private readonly Socket _claim;

    private ReservedPort(Socket claim, int port) => (_claim, Port) = (claim, port);

    public int Port { get; }

    public static ReservedPort Take()
    {
        for (var tried = 0; tried < Count; tried++)
        {
            var place = new IPEndPoint(IPAddress.Loopback, First + Interlocked.Increment(ref _taken) % Count);
            // The TCP port too, on every address: another program can have it, and the listener of Windows takes it on all of them.
            if (TryBind(new IPEndPoint(IPAddress.Any, place.Port), SocketType.Dgram, ProtocolType.Udp) is not { } claim)
                continue;
            if (TryBind(place, SocketType.Stream, ProtocolType.Tcp) is not { } free)
            {
                claim.Dispose();
                continue;
            }

            free.Dispose();
            return new ReservedPort(claim, place.Port);
        }

        throw new InvalidOperationException($"Every port from {First} to {First + Count - 1} is in use.");
    }

    private static Socket? TryBind(IPEndPoint place, SocketType type, ProtocolType protocol)
    {
        var socket = new Socket(AddressFamily.InterNetwork, type, protocol) { ExclusiveAddressUse = true };
        try
        {
            socket.Bind(place);
            return socket;
        }
        catch (SocketException)
        {
            socket.Dispose();
            return null;
        }
    }

    public void Dispose() => _claim.Dispose();
}
