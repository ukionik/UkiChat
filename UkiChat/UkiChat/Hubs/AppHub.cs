using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using Microsoft.AspNetCore.SignalR;
using Prism.Ioc;
using UkiChat.Diagnostics;
using UkiChat.Model.Chat;
using UkiChat.Model.Info;
using UkiChat.Model.Settings;
using UkiChat.Services;

namespace UkiChat.Hubs;

public class AppHub : Hub
{
    private readonly IDatabaseService _databaseService = ContainerLocator.Container.Resolve<IDatabaseService>();
    private readonly ISignalRService _signalRService = ContainerLocator.Container.Resolve<ISignalRService>();
    private readonly ITwitchChatService _twitchChatService = ContainerLocator.Container.Resolve<ITwitchChatService>();
    private readonly ITwitchEventSubService _twitchEventSubService = ContainerLocator.Container.Resolve<ITwitchEventSubService>();
    private readonly IVkVideoLiveChatService _vkVideoLiveChatService = ContainerLocator.Container.Resolve<IVkVideoLiveChatService>();
    private readonly IYouTubeChatService _youTubeChatService = ContainerLocator.Container.Resolve<IYouTubeChatService>();
    private readonly IWindowService _windowService = ContainerLocator.Container.Resolve<IWindowService>();
    private readonly ITwitchAuthService _twitchAuthService = ContainerLocator.Container.Resolve<ITwitchAuthService>();
    private readonly IDonationAlertsService _donationAlertsService = ContainerLocator.Container.Resolve<IDonationAlertsService>();
    private readonly ITwitchViewerCountService _twitchViewerCountService = ContainerLocator.Container.Resolve<ITwitchViewerCountService>();
    private readonly IVkVideoLiveViewerCountService _vkVideoLiveViewerCountService = ContainerLocator.Container.Resolve<IVkVideoLiveViewerCountService>();
    private readonly IYouTubeViewerCountService _youTubeViewerCountService = ContainerLocator.Container.Resolve<IYouTubeViewerCountService>();
    private readonly IFrontendReadyService _frontendReadyService = ContainerLocator.Container.Resolve<IFrontendReadyService>();

    public override Task OnConnectedAsync()
    {
        var ctx = Context.GetHttpContext();
        var remote = ctx?.Connection.RemoteIpAddress?.ToString() ?? "?";
        var userAgent = ctx?.Request.Headers["User-Agent"].ToString() ?? "?";
        StartupDiagnostics.Log("hub", $"OnConnectedAsync: connId={Context.ConnectionId} remote={remote} ua=\"{userAgent}\"");
        _signalRService.RegisterConnection(Context.ConnectionId);
        _frontendReadyService.NotifyReady();
        return base.OnConnectedAsync();
    }

    public override Task OnDisconnectedAsync(Exception? exception)
    {
        if (exception != null)
            StartupDiagnostics.LogError("hub", $"OnDisconnectedAsync: connId={Context.ConnectionId}", exception);
        else
            StartupDiagnostics.Log("hub", $"OnDisconnectedAsync: connId={Context.ConnectionId}");
        _signalRService.UnregisterConnection(Context.ConnectionId);
        return base.OnDisconnectedAsync(exception);
    }

    /// <summary>Метод для логирования с фронта (через SignalR). Бэк просто пишет в startup-лог.</summary>
    public Task LogClient(string level, string message)
    {
        StartupDiagnostics.Log($"front:{level}", message);
        return Task.CompletedTask;
    }

    public Task OpenSettingsWindow()
    {
        return Measure(nameof(OpenSettingsWindow), () =>
        {
            _windowService.ShowWindow<SettingsWindow>();
            return Task.CompletedTask;
        });
    }

    public Task OpenUrl(string url)
    {
        return Measure(nameof(OpenUrl), () =>
        {
            if (url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
            }
            return Task.CompletedTask;
        });
    }

    /// <summary>Открывает системный браузер на странице авторизации Twitch.</summary>
    public Task StartTwitchAuth()
    {
        return Measure(nameof(StartTwitchAuth), () =>
        {
            var url = _twitchAuthService.BuildAuthorizeUrl();
            if (!string.IsNullOrEmpty(url))
                Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
            return Task.CompletedTask;
        });
    }

    public Task<TwitchAuthStatusData> GetTwitchAuthStatus()
    {
        _signalRService.RegisterSettingsSubscriber(Context.ConnectionId);
        return MeasureResult(nameof(GetTwitchAuthStatus),
            () => Task.FromResult(_twitchAuthService.GetStatus()));
    }

    public Task LogoutTwitch()
    {
        return Measure(nameof(LogoutTwitch), () => _twitchAuthService.LogoutAsync());
    }

    /// <summary>Открывает системный браузер на странице авторизации Donation Alerts.</summary>
    public Task StartDonationAlertsAuth()
    {
        return Measure(nameof(StartDonationAlertsAuth), () =>
        {
            var url = _donationAlertsService.BuildAuthorizeUrl();
            if (!string.IsNullOrEmpty(url))
                Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
            return Task.CompletedTask;
        });
    }

    public Task<DonationAlertsAuthStatusData> GetDonationAlertsAuthStatus()
    {
        _signalRService.RegisterSettingsSubscriber(Context.ConnectionId);
        return MeasureResult(nameof(GetDonationAlertsAuthStatus),
            () => Task.FromResult(_donationAlertsService.GetStatus()));
    }

    public Task LogoutDonationAlerts()
    {
        return Measure(nameof(LogoutDonationAlerts), () => _donationAlertsService.LogoutAsync());
    }

    public async Task<string> GetLanguage(string language)
    {
        var sw = Stopwatch.StartNew();
        StartupDiagnostics.Log("hub", $"GetLanguage({language}): BEGIN connId={Context.ConnectionId}");
        try
        {
            var filePath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Localization", $"{language}.json");
            var content = await File.ReadAllTextAsync(filePath);
            sw.Stop();
            StartupDiagnostics.Log("hub", $"GetLanguage({language}): END took={sw.ElapsedMilliseconds} ms size={content.Length}");
            return content;
        }
        catch (Exception ex)
        {
            sw.Stop();
            StartupDiagnostics.LogError("hub", $"GetLanguage({language}) FAILED took={sw.ElapsedMilliseconds} ms", ex);
            throw;
        }
    }

    public Task<AppSettingsInfoData> GetActiveAppSettingsInfo()
    {
        return MeasureResult(nameof(GetActiveAppSettingsInfo),
            () => Task.FromResult(_databaseService.GetActiveAppSettingsInfo()));
    }

    public Task<AppSettingsData> GetActiveAppSettingsData()
    {
        return MeasureResult(nameof(GetActiveAppSettingsData),
            () => Task.FromResult(_databaseService.GetActiveAppSettingsData()));
    }

    // Счётчик зрителей после смены канала опрашивается сразу: сам по себе он ходит раз в минуту,
    // и до следующего тика в статус-баре висело бы значение прошлого канала (а после очистки —
    // значение уже отключённой площадки).
    public Task ChangeTwitchChannel(string newChannel)
    {
        return Measure($"{nameof(ChangeTwitchChannel)}({newChannel})", async () =>
        {
            await _twitchChatService.ChangeChannelAsync(newChannel);
            await _twitchEventSubService.RestartAsync();
            await _twitchViewerCountService.PollNowAsync();
        });
    }

    public Task ChangeVkVideoLiveChannel(string newChannel)
    {
        return Measure($"{nameof(ChangeVkVideoLiveChannel)}({newChannel})", async () =>
        {
            await _vkVideoLiveChatService.ChangeChannelAsync(newChannel);
            await _vkVideoLiveViewerCountService.PollNowAsync();
        });
    }

    public Task UpdateTwitchSettings(TwitchSettingsData settings)
    {
        return Measure(nameof(UpdateTwitchSettings), async () =>
        {
            _databaseService.UpdateTwitchSettings(settings);
            await _signalRService.SendTwitchReconnect();
            await _twitchViewerCountService.PollNowAsync();
        });
    }

    public Task UpdateVkVideoLiveSettings(VkVideoLiveSettingsData settings)
    {
        return Measure(nameof(UpdateVkVideoLiveSettings), async () =>
        {
            _databaseService.UpdateVkVideoLiveSettings(settings);
            await _signalRService.SendVkVideoLiveReconnect();
        });
    }

    public Task ChangeYouTubeChannel(string newChannel)
    {
        return Measure($"{nameof(ChangeYouTubeChannel)}({newChannel})", async () =>
        {
            await _youTubeChatService.ChangeChannelAsync(newChannel);
            await _youTubeViewerCountService.PollNowAsync();
        });
    }

    public Task UpdateYouTubeSettings(YouTubeSettingsData settings)
    {
        return Measure(nameof(UpdateYouTubeSettings), async () =>
        {
            _databaseService.UpdateYouTubeSettings(settings);
            await _signalRService.SendYouTubeReconnect();
        });
    }

    public Task<ScaleSettingsData> GetScaleSettings()
    {
        return MeasureResult(nameof(GetScaleSettings),
            () => Task.FromResult(_databaseService.GetScaleSettings()));
    }

    public Task BroadcastScaleSettings(int mainWindowScale, int overlayScale)
    {
        return Measure(nameof(BroadcastScaleSettings), async () =>
        {
            _databaseService.UpdateScaleSettings(new ScaleSettingsData(mainWindowScale, overlayScale));
            await Clients.All.SendAsync("OnScaleSettingsChanged", mainWindowScale, overlayScale);
        });
    }

    public Task<ThemeSettingsData> GetThemeSettings()
    {
        return MeasureResult(nameof(GetThemeSettings),
            () => Task.FromResult(_databaseService.GetThemeSettings()));
    }

    public Task BroadcastThemeSettings(string mainWindowTheme, string overlayTheme)
    {
        return Measure(nameof(BroadcastThemeSettings), async () =>
        {
            _databaseService.UpdateThemeSettings(new ThemeSettingsData(mainWindowTheme, overlayTheme));
            await Clients.All.SendAsync("OnThemeSettingsChanged", mainWindowTheme, overlayTheme);
        });
    }

    public Task<MessageHideSettingsData> GetMessageHideSettings()
    {
        return MeasureResult(nameof(GetMessageHideSettings),
            () => Task.FromResult(_databaseService.GetMessageHideSettings()));
    }

    public Task BroadcastMessageHideSettings(int mainWindowMessageHideDelay, int overlayMessageHideDelay)
    {
        return Measure(nameof(BroadcastMessageHideSettings), async () =>
        {
            _databaseService.UpdateMessageHideSettings(new MessageHideSettingsData(mainWindowMessageHideDelay, overlayMessageHideDelay));
            await Clients.All.SendAsync("OnMessageHideSettingsChanged", mainWindowMessageHideDelay, overlayMessageHideDelay);
        });
    }

    public Task<ClipSettingsData> GetClipSettings()
    {
        return MeasureResult(nameof(GetClipSettings),
            () => Task.FromResult(_databaseService.GetClipSettings()));
    }

    public Task BroadcastClipSettings(bool overlayHideClippedMessages)
    {
        return Measure(nameof(BroadcastClipSettings), async () =>
        {
            _databaseService.UpdateClipSettings(new ClipSettingsData(overlayHideClippedMessages));
            await Clients.All.SendAsync("OnClipSettingsChanged", overlayHideClippedMessages);
        });
    }

    public Task<SystemMessageSettingsData> GetSystemMessageSettings()
    {
        return MeasureResult(nameof(GetSystemMessageSettings),
            () => Task.FromResult(_databaseService.GetSystemMessageSettings()));
    }

    public Task BroadcastSystemMessageSettings(bool overlayHideSystemMessages)
    {
        return Measure(nameof(BroadcastSystemMessageSettings), async () =>
        {
            _databaseService.UpdateSystemMessageSettings(new SystemMessageSettingsData(overlayHideSystemMessages));
            await Clients.All.SendAsync("OnSystemMessageSettingsChanged", overlayHideSystemMessages);
        });
    }

    public Task<MentionSettingsData> GetMentionSettings()
    {
        return MeasureResult(nameof(GetMentionSettings),
            () => Task.FromResult(_databaseService.GetMentionSettings()));
    }

    public Task BroadcastMentionSettings(List<string> nicknames)
    {
        return Measure(nameof(BroadcastMentionSettings), async () =>
        {
            _databaseService.UpdateMentionSettings(new MentionSettingsData(nicknames));
            await Clients.All.SendAsync("OnMentionSettingsChanged", nicknames);
        });
    }

    public Task SendChatMessage(UkiChatMessage chatMessage)
    {
        return Measure(nameof(SendChatMessage),
            () => _signalRService.SendChatMessageAsync(chatMessage));
    }

    private async Task Measure(string method, Func<Task> action)
    {
        var sw = Stopwatch.StartNew();
        StartupDiagnostics.Log("hub", $"{method}: BEGIN connId={Context.ConnectionId}");
        try
        {
            await action();
            sw.Stop();
            StartupDiagnostics.Log("hub", $"{method}: END took={sw.ElapsedMilliseconds} ms");
        }
        catch (Exception ex)
        {
            sw.Stop();
            StartupDiagnostics.LogError("hub", $"{method} FAILED took={sw.ElapsedMilliseconds} ms", ex);
            throw;
        }
    }

    private async Task<T> MeasureResult<T>(string method, Func<Task<T>> action)
    {
        var sw = Stopwatch.StartNew();
        StartupDiagnostics.Log("hub", $"{method}: BEGIN connId={Context.ConnectionId}");
        try
        {
            var result = await action();
            sw.Stop();
            StartupDiagnostics.Log("hub", $"{method}: END took={sw.ElapsedMilliseconds} ms");
            return result;
        }
        catch (Exception ex)
        {
            sw.Stop();
            StartupDiagnostics.LogError("hub", $"{method} FAILED took={sw.ElapsedMilliseconds} ms", ex);
            throw;
        }
    }
}
