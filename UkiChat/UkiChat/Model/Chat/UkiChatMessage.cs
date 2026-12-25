using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using TwitchLib.Client.Models;
using TwitchLib.EventSub.Core.SubscriptionTypes.Channel;
using UkiChat.Model.VkVideoLive;
using UkiChat.Model.YouTube;
using UkiChat.Utils;
using EventSubChatMessage = TwitchLib.EventSub.Core.Models.Chat.ChatMessage;

namespace UkiChat.Model.Chat;

public record UkiChatMessage(ChatPlatform Platform
    , List<string> Badges
    , string DisplayName
    , string DisplayNameColor
    , List<UkiChatMessagePart> MessageParts
    , UkiChatReplyInfo? ReplyTo = null
    , UkiChatMessageType MessageType = UkiChatMessageType.Normal
    , string Id = ""
    , string? RewardTitle = null
    , int? RewardCost = null
    , string? DonationAmount = null
    , int? Bits = null
    , int? WatchStreakCount = null
    , int? WatchStreakReward = null
    , string? Username = null
    , bool IsFirstMessage = false
    , string? EventLabel = null)
{
    /// <summary>
    /// Форматирует ник пользователя Twitch: если display-name отличается от латинского логина
    /// не только регистром (например, японский, корейский или китайский ник), добавляет логин
    /// в скобках, как на самом Twitch: «関優太 (stylishnoob4)».
    /// </summary>
    public static string FormatTwitchDisplayName(string? displayName, string? login)
    {
        var cleanDisplayName = IrcTagUtil.Unescape(displayName ?? "").Trim();
        var cleanLogin = (login ?? "").Trim().ToLowerInvariant();

        if (string.IsNullOrEmpty(cleanDisplayName))
            return cleanLogin;

        if (string.IsNullOrEmpty(cleanLogin))
            return cleanDisplayName;

        if (string.Equals(cleanDisplayName, cleanLogin, StringComparison.OrdinalIgnoreCase))
            return cleanDisplayName;

        return $"{cleanDisplayName} ({cleanLogin})";
    }

    private static string? NormalizeLogin(string? login)
    {
        var trimmed = (login ?? "").Trim().ToLowerInvariant();
        return string.IsNullOrEmpty(trimmed) ? null : trimmed;
    }

    public static UkiChatMessage FromTwitchMessage(ChatMessage twitchMessage, List<string> badgeUrls, Dictionary<string, string>? thirdPartyEmotes = null, string? rewardTitle = null, int? rewardCost = null)
    {
        var messageParts = ParseMessageParts(twitchMessage.Message, twitchMessage.EmoteSet, thirdPartyEmotes);
        var displayName = FormatTwitchDisplayName(twitchMessage.DisplayName, twitchMessage.Username);
        var displayNameColor = ColorUtil.GetDisplayNameColor(displayName, twitchMessage.HexColor);

        UkiChatReplyInfo? replyTo = null;
        var messageType = UkiChatMessageType.Normal;

        if (twitchMessage.ChatReply != null)
        {
            var parentDisplayName = FormatTwitchDisplayName(
                twitchMessage.ChatReply.ParentDisplayName,
                twitchMessage.ChatReply.ParentUserLogin);
            var parentColor = ColorUtil.GetDisplayNameColor(parentDisplayName, "");
            var parentMsgBody = IrcTagUtil.Unescape(twitchMessage.ChatReply.ParentMsgBody);
            replyTo = new UkiChatReplyInfo(
                parentDisplayName,
                parentColor,
                [new UkiChatMessagePart(UkiChatMessagePartType.Text, parentMsgBody)]
            );
            messageType = UkiChatMessageType.Reply;
        }
        else if (twitchMessage.IsHighlighted || !string.IsNullOrEmpty(twitchMessage.CustomRewardId))
        {
            messageType = UkiChatMessageType.ChannelPointsRedemption;
        }
        else if (twitchMessage.Bits > 0)
        {
            // Cheer — обычное PRIVMSG с тегом bits. Эмоуты/чирмоуты и бейджи уже разобраны выше.
            messageType = UkiChatMessageType.Cheer;
        }

        var bits = twitchMessage.Bits > 0 ? twitchMessage.Bits : (int?)null;
        return new UkiChatMessage(
            ChatPlatform.Twitch,
            badgeUrls,
            displayName,
            displayNameColor,
            messageParts,
            replyTo,
            messageType,
            twitchMessage.Id,
            rewardTitle,
            rewardCost,
            Bits: bits,
            Username: NormalizeLogin(twitchMessage.Username),
            IsFirstMessage: twitchMessage.IsFirstMessage);
    }

    /// <summary>
    /// Событие канала, приходящее через IRC USERNOTICE (подписка, ресаб, подарок, рейд).
    /// Текст уже локализован вызывающей стороной. Имя показывается с цветом отправителя.
    /// </summary>
    public static UkiChatMessage FromTwitchEvent(string displayName, string hexColor, string text, UkiChatMessageType messageType, string? login = null)
    {
        var formattedDisplayName = FormatTwitchDisplayName(displayName, login);
        var displayNameColor = ColorUtil.GetDisplayNameColor(formattedDisplayName, hexColor);
        return new UkiChatMessage(ChatPlatform.Twitch, [], formattedDisplayName, displayNameColor,
            [new UkiChatMessagePart(UkiChatMessagePartType.Text, text)],
            MessageType: messageType, Id: Guid.NewGuid().ToString(), Username: NormalizeLogin(login));
    }

    /// <summary>
    /// Активация награды без текста (приходит через EventSub, не через IRC).
    /// </summary>
    public static UkiChatMessage FromTwitchChannelPointsRedemption(string displayName, string rewardTitle, int rewardCost, string? login = null)
    {
        var formattedDisplayName = FormatTwitchDisplayName(displayName, login);
        // Цвет ника недоступен в событиях EventSub — используем белый.
        return new UkiChatMessage(ChatPlatform.Twitch, [], formattedDisplayName, "#FFFFFF",
            [], MessageType: UkiChatMessageType.ChannelPointsRedemption,
            Id: Guid.NewGuid().ToString(), RewardTitle: rewardTitle, RewardCost: rewardCost,
            Username: NormalizeLogin(login));
    }

    public static UkiChatMessage FromTwitchMessageNotification(string message)
    {
        return new UkiChatMessage(ChatPlatform.Twitch, [], ChatPlatform.Twitch.ToString(), "#FFFFFF",
            [new UkiChatMessagePart(UkiChatMessagePartType.Text, message)], MessageType: UkiChatMessageType.Notification, Id: Guid.NewGuid().ToString());
    }

    /// <summary>
    /// Серия просмотров зрителя (EventSub channel.chat.notification, notice_type = watch_streak).
    /// Содержит счётчик серии, бонусные баллы (если есть) и сообщение зрителя с эмоутами и ссылками.
    /// </summary>
    public static UkiChatMessage FromTwitchWatchStreak(
        ChannelChatNotification notification,
        List<string> badgeUrls,
        Dictionary<string, string>? thirdPartyEmotes = null)
    {
        var displayName = FormatTwitchDisplayName(notification.ChatterUserName, notification.ChatterUserLogin);
        var displayNameColor = ColorUtil.GetDisplayNameColor(displayName, notification.Color ?? "");
        var messageParts = ParseEventSubMessageParts(notification.Message, thirdPartyEmotes);
        var id = !string.IsNullOrEmpty(notification.MessageId)
            ? notification.MessageId
            : Guid.NewGuid().ToString();
        var streakCount = notification.WatchStreak?.StreakCount ?? 0;
        var reward = notification.WatchStreak?.ChannelPointsAwarded is > 0
            ? notification.WatchStreak.ChannelPointsAwarded
            : (int?)null;

        return new UkiChatMessage(
            ChatPlatform.Twitch,
            badgeUrls,
            displayName,
            displayNameColor,
            messageParts,
            MessageType: UkiChatMessageType.WatchStreak,
            Id: id,
            WatchStreakCount: streakCount,
            WatchStreakReward: reward,
            Username: NormalizeLogin(notification.ChatterUserLogin));
    }

    internal static List<UkiChatMessagePart> ParseEventSubMessageParts(
        EventSubChatMessage? message,
        Dictionary<string, string>? thirdPartyEmotes = null)
    {
        var parts = new List<UkiChatMessagePart>();
        if (message == null)
            return parts;

        if (message.Fragments is { Length: > 0 })
        {
            foreach (var fragment in message.Fragments)
            {
                if (string.Equals(fragment.Type, "emote", StringComparison.OrdinalIgnoreCase) &&
                    !string.IsNullOrEmpty(fragment.Emote?.Id))
                {
                    var emoteUrl = $"https://static-cdn.jtvnw.net/emoticons/v2/{fragment.Emote.Id}/default/dark/3.0";
                    parts.Add(new UkiChatMessagePart(UkiChatMessagePartType.Emote, emoteUrl));
                }
                else if (!string.IsNullOrEmpty(fragment.Text))
                {
                    ParseTextWithThirdPartyEmotes(fragment.Text, thirdPartyEmotes, parts);
                }
            }
        }
        else if (!string.IsNullOrWhiteSpace(message.Text))
        {
            ParseTextWithThirdPartyEmotes(message.Text, thirdPartyEmotes, parts);
        }

        // Если зритель отправил серию без текста (или только пробелы) — не оставляем пустую текстовую часть.
        if (parts.Count > 0 && parts.All(p => p.Type == UkiChatMessagePartType.Text && string.IsNullOrWhiteSpace(p.Content)))
            parts.Clear();

        return parts;
    }

    public static UkiChatMessage FromVkVideoLiveMessage(VkVideoLiveChatMessage chatMessage)
    {
        var author = chatMessage.Data?.Author;
        var displayName = author?.DisplayName ?? author?.Nick ?? "Unknown";
        var displayNameColor = ColorUtil.GetVkVideoLiveNickColor(author?.NickColor, displayName);

        // Собираем бейджи
        var badges = new List<string>();

        // Добавляем обычные бейджи
        if (author?.Badges != null)
        {
            foreach (var badge in author.Badges)
            {
                var badgeUrl = badge.SmallUrl ?? badge.MediumUrl ?? badge.LargeUrl;
                if (!string.IsNullOrEmpty(badgeUrl))
                {
                    badges.Add(badgeUrl);
                }
            }
        }
        
        // Добавляем первую роль как бейдж (если есть)
        var firstRole = author?.Roles?.FirstOrDefault();
        if (firstRole != null)
        {
            var roleUrl = firstRole.SmallUrl ?? firstRole.MediumUrl ?? firstRole.LargeUrl;
            if (!string.IsNullOrEmpty(roleUrl))
            {
                badges.Add(roleUrl);
            }
        }

        // Парсим контент сообщения
        var messageParts = ParseVkVideoLiveContent(chatMessage.Data?.Content);

        // Парсим информацию об ответе (если есть)
        UkiChatReplyInfo? replyTo = null;
        var parent = chatMessage.Data?.Parent;
        if (parent != null)
        {
            var parentAuthor = parent.Author;
            var parentDisplayName = parentAuthor?.DisplayName ?? parentAuthor?.Nick ?? "Unknown";
            var parentDisplayNameColor = ColorUtil.GetVkVideoLiveNickColor(parentAuthor?.NickColor, parentDisplayName);
            var parentMessageParts = ParseVkVideoLiveContent(parent.Content);

            replyTo = new UkiChatReplyInfo(parentDisplayName, parentDisplayNameColor, parentMessageParts);
        }

        var messageId = chatMessage.Data?.Id > 0 ? chatMessage.Data.Id.ToString() : "";
        return new UkiChatMessage(ChatPlatform.VkVideoLive, badges, displayName, displayNameColor, messageParts, replyTo, Id: messageId);
    }
    
    public static UkiChatMessage FromYouTubeMessage(YouTubeChatMessage chatMessage)
    {
        var displayName = string.IsNullOrEmpty(chatMessage.AuthorName) ? "Unknown" : chatMessage.AuthorName;
        var displayNameColor = ColorUtil.GetDisplayNameColor(displayName, "");

        // Бейджи: картиночные (спонсорство) берём как есть, системные (вектор без URL)
        // мапим на локальные иконки.
        var badges = chatMessage.Badges
            .Select(YouTubeBadgeUrl)
            .Where(url => !string.IsNullOrEmpty(url))
            .Select(url => url!)
            .ToList();

        var messageParts = chatMessage.Parts
            .Select(p => p.Kind == YouTubeChatPartKind.Emote
                ? new UkiChatMessagePart(UkiChatMessagePartType.Emote, p.Content)
                : new UkiChatMessagePart(UkiChatMessagePartType.Text, p.Content))
            .ToList();

        // Суперчат — оформляем как донат (имя зелёным, сумма как у DonationAlerts).
        if (chatMessage.IsSuperChat)
            return new UkiChatMessage(ChatPlatform.YouTube, badges, displayName, "#4ade80",
                messageParts, MessageType: UkiChatMessageType.Donation, Id: chatMessage.Id,
                DonationAmount: chatMessage.AmountText);

        return new UkiChatMessage(ChatPlatform.YouTube, badges, displayName, displayNameColor, messageParts,
            Id: chatMessage.Id);
    }

    /// <summary>
    /// URL бейджа YouTube: картиночные (спонсорство) — как есть, системные — локальная иконка по iconType.
    /// </summary>
    private static string? YouTubeBadgeUrl(YouTubeChatBadge badge)
    {
        if (!string.IsNullOrEmpty(badge.ImageUrl))
            return badge.ImageUrl;

        return badge.IconType switch
        {
            "MODERATOR" => "/images/youtube/moderator.svg",
            "VERIFIED" => "/images/youtube/verified.svg",
            _ => null
        };
    }

    public static UkiChatMessage FromYouTubeMessageNotification(string message)
    {
        return new UkiChatMessage(ChatPlatform.YouTube, [], "YouTube", "#FFFFFF",
            [new UkiChatMessagePart(UkiChatMessagePartType.Text, message)], MessageType: UkiChatMessageType.Notification, Id: Guid.NewGuid().ToString());
    }

    public static UkiChatMessage FromVkVideoLiveMessageNotification(string message)
    {
        return new UkiChatMessage(ChatPlatform.VkVideoLive, [], ChatPlatform.VkVideoLive.ToString(), "#FFFFFF",
            [new UkiChatMessagePart(UkiChatMessagePartType.Text, message)], MessageType: UkiChatMessageType.Notification, Id: Guid.NewGuid().ToString());
    }

    /// <summary>
    /// Донат из Donation Alerts: имя донатера + сумма + текст сообщения.
    /// </summary>
    public static UkiChatMessage FromDonationAlertsDonation(string donorName, double amount, string currency, string message)
    {
        var messageParts = new List<UkiChatMessagePart>();
        ParseTextWithLinks(message ?? "", messageParts);

        // Цвет имени донатера — зелёный, в тон оформлению доната.
        return new UkiChatMessage(ChatPlatform.DonationAlerts, [], donorName, "#4ade80",
            messageParts, MessageType: UkiChatMessageType.Donation, Id: Guid.NewGuid().ToString(),
            DonationAmount: FormatDonationAmount(amount, currency));
    }

    /// <summary>
    /// Проверяет, упоминается ли в тексте один из заданных ников, и если да — помечает сообщение как Mention.
    /// Применяется только к сообщениям типа Normal.
    /// </summary>
    public UkiChatMessage WithMentionCheck(IReadOnlyList<string> nicknames)
    {
        if (MessageType != UkiChatMessageType.Normal || nicknames.Count == 0)
            return this;

        var text = string.Join("", MessageParts
            .Where(p => p.Type == UkiChatMessagePartType.Text)
            .Select(p => p.Content));

        foreach (var nick in nicknames)
        {
            if (string.IsNullOrEmpty(nick))
                continue;

            // Убираем ведущий символ "собаки", если ник задан как "@nick".
            var bareNick = nick.TrimStart('@');
            if (bareNick.Length == 0)
                continue;

            // Ищем ник как отдельное слово, а не как подстроку внутри другого слова
            // (чтобы "uki" не срабатывал в "ukichat"). Перед ником допускается
            // символ "собаки" (@nick), но не буква/цифра другого слова.
            // Справа стоит такой же просмотр вперёд, а не \b: граница слова требует, чтобы
            // последний символ ника был буквоцифрой, и ник вида "c++" не срабатывал никогда.
            var pattern = $@"(?<![\p{{L}}\p{{N}}_]){Regex.Escape(bareNick)}(?![\p{{L}}\p{{N}}_])";
            if (Regex.IsMatch(text, pattern, RegexOptions.IgnoreCase))
                return this with { MessageType = UkiChatMessageType.Mention };
        }

        return this;
    }

    public static UkiChatMessage FromDonationAlertsNotification(string message)
    {
        return new UkiChatMessage(ChatPlatform.DonationAlerts, [], "Donation Alerts", "#FFFFFF",
            [new UkiChatMessagePart(UkiChatMessagePartType.Text, message)], MessageType: UkiChatMessageType.Notification, Id: Guid.NewGuid().ToString());
    }

    internal static string FormatDonationAmount(double amount, string currency)
    {
        var symbol = currency?.ToUpperInvariant() switch
        {
            "RUB" => "₽",
            "USD" => "$",
            "EUR" => "€",
            "UAH" => "₴",
            "BRL" => "R$",
            _ => currency
        };
        // Целые суммы — без дробной части, иначе две цифры после запятой.
        var amountText = amount == Math.Floor(amount)
            ? amount.ToString("0", System.Globalization.CultureInfo.InvariantCulture)
            : amount.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture);
        return $"{amountText} {symbol}".Trim();
    }

    private static List<UkiChatMessagePart> ParseVkVideoLiveContent(List<VkVideoLiveChatContent>? content)
    {
        var parts = new List<UkiChatMessagePart>();

        if (content == null || content.Count == 0)
        {
            return parts;
        }

        // VK Video Live не всегда добавляет пробел вокруг блоков mention (при обращении по клику,
        // с мобильного или в системных сообщениях: [mention, text("привет")] без ведущего пробела),
        // а также разделяет абзацы маркерами BLOCK_END. Следим за границами, чтобы слова не склеивались.
        var lastPartWasMention = false;
        var pendingBlockBreak = false;

        foreach (var item in content)
        {
            // BLOCK_END — маркер конца абзаца; сам по себе ничего не выводит,
            // но если за ним следует ещё контент, разделим абзацы пробелом.
            if (item.Modificator == "BLOCK_END")
            {
                if (parts.Count > 0)
                    pendingBlockBreak = true;
                continue;
            }

            UkiChatMessagePart? newPart = null;
            var isMention = false;

            if (item.Type == "text" && !string.IsNullOrEmpty(item.Content))
            {
                // Контент в формате ["текст","стиль",[]]
                string? text;
                try
                {
                    using var doc = JsonDocument.Parse(item.Content);
                    text = doc.RootElement.ValueKind == JsonValueKind.Array && doc.RootElement.GetArrayLength() > 0
                        ? doc.RootElement[0].GetString()
                        : null;
                }
                catch
                {
                    // Если не JSON, добавляем как есть
                    text = item.Content;
                }

                if (!string.IsNullOrEmpty(text))
                {
                    newPart = new UkiChatMessagePart(UkiChatMessagePartType.Text, text);
                }
            }
            else if (item.Type == "smile")
            {
                // Эмоут - используем URL картинки (предпочитаем medium размер)
                var emoteUrl = item.MediumUrl ?? item.SmallUrl ?? item.LargeUrl;
                if (!string.IsNullOrEmpty(emoteUrl))
                {
                    newPart = new UkiChatMessagePart(UkiChatMessagePartType.Emote, emoteUrl);
                }
            }
            else if (item.Type == "mention")
            {
                // Упоминание пользователя - отображаем как текст с @
                var mentionName = FirstNonEmpty(item.DisplayName, item.Nick, item.Name);
                if (!string.IsNullOrEmpty(mentionName))
                {
                    newPart = new UkiChatMessagePart(UkiChatMessagePartType.Text, $"@{mentionName}");
                    isMention = true;
                }
            }
            else if (item.Type == "link" && !string.IsNullOrEmpty(item.Url))
            {
                newPart = new UkiChatMessagePart(UkiChatMessagePartType.Link, item.Url);
            }

            if (newPart == null)
                continue;

            if (parts.Count > 0 && NeedsVkSeparatorSpace(parts[^1], lastPartWasMention, newPart, isMention, pendingBlockBreak))
            {
                parts.Add(new UkiChatMessagePart(UkiChatMessagePartType.Text, " "));
            }

            parts.Add(newPart);
            lastPartWasMention = isMention;
            pendingBlockBreak = false;
        }

        return parts;
    }

    private static bool NeedsVkSeparatorSpace(
        UkiChatMessagePart previous,
        bool previousWasMention,
        UkiChatMessagePart next,
        bool nextIsMention,
        bool afterBlockBreak)
    {
        var prevEndsWithSpace = previous.Type == UkiChatMessagePartType.Text
                                && previous.Content.Length > 0
                                && char.IsWhiteSpace(previous.Content[^1]);
        var nextStartsWithSpace = next.Type == UkiChatMessagePartType.Text
                                  && next.Content.Length > 0
                                  && char.IsWhiteSpace(next.Content[0]);

        if (prevEndsWithSpace || nextStartsWithSpace)
            return false;

        if (afterBlockBreak)
            return true;

        // После mention нужен пробел, если дальше не идёт примыкающая пунктуация (@User, привет).
        if (previousWasMention)
        {
            return nextIsMention
                   || next.Type != UkiChatMessagePartType.Text
                   || !IsAttachingClosingPunctuation(next.Content[0]);
        }

        // Перед mention нужен пробел, если до него не стоит открывающая скобка/кавычка ((@User)).
        if (nextIsMention)
        {
            return previous.Type != UkiChatMessagePartType.Text
                   || !IsAttachingOpeningPunctuation(previous.Content[^1]);
        }

        return false;
    }

    private static bool IsAttachingClosingPunctuation(char c) =>
        c is ',' or '.' or ':' or ';' or '!' or '?' or ')' or ']' or '}' or '…' or '»';

    private static bool IsAttachingOpeningPunctuation(char c) =>
        c is '(' or '[' or '{' or '«' or '"' or '\'';

    private static string FirstNonEmpty(params string?[] values)
    {
        foreach (var value in values)
        {
            if (!string.IsNullOrEmpty(value))
                return value;
        }

        return "";
    }

    private static List<UkiChatMessagePart> ParseMessageParts(string message, EmoteSet emoteSet, Dictionary<string, string>? thirdPartyEmotes = null)
    {
        var parts = new List<UkiChatMessagePart>();

        // Если нет ни Twitch, ни сторонних эмоутов, парсим только ссылки
        if (emoteSet.Emotes.Count == 0 && (thirdPartyEmotes == null || thirdPartyEmotes.Count == 0))
        {
            ParseTextWithLinks(message, parts);
            return parts;
        }

        // Сортируем Twitch эмоуты по позиции начала
        var sortedEmotes = emoteSet.Emotes.OrderBy(e => e.StartIndex).ToList();
        var currentIndex = 0;

        foreach (var emote in sortedEmotes)
        {
            // Обрабатываем текст перед Twitch эмоутом (может содержать сторонние эмоуты)
            if (emote.StartIndex > currentIndex)
            {
                var textBefore = message.Substring(currentIndex, emote.StartIndex - currentIndex);
                ParseTextWithThirdPartyEmotes(textBefore, thirdPartyEmotes, parts);
            }

            // Добавляем Twitch эмоут
            var emoteUrl = $"https://static-cdn.jtvnw.net/emoticons/v2/{emote.Id}/default/dark/3.0";
            parts.Add(new UkiChatMessagePart(UkiChatMessagePartType.Emote, emoteUrl));

            currentIndex = emote.EndIndex + 1;
        }

        // Обрабатываем оставшийся текст после последнего Twitch эмоута
        if (currentIndex < message.Length)
        {
            var textAfter = message[currentIndex..];
            ParseTextWithThirdPartyEmotes(textAfter, thirdPartyEmotes, parts);
        }

        return parts;
    }

    internal static void ParseTextWithThirdPartyEmotes(string text, Dictionary<string, string>? thirdPartyEmotes, List<UkiChatMessagePart> parts)
    {
        if (string.IsNullOrEmpty(text))
            return;

        if (thirdPartyEmotes == null || thirdPartyEmotes.Count == 0)
        {
            ParseTextWithLinks(text, parts);
            return;
        }

        var words = text.Split(' ');
        var currentText = "";

        for (var i = 0; i < words.Length; i++)
        {
            var word = words[i];

            if (IsUrl(word))
            {
                if (!string.IsNullOrEmpty(currentText))
                {
                    parts.Add(new UkiChatMessagePart(UkiChatMessagePartType.Text, currentText));
                    currentText = "";
                }

                parts.Add(new UkiChatMessagePart(UkiChatMessagePartType.Link, word));
            }
            else if (thirdPartyEmotes.TryGetValue(word, out var emoteUrl))
            {
                if (!string.IsNullOrEmpty(currentText))
                {
                    parts.Add(new UkiChatMessagePart(UkiChatMessagePartType.Text, currentText));
                    currentText = "";
                }

                parts.Add(new UkiChatMessagePart(UkiChatMessagePartType.Emote, emoteUrl));
            }
            else
            {
                currentText += word;
            }

            if (i < words.Length - 1)
                currentText += " ";
        }

        if (!string.IsNullOrEmpty(currentText))
            parts.Add(new UkiChatMessagePart(UkiChatMessagePartType.Text, currentText));
    }

    internal static void ParseTextWithLinks(string text, List<UkiChatMessagePart> parts)
    {
        if (string.IsNullOrEmpty(text))
            return;

        var words = text.Split(' ');
        var currentText = "";

        for (var i = 0; i < words.Length; i++)
        {
            var word = words[i];

            if (IsUrl(word))
            {
                if (!string.IsNullOrEmpty(currentText))
                {
                    parts.Add(new UkiChatMessagePart(UkiChatMessagePartType.Text, currentText));
                    currentText = "";
                }

                parts.Add(new UkiChatMessagePart(UkiChatMessagePartType.Link, word));
            }
            else
            {
                currentText += word;
            }

            if (i < words.Length - 1)
                currentText += " ";
        }

        if (!string.IsNullOrEmpty(currentText))
            parts.Add(new UkiChatMessagePart(UkiChatMessagePartType.Text, currentText));
    }

    private static bool IsUrl(string word) =>
        word.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
        word.StartsWith("https://", StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// Информация об ответе на сообщение
/// </summary>
public record UkiChatReplyInfo(
    string DisplayName,
    string DisplayNameColor,
    List<UkiChatMessagePart> MessageParts
);