using System.Collections.Generic;
using TwitchLib.EventSub.Core.Models.Bits;
using TwitchLib.EventSub.Core.Models.ChannelPoints;
using TwitchLib.EventSub.Core.Models.Charity;
using TwitchLib.EventSub.Core.Models.Chat;
using TwitchLib.EventSub.Core.Models.Polls;
using TwitchLib.EventSub.Core.Models.Predictions;
using TwitchLib.EventSub.Core.Models.SharedChat;
using TwitchLib.EventSub.Core.SubscriptionTypes.Channel;
using UkiChat.Model.Chat;
using UkiChat.Twitch;
using Xunit;
using EventSubChatMessage = TwitchLib.EventSub.Core.Models.Chat.ChatMessage;

namespace UkiChat.Tests;

/// <summary>
///     Юнит-тесты разбора событий Twitch EventSub в UkiChatMessage (без сети и WebSocket).
/// </summary>
public class TwitchEventSubMapperTest
{
    private static readonly Dictionary<string, string> Strings = new()
    {
        ["twitch.anonymousGifter"] = "Аноним",
        ["twitch.sub"] = "оформил подписку {0}!",
        ["twitch.resub"] = "продлил подписку {0} ({1} мес.)!",
        ["twitch.subGift"] = "подарил подписку {0} для {1}!",
        ["twitch.subGiftCommunity"] = "разыграл {0} подписок {1} на канале!",
        ["twitch.primePaidUpgrade"] = "перешёл с Prime на платную подписку {0}!",
        ["twitch.giftPaidUpgrade"] = "продлил подарочную подписку!",
        ["twitch.giftPaidUpgradeFrom"] = "продлил подарочную подписку от {0}!",
        ["twitch.payItForward"] = "передал эстафету и подарил подписку!",
        ["twitch.payItForwardFrom"] = "передал эстафету и подарил подписку (после подарка от {0})!",
        ["twitch.raid"] = "влетел на канал с {0} зрителями!",
        ["twitch.announcement"] = "Анонс",
        ["twitch.bitsBadgeTier"] = "получил значок за {0} бит!",
        ["twitch.charityDonation"] = "пожертвовал в фонд «{0}»!",
        ["twitch.charityDonationUnnamed"] = "сделал благотворительное пожертвование!",
        ["twitch.modiversary"] = "отмечает годовщину модератора!",
        ["twitch.giftedDropsSummary"] = "подарил подписки с Drops!",
        ["twitch.follow"] = "начал отслеживать канал!",
        ["twitch.bitsCombo"] = "Комбо за биты",
        ["twitch.powerUp"] = "Бонус за биты",
        ["twitch.powerUpMessageEffect"] = "Эффект сообщения",
        ["twitch.powerUpCelebration"] = "Празднование на экране",
        ["twitch.powerUpGigantifyEmote"] = "Увеличение эмоута",
        ["twitch.autoRewardBypassSubMode"] = "Сообщение в режиме для подписчиков",
        ["twitch.autoRewardRandomEmote"] = "Случайный эмоут подписчика",
        ["twitch.autoRewardChosenEmote"] = "Выбранный эмоут подписчика",
        ["twitch.autoRewardModifiedEmote"] = "Модификация эмоута",
        ["twitch.autoRewardDefault"] = "Награда за баллы",
        ["twitch.hypeTrainBegin"] = "Начался хайповоз (уровень {0})!",
        ["twitch.hypeTrainEnd"] = "Хайповоз завершён на уровне {0}!",
        ["twitch.pollBegin"] = "Начался опрос: «{0}»",
        ["twitch.pollEnd"] = "Опрос «{0}» завершён",
        ["twitch.pollEndWinner"] = "Опрос «{0}» завершён! Победитель: {1} ({2})",
        ["twitch.predictionBegin"] = "Открыт прогноз: «{0}»",
        ["twitch.predictionLock"] = "Приём ставок закрыт: «{0}»",
        ["twitch.predictionEnd"] = "Прогноз «{0}» завершён",
        ["twitch.predictionEndWinner"] = "Прогноз «{0}» завершён! Победил исход: {1}",
        ["twitch.predictionEndCanceled"] = "Прогноз «{0}» отменён, баллы возвращены",
        ["twitch.shoutoutCreate"] = "получил шаутаут от канала!",
        ["twitch.shoutoutReceive"] = "сделал шаутаут этому каналу ({0} зрителей)!",
        ["twitch.adBreakBeginAuto"] = "Началась реклама ({0} сек., авто)",
        ["twitch.adBreakBeginManual"] = "Началась реклама ({0} сек.)",
        ["twitch.chatCleared"] = "Чат очищен",
        ["twitch.chatSettingsUpdated"] = "Режим чата: {0}",
        ["twitch.chatSettingsNormal"] = "Режим чата: обычный",
        ["twitch.chatModeEmoteOnly"] = "только эмоуты",
        ["twitch.chatModeSubOnly"] = "только подписчики",
        ["twitch.chatModeFollowerOnly"] = "только фолловеры",
        ["twitch.chatModeFollowerOnlyDuration"] = "только фолловеры ({0} мин.)",
        ["twitch.chatModeSlow"] = "слоумод",
        ["twitch.chatModeSlowDuration"] = "слоумод ({0} сек.)",
        ["twitch.chatModeUnique"] = "уникальные сообщения",
        ["twitch.sharedChatBegin"] = "Запущен совместный чат",
        ["twitch.sharedChatBeginWith"] = "Запущен совместный чат с {0}",
        ["twitch.sharedChatEnd"] = "Совместный чат завершён"
    };

    private static string Loc(string key) => Strings.TryGetValue(key, out var val) ? val : key;

    [Fact]
    public void MapChatNotification_ResubWithMessageAndEmotes_SetsEventLabelAndParts()
    {
        var notification = new ChannelChatNotification
        {
            ChatterUserName = "Viewer",
            ChatterUserLogin = "viewer",
            Color = "#00FF00",
            MessageId = "resub-1",
            NoticeType = "resub",
            Resub = new ChatResub { SubTier = "2000", CumulativeMonths = 12, IsPrime = false },
            Message = new EventSubChatMessage
            {
                Text = "Спасибо Kappa",
                Fragments =
                [
                    new ChatMessageFragment { Type = "text", Text = "Спасибо " },
                    new ChatMessageFragment { Type = "emote", Text = "Kappa", Emote = new ChatEmote { Id = "25" } }
                ]
            }
        };

        var msg = TwitchEventSubMapper.MapChatNotification(notification, ["https://cdn/badge.png"], null, Loc);

        Assert.NotNull(msg);
        Assert.Equal(UkiChatMessageType.Subscription, msg.MessageType);
        Assert.Equal("продлил подписку Tier 2 (12 мес.)!", msg.EventLabel);
        Assert.Equal(["https://cdn/badge.png"], msg.Badges);
        Assert.Equal(2, msg.MessageParts.Count);
        Assert.Equal(UkiChatMessagePartType.Emote, msg.MessageParts[1].Type);
    }

    [Fact]
    public void MapChatNotification_SubGiftPartOfCommunityGift_ReturnsNull()
    {
        var notification = new ChannelChatNotification
        {
            ChatterUserName = "Gifter",
            ChatterUserLogin = "gifter",
            NoticeType = "sub_gift",
            SubGift = new ChatSubGift
            {
                SubTier = "1000",
                RecipientUserName = "Lucky",
                RecipientUserLogin = "lucky",
                CommunityGiftId = "comm-123"
            }
        };

        Assert.Null(TwitchEventSubMapper.MapChatNotification(notification, [], null, Loc));
    }

    [Fact]
    public void MapChatNotification_AnnouncementAndSharedChatPrefix()
    {
        var notification = new ChannelChatNotification
        {
            BroadcasterUserId = "1",
            SourceBroadcasterUserId = "2",
            SourceBroadcasterUserName = "FriendChannel",
            SourceBroadcasterUserLogin = "friendchannel",
            ChatterUserName = "ModUser",
            ChatterUserLogin = "moduser",
            NoticeType = "shared_chat_announcement",
            SharedChatAnnouncement = new ChatAnnouncement { Color = "PURPLE" },
            Message = new EventSubChatMessage { Text = "Не забудьте попить воды!" }
        };

        var msg = TwitchEventSubMapper.MapChatNotification(notification, [], null, Loc);

        Assert.NotNull(msg);
        Assert.Equal(UkiChatMessageType.ChannelEvent, msg.MessageType);
        Assert.Equal("[FriendChannel] Анонс", msg.EventLabel);
        Assert.Equal("Не забудьте попить воды!", Assert.Single(msg.MessageParts).Content);
    }

    [Fact]
    public void MapChatNotification_CharityDonation_FormatsAmount()
    {
        var notification = new ChannelChatNotification
        {
            ChatterUserName = "KindSoul",
            ChatterUserLogin = "kindsoul",
            NoticeType = "charity_donation",
            CharityDonation = new ChatCharityDonation
            {
                Name = "Save The Cats",
                Amount = new CharityAmount { Value = 1550, DecimalPlaces = 2, Currency = "USD" }
            }
        };

        var msg = TwitchEventSubMapper.MapChatNotification(notification, [], null, Loc);

        Assert.NotNull(msg);
        Assert.Equal(UkiChatMessageType.Donation, msg.MessageType);
        Assert.Equal("15.50 $", msg.DonationAmount);
        Assert.Equal("пожертвовал в фонд «Save The Cats»!", Assert.Single(msg.MessageParts).Content);
    }

    [Fact]
    public void MapChatNotification_ModiversaryWithUserText_UsesSystemMessageAndParts()
    {
        var notification = new ChannelChatNotification
        {
            ChatterUserName = "SuperMod",
            ChatterUserLogin = "supermod",
            NoticeType = "modiversary",
            SystemMessage = "SuperMod is celebrating 6 months as a moderator!",
            Message = new EventSubChatMessage { Text = "Лучший чат!" }
        };

        var msg = TwitchEventSubMapper.MapChatNotification(notification, ["https://cdn/mod.png"], null, Loc);

        Assert.NotNull(msg);
        Assert.Equal(UkiChatMessageType.ChannelEvent, msg.MessageType);
        Assert.Equal("SuperMod is celebrating 6 months as a moderator!", msg.EventLabel);
        Assert.Equal("Лучший чат!", Assert.Single(msg.MessageParts).Content);
    }

    [Fact]
    public void MapChatNotification_GiftedDropsSummary_MapsToSubscription()
    {
        var notification = new ChannelChatNotification
        {
            ChatterUserName = "Gifter",
            ChatterUserLogin = "gifter",
            NoticeType = "gifted_drops_summary",
            SystemMessage = "Gifter gifted 5 Drops subs!"
        };

        var msg = TwitchEventSubMapper.MapChatNotification(notification, [], null, Loc);

        Assert.NotNull(msg);
        Assert.Equal(UkiChatMessageType.Subscription, msg.MessageType);
        Assert.Equal("Gifter gifted 5 Drops subs!", Assert.Single(msg.MessageParts).Content);
    }

    [Fact]
    public void MapFollow_MapsToChannelEvent()
    {
        var follow = new ChannelFollow { UserName = "NewFan", UserLogin = "newfan" };

        var msg = TwitchEventSubMapper.MapFollow(follow, Loc);

        Assert.Equal(UkiChatMessageType.ChannelEvent, msg.MessageType);
        Assert.Equal("NewFan", msg.DisplayName);
        Assert.Equal("начал отслеживать канал!", Assert.Single(msg.MessageParts).Content);
    }

    [Fact]
    public void MapBitsUse_SkipsRegularCheerAndMapsPowerUp()
    {
        var cheer = new ChannelBitsUse { Type = "cheer", Bits = 100, UserName = "A", UserLogin = "a" };
        Assert.Null(TwitchEventSubMapper.MapBitsUse(cheer, null, Loc));

        var powerUp = new ChannelBitsUse
        {
            Type = "power_up",
            Bits = 50,
            UserName = "B",
            UserLogin = "b",
            PowerUp = new PowerUp
            {
                Type = "gigantify_an_emote",
                Emote = new PowerUpEmote { Id = "42", Name = "Kappa" }
            }
        };

        var msg = TwitchEventSubMapper.MapBitsUse(powerUp, null, Loc);
        Assert.NotNull(msg);
        Assert.Equal(UkiChatMessageType.Cheer, msg.MessageType);
        Assert.Equal(50, msg.Bits);
        Assert.Equal("Увеличение эмоута", msg.EventLabel);
        Assert.Equal(UkiChatMessagePartType.Emote, Assert.Single(msg.MessageParts).Type);
    }

    [Fact]
    public void MapBitsUse_MapsCustomPowerUpTitle()
    {
        var custom = new ChannelBitsUse
        {
            Type = "custom_power_up",
            Bits = 250,
            UserName = "Fan",
            UserLogin = "fan",
            CustomPowerUp = new CustomPowerUp { Title = "Хоррор-скример" }
        };

        var msg = TwitchEventSubMapper.MapBitsUse(custom, null, Loc);

        Assert.NotNull(msg);
        Assert.Equal(UkiChatMessageType.Cheer, msg.MessageType);
        Assert.Equal(250, msg.Bits);
        Assert.Equal("Хоррор-скример", Assert.Single(msg.MessageParts).Content);
    }

    [Fact]
    public void MapAutomaticRewardRedemption_SkipsHighlightedAndZeroCostBitPowerUp()
    {
        var highlighted = new ChannelPointsAutomaticRewardRedemptionV2
        {
            UserName = "U",
            UserLogin = "u",
            Reward = new AutomaticRedemptionRewardV2 { Type = "send_highlighted_message", ChannelPoints = 300 }
        };
        Assert.Null(TwitchEventSubMapper.MapAutomaticRewardRedemption(highlighted, null, Loc));

        var bitPowerUp = new ChannelPointsAutomaticRewardRedemptionV2
        {
            UserName = "U",
            UserLogin = "u",
            Reward = new AutomaticRedemptionRewardV2 { Type = "celebration", ChannelPoints = 0 }
        };
        Assert.Null(TwitchEventSubMapper.MapAutomaticRewardRedemption(bitPowerUp, null, Loc));

        var randomEmote = new ChannelPointsAutomaticRewardRedemptionV2
        {
            Id = "auto-1",
            UserName = "U",
            UserLogin = "u",
            Reward = new AutomaticRedemptionRewardV2 { Type = "random_sub_emote_unlock", ChannelPoints = 200 }
        };
        var msg = TwitchEventSubMapper.MapAutomaticRewardRedemption(randomEmote, null, Loc);
        Assert.NotNull(msg);
        Assert.Equal(UkiChatMessageType.ChannelPointsRedemption, msg.MessageType);
        Assert.Equal("Случайный эмоут подписчика", msg.RewardTitle);
        Assert.Equal(200, msg.RewardCost);
    }

    [Fact]
    public void MapPollAndPredictionAndHypeTrain_MapKeyMilestones()
    {
        var pollEnd = new ChannelPollEnd
        {
            Title = "Во что играем?",
            Status = "completed",
            Choices =
            [
                new PollChoice { Title = "Dota 2", Votes = 10 },
                new PollChoice { Title = "Hollow Knight", Votes = 25 }
            ]
        };
        var pollMsg = TwitchEventSubMapper.MapPollEnd(pollEnd, Loc);
        Assert.Equal(UkiChatMessageType.ChannelEvent, pollMsg.MessageType);
        Assert.Equal("Опрос «Во что играем?» завершён! Победитель: Hollow Knight (25)", Assert.Single(pollMsg.MessageParts).Content);

        var predEnd = new ChannelPredictionEnd
        {
            Title = "Победим босса?",
            Status = "resolved",
            WinningOutcomeId = "o2",
            Outcomes =
            [
                new PredictionOutcomes { Id = "o1", Title = "Да" },
                new PredictionOutcomes { Id = "o2", Title = "Нет" }
            ]
        };
        var predMsg = TwitchEventSubMapper.MapPredictionEnd(predEnd, Loc);
        Assert.Equal(UkiChatMessageType.ChannelEvent, predMsg.MessageType);
        Assert.Equal("Прогноз «Победим босса?» завершён! Победил исход: Нет", Assert.Single(predMsg.MessageParts).Content);

        var trainMsg = TwitchEventSubMapper.MapHypeTrainBegin(new HypeTrainBeginV2 { Level = 2 }, Loc);
        Assert.Equal("Начался хайповоз (уровень 2)!", Assert.Single(trainMsg.MessageParts).Content);
    }

    [Fact]
    public void MapServiceNotifications_UseNotificationMessageType()
    {
        var adMsg = TwitchEventSubMapper.MapAdBreakBegin(new ChannelAdBreakBegin { DurationSeconds = 90, IsAutomatic = true }, Loc);
        Assert.Equal(UkiChatMessageType.Notification, adMsg.MessageType);
        Assert.Equal("Началась реклама (90 сек., авто)", Assert.Single(adMsg.MessageParts).Content);

        var settingsMsg = TwitchEventSubMapper.MapChatSettingsUpdate(
            new ChannelChatSettingsUpdate { EmoteMode = true, SlowMode = true, SlowModeWaitTimeSeconds = 15 }, Loc);
        Assert.Equal(UkiChatMessageType.Notification, settingsMsg.MessageType);
        Assert.Equal("Режим чата: только эмоуты, слоумод (15 сек.)", Assert.Single(settingsMsg.MessageParts).Content);

        var sharedSession = new ChannelSharedChatSessionBegin
        {
            BroadcasterUserId = "1",
            Participants =
            [
                CreateSharedChatParticipant("1", "Me", "me"),
                CreateSharedChatParticipant("2", "Friend", "friend")
            ]
        };

        var sharedBegin = TwitchEventSubMapper.MapSharedChatBegin(sharedSession, Loc);
        Assert.Equal(UkiChatMessageType.Notification, sharedBegin.MessageType);
        Assert.Equal("Запущен совместный чат с Friend", Assert.Single(sharedBegin.MessageParts).Content);
    }

    private static SharedChatParticipant CreateSharedChatParticipant(string id, string name, string login)
    {
        var participant = new SharedChatParticipant();
        typeof(SharedChatParticipant).GetProperty(nameof(SharedChatParticipant.BroadcasterUserId))!.SetValue(participant, id);
        typeof(SharedChatParticipant).GetProperty(nameof(SharedChatParticipant.BroadcasterUserName))!.SetValue(participant, name);
        typeof(SharedChatParticipant).GetProperty(nameof(SharedChatParticipant.BroadcasterUserLogin))!.SetValue(participant, login);
        return participant;
    }
}
