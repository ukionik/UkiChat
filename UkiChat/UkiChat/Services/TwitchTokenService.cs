using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using TwitchLib.Api.Core.Exceptions;
using UkiChat.Configuration;
using UkiChat.Diagnostics;
using UkiChat.Model.Chat;

namespace UkiChat.Services;

/// <summary>
///     Обновление токена пользователя Twitch по refresh_token.
///     Токен живёт около 4 часов, а эфир идёт дольше. Раньше обновление было только на старте
///     приложения, и посреди стрима токен протухал: Helix начинал отвечать 401 (пропадал счётчик
///     зрителей), а IRC при первом же разрыве не мог залогиниться — чат уходил в бесконечный
///     цикл переподключений по мёртвому токену.
/// </summary>
public class TwitchTokenService : ITwitchTokenService
{
    // Как часто фоновая проверка спрашивает Twitch о состоянии токена.
    private static readonly TimeSpan CheckInterval = TimeSpan.FromMinutes(20);

    // Обновляем заранее, не дожидаясь истечения: иначе окно между «токен ещё жив» и «уже нет»
    // может прийтись ровно на разрыв IRC, и чат снова упрётся в отказ авторизации.
    private static readonly TimeSpan RefreshBefore = TimeSpan.FromMinutes(30);

    private readonly IDatabaseContext _databaseContext;
    private readonly IDatabaseService _databaseService;
    private readonly ITwitchApiService _twitchApiService;
    private readonly ITwitchEventSubService _twitchEventSubService;
    private readonly ISignalRService _signalRService;
    private readonly ILocalizationService _localizationService;
    private readonly ILogger<TwitchTokenService> _logger;

    // Обновление сериализовано: на протухшем токене одновременно спотыкаются и чат, и Helix,
    // а refresh_token одноразовый — параллельные обмены отозвали бы токен друг друга.
    private readonly SemaphoreSlim _gate = new(1, 1);

    // Фоновая проверка запускается один раз за сессию.
    private int _autoRefreshStarted;

    // Выставляется, когда авторизация сброшена именно из-за устаревших scopes и в чат уже
    // ушло системное сообщение — чтобы TwitchChatService не дублировал следом общее authRequired.
    private int _outdatedScopesNotified;

    public TwitchTokenService(
        IDatabaseContext databaseContext,
        IDatabaseService databaseService,
        ITwitchApiService twitchApiService,
        ITwitchEventSubService twitchEventSubService,
        ISignalRService signalRService,
        ILocalizationService localizationService,
        ILogger<TwitchTokenService> logger)
    {
        _databaseContext = databaseContext;
        _databaseService = databaseService;
        _twitchApiService = twitchApiService;
        _twitchEventSubService = twitchEventSubService;
        _signalRService = signalRService;
        _localizationService = localizationService;
        _logger = logger;
    }

    public async Task<bool> EnsureValidAsync()
    {
        await _gate.WaitAsync();
        try
        {
            return await EnsureValidCoreAsync(force: false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<bool> RefreshAsync()
    {
        await _gate.WaitAsync();
        try
        {
            return await EnsureValidCoreAsync(force: true);
        }
        finally
        {
            _gate.Release();
        }
    }

    public void StartAutoRefresh()
    {
        if (Interlocked.Exchange(ref _autoRefreshStarted, 1) != 0)
            return;
        _ = Task.Run(AutoRefreshLoopAsync);
    }

    public bool ConsumeOutdatedScopesNotice() =>
        Interlocked.Exchange(ref _outdatedScopesNotified, 0) == 1;

    private async Task AutoRefreshLoopAsync()
    {
        while (true)
        {
            await Task.Delay(CheckInterval);
            try
            {
                await EnsureValidAsync();
            }
            catch (Exception ex)
            {
                // Цикл обязан пережить любую осечку: упавшая проверка означала бы, что до конца
                // сессии токен больше никто не обновит.
                _logger.LogError(ex, "Фоновая проверка токена Twitch не удалась");
            }
        }
        // ReSharper disable once FunctionNeverReturns
    }

    private async Task<bool> EnsureValidCoreAsync(bool force)
    {
        var settings = _databaseContext.TwitchSettingsRepository.GetActiveSettings();
        if (string.IsNullOrEmpty(settings.UserAccessToken) ||
            string.IsNullOrEmpty(settings.UserRefreshToken) ||
            string.IsNullOrEmpty(settings.ApiClientId) ||
            string.IsNullOrEmpty(settings.ApiClientSecret))
        {
            _logger.LogDebug("EnsureValid: авторизации Twitch нет — обновлять нечего");
            return false;
        }

        if (!force)
        {
            var check = await CheckTokenAsync(settings.UserAccessToken, settings.ApiClientId);
            if (check == TokenCheck.Ok) return true;
            // Токену не хватает scope — авторизация уже снята, продлевать нечего.
            if (check == TokenCheck.Unusable) return false;
        }

        try
        {
            var refreshed = await _twitchApiService.RefreshTokenAsync(
                settings.UserRefreshToken, settings.ApiClientId, settings.ApiClientSecret);

            // Refresh возвращает тот же набор scope, что был выдан изначально — проверяем и его,
            // иначе негодный токен просто продлится и чат снова не поднимется.
            if (!TwitchAuthService.HasRequiredScopes(refreshed.Scopes))
            {
                _logger.LogWarning("Обновлённому токену Twitch не хватает scope — нужна повторная авторизация");
                StartupDiagnostics.Log("twitch-token",
                    "Обновлённому токену не хватает scope — требуется повторная авторизация");
                await HandleOutdatedScopesAsync(settings.ApiClientId);
                return false;
            }

            Interlocked.Exchange(ref _outdatedScopesNotified, 0);

            _databaseService.UpdateTwitchUserTokens(
                refreshed.AccessToken, refreshed.RefreshToken,
                settings.UserId ?? "", settings.UserLogin ?? "");

            // Helix ходит токеном пользователя: без пересоздания клиента все вызовы (счётчик
            // зрителей, бейджи, награды) продолжили бы уходить со старым, уже мёртвым токеном.
            await _twitchApiService.InitializeAsync(settings.ApiClientId, refreshed.AccessToken);

            // EventSub держит сессию на том же токене — переподписываемся под новым.
            await _twitchEventSubService.RestartAsync();

            _logger.LogInformation("Токен Twitch обновлён");
            StartupDiagnostics.Log("twitch-token", "Токен пользователя обновлён");
            return true;
        }
        catch (Exception ex) when (IsTokenRejected(ex))
        {
            // Refresh-токен отозван (сменён пароль, приложение отключено в настройках Twitch) —
            // сам он не починится. Снимаем авторизацию, чтобы вызывающая сторона перестала
            // долбиться и попросила пользователя войти заново.
            _logger.LogError(ex, "Refresh-токен Twitch отвергнут — снимаем авторизацию");
            StartupDiagnostics.LogError("twitch-token", "Refresh-токен отвергнут, сбрасываем авторизацию", ex);
            _databaseService.ClearTwitchUserAuth();
            if (!string.IsNullOrEmpty(settings.ApiClientId))
                await _twitchApiService.InitializeAsync(settings.ApiClientId, "");
            return false;
        }
        catch (Exception ex)
        {
            // Сеть недоступна, 5xx или троттлинг — токен, скорее всего, в порядке. Авторизацию
            // НЕ трогаем: разлогинивать пользователя из-за отвалившегося интернета нельзя.
            _logger.LogWarning(ex, "Обновить токен Twitch сейчас не удалось — попробуем позже");
            return false;
        }
    }

    private enum TokenCheck
    {
        // Токен жив и проживёт достаточно долго — трогать не нужно.
        Ok,

        // Пора обновляться по refresh_token.
        NeedsRefresh,

        // Токен негоден так, что refresh не спасёт (не хватает scope) — авторизация снята.
        Unusable
    }

    /// <summary>
    ///     Спрашивает Twitch о состоянии токена.
    ///     Недоступный /validate трактуем в пользу токена: заменять живой токен из-за пропавшей
    ///     сети не нужно, а если он всё-таки мёртв — это выяснится при следующей проверке.
    /// </summary>
    private async Task<TokenCheck> CheckTokenAsync(string accessToken, string? apiClientId)
    {
        try
        {
            var tokenInfo = await _twitchApiService.GetTokenInfoAsync(accessToken);
            if (tokenInfo == null)
            {
                _logger.LogInformation("Токен Twitch не прошёл проверку — обновляем по refresh_token");
                return TokenCheck.NeedsRefresh;
            }

            // Токен может быть валиден и при этом негоден: выдан до того, как приложению
            // понадобились новые scopes. Twitch недостающий scope при refresh не доклеивает —
            // спасает только повторная авторизация, поэтому сбрасываем и просим войти заново.
            if (!TwitchAuthService.HasRequiredScopes(tokenInfo.Scopes))
            {
                _logger.LogWarning("Токену Twitch не хватает scope — нужна повторная авторизация");
                StartupDiagnostics.Log("twitch-token",
                    "Сохранённому токену не хватает scope — требуется повторная авторизация");
                await HandleOutdatedScopesAsync(apiClientId);
                return TokenCheck.Unusable;
            }

            Interlocked.Exchange(ref _outdatedScopesNotified, 0);

            var expiresIn = TimeSpan.FromSeconds(tokenInfo.ExpiresIn);
            if (expiresIn > RefreshBefore)
            {
                _logger.LogDebug("Токен Twitch валиден ещё {Minutes:F0} мин", expiresIn.TotalMinutes);
                return TokenCheck.Ok;
            }

            _logger.LogInformation("Токен Twitch истекает через {Minutes:F0} мин — обновляем заранее",
                expiresIn.TotalMinutes);
            return TokenCheck.NeedsRefresh;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Проверка токена Twitch не удалась — считаем токен пригодным");
            return TokenCheck.Ok;
        }
    }

    private async Task HandleOutdatedScopesAsync(string? apiClientId)
    {
        _databaseService.ClearTwitchUserAuth();
        if (!string.IsNullOrEmpty(apiClientId))
            await _twitchApiService.InitializeAsync(apiClientId, "");
        Interlocked.Exchange(ref _outdatedScopesNotified, 1);
        await _signalRService.SendTwitchAuthChanged(_databaseService.GetTwitchAuthStatus());
        await _signalRService.SendChatMessageAsync(
            UkiChatMessage.FromTwitchMessageNotification(
                _localizationService.GetString("twitch.authScopeOutdated")));
    }

    /// <summary>
    ///     Отказ именно по токену (Twitch ответил, что он негоден), а не сбой связи. Только в этом
    ///     случае авторизацию имеет смысл снимать: на сетевую ошибку или 5xx токен ни при чём.
    /// </summary>
    private static bool IsTokenRejected(Exception ex) => ex is BadRequestException
        or BadScopeException
        or BadTokenException
        or InvalidCredentialException
        or TokenExpiredException
        or ClientIdAndOAuthTokenRequired;
}
