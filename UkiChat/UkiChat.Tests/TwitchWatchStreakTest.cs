using System.Collections.Generic;
using TwitchLib.EventSub.Core.Models.Chat;
using TwitchLib.EventSub.Core.SubscriptionTypes.Channel;
using UkiChat.Model.Chat;
using UkiChat.Services;
using Xunit;
using EventSubChatMessage = TwitchLib.EventSub.Core.Models.Chat.ChatMessage;

namespace UkiChat.Tests;

/// <summary>
///     Сборка сообщения серии просмотров из EventSub channel.chat.notification (notice_type = watch_streak),
///     включая пользовательский текст с эмоутами и ссылками, а также проверку нужных OAuth-скоупов.
/// </summary>
public class TwitchWatchStreakTest
{
    private static ChannelChatNotification CreateNotification(
        int streakCount = 7,
        int pointsAwarded = 350,
        string userName = "TestUser",
        string userLogin = "testuser",
        string color = "#FF0000",
        string messageId = "msg-123",
        EventSubChatMessage? message = null) =>
        new()
        {
            ChatterUserName = userName,
            ChatterUserLogin = userLogin,
            Color = color,
            MessageId = messageId,
            NoticeType = "watch_streak",
            WatchStreak = new WatchStreak
            {
                StreakCount = streakCount,
                ChannelPointsAwarded = pointsAwarded
            },
            Message = message!
        };

    [Fact]
    public void FromTwitchWatchStreak_WithUserMessageAndEmotes_ParsesAllParts()
    {
        var notification = CreateNotification(
            message: new EventSubChatMessage
            {
                Text = "Привет Kappa catJAM https://twitch.tv/ukionik",
                Fragments =
                [
                    new ChatMessageFragment { Type = "text", Text = "Привет " },
                    new ChatMessageFragment
                    {
                        Type = "emote",
                        Text = "Kappa",
                        Emote = new ChatEmote { Id = "25" }
                    },
                    new ChatMessageFragment { Type = "text", Text = " catJAM https://twitch.tv/ukionik" }
                ]
            });

        var thirdPartyEmotes = new Dictionary<string, string>
        {
            ["catJAM"] = "https://cdn.7tv.app/emote/catjam/4x.webp"
        };
        List<string> badges = ["https://cdn/sub.png"];

        var msg = UkiChatMessage.FromTwitchWatchStreak(notification, badges, thirdPartyEmotes);

        Assert.Equal(ChatPlatform.Twitch, msg.Platform);
        Assert.Equal(UkiChatMessageType.WatchStreak, msg.MessageType);
        Assert.Equal("TestUser", msg.DisplayName);
        Assert.Equal("#FF0000", msg.DisplayNameColor);
        Assert.Equal("msg-123", msg.Id);
        Assert.Equal(badges, msg.Badges);
        Assert.Equal(7, msg.WatchStreakCount);
        Assert.Equal(350, msg.WatchStreakReward);

        Assert.Equal(6, msg.MessageParts.Count);
        Assert.Equal(new UkiChatMessagePart(UkiChatMessagePartType.Text, "Привет "), msg.MessageParts[0]);
        Assert.Equal(
            new UkiChatMessagePart(UkiChatMessagePartType.Emote, "https://static-cdn.jtvnw.net/emoticons/v2/25/default/dark/3.0"),
            msg.MessageParts[1]);
        Assert.Equal(new UkiChatMessagePart(UkiChatMessagePartType.Text, " "), msg.MessageParts[2]);
        Assert.Equal(new UkiChatMessagePart(UkiChatMessagePartType.Emote, "https://cdn.7tv.app/emote/catjam/4x.webp"), msg.MessageParts[3]);
        Assert.Equal(new UkiChatMessagePart(UkiChatMessagePartType.Text, " "), msg.MessageParts[4]);
        Assert.Equal(new UkiChatMessagePart(UkiChatMessagePartType.Link, "https://twitch.tv/ukionik"), msg.MessageParts[5]);
    }

    [Fact]
    public void FromTwitchWatchStreak_WithoutUserMessage_HasEmptyMessageParts()
    {
        var notification = CreateNotification(message: new EventSubChatMessage
        {
            Text = "",
            Fragments = []
        });

        var msg = UkiChatMessage.FromTwitchWatchStreak(notification, []);

        Assert.Equal(UkiChatMessageType.WatchStreak, msg.MessageType);
        Assert.Equal(7, msg.WatchStreakCount);
        Assert.Empty(msg.MessageParts);
    }

    [Fact]
    public void FromTwitchWatchStreak_WhitespaceOnlyUserMessage_HasEmptyMessageParts()
    {
        var notification = CreateNotification(message: new EventSubChatMessage
        {
            Text = "   ",
            Fragments = [new ChatMessageFragment { Type = "text", Text = "   " }]
        });

        var msg = UkiChatMessage.FromTwitchWatchStreak(notification, []);

        Assert.Empty(msg.MessageParts);
    }

    [Fact]
    public void FromTwitchWatchStreak_NullMessage_HasEmptyMessageParts()
    {
        var notification = CreateNotification(message: null);

        var msg = UkiChatMessage.FromTwitchWatchStreak(notification, []);

        Assert.Empty(msg.MessageParts);
    }

    [Fact]
    public void FromTwitchWatchStreak_TextWithoutFragments_FallsBackToText()
    {
        var notification = CreateNotification(message: new EventSubChatMessage
        {
            Text = "Спасибо за стрим!",
            Fragments = []
        });

        var msg = UkiChatMessage.FromTwitchWatchStreak(notification, []);

        var part = Assert.Single(msg.MessageParts);
        Assert.Equal(new UkiChatMessagePart(UkiChatMessagePartType.Text, "Спасибо за стрим!"), part);
    }

    [Fact]
    public void FromTwitchWatchStreak_ZeroReward_SetsRewardNull()
    {
        var notification = CreateNotification(pointsAwarded: 0);

        var msg = UkiChatMessage.FromTwitchWatchStreak(notification, []);

        Assert.Equal(7, msg.WatchStreakCount);
        Assert.Null(msg.WatchStreakReward);
    }

    [Fact]
    public void FromTwitchWatchStreak_EmptyDisplayNameAndMessageId_UsesFallbacks()
    {
        var notification = CreateNotification(userName: "", userLogin: "fallback_login", color: "", messageId: "");

        var msg = UkiChatMessage.FromTwitchWatchStreak(notification, []);

        Assert.Equal("fallback_login", msg.DisplayName);
        Assert.False(string.IsNullOrEmpty(msg.DisplayNameColor));
        Assert.False(string.IsNullOrEmpty(msg.Id));
    }

    [Fact]
    public void HasRequiredScopes_RequiresUserReadChat()
    {
        Assert.False(TwitchAuthService.HasRequiredScopes(["channel:read:redemptions", "chat:read"]));
        Assert.True(TwitchAuthService.HasRequiredScopes(["channel:read:redemptions", "chat:read", "user:read:chat"]));
    }
}
