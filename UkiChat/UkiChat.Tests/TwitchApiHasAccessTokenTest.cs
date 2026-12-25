using System.Threading.Tasks;
using UkiChat.Services;
using Xunit;

namespace UkiChat.Tests;

/// <summary>
///     Проверяем, что <see cref="TwitchApiService.HasAccessToken" /> корректно отличает
///     режим «только под OAuth (пустой токен)» от полноценного клиента с токеном пользователя.
/// </summary>
public class TwitchApiHasAccessTokenTest
{
    [Fact]
    public void HasAccessToken_BeforeInitialize_IsFalse()
    {
        var service = new TwitchApiService();

        Assert.False(service.HasAccessToken);
    }

    [Theory]
    [InlineData("", "token")]
    [InlineData("   ", "token")]
    [InlineData("client-id", "")]
    [InlineData("client-id", "   ")]
    [InlineData("", "")]
    public async Task HasAccessToken_MissingClientIdOrToken_IsFalse(string clientId, string accessToken)
    {
        var service = new TwitchApiService();

        await service.InitializeAsync(clientId, accessToken);

        Assert.False(service.HasAccessToken);
    }

    [Fact]
    public async Task HasAccessToken_WithClientIdAndToken_IsTrue_AndResetsOnClear()
    {
        var service = new TwitchApiService();

        await service.InitializeAsync("client-id", "user-access-token");
        Assert.True(service.HasAccessToken);

        await service.InitializeAsync("client-id", "");
        Assert.False(service.HasAccessToken);
    }
}
