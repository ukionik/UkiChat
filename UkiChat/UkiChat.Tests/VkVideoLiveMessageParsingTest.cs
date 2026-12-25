using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using UkiChat.Model.Chat;
using UkiChat.Model.VkVideoLive;
using Xunit;

namespace UkiChat.Tests;

/// <summary>
///     Регрессионные тесты десериализации и разбора сообщений VK Video Live:
///     ответы с числовым threadId и пробелы вокруг обращений (mention) / разрывов блоков.
/// </summary>
public class VkVideoLiveMessageParsingTest
{
    private static string JoinText(IEnumerable<UkiChatMessagePart> parts) =>
        string.Join("", parts.Where(p => p.Type == UkiChatMessagePartType.Text).Select(p => p.Content));

    private static UkiChatMessage FromContent(params VkVideoLiveChatContent[] items)
    {
        var msg = new VkVideoLiveChatMessage
        {
            Type = "message",
            Data = new VkVideoLiveChatMessageData
            {
                Id = 1,
                Author = new VkVideoLiveChatAuthor { Id = 1, DisplayName = "Viewer" },
                Content = [..items]
            }
        };
        return UkiChatMessage.FromVkVideoLiveMessage(msg);
    }

    private static VkVideoLiveChatContent TextItem(string text) => new()
    {
        Type = "text",
        Content = JsonSerializer.Serialize(new object[] { text, "unstyled", System.Array.Empty<object>() })
    };

    private static VkVideoLiveChatContent BlockEndItem() => new()
    {
        Type = "text",
        Content = "",
        Modificator = "BLOCK_END"
    };

    private static VkVideoLiveChatContent MentionItem(string displayName) => new()
    {
        Type = "mention",
        DisplayName = displayName,
        Nick = displayName,
        Name = displayName
    };

    private static VkVideoLiveChatContent SmileItem(string url) => new()
    {
        Type = "smile",
        MediumUrl = url
    };

    private static VkVideoLiveChatContent LinkItem(string url) => new()
    {
        Type = "link",
        Url = url
    };
    [Fact]
    public void Deserialize_ReplyWithNumericThreadId_ParsesMessageAndParent()
    {
        // Реальная структура push-сообщения с ответом из чата VK Video Live.
        const string json = """
            {
              "type": "message",
              "data": {
                "parent": {
                  "parent": null,
                  "id": 679207201,
                  "createdAt": 1790622933,
                  "author": {
                    "id": 20555650,
                    "nick": "TeamDuncan21",
                    "name": "TeamDuncan21",
                    "displayName": "TeamDuncan21",
                    "nickColor": 1
                  },
                  "isDeleted": false,
                  "isPrivate": false,
                  "data": [
                    {
                      "type": "text",
                      "content": "[\"или как у Оли с Яло\",\"unstyled\",[]]",
                      "modificator": ""
                    }
                  ],
                  "threadId": null
                },
                "id": 679207793,
                "createdAt": 1790622965,
                "author": {
                  "id": 12755015,
                  "nick": "Haul26",
                  "name": "Haul26",
                  "displayName": "Haul26",
                  "nickColor": 0
                },
                "isDeleted": false,
                "isPrivate": false,
                "data": [
                  {
                    "type": "text",
                    "content": "[\"не смотрел с раннего детства\",\"unstyled\",[]]",
                    "modificator": ""
                  }
                ],
                "threadId": 35658368
              }
            }
            """;

        var parsed = JsonSerializer.Deserialize<VkVideoLiveChatMessage>(json);

        Assert.NotNull(parsed);
        Assert.Equal("message", parsed!.Type);
        Assert.NotNull(parsed.Data);
        Assert.Equal(679207793, parsed.Data!.Id);
        Assert.NotNull(parsed.Data.ThreadId);
        Assert.Equal(JsonValueKind.Number, parsed.Data.ThreadId!.Value.ValueKind);
        Assert.Equal(35658368, parsed.Data.ThreadId.Value.GetInt64());

        var chatMessage = UkiChatMessage.FromVkVideoLiveMessage(parsed);
        Assert.Equal(ChatPlatform.VkVideoLive, chatMessage.Platform);
        Assert.Equal("Haul26", chatMessage.DisplayName);
        Assert.Single(chatMessage.MessageParts);
        Assert.Equal("не смотрел с раннего детства", chatMessage.MessageParts[0].Content);
        Assert.NotNull(chatMessage.ReplyTo);
        Assert.Equal("TeamDuncan21", chatMessage.ReplyTo!.DisplayName);
        Assert.Single(chatMessage.ReplyTo.MessageParts);
        Assert.Equal("или как у Оли с Яло", chatMessage.ReplyTo.MessageParts[0].Content);
    }

    [Theory]
    [InlineData("null")]
    [InlineData("\"thread-abc\"")]
    [InlineData("123456")]
    public void Deserialize_ThreadIdOfAnyKind_Succeeds(string threadIdJson)
    {
        var json = $$"""
            {
              "type": "message",
              "data": {
                "id": 1,
                "author": { "id": 1, "displayName": "Viewer" },
                "data": [],
                "threadId": {{threadIdJson}}
              }
            }
            """;

        var parsed = JsonSerializer.Deserialize<VkVideoLiveChatMessage>(json);

        Assert.NotNull(parsed?.Data);
        Assert.Equal("Viewer", parsed!.Data!.Author!.DisplayName);
    }

    [Fact]
    public void ParseContent_MentionFollowedByTextWithoutLeadingSpace_InsertsSpaceAndTriggersMentionCheck()
    {
        // Реальный формат VK Video Live при клике по нику / с мобильного / в уведомлениях:
        // блок mention идёт сразу перед текстом без ведущего пробела.
        var chatMessage = FromContent(MentionItem("ukionik"), TextItem("привет как дела"))
            .WithMentionCheck(["ukionik"]);

        Assert.Equal("@ukionik привет как дела", JoinText(chatMessage.MessageParts));
        Assert.Equal(UkiChatMessageType.Mention, chatMessage.MessageType);
    }

    [Fact]
    public void ParseContent_MentionFollowedByTextWithLeadingSpace_DoesNotDuplicateSpace()
    {
        var chatMessage = FromContent(MentionItem("Lasqa"), TextItem(" ЗАВТРА ХОТЬ БУДЕТ СТРИМ?"));

        Assert.Equal("@Lasqa ЗАВТРА ХОТЬ БУДЕТ СТРИМ?", JoinText(chatMessage.MessageParts));
    }

    [Fact]
    public void ParseContent_MentionFollowedBySeparateSpaceText_DoesNotDuplicateSpace()
    {
        var chatMessage = FromContent(MentionItem("Sh0tnik"), TextItem(" "), TextItem("Очень много работы"));

        Assert.Equal("@Sh0tnik Очень много работы", JoinText(chatMessage.MessageParts));
    }

    [Theory]
    [InlineData(", привет", "@User, привет")]
    [InlineData(": смотри", "@User: смотри")]
    [InlineData("!", "@User!")]
    [InlineData("?", "@User?")]
    [InlineData(".", "@User.")]
    public void ParseContent_MentionFollowedByAttachingPunctuation_DoesNotInsertSpace(string trailingText, string expected)
    {
        var chatMessage = FromContent(MentionItem("User"), TextItem(trailingText));

        Assert.Equal(expected, JoinText(chatMessage.MessageParts));
    }

    [Fact]
    public void ParseContent_TextWithoutTrailingSpaceFollowedByMention_InsertsSpace()
    {
        var chatMessage = FromContent(TextItem("тебе это не сдалось в принципе"), MentionItem("Lasqa"));

        Assert.Equal("тебе это не сдалось в принципе @Lasqa", JoinText(chatMessage.MessageParts));
    }

    [Fact]
    public void ParseContent_TextWithTrailingSpaceFollowedByMention_DoesNotDuplicateSpace()
    {
        var chatMessage = FromContent(TextItem("Даю роль "), MentionItem("Viewer"));

        Assert.Equal("Даю роль @Viewer", JoinText(chatMessage.MessageParts));
    }

    [Fact]
    public void ParseContent_MentionInsideParentheses_DoesNotInsertSpacesInsideBrackets()
    {
        var chatMessage = FromContent(TextItem("привет ("), MentionItem("User"), TextItem(")"));

        Assert.Equal("привет (@User)", JoinText(chatMessage.MessageParts));
    }

    [Fact]
    public void ParseContent_TwoAdjacentMentionsAndText_SeparatesAllWithSpaces()
    {
        // Реальный пример рейда VK Video Live: [mention, mention, text("начинает на вас рейд...")].
        var chatMessage = FromContent(
            MentionItem("LeBwa"),
            MentionItem("Glog MT"),
            TextItem("начинает на вас рейд с 99 зрителей"),
            BlockEndItem());

        Assert.Equal("@LeBwa @Glog MT начинает на вас рейд с 99 зрителей", JoinText(chatMessage.MessageParts));
    }

    [Fact]
    public void ParseContent_MentionFollowedByConsecutiveSmiles_InsertsSpaceAfterMentionOnly()
    {
        var chatMessage = FromContent(
            MentionItem("ШтушаКутуша"),
            SmileItem("https://cdn/emote1.webp"),
            SmileItem("https://cdn/emote2.webp"));

        Assert.Equal(4, chatMessage.MessageParts.Count);
        Assert.Equal(new UkiChatMessagePart(UkiChatMessagePartType.Text, "@ШтушаКутуша"), chatMessage.MessageParts[0]);
        Assert.Equal(new UkiChatMessagePart(UkiChatMessagePartType.Text, " "), chatMessage.MessageParts[1]);
        Assert.Equal(new UkiChatMessagePart(UkiChatMessagePartType.Emote, "https://cdn/emote1.webp"), chatMessage.MessageParts[2]);
        // Два смайла подряд (например, составной широкий эмоут) пробелом не разрываются.
        Assert.Equal(new UkiChatMessagePart(UkiChatMessagePartType.Emote, "https://cdn/emote2.webp"), chatMessage.MessageParts[3]);
    }

    [Fact]
    public void ParseContent_SmileBeforeMention_AndMentionBeforeLink_InsertSpaces()
    {
        var chatMessage = FromContent(
            SmileItem("https://cdn/hi.webp"),
            MentionItem("User"),
            LinkItem("https://example.com"));

        Assert.Equal(5, chatMessage.MessageParts.Count);
        Assert.Equal(UkiChatMessagePartType.Emote, chatMessage.MessageParts[0].Type);
        Assert.Equal(new UkiChatMessagePart(UkiChatMessagePartType.Text, " "), chatMessage.MessageParts[1]);
        Assert.Equal(new UkiChatMessagePart(UkiChatMessagePartType.Text, "@User"), chatMessage.MessageParts[2]);
        Assert.Equal(new UkiChatMessagePart(UkiChatMessagePartType.Text, " "), chatMessage.MessageParts[3]);
        Assert.Equal(new UkiChatMessagePart(UkiChatMessagePartType.Link, "https://example.com"), chatMessage.MessageParts[4]);
    }

    [Fact]
    public void ParseContent_BlockEndBetweenLines_InsertsSpaceWithoutLeadingOrTrailingSpaces()
    {
        var chatMessage = FromContent(
            BlockEndItem(),
            TextItem("Первая строка"),
            BlockEndItem(),
            TextItem("Вторая строка"),
            BlockEndItem(),
            BlockEndItem());

        Assert.Equal("Первая строка Вторая строка", JoinText(chatMessage.MessageParts));
    }

    [Fact]
    public void ParseContent_NewlineBeforeBlockEnd_DoesNotAddExtraSpace()
    {
        var chatMessage = FromContent(
            MentionItem("Фелла"),
            TextItem("получает награду"),
            TextItem("\n"),
            BlockEndItem(),
            TextItem("5/8. Даю роль"));

        Assert.Equal("@Фелла получает награду\n5/8. Даю роль", JoinText(chatMessage.MessageParts));
    }

    [Fact]
    public void ParseContent_MentionInReplyParent_AlsoGetsSpace()
    {
        var msg = new VkVideoLiveChatMessage
        {
            Type = "message",
            Data = new VkVideoLiveChatMessageData
            {
                Id = 2,
                Author = new VkVideoLiveChatAuthor { Id = 2, DisplayName = "Replier" },
                Content = [TextItem("привет")],
                Parent = new VkVideoLiveChatParentMessage
                {
                    Id = 1,
                    Author = new VkVideoLiveChatAuthor { Id = 1, DisplayName = "Author" },
                    Content = [MentionItem("Satarial"), TextItem("ку юлька")]
                }
            }
        };

        var chatMessage = UkiChatMessage.FromVkVideoLiveMessage(msg);

        Assert.NotNull(chatMessage.ReplyTo);
        Assert.Equal("@Satarial ку юлька", JoinText(chatMessage.ReplyTo!.MessageParts));
    }
}
