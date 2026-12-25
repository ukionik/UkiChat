using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using TwitchLib.EventSub.Core.EventArgs.Channel;
using TwitchLib.EventSub.Websockets;
using TwitchLib.EventSub.Websockets.Core.EventArgs;
using UkiChat.Configuration;
using UkiChat.Entities;
using UkiChat.Model.Chat;
using UkiChat.Repositories.Memory;

namespace UkiChat.Services;

public class TwitchEventSubService : ITwitchEventSubService
{
    private readonly ILoggerFactory _loggerFactory;
    private readonly ILogger<TwitchEventSubService> _logger;
    private readonly IDatabaseContext _databaseContext;
    private readonly ITwitchApiService _twitchApiService;
    private readonly ISignalRService _signalRService;
    private readonly ITwitchBadgesRepository _twitchBadgesRepository;
    private readonly ISevenTvEmotesRepository _sevenTvEmotesRepository;
    private readonly IFfzEmotesRepository _ffzEmotesRepository;
    private readonly IBttvEmotesRepository _bttvEmotesRepository;

    private readonly SemaphoreSlim _lifecycleGate = new(1, 1);

    private EventSubWebsocketClient? _client;
    private string _userId = "";
    private string _channelBroadcasterId = "";
    private string _accessToken = "";
    private bool _stopping;

    public TwitchEventSubService(
        ILoggerFactory loggerFactory,
        ILogger<TwitchEventSubService> logger,
        IDatabaseContext databaseContext,
        ITwitchApiService twitchApiService,
        ISignalRService signalRService,
        ITwitchBadgesRepository twitchBadgesRepository,
        ISevenTvEmotesRepository sevenTvEmotesRepository,
        IFfzEmotesRepository ffzEmotesRepository,
        IBttvEmotesRepository bttvEmotesRepository)
    {
        _loggerFactory = loggerFactory;
        _logger = logger;
        _databaseContext = databaseContext;
        _twitchApiService = twitchApiService;
        _signalRService = signalRService;
        _twitchBadgesRepository = twitchBadgesRepository;
        _sevenTvEmotesRepository = sevenTvEmotesRepository;
        _ffzEmotesRepository = ffzEmotesRepository;
        _bttvEmotesRepository = bttvEmotesRepository;
    }

    public async Task StartAsync()
    {
        await _lifecycleGate.WaitAsync();
        try
        {
            await StartCoreAsync();
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    public async Task StopAsync()
    {
        await _lifecycleGate.WaitAsync();
        try
        {
            await StopCoreAsync();
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    public async Task RestartAsync()
    {
        await _lifecycleGate.WaitAsync();
        try
        {
            await StopCoreAsync();
            await StartCoreAsync();
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    private async Task StartCoreAsync()
    {
        if (_client != null)
            return; // уже запущено

        var settings = _databaseContext.TwitchSettingsRepository.GetActiveSettings();
        if (string.IsNullOrEmpty(settings.UserId) || string.IsNullOrEmpty(settings.UserAccessToken))
        {
            _logger.LogDebug("EventSub: пользователь не авторизован — старт пропущен");
            return;
        }

        _userId = settings.UserId;
        _accessToken = settings.UserAccessToken;
        _channelBroadcasterId = await ResolveChannelBroadcasterIdAsync(settings);
        _stopping = false;

        _client = new EventSubWebsocketClient(_loggerFactory);
        _client.WebsocketConnected += OnWebsocketConnected;
        _client.WebsocketDisconnected += OnWebsocketDisconnected;
        _client.ErrorOccurred += OnErrorOccurred;
        _client.ChannelPointsCustomRewardRedemptionAdd += OnRedemptionAdd;
        _client.ChannelChatNotification += OnChatNotification;

        if (!await _client.ConnectAsync())
        {
            // Первое подключение не удалось (например, DNS ещё не поднялся после старта ПК) —
            // повторяем в фоне, иначе EventSub молча остаётся мёртвым на всю сессию.
            _logger.LogWarning("EventSub: подключение не удалось — повторяем в фоне");
            var client = _client;
            _ = Task.Run(() => ReconnectLoopAsync(client));
            return;
        }

        _logger.LogInformation("EventSub: подключение инициировано (user={UserId}, channel={ChannelBroadcasterId})",
            _userId, _channelBroadcasterId);
    }

    private async Task StopCoreAsync()
    {
        if (_client == null)
            return;

        _stopping = true;
        var client = _client;
        _client = null;
        try
        {
            await client.DisconnectAsync();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "EventSub: ошибка при отключении");
        }
        _logger.LogInformation("EventSub: остановлен");
    }

    private async Task<string> ResolveChannelBroadcasterIdAsync(TwitchSettings settings)
    {
        if (string.IsNullOrEmpty(settings.Channel))
            return "";

        if (!string.IsNullOrEmpty(settings.ApiBroadcasterId))
            return settings.ApiBroadcasterId;

        try
        {
            return await _twitchApiService.GetBroadcasterIdAsync(settings.Channel);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "EventSub: не удалось получить broadcasterId для канала {Channel}", settings.Channel);
            return "";
        }
    }

    private async Task OnWebsocketConnected(object? sender, WebsocketConnectedArgs e)
    {
        // При переподключении (reconnect) подписки сохраняются — заново подписываться не нужно.
        if (e.IsRequestedReconnect || _client == null || !ReferenceEquals(_client, sender))
            return;

        var sessionId = _client.SessionId;
        var userId = _userId;
        var channelBroadcasterId = _channelBroadcasterId;
        var accessToken = _accessToken;

        try
        {
            await _twitchApiService.CreateChannelPointsRedemptionSubscriptionAsync(
                userId, sessionId, accessToken);
            _logger.LogInformation("EventSub: подписка на активации наград создана");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "EventSub: не удалось создать подписку на награды");
        }

        if (string.IsNullOrEmpty(channelBroadcasterId))
        {
            _logger.LogDebug("EventSub: канал не задан — подписка на уведомления чата пропущена");
            return;
        }

        try
        {
            await _twitchApiService.CreateChannelChatNotificationSubscriptionAsync(
                channelBroadcasterId, userId, sessionId, accessToken);
            _logger.LogInformation("EventSub: подписка на уведомления чата создана для канала {BroadcasterId}",
                channelBroadcasterId);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "EventSub: не удалось создать подписку на уведомления чата");
        }
    }

    private async Task OnWebsocketDisconnected(object? sender, WebsocketDisconnectedArgs e)
    {
        if (_stopping || _client == null || !ReferenceEquals(_client, sender))
            return;

        _logger.LogWarning("EventSub: соединение потеряно, переподключаемся");
        await ReconnectLoopAsync(_client);
    }

    private static readonly TimeSpan InitialReconnectDelay = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan MaxReconnectDelay = TimeSpan.FromSeconds(30);

    /// <summary>
    ///     Повторяет ReconnectAsync (клиент пересоздаёт WebSocket внутри) с нарастающей паузой до успеха.
    ///     Прекращается при остановке сервиса или замене клиента (RestartAsync).
    /// </summary>
    private async Task ReconnectLoopAsync(EventSubWebsocketClient client)
    {
        var delay = InitialReconnectDelay;
        try
        {
            while (!_stopping && ReferenceEquals(_client, client) && !await client.ReconnectAsync())
            {
                await Task.Delay(delay);
                delay = TimeSpan.FromTicks(Math.Min(delay.Ticks * 2, MaxReconnectDelay.Ticks));
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "EventSub: цикл переподключения прерван ошибкой");
        }
    }

    private Task OnErrorOccurred(object? sender, ErrorOccuredArgs e)
    {
        _logger.LogError(e.Exception, "EventSub: ошибка соединения");
        return Task.CompletedTask;
    }

    private async Task OnRedemptionAdd(object? sender, ChannelPointsCustomRewardRedemptionArgs e)
    {
        var redemption = e.Payload.Event;

        // Награды С вводом текста приходят и через IRC (там они отображаются с эмоутами/бейджами).
        // Здесь обрабатываем только награды БЕЗ текста, чтобы не было дублей.
        if (!string.IsNullOrWhiteSpace(redemption.UserInput))
            return;

        _logger.LogDebug("EventSub: награда без текста {Title} от {User}",
            redemption.Reward.Title, redemption.UserName);

        await _signalRService.SendChatMessageAsync(
            UkiChatMessage.FromTwitchChannelPointsRedemption(
                redemption.UserName, redemption.Reward.Title, redemption.Reward.Cost, redemption.UserLogin));
    }

    private async Task OnChatNotification(object? sender, ChannelChatNotificationArgs e)
    {
        var notification = e.Payload.Event;

        // Подписки, подарки и рейды пока идут через IRC — здесь берём только серии просмотров,
        // чтобы не дублировать остальные уведомления чата.
        if (!string.Equals(notification.NoticeType, "watch_streak", StringComparison.OrdinalIgnoreCase)
            || notification.WatchStreak == null)
            return;

        var broadcasterId = !string.IsNullOrEmpty(notification.BroadcasterUserId)
            ? notification.BroadcasterUserId
            : _channelBroadcasterId;

        var badgePairs = notification.Badges?
            .Select(b => new KeyValuePair<string, string>(b.SetId, b.Id))
            .ToList() ?? [];
        var badgeUrls = _twitchBadgesRepository.GetBadgeUrls(badgePairs, broadcasterId);
        var thirdPartyEmotes = GetThirdPartyEmotes(broadcasterId);

        _logger.LogInformation("EventSub: watch streak x{StreakCount} (+{Points}) от {User}: {Message}",
            notification.WatchStreak.StreakCount,
            notification.WatchStreak.ChannelPointsAwarded,
            notification.ChatterUserName,
            notification.Message?.Text ?? "");

        await _signalRService.SendChatMessageAsync(
            UkiChatMessage.FromTwitchWatchStreak(notification, badgeUrls, thirdPartyEmotes));
    }

    private Dictionary<string, string> GetThirdPartyEmotes(string broadcasterId)
    {
        var emotes = new Dictionary<string, string>();

        // Приоритет (возрастающий): FFZ → BTTV → 7TV
        foreach (var (name, emote) in _ffzEmotesRepository.GetGlobalEmotes()) emotes[name] = emote.Url;
        foreach (var (name, emote) in _bttvEmotesRepository.GetGlobalEmotes()) emotes[name] = emote.Url;
        foreach (var (name, emote) in _sevenTvEmotesRepository.GetGlobalEmotes()) emotes[name] = emote.Url;

        if (string.IsNullOrEmpty(broadcasterId))
            return emotes;

        foreach (var (name, emote) in _ffzEmotesRepository.GetChannelEmotes(broadcasterId)) emotes[name] = emote.Url;
        foreach (var (name, emote) in _bttvEmotesRepository.GetChannelEmotes(broadcasterId)) emotes[name] = emote.Url;
        foreach (var (name, emote) in _sevenTvEmotesRepository.GetChannelEmotes(broadcasterId)) emotes[name] = emote.Url;

        return emotes;
    }
}
