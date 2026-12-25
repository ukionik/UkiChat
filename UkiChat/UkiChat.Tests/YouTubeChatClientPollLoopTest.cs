using System;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using UkiChat.Model.YouTube;
using Xunit;

namespace UkiChat.Tests;

/// <summary>
///     Юнит-тесты устойчивости цикла polling в <see cref="YouTubeChatClient" />:
///     таймаут HttpClient не должен убивать цикл, а HTTP 400 / серия ошибок — должны инициировать Disconnected.
/// </summary>
public class YouTubeChatClientPollLoopTest
{
    private const string LiveChatHtml =
        """
        <html><script>
        "INNERTUBE_API_KEY":"test-key",
        "INNERTUBE_CONTEXT_CLIENT_VERSION":"2.20260101.00.00",
        "timedContinuationData":{"continuation":"cont-1"}
        </script></html>
        """;

    private const string ChatMessageResponseJson =
        """
        {
          "continuationContents": {
            "liveChatContinuation": {
              "continuations": [
                { "timedContinuationData": { "continuation": "cont-2", "timeoutMs": 10 } }
              ],
              "actions": [
                {
                  "addChatItemAction": {
                    "item": {
                      "liveChatTextMessageRenderer": {
                        "id": "msg-1",
                        "authorName": { "simpleText": "Viewer" },
                        "message": { "runs": [ { "text": "hello after timeout" } ] }
                      }
                    }
                  }
                }
              ]
            }
          }
        }
        """;

    private sealed class StubHttpMessageHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => handler(request, cancellationToken);
    }

    [Fact]
    public async Task PollLoop_HttpTimeout_ContinuesPollingAndReceivesNextMessage()
    {
        var pollAttempt = 0;
        var handler = new StubHttpMessageHandler((req, _) =>
        {
            if (req.Method == HttpMethod.Get)
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(LiveChatHtml, Encoding.UTF8, "text/html")
                });
            }

            if (Interlocked.Increment(ref pollAttempt) == 1)
                throw new TaskCanceledException("Simulated HttpClient timeout");

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(ChatMessageResponseJson, Encoding.UTF8, "application/json")
            });
        });

        using var httpClient = new HttpClient(handler);
        using var client = new YouTubeChatClient(NullLogger<YouTubeChatClient>.Instance, httpClient)
        {
            InitialErrorRetryDelay = TimeSpan.FromMilliseconds(20),
            MaxErrorRetryDelay = TimeSpan.FromMilliseconds(50)
        };

        var received = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        client.MessageReceived += (_, e) =>
        {
            if (e.Message?.Parts.Count > 0)
                received.TrySetResult(e.Message.Parts[0].Content);
        };

        await client.ConnectByVideoIdAsync("vid123");

        var text = await received.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("hello after timeout", text);

        await client.DisconnectAsync();
    }

    [Fact]
    public async Task PollLoop_Http400_TriggersDisconnectedForReconnect()
    {
        var handler = new StubHttpMessageHandler((req, _) =>
        {
            if (req.Method == HttpMethod.Get)
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(LiveChatHtml, Encoding.UTF8, "text/html")
                });
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest));
        });

        using var httpClient = new HttpClient(handler);
        using var client = new YouTubeChatClient(NullLogger<YouTubeChatClient>.Instance, httpClient);

        var disconnected = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        client.Disconnected += (_, e) => disconnected.TrySetResult(e.Reason);

        await client.ConnectByVideoIdAsync("vid123");

        var reason = await disconnected.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Contains("400", reason);
    }

    [Fact]
    public async Task PollLoop_Repeated503Errors_TriggersDisconnectedAfterLimit()
    {
        var handler = new StubHttpMessageHandler((req, _) =>
        {
            if (req.Method == HttpMethod.Get)
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(LiveChatHtml, Encoding.UTF8, "text/html")
                });
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        });

        using var httpClient = new HttpClient(handler);
        using var client = new YouTubeChatClient(NullLogger<YouTubeChatClient>.Instance, httpClient)
        {
            InitialErrorRetryDelay = TimeSpan.FromMilliseconds(10),
            MaxErrorRetryDelay = TimeSpan.FromMilliseconds(20),
            MaxConsecutivePollErrors = 3
        };

        var disconnected = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        client.Disconnected += (_, e) => disconnected.TrySetResult(e.Reason);

        await client.ConnectByVideoIdAsync("vid123");

        var reason = await disconnected.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Contains("3", reason);
    }
}
