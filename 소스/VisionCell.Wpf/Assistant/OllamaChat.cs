using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace VisionCell.Wpf.Assistant;

internal sealed class OllamaChat(AssistantSettings settings, HttpMessageHandler? handler = null) : IDisposable
{
    private readonly HttpClient http = new(handler ?? new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false })
        { BaseAddress = settings.BaseUrl, Timeout = Timeout.InfiniteTimeSpan };

    internal async Task EnsureLocalModelAsync(CancellationToken token)
    {
        using var list = await http.GetFromJsonAsync<JsonDocument>("/api/tags", token).ConfigureAwait(false);
        if (list is null || !HasLocalModel(list.RootElement, settings.Model))
            throw new InvalidDataException("선택 모델의 로컬 설치를 확인할 수 없습니다.");
    }

    internal static bool HasLocalModel(JsonElement inventory, string tag)
    {
        if (!inventory.TryGetProperty("models", out var entries) || entries.ValueKind != JsonValueKind.Array) return false;
        return entries.EnumerateArray().Any(entry => entry.ValueKind == JsonValueKind.Object &&
            (entry.TryGetProperty("model", out var name) || entry.TryGetProperty("name", out name)) &&
            name.ValueKind == JsonValueKind.String && name.GetString() is { } listed &&
            RemoveLatest(listed).Equals(RemoveLatest(tag), StringComparison.OrdinalIgnoreCase) &&
            entry.TryGetProperty("size", out var size) && size.ValueKind == JsonValueKind.Number && size.TryGetInt64(out long bytes) && bytes > 0 &&
            !HasRemote(entry, "remote_model") && !HasRemote(entry, "remote_host"));

        static string RemoveLatest(string name) => name.EndsWith(":latest", StringComparison.OrdinalIgnoreCase) ? name[..^7] : name;
        static bool HasRemote(JsonElement model, string field) => model.TryGetProperty(field, out var value) &&
            value.ValueKind != JsonValueKind.Null && (value.ValueKind != JsonValueKind.String || !string.IsNullOrEmpty(value.GetString()));
    }

    internal async Task WarmAsync(CancellationToken token)
    {
        // Use the same context options as live requests so the first answer can reuse the loaded runner.
        using var request = Request([new("user", "준비")], false, null, 1);
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseContentRead, token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
    }

    internal async Task<(string[] Calls, bool ToolsUnsupported)> ChooseAsync(OllamaMessage[] messages, CancellationToken token)
    {
        using var request = Request(messages, false, AssistantTools.All.Select(tool => tool.Definition).ToArray(), 160);
        using var response = await http.SendAsync(request,
            HttpCompletionOption.ResponseContentRead, token).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.BadRequest)
        {
            string error = await response.Content.ReadAsStringAsync(token).ConfigureAwait(false);
            if (error.Contains("does not support tools", StringComparison.OrdinalIgnoreCase)) return ([], true);
        }
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: token).ConfigureAwait(false);
        return (ValidCalls(doc.RootElement), false);
    }

    internal static string[] ValidCalls(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("message", out var message) ||
            message.ValueKind != JsonValueKind.Object || !message.TryGetProperty("tool_calls", out var calls) ||
            calls.ValueKind != JsonValueKind.Array) return [];
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var call in calls.EnumerateArray().Take(12))
        {
            if (call.ValueKind != JsonValueKind.Object || !call.TryGetProperty("function", out var function) ||
                function.ValueKind != JsonValueKind.Object || !function.TryGetProperty("name", out var name) ||
                name.ValueKind != JsonValueKind.String || !function.TryGetProperty("arguments", out var arguments) ||
                arguments.ValueKind != JsonValueKind.Object || arguments.EnumerateObject().Any()) continue;
            string value = name.GetString()!;
            if (AssistantTools.All.Any(tool => tool.Name == value)) names.Add(value);
        }
        return names.ToArray();
    }

    internal async Task<string> ExplainAsync(OllamaMessage[] messages, Action<string> progress, CancellationToken token)
    {
        using var request = Request(messages, true, null, 138);
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        using var reader = new StreamReader(stream);
        var answer = new StringBuilder();
        bool completed = false;
        bool lengthLimited = false;
        while (await reader.ReadLineAsync(token).ConfigureAwait(false) is { } line)
        {
            if (line.Length == 0) continue;
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            if (root.TryGetProperty("error", out _)) throw new InvalidDataException("로컬 모델 스트리밍 오류");
            if (root.TryGetProperty("message", out var message) && message.TryGetProperty("content", out var content) &&
                content.ValueKind == JsonValueKind.String)
            {
                answer.Append(content.GetString());
                if (answer.Length > 2500) throw new InvalidDataException("로컬 모델 응답 길이 초과");
                progress(answer.ToString());
            }
            if (root.TryGetProperty("done", out var done) && done.ValueKind == JsonValueKind.True)
            {
                completed = true;
                lengthLimited = root.TryGetProperty("done_reason", out var reason) && reason.ValueKind == JsonValueKind.String &&
                    reason.GetString() == "length";
                break;
            }
        }
        string text = answer.ToString().Trim();
        if (lengthLimited) text = CompleteText(text);
        if (!completed || text.Length == 0) throw new InvalidDataException("로컬 모델 응답 미완료");
        return text;
    }

    internal static string CompleteText(string text)
    {
        var end = Regex.Matches(text, @"[.!?。](?=\s|$)|\n").LastOrDefault();
        return end is null ? "" : text[..(end.Index + end.Length)].TrimEnd();
    }

    private HttpRequestMessage Request(OllamaMessage[] messages, bool stream, object[]? tools, int tokens)
    {
        var body = new Dictionary<string, object>
        {
            ["model"] = settings.Model, ["messages"] = messages, ["stream"] = stream, ["keep_alive"] = "10m",
            ["options"] = new { temperature = 0.2, num_predict = tokens, num_ctx = 4096 }
        };
        if (tools is not null) body["tools"] = tools;
        return new HttpRequestMessage(HttpMethod.Post, "/api/chat") { Content = JsonContent.Create(body) };
    }

    public void Dispose() => http.Dispose();
}

internal sealed record OllamaMessage(string Role, string Content,
    [property: JsonPropertyName("tool_calls"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] object[]? ToolCalls = null,
    [property: JsonPropertyName("tool_name"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ToolName = null);
