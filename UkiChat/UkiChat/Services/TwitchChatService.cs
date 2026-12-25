using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using TwitchLib.Api.Helix.Models.Chat.Badges;
using TwitchLib.Client;
using TwitchLib.Client.Enums;
using TwitchLib.Client.Models;
using TwitchLib.Communication.Clients;
using TwitchLib.Communication.Models;
using UkiChat.Configuration;
using UkiChat.Diagnostics;
using UkiChat.Entities;
using UkiChat.Model.Bttv;
using UkiChat.Model.Chat;
using UkiChat.Model.Ffz;
using UkiChat.Model.SevenTv;
using UkiChat.Model.Twitch;
using UkiChat.Repositories.Database;
using UkiChat.Repositories.Memory;
using UkiChat.Twitch;

namespace UkiChat.Services;

public class TwitchChatService : ITwitchChatService
{
    private readonly IDatabaseContext _databaseContext;
    private readonly ISevenTvApiService _sevenTvApiService;
    private readonly ISevenTvEmotesRepository _sevenTvEmotesRepository;
    private readonly IFfzApiService _ffzApiService;
    private readonly IFfzEmotesRepository _ffzEmotesRepository;
    private readonly IBttvApiService _bttvApiService;
    private readonly IBttvEmotesRepository _bttvEmotesRepository;
    private readonly ISignalRService _signalRService;
    private readonly ILocalizationService _localizationService;
    private readonly ITwitchApiService _twitchApiService;
    private readonly ITwitchTokenService _twitchTokenService;
    private readonly ITwitchBadgesRepository _twitchBadgesRepository;
    private readonly ITwitchChannelPointsRewardsRepository _channelPointsRewardsRepository;
    private readonly ILogger<TwitchChatService> _logger;

    // NoReconnectionPolicy отключает внутренний авто-реконнект TwitchLib.Communication:
    // при разрыве библиотека не создаёт второй клиент и второй listen-task. Это критично — иначе
    // старый listen-task, не дождавшийся отмены, начинает читать НОВЫЙ сокет параллельно с новым,
    // фреймы WebSocket делятся между двумя читателями → обрезанные UTF-8 (�) и склейка raw IRC
    // в текст сообщений. Вместо этого библиотека сразу сдаётся (OnDisconnected/OnConnectionError),
    // а мы переподключаемся сами, ПЕРЕСОЗДАВАЯ клиент целиком (см. ReconnectLoopAsync).
    // ВНИМАНИЕ: здесь стояло new ReconnectionPolicy(5_000, 1) в расчёте на «интервал 5с, одна
    // попытка». У этой перегрузки другой смысл — (minReconnectInterval, maxReconnectInterval),
    // а попытки БЕСКОНЕЧНЫ. Из-за этого каждый заменённый клиент продолжал жить и переподключаться
    // сам: на протухшем токене к тринадцатому поколению в Twitch ломились тринадцать
    // зомби-клиентов сразу, каждый со своим отказом авторизации.
    private volatile TwitchClient _twitchClient;

    // Поколение текущего клиента. После пересоздания старое поколение становится неактуальным,
    // и обработчики «мёртвого» клиента (сообщения, разрывы) игнорируются по этой метке.
    private int _clientGeneration;

    // Учётные данные для IRC — нужны, чтобы инициализировать заново созданный клиент при реконнекте.
    // Это токен АВТОРИЗОВАННОГО ПОЛЬЗОВАТЕЛЯ (scope chat:read), а не отдельного бот-аккаунта:
    // логин обязан принадлежать владельцу токена, иначе Twitch рвёт соединение при авторизации.
    private string _chatUsername = "";
    private string _chatAccessToken = "";

    // Сериализует цикл реконнекта: одновременно выполняется не более одного пересоздания клиента.
    private readonly SemaphoreSlim _reconnectGate = new(1, 1);

    // Twitch отверг логин (OnIncorrectLogin / NOTICE «Login authentication failed»). Пересоздание
    // клиента с теми же учётными данными ничего не чинит — сначала обновляем токен.
    private volatile bool _authFailed;

    // Число попыток реконнекта подряд; обнуляется, когда мы реально зашли в канал. Пауза перед
    // попыткой растёт от ReconnectInitialDelay до ReconnectMaxDelay: разрыв по вине сети чинится
    // с первой попытки, а вот отказ авторизации раньше крутился по кругу каждые ~11 секунд,
    // заваливая чат служебными строками и долбя Twitch неудачными логинами.
    private int _reconnectAttempts;

    private static readonly TimeSpan ReconnectInitialDelay = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan ReconnectMaxDelay = TimeSpan.FromSeconds(60);

    private string _broadcasterId = "";
    private string _channelName = "";

    // true — отключение инициировано намеренно (пустой канал): перезаходить в канал после
    // авто-реконнекта TwitchLib не нужно.
    private volatile bool _intentionalDisconnect;

    // Origin-id недавних массовых подарков — чтобы не дублировать отдельными subgift-событиями.
    private readonly Dictionary<string, DateTime> _communityGiftOrigins = new();

    // Бейджи, в отличие от эмотов 7TV/FFZ/BTTV, обязательны для отображения чата, поэтому при
    // неудачной первой загрузке (например, DNS ещё не поднялся после старта ПК) повторяем в фоне
    // с нарастающей задержкой. Циклы (глобальный и канальный) хранятся по ключу, новый запуск
    // загрузки отменяет предыдущий цикл своего вида.
    private const int BadgesRetryMaxAttempts = 10;
    private static readonly TimeSpan BadgesInitialRetryDelay = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan BadgesMaxRetryDelay = TimeSpan.FromSeconds(30);

    private readonly Lock _badgesRetryLock = new();
    private readonly Dictionary<string, CancellationTokenSource> _badgesRetryLoops = new();

    // Сторож простоя: клиент может умереть молча, без OnDisconnected (см. IdleWatchdogLoopAsync).
    // Тишина до ~5 минут штатна (Twitch пингует примерно раз в 5 минут), поэтому после двух минут
    // без данных не гадаем, а сами шлём PING и ждём ответ — разрыв виден примерно за 2.5 минуты.
    private static readonly TimeSpan IdleCheckInterval = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan IdleProbeAfter = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan IdleProbeTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan IdleHardLimit = TimeSpan.FromMinutes(7);

    // Момент последних данных от Twitch (тики UTC): любая входящая строка, включая PING/PONG.
    private long _lastInboundTicks = DateTime.UtcNow.Ticks;

    public TwitchChatService(IDatabaseContext databaseContext
        , ISignalRService signalRService
        , ILocalizationService localizationService
        , ISevenTvApiService sevenTvApiService
        , ITwitchBadgesRepository twitchBadgesRepository
        , ITwitchChannelPointsRewardsRepository channelPointsRewardsRepository
        , ISevenTvEmotesRepository sevenTvEmotesRepository
        , IFfzApiService ffzApiService
        , IFfzEmotesRepository ffzEmotesRepository
        , IBttvApiService bttvApiService
        , IBttvEmotesRepository bttvEmotesRepository
        , ITwitchApiService twitchApiService
        , ITwitchTokenService twitchTokenService
        , ILogger<TwitchChatService> logger
    )
    {
        _databaseContext = databaseContext;
        _signalRService = signalRService;
        _localizationService = localizationService;
        _sevenTvApiService = sevenTvApiService;
        _twitchBadgesRepository = twitchBadgesRepository;
        _channelPointsRewardsRepository = channelPointsRewardsRepository;
        _sevenTvEmotesRepository = sevenTvEmotesRepository;
        _ffzApiService = ffzApiService;
        _ffzEmotesRepository = ffzEmotesRepository;
        _bttvApiService = bttvApiService;
        _bttvEmotesRepository = bttvEmotesRepository;
        _twitchApiService = twitchApiService;
        _twitchTokenService = twitchTokenService;
        _logger = logger;

        _twitchClient = BuildClient();
    }

    // Создаёт новый TwitchClient с подпиской на все события. Каждый клиент получает своё «поколение»,
    // чтобы обработчики предыдущего (уже мёртвого) экземпляра можно было отличить и игнорировать.
    private TwitchClient BuildClient()
    {
        var generation = Interlocked.Increment(ref _clientGeneration);
        // Транспорт обёрнут нормализатором: он чинит индексы эмоутов в сырой IRC-строке до разбора,
        // иначе сообщение с комбинирующим символом роняет парсер и молча убивает клиент.
        var client = new TwitchClient(
            new EmoteIndexNormalizingClient(new WebSocketClient(new ClientOptions(new NoReconnectionPolicy()))));
        WireClientEvents(client, generation);
        return client;
    }

    private void WireClientEvents(TwitchClient client, int generation)
    {
        client.OnMessageReceived += async (_, e) =>
        {
            // Сообщение от старого, уже заменённого клиента — игнорируем.
            if (generation != _clientGeneration) return;
            var badgeUrls = ResolveBadgeUrls(e.ChatMessage);
            var thirdPartyEmotes = GetThirdPartyEmotes();
            var (rewardTitle, rewardCost) = ResolveReward(e.ChatMessage);
            _logger.LogDebug("Получено сообщение от {DisplayName}: {Message}",
                e.ChatMessage.DisplayName, e.ChatMessage.Message);
            var mentionNicks = _databaseContext.AppSettingsRepository.GetActiveAppSettings().MentionNicknames;
            await _signalRService.SendChatMessageAsync(
                UkiChatMessage.FromTwitchMessage(e.ChatMessage, badgeUrls, thirdPartyEmotes, rewardTitle, rewardCost)
                    .WithMentionCheck(mentionNicks));
        };

        client.OnError += (_, e) =>
        {
            _logger.LogError(e.Exception, "TwitchClient ошибка");
            return Task.CompletedTask;
        };

        client.OnJoinedChannel += async (_, e) =>
        {
            StartupDiagnostics.Log("twitch-chat", $"OnJoinedChannel: {e.Channel}");
            _logger.LogInformation("Присоединились к каналу: {Channel}", e.Channel);
            // Вход в канал возможен только после успешной авторизации — значит, соединение
            // действительно поднялось: сбрасываем накопленную паузу реконнекта.
            Interlocked.Exchange(ref _reconnectAttempts, 0);
            _authFailed = false;
            await SendChatMessageNotification(string.Format(_localizationService.GetString("twitch.connectedToChannel"),
                e.Channel));
        };

        client.OnLeftChannel += async (_, e) =>
        {
            StartupDiagnostics.Log("twitch-chat", $"OnLeftChannel: {e.Channel}");
            _logger.LogInformation("Покинули канал: {Channel}", e.Channel);
            await SendChatMessageNotification(
                string.Format(_localizationService.GetString("twitch.disconnectedFromChannel"), e.Channel));
        };

        client.OnConnected += (_, _) =>
        {
            StartupDiagnostics.Log("twitch-chat", "OnConnected (IRC handshake done)");
            _logger.LogInformation("Подключено (IRC handshake done)");
            StartIdleWatchdog(client, generation);
            return Task.CompletedTask;
        };

        // Внутренний авто-реконнект отключён (maxAttempts=1): при разрыве библиотека сдаётся и шлёт
        // OnDisconnected. Запускаем собственный реконнект с пересозданием клиента.
        client.OnDisconnected += async (_, _) =>
        {
            // Событие от устаревшего клиента или намеренное отключение — реконнект не запускаем.
            if (generation != _clientGeneration) return;
            StartupDiagnostics.Log("twitch-chat", "OnDisconnected");
            _logger.LogWarning("Отключено от канала: {Channel}", _channelName);
            await NotifyDisconnectedOnceAsync();
            TriggerReconnect(generation);
        };

        // Twitch ответил «Login authentication failed»: токен протух или отозван. Помечаем это,
        // чтобы цикл реконнекта сначала обновил токен, а не бился в закрытую дверь тем же самым.
        client.OnIncorrectLogin += (_, e) =>
        {
            if (generation != _clientGeneration) return Task.CompletedTask;
            StartupDiagnostics.LogError("twitch-chat", $"OnIncorrectLogin: {e.Exception?.Message}");
            _logger.LogError("Twitch отверг логин — токен протух или отозван");
            _authFailed = true;
            return Task.CompletedTask;
        };

        client.OnConnectionError += async (_, e) =>
        {
            if (generation != _clientGeneration) return;
            StartupDiagnostics.LogError("twitch-chat", $"OnConnectionError: {e.Error?.Message}");
            _logger.LogError("Ошибка подключения: {Error}", e.Error?.Message);
            await NotifyDisconnectedOnceAsync();
            TriggerReconnect(generation);
        };

        client.OnMessageCleared += async (_, e) =>
        {
            _logger.LogDebug("Сообщение удалено: {MessageId}", e.TargetMessageId);
            await _signalRService.SendMessageDeletedAsync(e.TargetMessageId);
        };

        client.OnUserBanned += async (_, e) =>
        {
            _logger.LogInformation("Пользователь забанен: {Username}", e.UserBan.Username);
            await _signalRService.SendUserMessagesDeletedAsync(e.UserBan.Username);
        };

        client.OnUserTimedout += async (_, e) =>
        {
            _logger.LogInformation("Таймаут пользователя: {Username} ({Duration}с)",
                e.UserTimeout.Username, e.UserTimeout.TimeoutDuration);
            await _signalRService.SendUserMessagesDeletedAsync(e.UserTimeout.Username);
        };

        client.OnNewSubscriber += async (_, e) =>
        {
            var s = e.Subscriber;
            _logger.LogInformation("Новая подписка: {DisplayName} ({Tier})", s.DisplayName, s.MsgParamSubPlan);
            var text = string.Format(_localizationService.GetString("twitch.sub"), TierLabel(s.MsgParamSubPlan));
            await _signalRService.SendChatMessageAsync(
                UkiChatMessage.FromTwitchEvent(s.DisplayName, s.HexColor, text, UkiChatMessageType.Subscription));
        };

        client.OnReSubscriber += async (_, e) =>
        {
            var s = e.ReSubscriber;
            _logger.LogInformation("Ресаб: {DisplayName} ({Months} мес.)", s.DisplayName, s.MsgParamCumulativeMonths);
            var text = string.Format(_localizationService.GetString("twitch.resub"),
                TierLabel(s.MsgParamSubPlan), s.MsgParamCumulativeMonths);
            await _signalRService.SendChatMessageAsync(
                UkiChatMessage.FromTwitchEvent(s.DisplayName, s.HexColor, text, UkiChatMessageType.Subscription));
        };

        client.OnGiftedSubscription += async (_, e) =>
        {
            var g = e.GiftedSubscription;
            // Массовый подарок шлёт сводку (OnCommunitySubscription) + по одному subgift на каждого
            // получателя с тем же origin-id. Сводку уже показали — отдельные дубли пропускаем.
            if (IsPartOfCommunityGift(g.MsgParamOriginId))
                return;

            var gifter = g.IsAnonymous ? _localizationService.GetString("twitch.anonymousGifter") : g.DisplayName;
            _logger.LogInformation("Подарочная подписка: {Gifter} -> {Recipient}",
                gifter, g.MsgParamRecipientDisplayName);
            var text = string.Format(_localizationService.GetString("twitch.subGift"),
                TierLabel(g.MsgParamSubPlan), g.MsgParamRecipientDisplayName);
            await _signalRService.SendChatMessageAsync(
                UkiChatMessage.FromTwitchEvent(gifter, g.HexColor, text, UkiChatMessageType.Subscription));
        };

        client.OnCommunitySubscription += async (_, e) =>
        {
            var g = e.GiftedSubscription;
            RegisterCommunityGift(g.MsgParamOriginId);

            var gifter = g.IsAnonymous ? _localizationService.GetString("twitch.anonymousGifter") : g.DisplayName;
            _logger.LogInformation("Массовый подарок: {Gifter} x{Count}", gifter, g.MsgParamMassGiftCount);
            var text = string.Format(_localizationService.GetString("twitch.subGiftCommunity"),
                g.MsgParamMassGiftCount, TierLabel(g.MsgParamSubPlan));
            await _signalRService.SendChatMessageAsync(
                UkiChatMessage.FromTwitchEvent(gifter, g.HexColor, text, UkiChatMessageType.Subscription));
        };

        client.OnRaidNotification += async (_, e) =>
        {
            var r = e.RaidNotification;
            int.TryParse(r.MsgParamViewerCount, out var viewers);
            _logger.LogInformation("Рейд: {DisplayName} ({Viewers} зрителей)", r.MsgParamDisplayName, viewers);
            var text = string.Format(_localizationService.GetString("twitch.raid"), viewers);
            await _signalRService.SendChatMessageAsync(
                UkiChatMessage.FromTwitchEvent(r.MsgParamDisplayName, r.HexColor, text, UkiChatMessageType.Raid));
        };

        // Watch streak — Twitch шлёт как USERNOTICE viewermilestone, TwitchLib не обрабатывает нативно
        client.OnUnaccountedFor += async (_, e) =>
        {
            var watchStreak = TwitchWatchStreak.ParseFromRawIrc(e.RawIRC);
            if (watchStreak == null) return;
            _logger.LogInformation("Watch streak: {DisplayName} x{StreakCount}",
                watchStreak.DisplayName, watchStreak.StreakCount);
            await _signalRService.SendChatMessageAsync(UkiChatMessage.FromTwitchWatchStreak(watchStreak));
        };

        client.OnSendReceiveData += (_, e) =>
        {
            // Только данные АКТУАЛЬНОГО клиента считаются признаком живого соединения: старый,
            // уже заменённый клиент может дочитывать свой буфер и маскировать смерть текущего.
            if (e.Direction == SendReceiveDirection.Received && generation == _clientGeneration)
                Volatile.Write(ref _lastInboundTicks, DateTime.UtcNow.Ticks);
            _logger.LogDebug("IRC [{Direction}] (gen={Generation}): {Data}", e.Direction, generation, e.Data);
            return Task.CompletedTask;
        };
    }

    /// <summary>
    ///     Запускает сторож простоя для текущего клиента. Клиент может умереть молча — без
    ///     OnDisconnected и OnConnectionError (например, если исключение убило цикл чтения сокета),
    ///     и тогда чат просто замирает до перезапуска приложения.
    /// </summary>
    private void StartIdleWatchdog(TwitchClient client, int generation)
    {
        Volatile.Write(ref _lastInboundTicks, DateTime.UtcNow.Ticks);
        _ = Task.Run(() => IdleWatchdogLoopAsync(client, generation));
    }

    private async Task IdleWatchdogLoopAsync(TwitchClient client, int generation)
    {
        // Момент отправки контрольного PING; MinValue — пинг не отправлен.
        var probeSentAt = DateTime.MinValue;

        while (generation == _clientGeneration)
        {
            await Task.Delay(IdleCheckInterval);

            if (generation != _clientGeneration) return;
            if (_intentionalDisconnect || string.IsNullOrEmpty(_channelName)) continue;

            var silence = DateTime.UtcNow - new DateTime(Volatile.Read(ref _lastInboundTicks), DateTimeKind.Utc);

            // Пришли данные — соединение живо, счётчик пинга сбрасываем.
            if (silence < IdleProbeAfter)
            {
                probeSentAt = DateTime.MinValue;
                continue;
            }

            // Сама по себе тишина в пару минут — норма: Twitch шлёт PING примерно раз в 5 минут,
            // поэтому не гадаем, а спрашиваем сервер сами и ждём ответ.
            if (probeSentAt == DateTime.MinValue)
            {
                probeSentAt = DateTime.UtcNow;
                _logger.LogDebug("Сторож: от Twitch нет данных {Seconds:F0}с — отправляем PING", silence.TotalSeconds);
                try
                {
                    await client.SendRawAsync("PING :tmi.twitch.tv");
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Сторож: не удалось отправить PING");
                }

                continue;
            }

            // Ответа ждём ограниченное время; IdleHardLimit — страховка на случай, если PING не ушёл.
            if (DateTime.UtcNow - probeSentAt < IdleProbeTimeout && silence < IdleHardLimit)
                continue;

            StartupDiagnostics.LogError("twitch-chat", $"Idle watchdog: нет данных {silence.TotalSeconds:F0}с, реконнект");
            _logger.LogWarning("Сторож: ответа на PING нет, тишина {Seconds:F0}с — пересоздаём подключение",
                silence.TotalSeconds);
            TriggerReconnect(generation);
            return;
        }
    }

    // Запускает фоновый реконнект, если разрыв не намеренный и поколение клиента ещё актуально.
    private void TriggerReconnect(int generation)
    {
        if (generation != _clientGeneration) return;
        if (_intentionalDisconnect || string.IsNullOrEmpty(_channelName)) return;
        _ = ReconnectLoopAsync();
    }

    // Переподключается, ПЕРЕСОЗДАВАЯ TwitchClient целиком: внутренний авто-реконнект библиотеки
    // отключён (см. BuildClient), поэтому никаких параллельных listen-task и порчи сообщений.
    private async Task ReconnectLoopAsync()
    {
        // Одновременно крутится только один цикл реконнекта.
        if (!await _reconnectGate.WaitAsync(0))
            return;
        try
        {
            while (!_intentionalDisconnect && !string.IsNullOrEmpty(_channelName))
            {
                var channel = _channelName;

                var attempt = Interlocked.Increment(ref _reconnectAttempts);
                if (attempt > 1)
                {
                    var delay = ReconnectDelayFor(attempt);
                    _logger.LogInformation("Реконнект к {Channel}: попытка {Attempt} через {Delay:F0}с",
                        channel, attempt, delay.TotalSeconds);
                    await Task.Delay(delay);
                    if (_intentionalDisconnect || string.IsNullOrEmpty(_channelName)) return;
                    channel = _channelName;
                }

                // Разрыв мог случиться именно из-за истёкшего токена. IRC проверяет токен только
                // при логине, поэтому уже установленное соединение спокойно переживает истечение,
                // а вот переподключиться по такому токену уже нельзя — и цикл, ничего не
                // обновляя, крутился до конца сессии.
                if (!await EnsureChatTokenAsync())
                    return;

                try
                {
                    _logger.LogInformation("Реконнект: пересоздаём TwitchClient и переподключаемся к {Channel}", channel);
                    if (!await RebuildClientAndConnectAsync(channel))
                    {
                        _logger.LogWarning("Реконнект к {Channel} не удался: не удалось установить соединение", channel);
                        continue;
                    }
                    // Соединение поднято, но авторизацию Twitch проверяет уже после: если логин
                    // отвергнут, придёт OnIncorrectLogin и следом разрыв, который заведёт цикл
                    // заново — с обновлением токена и следующей, более длинной паузой.
                    _logger.LogInformation("Реконнект к {Channel}: соединение установлено", channel);
                    return;
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Реконнект к {Channel} не удался", channel);
                }
            }
        }
        finally
        {
            _reconnectGate.Release();
        }
    }

    // Пауза перед попыткой: 5, 10, 20, 40 и далее до потолка в минуту.
    private static TimeSpan ReconnectDelayFor(int attempt)
    {
        var steps = Math.Min(Math.Max(attempt - 2, 0), 8);
        var ticks = ReconnectInitialDelay.Ticks * (1L << steps);
        return ticks >= ReconnectMaxDelay.Ticks ? ReconnectMaxDelay : TimeSpan.FromTicks(ticks);
    }

    /// <summary>
    ///     Готовит учётные данные к попытке подключения: обновляет токен, если он истекает или
    ///     Twitch уже отверг логин. Возвращает false, если подключаться больше нечем и цикл
    ///     реконнекта нужно остановить.
    /// </summary>
    private async Task<bool> EnsureChatTokenAsync()
    {
        // Логин отвергнут — проверять токен через /validate незачем, сразу меняем его на новый.
        var rejected = _authFailed;
        _authFailed = false;

        try
        {
            if (rejected)
                await _twitchTokenService.RefreshAsync();
            else
                await _twitchTokenService.EnsureValidAsync();
        }
        catch (Exception ex)
        {
            // Обновление не должно ронять реконнект: без токена подключение просто не удастся,
            // и мы зайдём на следующий круг с большей паузой.
            _logger.LogWarning(ex, "Реконнект: обновить токен Twitch не удалось");
        }

        var settings = _databaseContext.TwitchSettingsRepository.GetActiveSettings();
        var username = settings.UserLogin ?? "";
        var accessToken = settings.UserAccessToken ?? "";

        if (string.IsNullOrEmpty(username) || string.IsNullOrEmpty(accessToken))
        {
            // Авторизация снята (refresh-токен отозван) — сама она не вернётся. Останавливаем
            // цикл: чат поднимется из ReapplyCredentialsAsync, когда пользователь войдёт заново.
            _logger.LogError("Реконнект остановлен: рабочего токена Twitch нет, нужна повторная авторизация");
            StartupDiagnostics.LogError("twitch-chat", "Реконнект остановлен — требуется повторная авторизация");
            _intentionalDisconnect = true;
            await SendChatMessageNotification(_localizationService.GetString("twitch.authRequired"));
            return false;
        }

        _chatUsername = username;
        _chatAccessToken = accessToken;
        return true;
    }

    /// <summary>
    ///     Сообщает в чат о разрыве только один раз за обрыв связи. Иначе каждая попытка
    ///     реконнекта добавляла в чат пару служебных строк, и при отказе авторизации чат
    ///     превращался в бесконечную ленту «отключился / подключился».
    /// </summary>
    private async Task NotifyDisconnectedOnceAsync()
    {
        if (Volatile.Read(ref _reconnectAttempts) != 0) return;
        await SendChatMessageNotification(
            string.Format(_localizationService.GetString("twitch.disconnectedFromChannel"), _channelName));
    }

    private async Task<bool> RebuildClientAndConnectAsync(string channel)
    {
        var old = _twitchClient;
        // Новый клиент получает новое поколение — обработчики старого сразу становятся неактуальными.
        var fresh = BuildClient();
        _twitchClient = fresh;

        // Старый сокет библиотека уже оборвала; гасим остатки В ФОНЕ, не блокируя новое подключение.
        // DisconnectAsync внутри спит ~1.9с (DisconnectWait), ждать его перед реконнектом незачем.
        _ = Task.Run(async () =>
        {
            try { await old.DisconnectAsync(); }
            catch (Exception ex) { _logger.LogDebug(ex, "Ошибка при закрытии старого TwitchClient (игнорируем)"); }
        });

        fresh.Initialize(new ConnectionCredentials(_chatUsername, _chatAccessToken));
        // При отсутствии сети TwitchLib возвращает false, не бросая исключения — проверяем
        // результат до JoinChannelAsync, чтобы не ловить лишний ClientNotConnectedException.
        var connected = await fresh.ConnectAsync();
        if (!connected || !fresh.IsConnected)
            return false;

        await fresh.JoinChannelAsync(channel, true);
        return true;
    }

    // Человекочитаемая метка уровня подписки для текста события.
    private static string TierLabel(SubscriptionPlan plan) => plan switch
    {
        SubscriptionPlan.Prime => "Prime",
        SubscriptionPlan.Tier2 => "Tier 2",
        SubscriptionPlan.Tier3 => "Tier 3",
        _ => "Tier 1"
    };

    private void RegisterCommunityGift(string? originId)
    {
        if (string.IsNullOrEmpty(originId)) return;
        lock (_communityGiftOrigins)
        {
            PruneCommunityGiftOrigins();
            _communityGiftOrigins[originId] = DateTime.UtcNow;
        }
    }

    private bool IsPartOfCommunityGift(string? originId)
    {
        if (string.IsNullOrEmpty(originId)) return false;
        lock (_communityGiftOrigins)
        {
            PruneCommunityGiftOrigins();
            return _communityGiftOrigins.ContainsKey(originId);
        }
    }

    // Отдельные subgift приходят сразу следом за сводкой; держим origin-id пару минут с запасом.
    private void PruneCommunityGiftOrigins()
    {
        var cutoff = DateTime.UtcNow.AddMinutes(-2);
        var stale = _communityGiftOrigins.Where(kv => kv.Value < cutoff).Select(kv => kv.Key).ToList();
        foreach (var key in stale)
            _communityGiftOrigins.Remove(key);
    }

    public async Task ConnectAsync(TwitchConnectionParams connectionParams)
    {
        using var _ = StartupDiagnostics.Measure("twitch-chat",
            $"ConnectAsync(old={connectionParams.OldChannel}, new={connectionParams.NewChannel})");
        // Пустым значением не затираем: на старте ConnectAsync идёт параллельно с
        // LoadChannelDataAsync, который мог уже выяснить id через Helix (EnsureBroadcasterIdAsync),
        // а в connectionParams лежит то, что было в базе на момент запуска.
        if (!string.IsNullOrEmpty(connectionParams.BroadcasterId))
            _broadcasterId = connectionParams.BroadcasterId;

        // Запоминаем учётные данные — они понадобятся для пересоздания клиента при реконнекте.
        _chatUsername = connectionParams.ChatUsername;
        _chatAccessToken = connectionParams.ChatAccessToken;
        _logger.LogInformation("ConnectAsync: старый={OldChannel} новый={NewChannel} broadcasterId={BroadcasterId}",
            connectionParams.OldChannel, connectionParams.NewChannel, connectionParams.BroadcasterId);

        // Без авторизации подключаться нечем. Раньше здесь лежал вшитый токен чат-бота и чат
        // работал сразу после установки; теперь до прохождения OAuth валидных учётных данных нет.
        // Молча выходим, НЕ запуская реконнект: пустой токен сам не починится, а цикл реконнекта
        // раз в 5 секунд писал бы в лог до конца сессии. Подключимся из ReapplyCredentialsAsync,
        // когда пользователь авторизуется.
        if (string.IsNullOrEmpty(_chatAccessToken) || string.IsNullOrEmpty(_chatUsername))
        {
            _logger.LogInformation("ConnectAsync: нет авторизации Twitch — чат не подключаем");
            StartupDiagnostics.Log("twitch-chat", "Нет авторизации — подключение к чату пропущено");
            _channelName = connectionParams.NewChannel;
            await SendChatMessageNotification(_localizationService.GetString("twitch.authRequired"));
            return;
        }

        // Запоминаем целевой канал ДО попытки подключения: при неудачном ПЕРВОМ коннекте
        // (например, DNS ещё не поднялся после старта ПК) TriggerReconnect иначе отсеет
        // реконнект по пустому _channelName.
        if (connectionParams.NewChannel != "")
        {
            _channelName = connectionParams.NewChannel;
            _intentionalDisconnect = false;
            // Подключение по команде — начинаем счёт попыток заново, без накопленной паузы.
            Interlocked.Exchange(ref _reconnectAttempts, 0);
            _authFailed = false;
        }

        try
        {
            if (!_twitchClient.IsConnected)
            {
                _logger.LogInformation("TwitchClient не подключён — инициализируем и подключаемся (WebSocket)");
                var credentials =
                    new ConnectionCredentials(connectionParams.ChatUsername, connectionParams.ChatAccessToken);
                _twitchClient.Initialize(credentials);
                using (StartupDiagnostics.Measure("twitch-chat", "  TwitchClient.ConnectAsync (WebSocket)"))
                {
                    var connected = await _twitchClient.ConnectAsync();
                    if (!connected || !_twitchClient.IsConnected)
                    {
                        _logger.LogWarning("Не удалось подключиться к Twitch IRC (канал {Channel}) — запускаем реконнект",
                            connectionParams.NewChannel);
                        TriggerReconnect(_clientGeneration);
                        return;
                    }
                }
            }

            if (_twitchClient.JoinedChannels.Any(x => x.Channel == connectionParams.OldChannel))
            {
                _logger.LogInformation("Покидаем старый канал: {OldChannel}", connectionParams.OldChannel);
                using (StartupDiagnostics.Measure("twitch-chat", $"  LeaveChannelAsync({connectionParams.OldChannel})"))
                {
                    await _twitchClient.LeaveChannelAsync(connectionParams.OldChannel);
                }
            }

            if (connectionParams.NewChannel == "")
            {
                // Намеренное отключение от канала — после авто-реконнекта перезаходить не нужно.
                _intentionalDisconnect = true;
                _channelName = "";
                _logger.LogInformation("Новый канал пустой — завершаем ConnectAsync");
                return;
            }

            await SendChatMessageNotification(string.Format(_localizationService.GetString("twitch.connectingToChannel"), connectionParams.NewChannel));
            _logger.LogInformation("Входим в канал: {NewChannel}", connectionParams.NewChannel);
            using (StartupDiagnostics.Measure("twitch-chat", $"  JoinChannelAsync({connectionParams.NewChannel})"))
            {
                await _twitchClient.JoinChannelAsync(connectionParams.NewChannel, true);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Ошибка подключения к Twitch чату (канал {Channel})", connectionParams.NewChannel);
            // При исключении события OnDisconnected/OnConnectionError могут не прийти —
            // запускаем реконнект сами. Параллельный запуск исключён (_reconnectGate).
            TriggerReconnect(_clientGeneration);
        }
    }

    /// <summary>
    ///     Перечитывает учётные данные IRC из настроек и переподключает чат под ними.
    ///     Вызывается после авторизации и после разлогина: чат ездит на токене пользователя,
    ///     поэтому смена авторизации обязана доехать до уже установленного соединения —
    ///     само оно живёт на старом токене до первого разрыва.
    /// </summary>
    public async Task ReapplyCredentialsAsync()
    {
        var twitchSettings = _databaseContext.TwitchSettingsRepository.GetActiveSettings();
        var username = twitchSettings.UserLogin ?? "";
        var accessToken = twitchSettings.UserAccessToken ?? "";

        if (username == _chatUsername && accessToken == _chatAccessToken && _twitchClient.IsConnected)
        {
            _logger.LogDebug("ReapplyCredentialsAsync: учётные данные не изменились, подключение живо");
            return;
        }

        _chatUsername = username;
        _chatAccessToken = accessToken;

        if (string.IsNullOrEmpty(accessToken) || string.IsNullOrEmpty(username))
        {
            // Разлогин. Поднимаем поколение, чтобы обработчики гасимого клиента (в том числе
            // OnDisconnected) не утащили нас в цикл реконнекта по уже отозванному токену.
            _logger.LogInformation("ReapplyCredentialsAsync: авторизация снята — отключаем чат");
            _intentionalDisconnect = true;
            Interlocked.Increment(ref _clientGeneration);
            var old = _twitchClient;
            _ = Task.Run(async () =>
            {
                try { await old.DisconnectAsync(); }
                catch (Exception ex) { _logger.LogDebug(ex, "Ошибка при закрытии TwitchClient после разлогина (игнорируем)"); }
            });
            await SendChatMessageNotification(_localizationService.GetString("twitch.authRequired"));
            return;
        }

        if (string.IsNullOrEmpty(_channelName))
        {
            _logger.LogInformation("ReapplyCredentialsAsync: канал не задан — подключаться некуда");
            return;
        }

        _intentionalDisconnect = false;
        // Учётные данные сменились — прошлые неудачи ни о чём не говорят, паузу обнуляем.
        Interlocked.Exchange(ref _reconnectAttempts, 0);
        _authFailed = false;
        _logger.LogInformation("ReapplyCredentialsAsync: переподключаем чат под {Login}", username);
        try
        {
            if (!await RebuildClientAndConnectAsync(_channelName))
            {
                _logger.LogWarning("ReapplyCredentialsAsync: не удалось подключиться к Twitch IRC, уходим в цикл реконнекта");
                TriggerReconnect(_clientGeneration);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "ReapplyCredentialsAsync: переподключение не удалось, уходим в цикл реконнекта");
            TriggerReconnect(_clientGeneration);
        }
    }

    public async Task ChangeChannelAsync(string newChannel)
    {
        var twitchSettings = _databaseContext.TwitchSettingsRepository.GetActiveSettings();
        var oldChannel = twitchSettings.Channel;
        _logger.LogInformation("ChangeChannelAsync: старый={OldChannel} новый={NewChannel}", oldChannel, newChannel);

        if (oldChannel == newChannel)
        {
            _logger.LogDebug("ChangeChannelAsync: каналы совпадают, пропускаем");
            return;
        }

        if (newChannel.Length == 0)
        {
            _logger.LogInformation("ChangeChannelAsync: новый канал пустой, отключаемся от {OldChannel}", oldChannel);
            // Намеренное отключение — гасим перезаход после авто-реконнекта.
            _intentionalDisconnect = true;
            _channelName = "";
            // Вместе с каналом обязательно сбрасываем и его broadcasterId: иначе в базе рядом
            // с пустым каналом оставался id прошлого, и значки с эмотами того канала считались
            // актуальными.
            _broadcasterId = "";
            UpdateTwitchDbSettings(twitchSettings);
            if (oldChannel != null)
                await _twitchClient.LeaveChannelAsync(oldChannel);
            return;
        }

        _channelName = newChannel;
        _intentionalDisconnect = false;
        _broadcasterId = await LoadBroadcasterIdAsync(newChannel);
        _logger.LogInformation("ChangeChannelAsync: broadcasterId={BroadcasterId}", _broadcasterId);
        UpdateTwitchDbSettings(twitchSettings);
        await Task.WhenAll(
            LoadChannelDataAsync(),
            ConnectAsync(TwitchConnectionParams.OfTwitchSettings(oldChannel ?? "", newChannel, twitchSettings))
        );
    }

    public async Task LoadGlobalDataAsync()
    {
        using var _ = StartupDiagnostics.Measure("twitch-chat", "LoadGlobalDataAsync");
        await LoadTwitchGlobalBadgesAsync();
        try
        {
            await Task.WhenAll(
                LoadSevenTvGlobalEmotesAsync(),
                LoadFfzGlobalEmotesAsync(),
                LoadBttvGlobalEmotesAsync()).WaitAsync(TimeSpan.FromSeconds(15));
        }
        catch (TimeoutException)
        {
            _logger.LogWarning("Загрузка глобальных эмотов 7TV/FFZ/BTTV прервана по таймауту (15с)");
        }
    }

    public async Task LoadChannelDataAsync()
    {
        using var _ = StartupDiagnostics.Measure("twitch-chat", "LoadChannelDataAsync");
        var twitchSettings = _databaseContext.TwitchSettingsRepository.GetActiveSettings();
        if (string.IsNullOrEmpty(twitchSettings.Channel))
        {
            StartupDiagnostics.Log("twitch-chat", "  no channel configured, skipping channel data");
            return;
        }

        await EnsureBroadcasterIdAsync(twitchSettings);

        await LoadTwitchChannelBadgesAsync(twitchSettings);
        try
        {
            await Task.WhenAll(
                LoadSevenTvChannelEmotesAsync(twitchSettings),
                LoadFfzChannelEmotesAsync(twitchSettings),
                LoadBttvChannelEmotesAsync(twitchSettings)).WaitAsync(TimeSpan.FromSeconds(15));
        }
        catch (TimeoutException)
        {
            _logger.LogWarning("Загрузка эмотов канала 7TV/FFZ/BTTV прервана по таймауту (15с)");
        }

        await LoadCustomRewardsAsync(twitchSettings);
    }

    private async Task LoadTwitchGlobalBadgesAsync()
    {
        CancelBadgesRetryLoop("global");

        // Сначала загружаем из базы — как fallback если API недоступен
        var dbBadges = _databaseContext.TwitchBadgeRepository.GetGlobalBadges();
        if (dbBadges.Count > 0)
        {
            _twitchBadgesRepository.SetGlobalBadges(dbBadges);
            _logger.LogInformation("Загружено {Count} глобальных значков Twitch из БД", dbBadges.Count);
        }

        if (!await TryLoadTwitchGlobalBadgesFromApiAsync())
            StartBadgesRetryLoop("global", TryLoadTwitchGlobalBadgesFromApiAsync);
    }

    private async Task<bool> TryLoadTwitchGlobalBadgesFromApiAsync()
    {
        try
        {
            var twitchGlobalBadges = await _twitchApiService.GetGlobalChatBadgesAsync();
            _twitchBadgesRepository.SetGlobalBadges(twitchGlobalBadges);
            _databaseContext.TwitchBadgeRepository.SaveGlobalBadges(
                ToBadgeEntities(twitchGlobalBadges.EmoteSet, null));
            _logger.LogInformation("Загружено {Count} глобальных наборов значков Twitch", twitchGlobalBadges.EmoteSet.Length);
            return true;
        }
        catch (Exception e)
        {
            _logger.LogError(e, "Ошибка загрузки глобальных значков Twitch");
            return false;
        }
    }

    private async Task LoadSevenTvGlobalEmotesAsync()
    {
        // Сначала загружаем из базы — как fallback если API недоступен
        var dbEmotes = _databaseContext.SevenTvEmoteRepository.GetGlobalEmotes();
        if (dbEmotes.Count > 0)
        {
            _sevenTvEmotesRepository.SetGlobalEmotes(dbEmotes.Select(e => new SevenTvEmote(e.EmoteId, e.Name, e.Url)).ToList());
            _logger.LogInformation("Загружено {Count} глобальных эмотов 7TV из БД", dbEmotes.Count);
        }

        try
        {
            var globalEmotes = await _sevenTvApiService.GetGlobalEmotesAsync();
            _sevenTvEmotesRepository.SetGlobalEmotes(globalEmotes);
            _databaseContext.SevenTvEmoteRepository.SaveGlobalEmotes(
                globalEmotes.Select(e => new SevenTvEmoteEntity {EmoteId = e.Id, Name = e.Name, Url = e.Url }));
            _logger.LogInformation("Загружено {Count} глобальных эмотов 7TV", globalEmotes.Count);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Ошибка загрузки глобальных эмотов 7TV");
        }
    }

    private async Task LoadTwitchChannelBadgesAsync(TwitchSettings twitchSettings)
    {
        if (string.IsNullOrEmpty(twitchSettings.ApiBroadcasterId))
            return;

        CancelBadgesRetryLoop("channel");

        // Сначала загружаем из базы — как fallback если API недоступен
        var dbBadges = _databaseContext.TwitchBadgeRepository.GetChannelBadges(twitchSettings.ApiBroadcasterId);
        if (dbBadges.Count > 0)
        {
            _twitchBadgesRepository.SetChannelBadges(twitchSettings.ApiBroadcasterId, dbBadges);
            _logger.LogInformation("Загружено {Count} значков канала {Channel} из БД",
                dbBadges.Count, twitchSettings.Channel);
        }

        if (!await TryLoadTwitchChannelBadgesFromApiAsync(twitchSettings))
        {
            var broadcasterId = twitchSettings.ApiBroadcasterId;
            StartBadgesRetryLoop("channel", async () =>
            {
                // Перечитываем настройки: за время ожидания канал мог смениться —
                // тогда этот цикл устарел и завершается (новый запустит LoadChannelDataAsync).
                var settings = _databaseContext.TwitchSettingsRepository.GetActiveSettings();
                if (settings.ApiBroadcasterId != broadcasterId)
                    return true;
                return await TryLoadTwitchChannelBadgesFromApiAsync(settings);
            });
        }
    }

    private async Task<bool> TryLoadTwitchChannelBadgesFromApiAsync(TwitchSettings twitchSettings)
    {
        try
        {
            var channelBadges = await _twitchApiService.GetChannelChatBadgesAsync(twitchSettings.ApiBroadcasterId);
            _twitchBadgesRepository.SetChannelBadges(twitchSettings.ApiBroadcasterId, channelBadges);
            _databaseContext.TwitchBadgeRepository.SaveChannelBadges(twitchSettings.ApiBroadcasterId,
                ToBadgeEntities(channelBadges.EmoteSet, twitchSettings.ApiBroadcasterId));
            _logger.LogInformation("Загружено {Count} наборов значков канала {Channel}",
                channelBadges.EmoteSet.Length, twitchSettings.Channel);
            return true;
        }
        catch (Exception e)
        {
            _logger.LogError(e, "Ошибка загрузки значков канала {Channel}", twitchSettings.Channel);
            return false;
        }
    }

    /// <summary>
    ///     Запускает фоновый цикл повторной загрузки бейджей: до <see cref="BadgesRetryMaxAttempts"/>
    ///     попыток с нарастающей задержкой. Уже идущий цикл того же вида отменяется.
    /// </summary>
    /// <param name="kind">Вид цикла ("global"/"channel") — ключ для отмены и логов</param>
    /// <param name="attempt">Попытка загрузки; true — успех (или цикл устарел), цикл завершается</param>
    private void StartBadgesRetryLoop(string kind, Func<Task<bool>> attempt)
    {
        lock (_badgesRetryLock)
        {
            if (_badgesRetryLoops.Remove(kind, out var existing))
            {
                existing.Cancel();
                existing.Dispose();
            }

            var cts = new CancellationTokenSource();
            _badgesRetryLoops[kind] = cts;
            _ = Task.Run(() => BadgesRetryLoopAsync(kind, attempt, cts));
        }
    }

    private void CancelBadgesRetryLoop(string kind)
    {
        lock (_badgesRetryLock)
        {
            if (_badgesRetryLoops.Remove(kind, out var cts))
            {
                cts.Cancel();
                cts.Dispose();
            }
        }
    }

    private async Task BadgesRetryLoopAsync(string kind, Func<Task<bool>> attempt, CancellationTokenSource cts)
    {
        var cancellationToken = cts.Token;
        var delay = BadgesInitialRetryDelay;
        try
        {
            for (var i = 1; i <= BadgesRetryMaxAttempts; i++)
            {
                try
                {
                    await Task.Delay(delay, cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    return;
                }

                if (cancellationToken.IsCancellationRequested) return;

                if (await attempt())
                    return;

                _logger.LogWarning("Повторная загрузка значков Twitch ({Kind}) не удалась: попытка {Attempt}/{Max}",
                    kind, i, BadgesRetryMaxAttempts);
                // Удваиваем задержку до потолка BadgesMaxRetryDelay.
                delay = TimeSpan.FromTicks(Math.Min(delay.Ticks * 2, BadgesMaxRetryDelay.Ticks));
            }

            _logger.LogWarning("Загрузка значков Twitch ({Kind}) не удалась после {Max} попыток", kind, BadgesRetryMaxAttempts);
        }
        finally
        {
            // Освобождаем CTS при выходе из цикла, чтобы следующая загрузка могла запустить новый.
            lock (_badgesRetryLock)
            {
                if (_badgesRetryLoops.TryGetValue(kind, out var current) && current == cts)
                {
                    _badgesRetryLoops.Remove(kind);
                    current.Dispose();
                }
            }
        }
    }

    /// <summary>
    ///     Разворачивает наборы бейджей из ответа API в плоский список сущностей для кэша в БД.
    /// </summary>
    private static IEnumerable<TwitchBadgeEntity> ToBadgeEntities(
        IEnumerable<BadgeEmoteSet> emoteSets, string? channel)
    {
        return emoteSets.SelectMany(set => set.Versions.Select(version => new TwitchBadgeEntity
        {
            SetId = set.SetId,
            VersionId = version.Id,
            ImageUrl = version.ImageUrl4x,
            Channel = channel
        }));
    }

    private async Task LoadSevenTvChannelEmotesAsync(TwitchSettings twitchSettings)
    {
        if (string.IsNullOrEmpty(twitchSettings.ApiBroadcasterId))
            return;

        var broadcasterId = twitchSettings.ApiBroadcasterId;

        // Сначала загружаем из базы — как fallback если API недоступен
        var dbEmotes = _databaseContext.SevenTvEmoteRepository.GetChannelEmotes(broadcasterId);
        if (dbEmotes.Count > 0)
        {
            _sevenTvEmotesRepository.SetChannelEmotes(broadcasterId, dbEmotes.Select(e => new SevenTvEmote(e.EmoteId, e.Name, e.Url)).ToList());
            _logger.LogInformation("Загружено {Count} эмотов 7TV канала {Channel} из БД", dbEmotes.Count, twitchSettings.Channel);
        }

        try
        {
            var channelEmotes = await _sevenTvApiService.GetChannelEmotesAsync(broadcasterId);
            _sevenTvEmotesRepository.SetChannelEmotes(broadcasterId, channelEmotes);
            _databaseContext.SevenTvEmoteRepository.SaveChannelEmotes(
                broadcasterId,
                channelEmotes.Select(e => new SevenTvEmoteEntity { EmoteId = e.Id, Name = e.Name, Url = e.Url }));
            _logger.LogInformation("Загружено {Count} эмотов 7TV канала {Channel}", channelEmotes.Count, twitchSettings.Channel);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Ошибка загрузки эмотов 7TV канала {Channel}", twitchSettings.Channel);
        }
    }

    private async Task LoadFfzGlobalEmotesAsync()
    {
        // Сначала загружаем из базы — как fallback если API недоступен
        var dbEmotes = _databaseContext.FfzEmoteRepository.GetGlobalEmotes();
        if (dbEmotes.Count > 0)
        {
            _ffzEmotesRepository.SetGlobalEmotes(dbEmotes.Select(e => new FfzEmote(e.EmoteId, e.Name, e.Url)).ToList());
            _logger.LogInformation("Загружено {Count} глобальных эмотов FFZ из БД", dbEmotes.Count);
        }

        try
        {
            var globalEmotes = await _ffzApiService.GetGlobalEmotesAsync();
            _ffzEmotesRepository.SetGlobalEmotes(globalEmotes);
            _databaseContext.FfzEmoteRepository.SaveGlobalEmotes(
                globalEmotes.Select(e => new FfzEmoteEntity { EmoteId = e.Id, Name = e.Name, Url = e.Url }));
            _logger.LogInformation("Загружено {Count} глобальных эмотов FFZ", globalEmotes.Count);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Ошибка загрузки глобальных эмотов FFZ");
        }
    }

    private async Task LoadFfzChannelEmotesAsync(TwitchSettings twitchSettings)
    {
        if (string.IsNullOrEmpty(twitchSettings.ApiBroadcasterId))
            return;

        var broadcasterId = twitchSettings.ApiBroadcasterId;

        // Сначала загружаем из базы — как fallback если API недоступен
        var dbEmotes = _databaseContext.FfzEmoteRepository.GetChannelEmotes(broadcasterId);
        if (dbEmotes.Count > 0)
        {
            _ffzEmotesRepository.SetChannelEmotes(broadcasterId, dbEmotes.Select(e => new FfzEmote(e.EmoteId, e.Name, e.Url)).ToList());
            _logger.LogInformation("Загружено {Count} эмотов FFZ канала {Channel} из БД", dbEmotes.Count, twitchSettings.Channel);
        }

        try
        {
            var channelEmotes = await _ffzApiService.GetChannelEmotesAsync(broadcasterId);
            _ffzEmotesRepository.SetChannelEmotes(broadcasterId, channelEmotes);
            _databaseContext.FfzEmoteRepository.SaveChannelEmotes(
                broadcasterId,
                channelEmotes.Select(e => new FfzEmoteEntity { EmoteId = e.Id, Name = e.Name, Url = e.Url }));
            _logger.LogInformation("Загружено {Count} эмотов FFZ канала {Channel}", channelEmotes.Count, twitchSettings.Channel);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Ошибка загрузки эмотов FFZ канала {Channel}", twitchSettings.Channel);
        }
    }

    private void UpdateTwitchDbSettings(TwitchSettings twitchSettings)
    {
        twitchSettings.Channel = _channelName;
        twitchSettings.ApiBroadcasterId = _broadcasterId;
        _databaseContext.TwitchSettingsRepository.Save(twitchSettings);
    }

    /// <summary>
    ///     Добивается известного broadcasterId для текущего канала: без него не грузятся ни значки
    ///     канала, ни эмоты 7TV/BTTV/FFZ канала — все загрузчики выходят по раннему return.
    ///     Раньше id вычислялся ТОЛЬКО в <see cref="ChangeChannelAsync" />, и если Helix в тот момент
    ///     был недоступен (типичный случай — канал задали до авторизации в Twitch), в базу уходила
    ///     пустая строка. Дальше она уже не исправлялась: при запуске id читается из базы, а повторный
    ///     ввод того же канала отбрасывается как "не изменился" — канальные эмоты пропадали навсегда.
    ///     Теперь пустой id перепроверяется при каждой загрузке данных канала: на старте и после OAuth.
    /// </summary>
    private async Task EnsureBroadcasterIdAsync(TwitchSettings twitchSettings)
    {
        if (!string.IsNullOrEmpty(twitchSettings.ApiBroadcasterId))
        {
            _broadcasterId = twitchSettings.ApiBroadcasterId;
            return;
        }

        var broadcasterId = await LoadBroadcasterIdAsync(twitchSettings.Channel!);
        if (string.IsNullOrEmpty(broadcasterId))
        {
            StartupDiagnostics.Log("twitch-chat",
                "  broadcasterId неизвестен — значки и эмоты канала будут пропущены");
            return;
        }

        _broadcasterId = broadcasterId;
        twitchSettings.ApiBroadcasterId = broadcasterId;
        _databaseContext.TwitchSettingsRepository.Save(twitchSettings);
    }

    private async Task<string> LoadBroadcasterIdAsync(string newChannel)
    {
        try
        {
            var id = await _twitchApiService.GetBroadcasterIdAsync(newChannel);
            _logger.LogInformation("Загружен broadcasterId={BroadcasterId} для канала {Channel}", id, newChannel);
            return id;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Не удалось загрузить broadcasterId для канала {Channel}", newChannel);
            return "";
        }
    }

    private List<string> ResolveBadgeUrls(ChatMessage chatMessage)
    {
        return _twitchBadgesRepository.GetBadgeUrls(chatMessage.Badges, _broadcasterId);
    }

    private Dictionary<string, string> GetThirdPartyEmotes()
    {
        var emotes = new Dictionary<string, string>();

        // Приоритет (возрастающий): FFZ → BTTV → 7TV
        foreach (var (name, emote) in _ffzEmotesRepository.GetGlobalEmotes()) emotes[name] = emote.Url;
        foreach (var (name, emote) in _bttvEmotesRepository.GetGlobalEmotes()) emotes[name] = emote.Url;
        foreach (var (name, emote) in _sevenTvEmotesRepository.GetGlobalEmotes()) emotes[name] = emote.Url;

        if (string.IsNullOrEmpty(_broadcasterId))
            return emotes;

        foreach (var (name, emote) in _ffzEmotesRepository.GetChannelEmotes(_broadcasterId)) emotes[name] = emote.Url;
        foreach (var (name, emote) in _bttvEmotesRepository.GetChannelEmotes(_broadcasterId)) emotes[name] = emote.Url;
        foreach (var (name, emote) in _sevenTvEmotesRepository.GetChannelEmotes(_broadcasterId)) emotes[name] = emote.Url;

        return emotes;
    }

    private async Task LoadBttvGlobalEmotesAsync()
    {
        var dbEmotes = _databaseContext.BttvEmoteRepository.GetGlobalEmotes();
        if (dbEmotes.Count > 0)
        {
            _bttvEmotesRepository.SetGlobalEmotes(dbEmotes.Select(e => new BttvEmote(e.EmoteId, e.Name, e.Url)).ToList());
            _logger.LogInformation("Загружено {Count} глобальных эмотов BTTV из БД", dbEmotes.Count);
        }

        try
        {
            var globalEmotes = await _bttvApiService.GetGlobalEmotesAsync();
            _bttvEmotesRepository.SetGlobalEmotes(globalEmotes);
            _databaseContext.BttvEmoteRepository.SaveGlobalEmotes(
                globalEmotes.Select(e => new BttvEmoteEntity { EmoteId = e.Id, Name = e.Name, Url = e.Url }));
            _logger.LogInformation("Загружено {Count} глобальных эмотов BTTV", globalEmotes.Count);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Ошибка загрузки глобальных эмотов BTTV");
        }
    }

    private async Task LoadBttvChannelEmotesAsync(TwitchSettings twitchSettings)
    {
        if (string.IsNullOrEmpty(twitchSettings.ApiBroadcasterId))
            return;

        var broadcasterId = twitchSettings.ApiBroadcasterId;

        var dbEmotes = _databaseContext.BttvEmoteRepository.GetChannelEmotes(broadcasterId);
        if (dbEmotes.Count > 0)
        {
            _bttvEmotesRepository.SetChannelEmotes(broadcasterId, dbEmotes.Select(e => new BttvEmote(e.EmoteId, e.Name, e.Url)).ToList());
            _logger.LogInformation("Загружено {Count} эмотов BTTV канала {Channel} из БД", dbEmotes.Count, twitchSettings.Channel);
        }

        try
        {
            var channelEmotes = await _bttvApiService.GetChannelEmotesAsync(broadcasterId);
            _bttvEmotesRepository.SetChannelEmotes(broadcasterId, channelEmotes);
            _databaseContext.BttvEmoteRepository.SaveChannelEmotes(
                broadcasterId,
                channelEmotes.Select(e => new BttvEmoteEntity { EmoteId = e.Id, Name = e.Name, Url = e.Url }));
            _logger.LogInformation("Загружено {Count} эмотов BTTV канала {Channel}", channelEmotes.Count, twitchSettings.Channel);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Ошибка загрузки эмотов BTTV канала {Channel}", twitchSettings.Channel);
        }
    }

    public async Task ReloadCustomRewardsAsync()
    {
        var twitchSettings = _databaseContext.TwitchSettingsRepository.GetActiveSettings();
        await LoadCustomRewardsAsync(twitchSettings);
    }

    private async Task LoadCustomRewardsAsync(TwitchSettings twitchSettings)
    {
        // Награды можно прочитать только для собственного канала авторизованного пользователя:
        // Twitch требует, чтобы broadcaster_id совпадал с user_id токена.
        if (string.IsNullOrEmpty(twitchSettings.UserId) ||
            string.IsNullOrEmpty(twitchSettings.UserAccessToken))
            return;

        try
        {
            var rewards = await _twitchApiService.GetCustomRewardsAsync(
                twitchSettings.UserId, twitchSettings.UserAccessToken);
            _channelPointsRewardsRepository.SetRewards(twitchSettings.UserId, rewards);
            _logger.LogInformation("Загружено {Count} кастомных наград пользователя {Login}",
                rewards.Count, twitchSettings.UserLogin);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Не удалось загрузить кастомные награды пользователя {Login}",
                twitchSettings.UserLogin);
        }
    }

    private (string? Title, int? Cost) ResolveReward(ChatMessage chatMessage)
    {
        if (chatMessage.IsHighlighted)
            return ("Highlight My Message", null);

        // Названия наград известны только для собственного канала пользователя —
        // _broadcasterId (текущий просматриваемый канал) совпадёт с UserId лишь на своём канале.
        if (!string.IsNullOrEmpty(chatMessage.CustomRewardId))
        {
            var reward = _channelPointsRewardsRepository.GetReward(_broadcasterId, chatMessage.CustomRewardId);
            return (reward?.Title, reward?.Cost);
        }

        return (null, null);
    }

    private async Task SendChatMessageNotification(string message)
    {
        await _signalRService.SendChatMessageAsync(UkiChatMessage.FromTwitchMessageNotification(message));
    }
}
