using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net.Http;
using System.Threading.Tasks;

namespace RTSP.Application.Services;

public sealed class TelegramService : IDisposable
{
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(10) };

    public async Task<bool> SendMessageAsync(string botToken, string chatId, string text)
    {
        if (string.IsNullOrWhiteSpace(botToken) || string.IsNullOrWhiteSpace(chatId))
            return false;

        var url = $"https://api.telegram.org/bot{botToken}/sendMessage";
        try
        {
            using var content = new FormUrlEncodedContent(new[]
            {
                new KeyValuePair<string, string>("chat_id",    chatId),
                new KeyValuePair<string, string>("text",       text),
                new KeyValuePair<string, string>("parse_mode", "HTML")
            });
            var response = await _http.PostAsync(url, content);
            return response.IsSuccessStatusCode;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[Telegram] {ex.Message}");
            return false;
        }
    }

    public void Dispose() => _http.Dispose();
}
