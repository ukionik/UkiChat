using System;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using UkiChat.Services;
using Xunit;

namespace UkiChat.Tests;

/// <summary>
///     Проверяем, что 7TV/FFZ/BTTV API-сервисы НЕ маскируют сетевые ошибки и таймауты пустым
///     списком (иначе TwitchChatService затирает кэш эмотов в памяти и БД), но при 404 для
///     канала возвращают пустой список штатно.
/// </summary>
public class ThirdPartyEmotesApiErrorHandlingTest
{
    private sealed class StubHttpMessageHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => handler(request, cancellationToken);
    }

    [Fact]
    public async Task FfzApiService_OnTimeout_ThrowsInsteadOfReturningEmpty()
    {
        var service = new FfzApiService(new StubHttpMessageHandler((_, _) =>
            throw new TaskCanceledException("Simulated timeout")));

        await Assert.ThrowsAsync<TaskCanceledException>(() => service.GetGlobalEmotesAsync());
        await Assert.ThrowsAsync<TaskCanceledException>(() => service.GetChannelEmotesAsync("12345"));
    }

    [Fact]
    public async Task FfzApiService_On503_ThrowsInsteadOfReturningEmpty()
    {
        var service = new FfzApiService(new StubHttpMessageHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable))));

        await Assert.ThrowsAsync<HttpRequestException>(() => service.GetGlobalEmotesAsync());
        await Assert.ThrowsAsync<HttpRequestException>(() => service.GetChannelEmotesAsync("12345"));
    }

    [Fact]
    public async Task FfzApiService_ChannelNotFound_ReturnsEmptyList()
    {
        var service = new FfzApiService(new StubHttpMessageHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound))));

        var result = await service.GetChannelEmotesAsync("12345");

        Assert.Empty(result);
    }

    [Fact]
    public async Task SevenTvApiService_OnTimeoutOr503_Throws_On404Channel_ReturnsEmpty()
    {
        var timeoutService = new SevenTvApiService(new StubHttpMessageHandler((_, _) =>
            throw new TaskCanceledException("Simulated timeout")));
        await Assert.ThrowsAsync<TaskCanceledException>(() => timeoutService.GetGlobalEmotesAsync());
        await Assert.ThrowsAsync<TaskCanceledException>(() => timeoutService.GetChannelEmotesAsync("12345"));

        var notFoundService = new SevenTvApiService(new StubHttpMessageHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound))));
        Assert.Empty(await notFoundService.GetChannelEmotesAsync("12345"));
    }

    [Fact]
    public async Task BttvApiService_OnTimeoutOr503_Throws_On404Channel_ReturnsEmpty()
    {
        var timeoutService = new BttvApiService(new StubHttpMessageHandler((_, _) =>
            throw new TaskCanceledException("Simulated timeout")));
        await Assert.ThrowsAsync<TaskCanceledException>(() => timeoutService.GetGlobalEmotesAsync());
        await Assert.ThrowsAsync<TaskCanceledException>(() => timeoutService.GetChannelEmotesAsync("12345"));

        var notFoundService = new BttvApiService(new StubHttpMessageHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound))));
        Assert.Empty(await notFoundService.GetChannelEmotesAsync("12345"));
    }
}
