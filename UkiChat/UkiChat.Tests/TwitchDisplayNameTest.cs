using System.Collections.Generic;
using TwitchLib.Client.Enums.Internal;
using TwitchLib.Client.Models;
using TwitchLib.Client.Models.Internal;
using TwitchLib.EventSub.Core.Models.Chat;
using TwitchLib.EventSub.Core.SubscriptionTypes.Channel;
using UkiChat.Model.Chat;
using Xunit;
using EventSubChatMessage = TwitchLib.EventSub.Core.Models.Chat.ChatMessage;
using TwitchChatMessage = TwitchLib.Client.Models.ChatMessage;

namespace UkiChat.Tests;

/// <summary>
///     Локализованные ники Twitch (японские, корейские, китайские и любые другие, отличающиеся от
///     латинского логина не только регистром) должны показываться с логином в скобках, как на самом
///     Twitch: «関優太 (stylishnoob4)». Обычные латинские ники (даже с другим регистром) остаются без скобок.
/// </summary>
public class TwitchDisplayNameTest
{
    private static TwitchChatMessage BuildTwitchChatMessage(
        string login,
        string displayName,
        string text = "hello",
        Dictionary<string, string>? extraTags = null)
    {
        var tags = new Dictionary<string, string>
        {
            ["badge-info"] = "",
            ["badges"] = "",
            ["color"] = "#1E90FF",
            ["display-name"] = displayName,
            ["emotes"] = "",
            ["id"] = "msg-1",
            ["user-id"] = "12345"
        };

        if (extraTags != null)
        {
            foreach (var (key, value) in extraTags)
                tags[key] = value;
        }

        var irc = new IrcMessage(
            IrcCommand.PrivMsg,
            ["#testchannel", text],
            $"{login}!{login}@{login}.tmi.twitch.tv",
            tags);

        return new TwitchChatMessage("bot", irc, new MessageEmoteCollection());
    }

    // ---------- FormatTwitchDisplayName ----------

    [Theory]
    [InlineData("関優太", "stylishnoob4", "関優太 (stylishnoob4)")]
    [InlineData("だるまいずごっど", "darumaisgod", "だるまいずごっど (darumaisgod)")]
    [InlineData("페이커", "faker", "페이커 (faker)")]
    [InlineData("中文名", "chinese_user", "中文名 (chinese_user)")]
    public void FormatTwitchDisplayName_LocalizedName_AppendsLoginInParentheses(
        string displayName, string login, string expected)
    {
        Assert.Equal(expected, UkiChatMessage.FormatTwitchDisplayName(displayName, login));
    }

    [Theory]
    [InlineData("UkiOnik", "ukionik", "UkiOnik")]
    [InlineData("ukionik", "ukionik", "ukionik")]
    [InlineData("UKIONIK", "ukionik", "UKIONIK")]
    public void FormatTwitchDisplayName_SameNameIgnoringCase_NoParentheses(
        string displayName, string login, string expected)
    {
        Assert.Equal(expected, UkiChatMessage.FormatTwitchDisplayName(displayName, login));
    }

    [Theory]
    [InlineData("", "stylishnoob4", "stylishnoob4")]
    [InlineData(null, "stylishnoob4", "stylishnoob4")]
    [InlineData("   ", "stylishnoob4", "stylishnoob4")]
    [InlineData("関優太", "", "関優太")]
    [InlineData("関優太", null, "関優太")]
    [InlineData("", "", "")]
    public void FormatTwitchDisplayName_MissingOnePart_ReturnsAvailableName(
        string? displayName, string? login, string expected)
    {
        Assert.Equal(expected, UkiChatMessage.FormatTwitchDisplayName(displayName, login));
    }

    [Fact]
    public void FormatTwitchDisplayName_LegacyTrailingIrcSpace_DoesNotTriggerParentheses()
    {
        // У старых аккаунтов Twitch тег display-name иногда заканчивается экранированным пробелом \s.
        Assert.Equal("SomeUser", UkiChatMessage.FormatTwitchDisplayName(@"SomeUser\s", "someuser"));
        Assert.Equal("関優太 (stylishnoob4)", UkiChatMessage.FormatTwitchDisplayName(@"関優太\s", "stylishnoob4"));
    }

    [Fact]
    public void FormatTwitchDisplayName_MixedCaseLogin_NormalizedToLowercaseInParentheses()
    {
        Assert.Equal("関優太 (stylishnoob4)", UkiChatMessage.FormatTwitchDisplayName("関優太", "StylishNoob4"));
    }

    // ---------- FromTwitchMessage ----------

    [Fact]
    public void FromTwitchMessage_LocalizedAuthor_FormatsDisplayNameAndKeepsUsername()
    {
        var twitchMessage = BuildTwitchChatMessage("stylishnoob4", "関優太", "こんにちは");

        var msg = UkiChatMessage.FromTwitchMessage(twitchMessage, []);

        Assert.Equal("関優太 (stylishnoob4)", msg.DisplayName);
        Assert.Equal("stylishnoob4", msg.Username);
    }

    [Fact]
    public void FromTwitchMessage_LatinAuthor_KeepsDisplayNameWithoutParentheses()
    {
        var twitchMessage = BuildTwitchChatMessage("ukionik", "UkiOnik", "привет");

        var msg = UkiChatMessage.FromTwitchMessage(twitchMessage, []);

        Assert.Equal("UkiOnik", msg.DisplayName);
        Assert.Equal("ukionik", msg.Username);
    }

    [Fact]
    public void FromTwitchMessage_ReplyToLocalizedAuthor_FormatsParentDisplayName()
    {
        var twitchMessage = BuildTwitchChatMessage("ukionik", "UkiOnik", "@darumaisgod привет",
            new Dictionary<string, string>
            {
                ["reply-parent-msg-id"] = "parent-1",
                ["reply-parent-user-id"] = "999",
                ["reply-parent-user-login"] = "darumaisgod",
                ["reply-parent-display-name"] = "だるまいずごっど",
                ["reply-parent-msg-body"] = @"こんにちは\sみんな"
            });

        var msg = UkiChatMessage.FromTwitchMessage(twitchMessage, []);

        Assert.Equal(UkiChatMessageType.Reply, msg.MessageType);
        Assert.NotNull(msg.ReplyTo);
        Assert.Equal("だるまいずごっど (darumaisgod)", msg.ReplyTo!.DisplayName);
    }

    [Fact]
    public void FromTwitchMessage_ReplyToLatinAuthor_NoParentheses()
    {
        var twitchMessage = BuildTwitchChatMessage("stylishnoob4", "関優太", "@UkiOnik hi",
            new Dictionary<string, string>
            {
                ["reply-parent-msg-id"] = "parent-2",
                ["reply-parent-user-id"] = "111",
                ["reply-parent-user-login"] = "ukionik",
                ["reply-parent-display-name"] = "UkiOnik",
                ["reply-parent-msg-body"] = "hi"
            });

        var msg = UkiChatMessage.FromTwitchMessage(twitchMessage, []);

        Assert.Equal("関優太 (stylishnoob4)", msg.DisplayName);
        Assert.NotNull(msg.ReplyTo);
        Assert.Equal("UkiOnik", msg.ReplyTo!.DisplayName);
    }

    // ---------- События Twitch ----------

    [Fact]
    public void FromTwitchEvent_LocalizedUser_FormatsDisplayNameAndKeepsUsername()
    {
        var msg = UkiChatMessage.FromTwitchEvent("関優太", "#FF0000", "оформил подписку Tier 1!",
            UkiChatMessageType.Subscription, "stylishnoob4");

        Assert.Equal("関優太 (stylishnoob4)", msg.DisplayName);
        Assert.Equal("stylishnoob4", msg.Username);
    }

    [Fact]
    public void FromTwitchEvent_AnonymousWithoutLogin_LeavesDisplayNameAsIs()
    {
        var msg = UkiChatMessage.FromTwitchEvent("Аноним", "", "подарил подписку",
            UkiChatMessageType.Subscription);

        Assert.Equal("Аноним", msg.DisplayName);
        Assert.Null(msg.Username);
    }

    [Fact]
    public void FromTwitchChannelPointsRedemption_LocalizedUser_FormatsDisplayName()
    {
        var msg = UkiChatMessage.FromTwitchChannelPointsRedemption("페이커", "Гидрация", 500, "faker");

        Assert.Equal("페이커 (faker)", msg.DisplayName);
        Assert.Equal("faker", msg.Username);
    }

    [Fact]
    public void FromTwitchWatchStreak_LocalizedUser_FormatsDisplayName()
    {
        var notification = new ChannelChatNotification
        {
            ChatterUserName = "関優太",
            ChatterUserLogin = "stylishnoob4",
            Color = "#FF0000",
            MessageId = "ws-1",
            NoticeType = "watch_streak",
            WatchStreak = new WatchStreak { StreakCount = 5, ChannelPointsAwarded = 350 },
            Message = new EventSubChatMessage { Text = "GG", Fragments = [] }
        };

        var msg = UkiChatMessage.FromTwitchWatchStreak(notification, []);

        Assert.Equal("関優太 (stylishnoob4)", msg.DisplayName);
        Assert.Equal("stylishnoob4", msg.Username);
    }
}
