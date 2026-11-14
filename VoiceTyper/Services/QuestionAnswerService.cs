using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace VoiceTyper.Services;

public sealed class QuestionAnswerService : IDisposable
{
    private readonly HttpClient _http;
    private readonly Func<string> _getApiKey;

    public QuestionAnswerService() : this(new HttpClient { Timeout = TimeSpan.FromSeconds(45) },
        OpenAiConfiguration.GetApiKeyOrThrow) { }

    internal QuestionAnswerService(HttpClient http, Func<string> getApiKey)
    {
        _http = http;
        _getApiKey = getApiKey;
    }

    public async Task<string> AnswerAsync(string question, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(question))
            throw new ArgumentException("A question is required.", nameof(question));

        using var request = CreateRequest("https://api.openai.com/v1/chat/completions", new
        {
            model = "gpt-4o-mini",
            messages = new[]
            {
                new { role = "system", content = "Answer the user's question directly in the same language. " +
                    "Keep the answer to one to three short sentences, normally under 60 words. " +
                    "Write for spoken playback: no Markdown or lists. If unsure, say so briefly. " +
                    "Do not claim to have checked live information or performed actions." },
                new { role = "user", content = question.Trim() }
            },
            max_completion_tokens = 200,
            temperature = 0.3
        });
        using var response = await _http.SendAsync(request, cancellationToken);
        response.EnsureSuccessStatusCode();
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
        var answer = json.RootElement.GetProperty("choices")[0].GetProperty("message")
            .GetProperty("content").GetString()?.Trim();
        if (string.IsNullOrWhiteSpace(answer))
            throw new InvalidOperationException("The answer was empty. Please ask again.");
        return answer;
    }

    public async Task<byte[]> CreateSpeechAsync(string answer, CancellationToken cancellationToken)
    {
        using var request = CreateRequest("https://api.openai.com/v1/audio/speech", new
        {
            model = "gpt-4o-mini-tts",
            voice = "coral",
            input = answer,
            instructions = "Speak clearly and naturally in the language of the text.",
            response_format = "pcm"
        });
        using var response = await _http.SendAsync(request, cancellationToken);
        response.EnsureSuccessStatusCode();
        var audio = await response.Content.ReadAsByteArrayAsync(cancellationToken);
        if (audio.Length == 0 || audio.Length % 2 != 0)
            throw new InvalidOperationException("The speech service returned invalid audio.");
        return audio;
    }

    private HttpRequestMessage CreateRequest(string url, object payload)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _getApiKey());
        request.Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
        return request;
    }

    public void Dispose() => _http.Dispose();
}
