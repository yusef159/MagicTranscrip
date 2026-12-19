using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;

namespace VoiceTyper.Services;

public sealed class QuestionAnswerService : IDisposable
{
    private const string SpeechModel = "gpt-realtime-2.1-mini";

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
            model = OpenAiConfiguration.TextModel,
            reasoning_effort = "none",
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
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(45));
        var token = timeout.Token;

        using var socket = new ClientWebSocket();
        socket.Options.SetRequestHeader("Authorization", $"Bearer {_getApiKey()}");
        await socket.ConnectAsync(new Uri($"wss://api.openai.com/v1/realtime?model={SpeechModel}"), token);

        await SendEventAsync(socket, new
        {
            type = "session.update",
            session = new
            {
                type = "realtime",
                instructions = "Read the user's text aloud exactly as written, without adding commentary. " +
                    "Speak clearly and naturally in the language of the text.",
                output_modalities = new[] { "audio" },
                audio = new
                {
                    output = new { voice = "coral", format = new { type = "audio/pcm", rate = 24000 } }
                }
            }
        }, token);

        await SendEventAsync(socket, new
        {
            type = "conversation.item.create",
            item = new
            {
                type = "message",
                role = "user",
                content = new[] { new { type = "input_text", text = answer } }
            }
        }, token);
        await SendEventAsync(socket, new { type = "response.create" }, token);

        using var audio = new MemoryStream();
        using var message = new MemoryStream();
        var buffer = new byte[16 * 1024];
        while (true)
        {
            var result = await socket.ReceiveAsync(buffer.AsMemory(), token);
            if (result.MessageType == WebSocketMessageType.Close)
                throw new InvalidOperationException("The speech service disconnected before completing the audio.");

            message.Write(buffer, 0, result.Count);
            if (!result.EndOfMessage)
                continue;

            using (var json = JsonDocument.Parse(message.GetBuffer().AsMemory(0, (int)message.Length)))
            {
                var evt = json.RootElement;
                switch (evt.GetProperty("type").GetString())
                {
                    case "response.output_audio.delta":
                        audio.Write(evt.GetProperty("delta").GetBytesFromBase64());
                        break;
                    case "error":
                        throw new InvalidOperationException(evt.GetProperty("error").GetProperty("message").GetString());
                    case "response.done":
                        var status = evt.GetProperty("response").GetProperty("status").GetString();
                        if (status != "completed")
                            throw new InvalidOperationException($"Speech generation ended with status '{status}'.");
                        if (audio.Length == 0 || audio.Length % 2 != 0)
                            throw new InvalidOperationException("The speech service returned invalid audio.");
                        return audio.ToArray();
                }
            }
            message.SetLength(0);
        }
    }

    private static ValueTask SendEventAsync(ClientWebSocket socket, object payload, CancellationToken token) =>
        socket.SendAsync(JsonSerializer.SerializeToUtf8Bytes(payload).AsMemory(), WebSocketMessageType.Text, true, token);

    private HttpRequestMessage CreateRequest(string url, object payload)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _getApiKey());
        request.Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
        return request;
    }

    public void Dispose() => _http.Dispose();
}
