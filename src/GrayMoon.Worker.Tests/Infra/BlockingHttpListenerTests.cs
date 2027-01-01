using System.Net;
using System.Net.Http;
using System.Net.Sockets;

namespace GrayMoon.Worker.Tests.Infra;

/// <summary>What goes wrong on the thread of the listener belongs to the test that uses it: it ends neither the test process nor waits for good.</summary>
public sealed class BlockingHttpListenerTests
{
    private static async Task<HttpStatusCode> PostAsync(int port, string body)
    {
        using var client = new HttpClient();
        using var response = await client.PostAsync($"http://127.0.0.1:{port}/hook", new StringContent(body), TestContext.Current.CancellationToken);
        return response.StatusCode;
    }

    [Fact]
    public async Task An_exception_on_the_thread_comes_to_the_test_and_the_next_request_is_answered()
    {
        var listener = new BlockingHttpListener((_, body) => { if (body != "good") throw new InvalidOperationException(body); });

        await Assert.ThrowsAsync<HttpRequestException>(() => PostAsync(listener.Port, "first"));
        await Assert.ThrowsAsync<HttpRequestException>(() => PostAsync(listener.Port, "second"));
        Assert.Equal(HttpStatusCode.Accepted, await PostAsync(listener.Port, "good"));

        Assert.Equal("first", Assert.Throws<InvalidOperationException>(listener.Dispose).Message);
        listener.Dispose();
    }

    [Theory]
    [InlineData("")]
    [InlineData("POST /hook HTTP/1.1\r\nContent-Length: 10\r\n\r\nhalf")]
    public async Task A_client_that_sends_too_little_holds_nobody(string sent)
    {
        var received = 0;
        var listener = new BlockingHttpListener((_, _) => Interlocked.Increment(ref received), TimeSpan.FromMilliseconds(100));
        using var client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        await client.ConnectAsync(IPAddress.Loopback, listener.Port, TestContext.Current.CancellationToken);
        await client.SendAsync(System.Text.Encoding.ASCII.GetBytes(sent), TestContext.Current.CancellationToken);

        // Connected before, so this one is answered after the client above was given up.
        Assert.Equal(HttpStatusCode.Accepted, await PostAsync(listener.Port, "good").WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken));
        await Task.Run(listener.Dispose, TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);

        Assert.Equal(1, received);
    }
}
