using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using UkiChat.Diagnostics;
using UkiChat.Model.SevenTv;

namespace UkiChat.Services;

/// <summary>
/// Сервис для работы с 7TV API
/// </summary>
public class SevenTvApiService : ISevenTvApiService
{
    private readonly HttpClient _httpClient;
    private const string BaseUrl = "https://7tv.io/v3/"; // Trailing slash is important!

    public SevenTvApiService() : this(new DiagnosticHttpHandler("7tv"))
    {
    }

    internal SevenTvApiService(HttpMessageHandler handler)
    {
        _httpClient = new HttpClient(handler)
        {
            BaseAddress = new Uri(BaseUrl),
            Timeout = TimeSpan.FromSeconds(15)
        };

        // Добавляем заголовки, похожие на браузерные
        _httpClient.DefaultRequestHeaders.Add("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0.0.0 Safari/537.36");
        _httpClient.DefaultRequestHeaders.Add("Accept", "application/json, text/plain, */*");
        _httpClient.DefaultRequestHeaders.Add("Accept-Language", "en-US,en;q=0.9");
    }

    public async Task<List<SevenTvEmote>> GetGlobalEmotesAsync()
    {
        using var response = await _httpClient.GetAsync("emote-sets/global");
        response.EnsureSuccessStatusCode();

        var json = await response.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(json);

        var emotes = new List<SevenTvEmote>();

        if (doc.RootElement.TryGetProperty("emotes", out var emotesArray))
        {
            foreach (var emoteElement in emotesArray.EnumerateArray())
            {
                var emote = ParseEmote(emoteElement);
                if (emote != null)
                    emotes.Add(emote);
            }
        }

        return emotes;
    }

    public async Task<List<SevenTvEmote>> GetChannelEmotesAsync(string twitchBroadcasterId)
    {
        using var response = await _httpClient.GetAsync($"users/twitch/{twitchBroadcasterId}");
        // 404 — канал не использует 7TV, пустой список валиден. Сетевые ошибки/таймауты/5xx
        // пробрасываем наверх, чтобы вызывающая сторона сохранила кэш из БД.
        if (response.StatusCode == HttpStatusCode.NotFound)
            return new List<SevenTvEmote>();

        response.EnsureSuccessStatusCode();

        var json = await response.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(json);

        var emotes = new List<SevenTvEmote>();

        // 7TV API возвращает emote_set -> emotes
        if (doc.RootElement.TryGetProperty("emote_set", out var emoteSet) &&
            emoteSet.TryGetProperty("emotes", out var emotesArray))
        {
            foreach (var emoteElement in emotesArray.EnumerateArray())
            {
                var emote = ParseEmote(emoteElement);
                if (emote != null)
                    emotes.Add(emote);
            }
        }

        return emotes;
    }

    private static SevenTvEmote? ParseEmote(JsonElement emoteElement)
    {
        try
        {
            if (!emoteElement.TryGetProperty("id", out var idProp) ||
                !emoteElement.TryGetProperty("name", out var nameProp))
            {
                return null;
            }

            var id = idProp.GetString();
            var name = nameProp.GetString();

            if (string.IsNullOrEmpty(id) || string.IsNullOrEmpty(name))
                return null;

            // URL формат: https://cdn.7tv.app/emote/{id}/4x.webp
            var url = $"https://cdn.7tv.app/emote/{id}/4x.webp";

            return new SevenTvEmote(id, name, url);
        }
        catch
        {
            return null;
        }
    }
}
