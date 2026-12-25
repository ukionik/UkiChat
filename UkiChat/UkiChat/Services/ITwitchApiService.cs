using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using TwitchLib.Api.Auth;
using TwitchLib.Api.Helix.Models.Chat.Badges.GetChannelChatBadges;
using TwitchLib.Api.Helix.Models.Chat.Badges.GetGlobalChatBadges;
using UkiChat.Model.Twitch;

namespace UkiChat.Services;

public interface ITwitchApiService
{
    /// <summary>
    ///     Готов ли клиент выполнять Helix-вызовы (инициализирован с непустыми ClientId и AccessToken).
    ///     Без пользовательской авторизации клиент инициализируется с пустым токеном только под
    ///     OAuth-операции (обмен кода, валидация, refresh).
    /// </summary>
    bool HasAccessToken { get; }

    Task InitializeAsync(string clientId, string accessToken);
    Task<bool> ValidateAccessTokenAsync();
    Task<GetGlobalChatBadgesResponse> GetGlobalChatBadgesAsync();
    Task<GetChannelChatBadgesResponse> GetChannelChatBadgesAsync(string broadcasterId);

    /// <summary>
    /// Получает broadcaster ID по имени канала
    /// </summary>
    /// <param name="channelName">Имя канала</param>
    /// <returns>Broadcaster ID или empty если пользователь не найден</returns>
    Task<string> GetBroadcasterIdAsync(string channelName);

    /// <summary>
    /// Возвращает количество зрителей канала, или null если стрим оффлайн.
    /// </summary>
    Task<int?> GetViewerCountAsync(string channel);

    /// <summary>
    /// Возвращает время начала трансляции (UTC), или null если стрим оффлайн.
    /// </summary>
    Task<DateTime?> GetStreamStartedAtAsync(string channel);

    /// <summary>
    /// Возвращает число зрителей и время начала трансляции (UTC) одним запросом Helix,
    /// или (null, null), если канал оффлайн.
    /// </summary>
    Task<(int? ViewerCount, DateTime? StartedAt)> GetStreamInfoAsync(string channel);

    /// <summary>
    /// Возвращает словарь rewardId → награда (название + стоимость) для всех ВКЛЮЧЁННЫХ наград канала.
    /// Требует токен с scope channel:read:redemptions.
    /// </summary>
    Task<Dictionary<string, TwitchChannelPointReward>> GetCustomRewardsAsync(string broadcasterId, string broadcasterAccessToken);

    /// <summary>
    /// Создаёт EventSub-подписку указанного типа и версии через WebSocket-сессию.
    /// </summary>
    Task CreateEventSubSubscriptionAsync(
        string type,
        string version,
        Dictionary<string, string> condition,
        string sessionId,
        string accessToken);

    /// <summary>
    /// Обменивает authorization code на access/refresh токены пользователя.
    /// </summary>
    Task<AuthCodeResponse> ExchangeCodeForTokensAsync(string code, string clientId, string clientSecret, string redirectUri);

    /// <summary>
    /// Возвращает информацию о токене (userId, login, scopes) или null если токен невалиден.
    /// </summary>
    Task<ValidateAccessTokenResponse?> GetTokenInfoAsync(string accessToken);

    /// <summary>
    /// Обновляет токен по refresh-токену, НЕ меняя сохранённый в TwitchAPI токен приложения.
    /// Используется для токенов авторизованного пользователя.
    /// </summary>
    Task<RefreshResponse> RefreshTokenAsync(string refreshToken, string clientId, string clientSecret);
}