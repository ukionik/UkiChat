using System;
using System.Collections.Generic;
using System.Linq;
using TwitchLib.EventSub.Core.Models.Bits;
using TwitchLib.EventSub.Core.Models.ChannelPoints;
using TwitchLib.EventSub.Core.SubscriptionTypes.Channel;
using UkiChat.Model.Chat;
using UkiChat.Utils;

namespace UkiChat.Twitch;

/// <summary>
///     Преобразует события Twitch EventSub в сообщения чата UkiChat.
///     Чистые функции без состояния и сети — легко покрываются юнит-тестами.
/// </summary>
internal static class TwitchEventSubMapper
{
    public static UkiChatMessage? MapChatNotification(
        ChannelChatNotification notification,
        List<string> badgeUrls,
        Dictionary<string, string>? thirdPartyEmotes,
        Func<string, string> loc)
    {
        var noticeType = (notification.NoticeType ?? "").ToLowerInvariant();
        if (string.IsNullOrEmpty(noticeType))
            return null;

        if (noticeType == "watch_streak")
        {
            return notification.WatchStreak != null
                ? UkiChatMessage.FromTwitchWatchStreak(notification, badgeUrls, thirdPartyEmotes)
                : null;
        }

        var displayName = notification.ChatterIsAnonymous
            ? loc("twitch.anonymousGifter")
            : UkiChatMessage.FormatTwitchDisplayName(notification.ChatterUserName, notification.ChatterUserLogin);
        var username = notification.ChatterIsAnonymous ? null : NormalizeLogin(notification.ChatterUserLogin);
        var color = ColorUtil.GetDisplayNameColor(displayName, notification.Color ?? "");
        var id = !string.IsNullOrEmpty(notification.MessageId) ? notification.MessageId : Guid.NewGuid().ToString();
        var userMessageParts = UkiChatMessage.ParseEventSubMessageParts(notification.Message, thirdPartyEmotes);

        switch (noticeType)
        {
            case "sub":
            case "shared_chat_sub":
            {
                var sub = notification.Sub ?? notification.SharedChatSub;
                if (sub == null) return null;
                var text = WithSharedChatPrefix(
                    string.Format(loc("twitch.sub"), TierLabel(sub.SubTier, sub.IsPrime)),
                    notification, noticeType);
                return BuildEventMessage(displayName, color, badgeUrls, id, username,
                    UkiChatMessageType.Subscription, text, userMessageParts);
            }

            case "resub":
            case "shared_chat_resub":
            {
                var resub = notification.Resub ?? notification.SharedChatResub;
                if (resub == null) return null;
                var text = WithSharedChatPrefix(
                    string.Format(loc("twitch.resub"), TierLabel(resub.SubTier, resub.IsPrime), resub.CumulativeMonths),
                    notification, noticeType);
                return BuildEventMessage(displayName, color, badgeUrls, id, username,
                    UkiChatMessageType.Subscription, text, userMessageParts);
            }

            case "sub_gift":
            case "shared_chat_sub_gift":
            {
                var gift = notification.SubGift ?? notification.SharedChatSubGift;
                if (gift == null) return null;
                // Массовый подарок шлёт сводку community_sub_gift + по одному sub_gift на каждого
                // получателя с заполненным CommunityGiftId. Пропускаем дубли.
                if (!string.IsNullOrEmpty(gift.CommunityGiftId))
                    return null;

                var recipient = UkiChatMessage.FormatTwitchDisplayName(gift.RecipientUserName, gift.RecipientUserLogin);
                var text = WithSharedChatPrefix(
                    string.Format(loc("twitch.subGift"), TierLabel(gift.SubTier, false), recipient),
                    notification, noticeType);
                return BuildEventMessage(displayName, color, badgeUrls, id, username,
                    UkiChatMessageType.Subscription, text, userMessageParts);
            }

            case "community_sub_gift":
            case "shared_chat_community_sub_gift":
            {
                var gift = notification.CommunitySubGift ?? notification.SharedChatCommunitySubGift;
                if (gift == null) return null;
                var text = WithSharedChatPrefix(
                    string.Format(loc("twitch.subGiftCommunity"), gift.Total, TierLabel(gift.SubTier, false)),
                    notification, noticeType);
                return BuildEventMessage(displayName, color, badgeUrls, id, username,
                    UkiChatMessageType.Subscription, text, userMessageParts);
            }

            case "prime_paid_upgrade":
            case "shared_chat_prime_paid_upgrade":
            {
                var upgrade = notification.PrimePaidUpgrade ?? notification.SharedChatPrimePaidUpgrade;
                if (upgrade == null) return null;
                var text = WithSharedChatPrefix(
                    string.Format(loc("twitch.primePaidUpgrade"), TierLabel(upgrade.SubTier, false)),
                    notification, noticeType);
                return BuildEventMessage(displayName, color, badgeUrls, id, username,
                    UkiChatMessageType.Subscription, text, userMessageParts);
            }

            case "gift_paid_upgrade":
            case "shared_chat_gift_paid_upgrade":
            {
                var upgrade = notification.GiftPaidUpgrade ?? notification.SharedChatGiftPaidUpgrade;
                if (upgrade == null) return null;
                var raw = !upgrade.GifterIsAnonymous && !string.IsNullOrWhiteSpace(upgrade.GifterUserName)
                    ? string.Format(loc("twitch.giftPaidUpgradeFrom"),
                        UkiChatMessage.FormatTwitchDisplayName(upgrade.GifterUserName, upgrade.GifterUserLogin))
                    : loc("twitch.giftPaidUpgrade");
                var text = WithSharedChatPrefix(raw, notification, noticeType);
                return BuildEventMessage(displayName, color, badgeUrls, id, username,
                    UkiChatMessageType.Subscription, text, userMessageParts);
            }

            case "pay_it_forward":
            case "shared_chat_pay_it_forward":
            {
                var pif = notification.PayItForward ?? notification.SharedChatPayItForward;
                if (pif == null) return null;
                var raw = !pif.GifterIsAnonymous && !string.IsNullOrWhiteSpace(pif.GifterUserName)
                    ? string.Format(loc("twitch.payItForwardFrom"),
                        UkiChatMessage.FormatTwitchDisplayName(pif.GifterUserName, pif.GifterUserLogin))
                    : loc("twitch.payItForward");
                var text = WithSharedChatPrefix(raw, notification, noticeType);
                return BuildEventMessage(displayName, color, badgeUrls, id, username,
                    UkiChatMessageType.Subscription, text, userMessageParts);
            }

            case "raid":
            case "shared_chat_raid":
            {
                var raid = notification.Raid ?? notification.SharedChatRaid;
                if (raid == null) return null;
                var raiderName = !string.IsNullOrWhiteSpace(raid.UserName) || !string.IsNullOrWhiteSpace(raid.UserLogin)
                    ? UkiChatMessage.FormatTwitchDisplayName(raid.UserName, raid.UserLogin)
                    : displayName;
                var raiderLogin = NormalizeLogin(raid.UserLogin) ?? username;
                var raiderColor = ColorUtil.GetDisplayNameColor(raiderName, notification.Color ?? "");
                var text = WithSharedChatPrefix(
                    string.Format(loc("twitch.raid"), raid.ViewerCount),
                    notification, noticeType);
                return BuildEventMessage(raiderName, raiderColor, badgeUrls, id, raiderLogin,
                    UkiChatMessageType.Raid, text, userMessageParts);
            }

            case "announcement":
            case "shared_chat_announcement":
            {
                var label = WithSharedChatPrefix(loc("twitch.announcement"), notification, noticeType);
                var parts = userMessageParts.Count > 0
                    ? userMessageParts
                    : !string.IsNullOrWhiteSpace(notification.SystemMessage)
                        ? [new UkiChatMessagePart(UkiChatMessagePartType.Text, notification.SystemMessage)]
                        : [];
                return new UkiChatMessage(
                    ChatPlatform.Twitch,
                    badgeUrls,
                    displayName,
                    color,
                    parts,
                    MessageType: UkiChatMessageType.ChannelEvent,
                    Id: id,
                    Username: username,
                    EventLabel: label);
            }

            case "bits_badge_tier":
            {
                var tier = notification.BitsBadgeTier?.Tier ?? 0;
                if (tier <= 0) return null;
                var text = string.Format(loc("twitch.bitsBadgeTier"), tier);
                return BuildEventMessage(displayName, color, badgeUrls, id, username,
                    UkiChatMessageType.Cheer, text, userMessageParts);
            }

            case "charity_donation":
            {
                var charity = notification.CharityDonation;
                if (charity == null) return null;
                var amountText = charity.Amount != null
                    ? UkiChatMessage.FormatDonationAmount(
                        charity.Amount.Value / Math.Pow(10, charity.Amount.DecimalPlaces),
                        charity.Amount.Currency)
                    : null;
                var text = !string.IsNullOrWhiteSpace(charity.Name)
                    ? string.Format(loc("twitch.charityDonation"), charity.Name)
                    : loc("twitch.charityDonationUnnamed");
                return BuildEventMessage(displayName, color, badgeUrls, id, username,
                    UkiChatMessageType.Donation, text, userMessageParts, donationAmount: amountText);
            }

            case "modiversary":
            case "shared_chat_modiversary":
            {
                var raw = !string.IsNullOrWhiteSpace(notification.SystemMessage)
                    ? notification.SystemMessage
                    : loc("twitch.modiversary");
                var headline = WithSharedChatPrefix(raw, notification, noticeType);
                return BuildEventMessage(displayName, color, badgeUrls, id, username,
                    UkiChatMessageType.ChannelEvent, headline, userMessageParts);
            }

            case "gifted_drops_summary":
            case "shared_chat_gifted_drops_summary":
            {
                var raw = !string.IsNullOrWhiteSpace(notification.SystemMessage)
                    ? notification.SystemMessage
                    : loc("twitch.giftedDropsSummary");
                var headline = WithSharedChatPrefix(raw, notification, noticeType);
                return BuildEventMessage(displayName, color, badgeUrls, id, username,
                    UkiChatMessageType.Subscription, headline, userMessageParts);
            }

            default:
                return null;
        }
    }

    public static UkiChatMessage MapFollow(ChannelFollow follow, Func<string, string> loc)
    {
        var displayName = UkiChatMessage.FormatTwitchDisplayName(follow.UserName, follow.UserLogin);
        var color = ColorUtil.GetDisplayNameColor(displayName, "");
        return new UkiChatMessage(
            ChatPlatform.Twitch,
            [],
            displayName,
            color,
            [new UkiChatMessagePart(UkiChatMessagePartType.Text, loc("twitch.follow"))],
            MessageType: UkiChatMessageType.ChannelEvent,
            Id: Guid.NewGuid().ToString(),
            Username: NormalizeLogin(follow.UserLogin));
    }

    public static UkiChatMessage? MapBitsUse(
        ChannelBitsUse bitsUse,
        Dictionary<string, string>? thirdPartyEmotes,
        Func<string, string> loc)
    {
        // Обычные cheers приходят через IRC с бейджами, цветом ника и MessageId — не дублируем.
        if (string.Equals(bitsUse.Type, "cheer", StringComparison.OrdinalIgnoreCase))
            return null;

        var displayName = UkiChatMessage.FormatTwitchDisplayName(bitsUse.UserName, bitsUse.UserLogin);
        var color = ColorUtil.GetDisplayNameColor(displayName, "");

        var title = ResolveBitsUseTitle(bitsUse, loc);
        var parts = ParseBitsMessageParts(bitsUse.Message, thirdPartyEmotes);

        // Если это power-up с эмоутом (например, gigantify_an_emote / celebration), а текст пустой —
        // покажем сам эмоут.
        if (parts.Count == 0 && !string.IsNullOrEmpty(bitsUse.PowerUp?.Emote?.Id))
        {
            parts.Add(new UkiChatMessagePart(
                UkiChatMessagePartType.Emote,
                $"https://static-cdn.jtvnw.net/emoticons/v2/{bitsUse.PowerUp.Emote.Id}/default/dark/3.0"));
        }

        return BuildEventMessage(
            displayName,
            color,
            [],
            Guid.NewGuid().ToString(),
            NormalizeLogin(bitsUse.UserLogin),
            UkiChatMessageType.Cheer,
            title,
            parts,
            bits: bitsUse.Bits > 0 ? bitsUse.Bits : null);
    }

    public static UkiChatMessage? MapAutomaticRewardRedemption(
        ChannelPointsAutomaticRewardRedemptionV2 redemption,
        Dictionary<string, string>? thirdPartyEmotes,
        Func<string, string> loc)
    {
        var rewardType = (redemption.Reward?.Type ?? "").ToLowerInvariant();
        if (string.IsNullOrEmpty(rewardType))
            return null;

        // Highlighted message уже приходит через IRC (IsHighlighted = true) — пропускаем.
        if (rewardType == "send_highlighted_message")
            return null;

        // Встроенные Bit Power-ups без стоимости в баллах обрабатываются через channel.bits.use.
        var cost = redemption.Reward?.ChannelPoints ?? 0;
        if (cost <= 0 && rewardType is "message_effect" or "celebration" or "gigantify_an_emote")
            return null;

        var displayName = UkiChatMessage.FormatTwitchDisplayName(redemption.UserName, redemption.UserLogin);
        var color = ColorUtil.GetDisplayNameColor(displayName, "");
        var title = ResolveAutomaticRewardTitle(rewardType, loc);
        var parts = ParseAutomaticRewardMessageParts(redemption.Message, thirdPartyEmotes);

        if (parts.Count == 0 && !string.IsNullOrEmpty(redemption.Reward?.Emote?.Id))
        {
            parts.Add(new UkiChatMessagePart(
                UkiChatMessagePartType.Emote,
                $"https://static-cdn.jtvnw.net/emoticons/v2/{redemption.Reward.Emote.Id}/default/dark/3.0"));
        }

        return new UkiChatMessage(
            ChatPlatform.Twitch,
            [],
            displayName,
            color,
            parts,
            MessageType: UkiChatMessageType.ChannelPointsRedemption,
            Id: !string.IsNullOrEmpty(redemption.Id) ? redemption.Id : Guid.NewGuid().ToString(),
            RewardTitle: title,
            RewardCost: cost > 0 ? cost : null,
            Username: NormalizeLogin(redemption.UserLogin));
    }

    public static UkiChatMessage MapHypeTrainBegin(HypeTrainBeginV2 hypeTrain, Func<string, string> loc) =>
        CreateChannelEvent(string.Format(loc("twitch.hypeTrainBegin"), hypeTrain.Level));

    public static UkiChatMessage MapHypeTrainEnd(HypeTrainEndV2 hypeTrain, Func<string, string> loc) =>
        CreateChannelEvent(string.Format(loc("twitch.hypeTrainEnd"), hypeTrain.Level));

    public static UkiChatMessage MapPollBegin(ChannelPollBegin poll, Func<string, string> loc) =>
        CreateChannelEvent(string.Format(loc("twitch.pollBegin"), poll.Title));

    public static UkiChatMessage MapPollEnd(ChannelPollEnd poll, Func<string, string> loc)
    {
        if (string.Equals(poll.Status, "completed", StringComparison.OrdinalIgnoreCase)
            && poll.Choices is { Length: > 0 })
        {
            var winner = poll.Choices.OrderByDescending(c => c.Votes).First();
            return CreateChannelEvent(string.Format(loc("twitch.pollEndWinner"), poll.Title, winner.Title, winner.Votes));
        }

        return CreateChannelEvent(string.Format(loc("twitch.pollEnd"), poll.Title));
    }

    public static UkiChatMessage MapPredictionBegin(ChannelPredictionBegin prediction, Func<string, string> loc) =>
        CreateChannelEvent(string.Format(loc("twitch.predictionBegin"), prediction.Title));

    public static UkiChatMessage MapPredictionLock(ChannelPredictionLock prediction, Func<string, string> loc) =>
        CreateChannelEvent(string.Format(loc("twitch.predictionLock"), prediction.Title));

    public static UkiChatMessage MapPredictionEnd(ChannelPredictionEnd prediction, Func<string, string> loc)
    {
        if (string.Equals(prediction.Status, "resolved", StringComparison.OrdinalIgnoreCase))
        {
            var winner = prediction.Outcomes?.FirstOrDefault(o => o.Id == prediction.WinningOutcomeId);
            if (winner != null)
                return CreateChannelEvent(string.Format(loc("twitch.predictionEndWinner"), prediction.Title, winner.Title));
        }

        if (string.Equals(prediction.Status, "canceled", StringComparison.OrdinalIgnoreCase))
            return CreateChannelEvent(string.Format(loc("twitch.predictionEndCanceled"), prediction.Title));

        return CreateChannelEvent(string.Format(loc("twitch.predictionEnd"), prediction.Title));
    }

    public static UkiChatMessage MapShoutoutCreate(ChannelShoutoutCreate shoutout, Func<string, string> loc)
    {
        var target = UkiChatMessage.FormatTwitchDisplayName(shoutout.ToBroadcasterUserName, shoutout.ToBroadcasterUserLogin);
        var color = ColorUtil.GetDisplayNameColor(target, "");
        return new UkiChatMessage(
            ChatPlatform.Twitch,
            [],
            target,
            color,
            [new UkiChatMessagePart(UkiChatMessagePartType.Text, loc("twitch.shoutoutCreate"))],
            MessageType: UkiChatMessageType.ChannelEvent,
            Id: Guid.NewGuid().ToString(),
            Username: NormalizeLogin(shoutout.ToBroadcasterUserLogin));
    }

    public static UkiChatMessage MapShoutoutReceive(ChannelShoutoutReceive shoutout, Func<string, string> loc)
    {
        var sender = UkiChatMessage.FormatTwitchDisplayName(shoutout.FromBroadcasterUserName, shoutout.FromBroadcasterUserLogin);
        var color = ColorUtil.GetDisplayNameColor(sender, "");
        var text = string.Format(loc("twitch.shoutoutReceive"), shoutout.ViewerCount);
        return new UkiChatMessage(
            ChatPlatform.Twitch,
            [],
            sender,
            color,
            [new UkiChatMessagePart(UkiChatMessagePartType.Text, text)],
            MessageType: UkiChatMessageType.ChannelEvent,
            Id: Guid.NewGuid().ToString(),
            Username: NormalizeLogin(shoutout.FromBroadcasterUserLogin));
    }

    public static UkiChatMessage MapAdBreakBegin(ChannelAdBreakBegin adBreak, Func<string, string> loc)
    {
        var key = adBreak.IsAutomatic ? "twitch.adBreakBeginAuto" : "twitch.adBreakBeginManual";
        return UkiChatMessage.FromTwitchMessageNotification(string.Format(loc(key), adBreak.DurationSeconds));
    }

    public static UkiChatMessage MapChatSettingsUpdate(ChannelChatSettingsUpdate settings, Func<string, string> loc)
    {
        var modes = new List<string>();
        if (settings.EmoteMode)
            modes.Add(loc("twitch.chatModeEmoteOnly"));
        if (settings.SubscriberMode)
            modes.Add(loc("twitch.chatModeSubOnly"));
        if (settings.FollowerMode)
        {
            modes.Add(settings.FollowerModeDurationMinutes is > 0
                ? string.Format(loc("twitch.chatModeFollowerOnlyDuration"), settings.FollowerModeDurationMinutes)
                : loc("twitch.chatModeFollowerOnly"));
        }
        if (settings.SlowMode)
        {
            modes.Add(settings.SlowModeWaitTimeSeconds is > 0
                ? string.Format(loc("twitch.chatModeSlowDuration"), settings.SlowModeWaitTimeSeconds)
                : loc("twitch.chatModeSlow"));
        }
        if (settings.UniqueChatMode)
            modes.Add(loc("twitch.chatModeUnique"));

        var text = modes.Count > 0
            ? string.Format(loc("twitch.chatSettingsUpdated"), string.Join(", ", modes))
            : loc("twitch.chatSettingsNormal");

        return UkiChatMessage.FromTwitchMessageNotification(text);
    }

    public static UkiChatMessage MapSharedChatBegin(ChannelSharedChatSessionBegin session, Func<string, string> loc)
    {
        var others = session.Participants?
            .Where(p => !string.Equals(p.BroadcasterUserId, session.BroadcasterUserId, StringComparison.Ordinal))
            .Select(p => UkiChatMessage.FormatTwitchDisplayName(p.BroadcasterUserName, p.BroadcasterUserLogin))
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .ToList() ?? [];

        var text = others.Count > 0
            ? string.Format(loc("twitch.sharedChatBeginWith"), string.Join(", ", others))
            : loc("twitch.sharedChatBegin");

        return UkiChatMessage.FromTwitchMessageNotification(text);
    }

    public static UkiChatMessage MapSharedChatEnd(Func<string, string> loc) =>
        UkiChatMessage.FromTwitchMessageNotification(loc("twitch.sharedChatEnd"));

    public static UkiChatMessage MapChatCleared(Func<string, string> loc) =>
        UkiChatMessage.FromTwitchMessageNotification(loc("twitch.chatCleared"));

    private static UkiChatMessage CreateChannelEvent(string text) =>
        new(
            ChatPlatform.Twitch,
            [],
            ChatPlatform.Twitch.ToString(),
            "#9146ff",
            [new UkiChatMessagePart(UkiChatMessagePartType.Text, text)],
            MessageType: UkiChatMessageType.ChannelEvent,
            Id: Guid.NewGuid().ToString());

    private static UkiChatMessage BuildEventMessage(
        string displayName,
        string color,
        List<string> badgeUrls,
        string id,
        string? username,
        UkiChatMessageType messageType,
        string headline,
        List<UkiChatMessagePart> userMessageParts,
        string? donationAmount = null,
        int? bits = null)
    {
        if (userMessageParts.Count > 0)
        {
            return new UkiChatMessage(
                ChatPlatform.Twitch,
                badgeUrls,
                displayName,
                color,
                userMessageParts,
                MessageType: messageType,
                Id: id,
                DonationAmount: donationAmount,
                Bits: bits,
                Username: username,
                EventLabel: headline);
        }

        return new UkiChatMessage(
            ChatPlatform.Twitch,
            badgeUrls,
            displayName,
            color,
            [new UkiChatMessagePart(UkiChatMessagePartType.Text, headline)],
            MessageType: messageType,
            Id: id,
            DonationAmount: donationAmount,
            Bits: bits,
            Username: username);
    }

    private static string WithSharedChatPrefix(string text, ChannelChatNotification notification, string noticeType)
    {
        if (!noticeType.StartsWith("shared_chat_", StringComparison.Ordinal))
            return text;

        if (string.IsNullOrWhiteSpace(notification.SourceBroadcasterUserName)
            || string.Equals(notification.SourceBroadcasterUserId, notification.BroadcasterUserId, StringComparison.Ordinal))
            return text;

        var sourceName = UkiChatMessage.FormatTwitchDisplayName(
            notification.SourceBroadcasterUserName,
            notification.SourceBroadcasterUserLogin);
        return $"[{sourceName}] {text}";
    }

    internal static string TierLabel(string? subTier, bool isPrime)
    {
        if (isPrime) return "Prime";
        return subTier switch
        {
            "2000" => "Tier 2",
            "3000" => "Tier 3",
            _ => "Tier 1"
        };
    }

    private static string ResolveBitsUseTitle(ChannelBitsUse bitsUse, Func<string, string> loc)
    {
        if (!string.IsNullOrWhiteSpace(bitsUse.CustomPowerUp?.Title))
            return bitsUse.CustomPowerUp.Title;

        if (string.Equals(bitsUse.Type, "combo", StringComparison.OrdinalIgnoreCase))
            return loc("twitch.bitsCombo");

        return (bitsUse.PowerUp?.Type ?? "").ToLowerInvariant() switch
        {
            "message_effect" => loc("twitch.powerUpMessageEffect"),
            "celebration" => loc("twitch.powerUpCelebration"),
            "gigantify_an_emote" => loc("twitch.powerUpGigantifyEmote"),
            _ => loc("twitch.powerUp")
        };
    }

    private static string ResolveAutomaticRewardTitle(string rewardType, Func<string, string> loc) =>
        rewardType switch
        {
            "single_message_bypass_sub_mode" => loc("twitch.autoRewardBypassSubMode"),
            "random_sub_emote_unlock" => loc("twitch.autoRewardRandomEmote"),
            "chosen_sub_emote_unlock" => loc("twitch.autoRewardChosenEmote"),
            "chosen_modified_sub_emote_unlock" => loc("twitch.autoRewardModifiedEmote"),
            "message_effect" => loc("twitch.powerUpMessageEffect"),
            "celebration" => loc("twitch.powerUpCelebration"),
            "gigantify_an_emote" => loc("twitch.powerUpGigantifyEmote"),
            _ => loc("twitch.autoRewardDefault")
        };

    private static List<UkiChatMessagePart> ParseBitsMessageParts(
        BitsMessage? message,
        Dictionary<string, string>? thirdPartyEmotes)
    {
        var parts = new List<UkiChatMessagePart>();
        if (message == null) return parts;

        if (message.Fragments is { Length: > 0 })
        {
            foreach (var fragment in message.Fragments)
            {
                if (string.Equals(fragment.Type, "emote", StringComparison.OrdinalIgnoreCase)
                    && !string.IsNullOrEmpty(fragment.Emote?.Id))
                {
                    parts.Add(new UkiChatMessagePart(
                        UkiChatMessagePartType.Emote,
                        $"https://static-cdn.jtvnw.net/emoticons/v2/{fragment.Emote.Id}/default/dark/3.0"));
                }
                else if (!string.IsNullOrEmpty(fragment.Text))
                {
                    UkiChatMessage.ParseTextWithThirdPartyEmotes(fragment.Text, thirdPartyEmotes, parts);
                }
            }
        }
        else if (!string.IsNullOrWhiteSpace(message.Text))
        {
            UkiChatMessage.ParseTextWithThirdPartyEmotes(message.Text, thirdPartyEmotes, parts);
        }

        if (parts.Count > 0 && parts.All(p => p.Type == UkiChatMessagePartType.Text && string.IsNullOrWhiteSpace(p.Content)))
            parts.Clear();

        return parts;
    }

    private static List<UkiChatMessagePart> ParseAutomaticRewardMessageParts(
        AutomaticRedemptionRewardV2Message? message,
        Dictionary<string, string>? thirdPartyEmotes)
    {
        var parts = new List<UkiChatMessagePart>();
        if (message == null) return parts;

        if (message.Fragments is { Length: > 0 })
        {
            foreach (var fragment in message.Fragments)
            {
                if (string.Equals(fragment.Type, "emote", StringComparison.OrdinalIgnoreCase)
                    && !string.IsNullOrEmpty(fragment.Emote?.Id))
                {
                    parts.Add(new UkiChatMessagePart(
                        UkiChatMessagePartType.Emote,
                        $"https://static-cdn.jtvnw.net/emoticons/v2/{fragment.Emote.Id}/default/dark/3.0"));
                }
                else if (!string.IsNullOrEmpty(fragment.Text))
                {
                    UkiChatMessage.ParseTextWithThirdPartyEmotes(fragment.Text, thirdPartyEmotes, parts);
                }
            }
        }
        else if (!string.IsNullOrWhiteSpace(message.Text))
        {
            UkiChatMessage.ParseTextWithThirdPartyEmotes(message.Text, thirdPartyEmotes, parts);
        }

        if (parts.Count > 0 && parts.All(p => p.Type == UkiChatMessagePartType.Text && string.IsNullOrWhiteSpace(p.Content)))
            parts.Clear();

        return parts;
    }

    private static string? NormalizeLogin(string? login)
    {
        var trimmed = (login ?? "").Trim().ToLowerInvariant();
        return string.IsNullOrEmpty(trimmed) ? null : trimmed;
    }
}
