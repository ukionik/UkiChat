using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Prism.Events;
using TwitchLib.EventSub.Core.EventArgs.Channel;
using TwitchLib.EventSub.Core.EventArgs.Stream;
using TwitchLib.EventSub.Websockets;
using TwitchLib.EventSub.Websockets.Core.EventArgs;
using UkiChat.Configuration;
using UkiChat.Entities;
using UkiChat.Events;
using UkiChat.Model.Chat;
using UkiChat.Repositories.Memory;
using UkiChat.Twitch;

namespace UkiChat.Services;

public class TwitchEventSubService : ITwitchEventSubService
{
    private readonly ILoggerFactory _loggerFactory;
    private readonly ILogger<TwitchEventSubService> _logger;
    private readonly IDatabaseContext _databaseContext;
    private readonly ITwitchApiService _twitchApiService;
    private readonly ISignalRService _signalRService;
    private readonly ILocalizationService _localizationService;
    private readonly ITwitchViewerCountService _twitchViewerCountService;
    private readonly IEventAggregator _eventAggregator;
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
        ILocalizationService localizationService,
        ITwitchViewerCountService twitchViewerCountService,
        IEventAggregator eventAggregator,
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
        _localizationService = localizationService;
        _twitchViewerCountService = twitchViewerCountService;
        _eventAggregator = eventAggregator;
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
        if (string.IsNullOrEmpty(settings.UserId) ||
            string.IsNullOrEmpty(settings.UserAccessToken) ||
            !_twitchApiService.HasAccessToken)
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

        // События, работающие на любом канале
        _client.ChannelChatNotification += OnChatNotification;
        _client.ChannelChatClear += OnChatClear;
        _client.ChannelChatSettingsUpdate += OnChatSettingsUpdate;
        _client.ChannelSharedChatSessionBegin += OnSharedChatSessionBegin;
        _client.ChannelSharedChatSessionEnd += OnSharedChatSessionEnd;
        _client.StreamOnline += OnStreamOnline;
        _client.StreamOffline += OnStreamOffline;

        // События своего канала
        _client.ChannelPointsCustomRewardRedemptionAdd += OnRedemptionAdd;
        _client.ChannelPointsAutomaticRewardRedemptionAddV2 += OnAutomaticRewardRedemptionAddV2;
        _client.ChannelFollow += OnChannelFollow;
        _client.ChannelBitsUse += OnChannelBitsUse;
        _client.ChannelHypeTrainBeginV2 += OnHypeTrainBeginV2;
        _client.ChannelHypeTrainEndV2 += OnHypeTrainEndV2;
        _client.ChannelPollBegin += OnPollBegin;
        _client.ChannelPollEnd += OnPollEnd;
        _client.ChannelPredictionBegin += OnPredictionBegin;
        _client.ChannelPredictionLock += OnPredictionLock;
        _client.ChannelPredictionEnd += OnPredictionEnd;
        _client.ChannelAdBreakBegin += OnAdBreakBegin;
        _client.ChannelShoutoutCreate += OnShoutoutCreate;
        _client.ChannelShoutoutReceive += OnShoutoutReceive;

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

        if (string.IsNullOrEmpty(channelBroadcasterId))
        {
            _logger.LogDebug("EventSub: канал не задан — подписки пропущены");
            return;
        }

        var chatCondition = new Dictionary<string, string>
        {
            ["broadcaster_user_id"] = channelBroadcasterId,
            ["user_id"] = userId
        };
        var channelCondition = new Dictionary<string, string>
        {
            ["broadcaster_user_id"] = channelBroadcasterId
        };

        var subscriptions = new List<(string Type, string Version, Dictionary<string, string> Condition)>
        {
            ("channel.chat.notification", "1", chatCondition),
            ("channel.chat.clear", "1", chatCondition),
            ("channel.chat_settings.update", "1", chatCondition),
            ("channel.shared_chat.begin", "1", channelCondition),
            ("channel.shared_chat.end", "1", channelCondition),
            ("stream.online", "1", channelCondition),
            ("stream.offline", "1", channelCondition)
        };

        // События владельца канала оформляем только когда подключён свой канал — на чужом
        // Twitch всё равно вернёт 403 Forbidden.
        if (string.Equals(channelBroadcasterId, userId, StringComparison.Ordinal))
        {
            var broadcasterCondition = new Dictionary<string, string>
            {
                ["broadcaster_user_id"] = userId
            };
            var moderatorCondition = new Dictionary<string, string>
            {
                ["broadcaster_user_id"] = userId,
                ["moderator_user_id"] = userId
            };

            subscriptions.AddRange(
            [
                ("channel.channel_points_custom_reward_redemption.add", "1", broadcasterCondition),
                ("channel.channel_points_automatic_reward_redemption.add", "2", broadcasterCondition),
                ("channel.follow", "2", moderatorCondition),
                ("channel.bits.use", "1", broadcasterCondition),
                ("channel.hype_train.begin", "2", broadcasterCondition),
                ("channel.hype_train.end", "2", broadcasterCondition),
                ("channel.poll.begin", "1", broadcasterCondition),
                ("channel.poll.end", "1", broadcasterCondition),
                ("channel.prediction.begin", "1", broadcasterCondition),
                ("channel.prediction.lock", "1", broadcasterCondition),
                ("channel.prediction.end", "1", broadcasterCondition),
                ("channel.ad_break.begin", "1", broadcasterCondition),
                ("channel.shoutout.create", "1", moderatorCondition),
                ("channel.shoutout.receive", "1", moderatorCondition)
            ]);
        }

        await Task.WhenAll(subscriptions.Select(s =>
            TrySubscribeAsync(s.Type, s.Version, s.Condition, sessionId, accessToken)));
    }

    private async Task TrySubscribeAsync(
        string type,
        string version,
        Dictionary<string, string> condition,
        string sessionId,
        string accessToken)
    {
        try
        {
            await _twitchApiService.CreateEventSubSubscriptionAsync(type, version, condition, sessionId, accessToken);
            _logger.LogInformation("EventSub: подписка {Type} v{Version} создана", type, version);
        }
        catch (Exception ex)
        {
            // Ошибка на одной подписке (например, у не-компаньона нет наград/опросов/хайповоза)
            // не должна мешать всем остальным подпискам сессии.
            _logger.LogWarning(ex, "EventSub: не удалось создать подписку {Type} v{Version}", type, version);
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

    private async Task OnAutomaticRewardRedemptionAddV2(object? sender, ChannelPointsAutomaticRewardRedemptionAddV2Args e)
    {
        var redemption = e.Payload.Event;
        var broadcasterId = !string.IsNullOrEmpty(redemption.BroadcasterUserId)
            ? redemption.BroadcasterUserId
            : _channelBroadcasterId;
        var thirdPartyEmotes = GetThirdPartyEmotes(broadcasterId);

        var message = TwitchEventSubMapper.MapAutomaticRewardRedemption(
            redemption, thirdPartyEmotes, _localizationService.GetString);
        if (message == null)
            return;

        _logger.LogInformation("EventSub: автоматическая награда {Type} от {User}",
            redemption.Reward?.Type, redemption.UserName);
        await _signalRService.SendChatMessageAsync(message);
    }

    private async Task OnChatNotification(object? sender, ChannelChatNotificationArgs e)
    {
        var notification = e.Payload.Event;
        var broadcasterId = !string.IsNullOrEmpty(notification.BroadcasterUserId)
            ? notification.BroadcasterUserId
            : _channelBroadcasterId;

        var badgePairs = notification.Badges?
            .Select(b => new KeyValuePair<string, string>(b.SetId, b.Id))
            .ToList() ?? [];
        var badgeUrls = _twitchBadgesRepository.GetBadgeUrls(badgePairs, broadcasterId);
        var thirdPartyEmotes = GetThirdPartyEmotes(broadcasterId);

        var message = TwitchEventSubMapper.MapChatNotification(
            notification, badgeUrls, thirdPartyEmotes, _localizationService.GetString);
        if (message == null)
            return;

        _logger.LogInformation("EventSub: chat notification {NoticeType} от {User}",
            notification.NoticeType, notification.ChatterUserName);
        await _signalRService.SendChatMessageAsync(message);
    }

    private async Task OnChatClear(object? sender, ChannelChatClearArgs e)
    {
        _logger.LogInformation("EventSub: чат очищен ({Channel})", e.Payload.Event.BroadcasterUserName);
        await _signalRService.SendChatClearedAsync(ChatPlatform.Twitch);
        await _signalRService.SendChatMessageAsync(
            TwitchEventSubMapper.MapChatCleared(_localizationService.GetString));
    }

    private async Task OnChatSettingsUpdate(object? sender, ChannelChatSettingsUpdateArgs e)
    {
        _logger.LogDebug("EventSub: обновлены настройки чата ({Channel})", e.Payload.Event.BroadcasterUserName);
        await _signalRService.SendChatMessageAsync(
            TwitchEventSubMapper.MapChatSettingsUpdate(e.Payload.Event, _localizationService.GetString));
    }

    private async Task OnSharedChatSessionBegin(object? sender, ChannelSharedChatSessionBeginArgs e)
    {
        _logger.LogInformation("EventSub: начат совместный чат ({Count} участников)",
            e.Payload.Event.Participants?.Length ?? 0);
        await _signalRService.SendChatMessageAsync(
            TwitchEventSubMapper.MapSharedChatBegin(e.Payload.Event, _localizationService.GetString));
    }

    private async Task OnSharedChatSessionEnd(object? sender, ChannelSharedChatSessionEndArgs e)
    {
        _logger.LogInformation("EventSub: совместный чат завершён");
        await _signalRService.SendChatMessageAsync(
            TwitchEventSubMapper.MapSharedChatEnd(_localizationService.GetString));
    }

    private async Task OnStreamOnline(object? sender, StreamOnlineArgs e)
    {
        _logger.LogInformation("EventSub: стрим {Channel} вышел в эфир", e.Payload.Event.BroadcasterUserName);
        await _twitchViewerCountService.PollNowAsync();
    }

    private Task OnStreamOffline(object? sender, StreamOfflineArgs e)
    {
        _logger.LogInformation("EventSub: стрим {Channel} завершён", e.Payload.Event.BroadcasterUserName);
        _eventAggregator.GetEvent<TwitchViewerCountUpdatedEvent>().Publish(null);
        _eventAggregator.GetEvent<TwitchStreamStartedAtUpdatedEvent>().Publish(null);
        return Task.CompletedTask;
    }

    private async Task OnChannelFollow(object? sender, ChannelFollowArgs e)
    {
        var follow = e.Payload.Event;
        _logger.LogInformation("EventSub: новый фолловер {User}", follow.UserName);
        await _signalRService.SendChatMessageAsync(
            TwitchEventSubMapper.MapFollow(follow, _localizationService.GetString));
    }

    private async Task OnChannelBitsUse(object? sender, ChannelBitsUseArgs e)
    {
        var bitsUse = e.Payload.Event;
        var broadcasterId = !string.IsNullOrEmpty(bitsUse.BroadcasterUserId)
            ? bitsUse.BroadcasterUserId
            : _channelBroadcasterId;
        var thirdPartyEmotes = GetThirdPartyEmotes(broadcasterId);

        var message = TwitchEventSubMapper.MapBitsUse(bitsUse, thirdPartyEmotes, _localizationService.GetString);
        if (message == null)
            return;

        _logger.LogInformation("EventSub: bits.use {Type} ({Bits} бит) от {User}",
            bitsUse.Type, bitsUse.Bits, bitsUse.UserName);
        await _signalRService.SendChatMessageAsync(message);
    }

    private async Task OnHypeTrainBeginV2(object? sender, ChannelHypeTrainBeginV2Args e)
    {
        _logger.LogInformation("EventSub: хайповоз начат (уровень {Level})", e.Payload.Event.Level);
        await _signalRService.SendChatMessageAsync(
            TwitchEventSubMapper.MapHypeTrainBegin(e.Payload.Event, _localizationService.GetString));
    }

    private async Task OnHypeTrainEndV2(object? sender, ChannelHypeTrainEndV2Args e)
    {
        _logger.LogInformation("EventSub: хайповоз завершён (уровень {Level})", e.Payload.Event.Level);
        await _signalRService.SendChatMessageAsync(
            TwitchEventSubMapper.MapHypeTrainEnd(e.Payload.Event, _localizationService.GetString));
    }

    private async Task OnPollBegin(object? sender, ChannelPollBeginArgs e)
    {
        _logger.LogInformation("EventSub: начат опрос «{Title}»", e.Payload.Event.Title);
        await _signalRService.SendChatMessageAsync(
            TwitchEventSubMapper.MapPollBegin(e.Payload.Event, _localizationService.GetString));
    }

    private async Task OnPollEnd(object? sender, ChannelPollEndArgs e)
    {
        _logger.LogInformation("EventSub: завершён опрос «{Title}» ({Status})",
            e.Payload.Event.Title, e.Payload.Event.Status);
        await _signalRService.SendChatMessageAsync(
            TwitchEventSubMapper.MapPollEnd(e.Payload.Event, _localizationService.GetString));
    }

    private async Task OnPredictionBegin(object? sender, ChannelPredictionBeginArgs e)
    {
        _logger.LogInformation("EventSub: открыт прогноз «{Title}»", e.Payload.Event.Title);
        await _signalRService.SendChatMessageAsync(
            TwitchEventSubMapper.MapPredictionBegin(e.Payload.Event, _localizationService.GetString));
    }

    private async Task OnPredictionLock(object? sender, ChannelPredictionLockArgs e)
    {
        _logger.LogInformation("EventSub: приём ставок закрыт «{Title}»", e.Payload.Event.Title);
        await _signalRService.SendChatMessageAsync(
            TwitchEventSubMapper.MapPredictionLock(e.Payload.Event, _localizationService.GetString));
    }

    private async Task OnPredictionEnd(object? sender, ChannelPredictionEndArgs e)
    {
        _logger.LogInformation("EventSub: прогноз завершён «{Title}» ({Status})",
            e.Payload.Event.Title, e.Payload.Event.Status);
        await _signalRService.SendChatMessageAsync(
            TwitchEventSubMapper.MapPredictionEnd(e.Payload.Event, _localizationService.GetString));
    }

    private async Task OnAdBreakBegin(object? sender, ChannelAdBreakBeginArgs e)
    {
        _logger.LogInformation("EventSub: реклама {Duration}с (авто={Auto})",
            e.Payload.Event.DurationSeconds, e.Payload.Event.IsAutomatic);
        await _signalRService.SendChatMessageAsync(
            TwitchEventSubMapper.MapAdBreakBegin(e.Payload.Event, _localizationService.GetString));
    }

    private async Task OnShoutoutCreate(object? sender, ChannelShoutoutCreateArgs e)
    {
        _logger.LogInformation("EventSub: исходящий шаутаут -> {Target}", e.Payload.Event.ToBroadcasterUserName);
        await _signalRService.SendChatMessageAsync(
            TwitchEventSubMapper.MapShoutoutCreate(e.Payload.Event, _localizationService.GetString));
    }

    private async Task OnShoutoutReceive(object? sender, ChannelShoutoutReceiveArgs e)
    {
        _logger.LogInformation("EventSub: входящий шаутаут <- {From} ({Viewers})",
            e.Payload.Event.FromBroadcasterUserName, e.Payload.Event.ViewerCount);
        await _signalRService.SendChatMessageAsync(
            TwitchEventSubMapper.MapShoutoutReceive(e.Payload.Event, _localizationService.GetString));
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
