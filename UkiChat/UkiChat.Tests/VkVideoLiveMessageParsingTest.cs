using System.Text.Json;
using UkiChat.Model.Chat;
using UkiChat.Model.VkVideoLive;
using Xunit;

namespace UkiChat.Tests;

/// <summary>
///     Регрессионные тесты десериализации сообщений VK Video Live.
///     Отдельно фиксируем ответы (reply): VK присылает threadId числом, а не строкой.
/// </summary>
public class VkVideoLiveMessageParsingTest
{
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
}
