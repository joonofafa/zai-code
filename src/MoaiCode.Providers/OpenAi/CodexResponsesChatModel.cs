using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using MoaiCode.Core;
using MoaiCode.Core.Agent;
using MoaiCode.Core.Messages;
using MoaiCode.Core.Tools;
using MoaiCode.Localization;
using MoaiCode.Providers.Anthropic;
using MoaiCode.Providers.Http;

namespace MoaiCode.Providers.OpenAi;

/// <summary>
/// ChatGPT subscription (Codex OAuth) Responses API streaming model.
/// Request shape and SSE events follow the Codex CLI. Separate from OpenAiChatModel (chat/completions).
/// </summary>
public sealed class CodexResponsesChatModel : IChatModel, IModelControl
{
    public const string ProviderId = "codex";
    public const string ResponsesUrl = "https://chatgpt.com/backend-api/codex/responses";
    public const string ModelsUrl = "https://chatgpt.com/backend-api/codex/models";

    private readonly HttpClient _http;
    private readonly Func<bool, CancellationToken, Task<CodexOAuth.Tokens?>> _tokens;
    private string _model;
    private readonly HashSet<string> _rejected = new(StringComparer.Ordinal);

    private static readonly string[] OptionalFields =
        ["reasoning", "include", "prompt_cache_key", "parallel_tool_calls", "text"];

    /// <param name="tokens">Asks for a valid token at request time (refreshes if expired). forceRefresh is for the 401 retry. null = not logged in.</param>
    public CodexResponsesChatModel(HttpClient http, string model, Func<bool, CancellationToken, Task<CodexOAuth.Tokens?>> tokens)
    {
        _http = http;
        _model = model;
        _tokens = tokens;
    }

    public string CurrentModel
    {
        get => _model;
        set
        {
            if (!string.IsNullOrWhiteSpace(value))
            {
                _model = value;
                lock (_rejected)
                {
                    _rejected.Clear();
                }
            }
        }
    }

    public async Task<IReadOnlyList<string>> ListModelsAsync(CancellationToken ct)
    {
        var t = await _tokens(false, ct).ConfigureAwait(false);
        if (t is null)
        {
            return [];
        }

        using var req = new HttpRequestMessage(HttpMethod.Get, ModelsUrl);
        CodexOAuth.AddAuth(req, t.AccessToken, t.AccountId);
        using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
        var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
        {
            throw new ProviderException((int)resp.StatusCode, Truncate(body, 300));
        }

        using var doc = JsonDocument.Parse(body);
        var list = new List<string>();
        foreach (var m in doc.RootElement.EnumerateArray())
        {
            if (m.ValueKind == JsonValueKind.Object && Str(m, "slug") is { } slug)
            {
                list.Add(slug);
            }
        }

        return list;
    }

    public IAsyncEnumerable<StreamEvent> StreamAsync(
        IReadOnlyList<Message> messages,
        IReadOnlyList<ITool> tools,
        CancellationToken ct = default)
        => StreamCoreAsync(messages, tools, ct);

    private async IAsyncEnumerable<StreamEvent> StreamCoreAsync(
        IReadOnlyList<Message> messages,
        IReadOnlyList<ITool> tools,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var names = new ToolNames();
        var retriedAuth = false;
        HttpResponseMessage resp;
        while (true)
        {
            var tokens = await _tokens(retriedAuth, ct).ConfigureAwait(false);
            if (tokens is null)
            {
                throw new ProviderException(L10n.Get("providers.codexOAuth.loginRequired"), ErrorCategory.AuthInvalid);
            }

            var body = BuildBody(messages, tools, names);
            resp = await StreamingHttp.SendAsync(_http, BuildRequest(body, tokens), ct).ConfigureAwait(false);
            if (resp.IsSuccessStatusCode)
            {
                break;
            }

            var errBody = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            var status = (int)resp.StatusCode;
            resp.Dispose();

            if (status == 401 && !retriedAuth)
            {
                retriedAuth = true;
                continue;
            }

            if (status == 400 && DropRejectedField(body, errBody) is not null)
            {
                continue;
            }

            throw new ProviderException(status, Truncate(errBody, 500));
        }

        using var _ = resp;
        await using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);

        var toolAccum = new SortedDictionary<int, ToolCallBuilder>();
        var reasoning = new StringBuilder();
        int input = 0, output = 0, cacheRead = 0;
        var stopReason = "end_turn";
        var emittedText = false;
        var sawEnd = false;

        await foreach (var data in SseReader.ReadDataLinesAsync(stream, ct).ConfigureAwait(false))
        {
            JsonDocument doc;
            try
            {
                doc = JsonDocument.Parse(data);
            }
            catch (JsonException)
            {
                continue;
            }

            using (doc)
            {
                var root = doc.RootElement;
                switch (Str(root, "type"))
                {
                    case "response.output_text.delta":
                        if (Str(root, "delta") is { } text && text.Length > 0)
                        {
                            emittedText = true;
                            yield return new TextDelta(text);
                        }

                        break;

                    case "response.reasoning_text.delta":
                    case "response.reasoning_summary_text.delta":
                        if (Str(root, "delta") is { } rtext)
                        {
                            reasoning.Append(rtext);
                        }

                        break;

                    case "response.output_item.added":
                        if (root.TryGetProperty("item", out var item) && Str(item, "type") == "function_call")
                        {
                            toolAccum[Int(root, "output_index") ?? -1] = ToolCallBuilder.Start(item);
                        }

                        break;

                    case "response.function_call_arguments.delta":
                        if (Str(root, "delta") is { } args && toolAccum.TryGetValue(Int(root, "output_index") ?? -1, out var b))
                        {
                            b.Args.Append(args);
                        }

                        break;

                    case "response.function_call_arguments.done":
                        if (Str(root, "arguments") is { } full && toolAccum.TryGetValue(Int(root, "output_index") ?? -1, out var bd))
                        {
                            bd.Args.Clear();
                            bd.Args.Append(full);
                        }

                        break;

                    case "response.completed":
                    case "response.incomplete":
                        if (root.TryGetProperty("response", out var done))
                        {
                            if (Str(done, "status") == "incomplete"
                                && done.TryGetProperty("incomplete_details", out var inc) && Str(inc, "reason") is { } reason)
                            {
                                stopReason = reason;
                            }

                            if (done.TryGetProperty("usage", out var u))
                            {
                                ReadUsage(u, ref input, ref output, ref cacheRead);
                            }
                        }

                        sawEnd = true;
                        break;

                    case "error":
                    case "response.failed":
                        var err = root.TryGetProperty("error", out var e) ? e : root;
                        throw new ProviderException(400, Str(err, "message") ?? data);
                }
            }

            if (sawEnd)
            {
                break;
            }
        }

        if (!sawEnd)
        {
            throw new ProviderException(
                L10n.Get("providers.streamEndedEarly", "no response.completed"),
                ErrorCategory.NetworkTransient);
        }

        if (!emittedText && toolAccum.Count == 0 && reasoning.Length > 0)
        {
            yield return new TextDelta(reasoning.ToString());
        }

        foreach (var b in toolAccum.Values)
        {
            if (string.IsNullOrEmpty(b.Name))
            {
                continue;
            }

            yield return new ToolCallRequested(
                new ToolUseBlock(b.Id, names.Original(b.Name), ToolArguments.Parse(b.Args.ToString())));
        }

        var mapped = stopReason switch
        {
            "max_output_tokens" => "length",
            "max_tokens" => "length",
            _ => toolAccum.Count > 0 ? "tool_calls" : "end_turn",
        };
        yield return new TurnCompleted(new Usage(input, output, cacheRead), mapped);
    }

    private HttpRequestMessage BuildRequest(JsonObject body, CodexOAuth.Tokens tokens)
    {
        var req = new HttpRequestMessage(HttpMethod.Post, ResponsesUrl);
        CodexOAuth.AddAuth(req, tokens.AccessToken, tokens.AccountId);
        req.Headers.TryAddWithoutValidation("Accept", "text/event-stream");
        req.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        return req;
    }

    internal JsonObject BuildBody(IReadOnlyList<Message> messages, IReadOnlyList<ITool> tools, ToolNames names)
    {
        var system = string.Join("\n\n", messages.OfType<SystemMessage>().Select(m => m.Text).Where(t => t.Length > 0));
        var body = new JsonObject
        {
            ["model"] = _model,
            ["instructions"] = system.Length > 0 ? system : DefaultInstructions,
            ["input"] = BuildInput(messages),
            ["tools"] = BuildTools(tools, names),
            ["tool_choice"] = "auto",
            ["parallel_tool_calls"] = IsRejected("parallel_tool_calls") ? null : (JsonNode?)false,
        };

        if (!IsRejected("reasoning") && ResolveEffort() is { } effort)
        {
            body["reasoning"] = new JsonObject { ["effort"] = effort };
        }

        if (!IsRejected("include"))
        {
            body["include"] = new JsonArray("reasoning.encrypted_content");
        }

        if (!IsRejected("store"))
        {
            body["store"] = false;
        }

        if (!IsRejected("stream"))
        {
            body["stream"] = true;
        }

        if (!IsRejected("prompt_cache_key"))
        {
            body["prompt_cache_key"] = Guid.NewGuid().ToString();
        }

        if (tools.Count > 0 && !IsRejected("text"))
        {
            body["text"] = new JsonObject { ["verbosity"] = "medium" };
        }

        return body;
    }

    private const string DefaultInstructions =
        "You are Codex, based on GPT-5. You are running as a coding agent in the Codex CLI on a user's computer.";

    private static JsonArray BuildInput(IReadOnlyList<Message> messages)
    {
        var arr = new JsonArray();
        foreach (var m in messages)
        {
            switch (m)
            {
                case UserMessage u:
                    arr.Add(new JsonObject { ["role"] = "user", ["content"] = new JsonArray(new JsonObject { ["type"] = "input_text", ["text"] = u.Text }) });
                    break;

                case AssistantMessage a:
                    foreach (var block in a.Content)
                    {
                        switch (block)
                        {
                            case TextBlock tb when tb.Text.Length > 0:
                                arr.Add(new JsonObject { ["type"] = "message", ["role"] = "assistant", ["content"] = new JsonArray(new JsonObject { ["type"] = "output_text", ["text"] = tb.Text }) });
                                break;

                            case ToolUseBlock tu:
                                arr.Add(new JsonObject
                                {
                                    ["type"] = "function_call",
                                    ["call_id"] = tu.Id,
                                    ["name"] = tu.Name,
                                    ["arguments"] = tu.Input.GetRawText(),
                                });
                                break;

                            case ReasoningBlock rb:
                                arr.Add(new JsonObject { ["type"] = "reasoning", ["encrypted_content"] = rb.Raw.ToString(), ["summary"] = new JsonArray() });
                                break;
                        }
                    }

                    break;

                case ToolResultMessage tr:
                    arr.Add(new JsonObject
                    {
                        ["type"] = "function_call_output",
                        ["call_id"] = tr.ToolUseId,
                        ["output"] = tr.Output,
                    });
                    break;
            }
        }

        return arr;
    }

    private static JsonArray BuildTools(IReadOnlyList<ITool> tools, ToolNames names)
    {
        var arr = new JsonArray();
        foreach (var t in tools)
        {
            arr.Add(new JsonObject
            {
                ["type"] = "function",
                ["name"] = names.Safe(t.Name),
                ["description"] = t.Description,
                ["parameters"] = JsonNode.Parse(t.InputSchema.GetRawText()),
            });
        }

        return arr;
    }

    private static void ReadUsage(JsonElement u, ref int input, ref int output, ref int cacheRead)
    {
        if (Int(u, "input_tokens") is { } i) input = i;
        if (Int(u, "output_tokens") is { } o) output = o;
        if (u.TryGetProperty("input_tokens_details", out var d) && d.ValueKind == JsonValueKind.Object && Int(d, "cached_tokens") is { } c)
        {
            cacheRead = c;
        }
    }

    private static string? ResolveEffort()
    {
        var effort = (Environment.GetEnvironmentVariable("MOAI_REASONING_EFFORT")
                      ?? Environment.GetEnvironmentVariable("MOAI_EFFORT"))?.Trim().ToLowerInvariant();
        return effort is "minimal" or "low" or "medium" or "high" or "xhigh" ? effort : "medium";
    }

    private bool IsRejected(string field)
    {
        lock (_rejected)
        {
            return _rejected.Contains(field);
        }
    }

    private string? DropRejectedField(JsonObject body, string errorBody)
    {
        foreach (var field in OptionalFields)
        {
            if (body.ContainsKey(field) && errorBody.Contains(field, StringComparison.OrdinalIgnoreCase))
            {
                body.Remove(field);
                lock (_rejected)
                {
                    _rejected.Add(field);
                }

                return field;
            }
        }

        return null;
    }

    private static string? Str(JsonElement e, string name)
        => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString()
            : null;

    private static int? Int(JsonElement e, string name)
        => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n)
            ? n
            : null;

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max] + "…";

    private sealed class ToolCallBuilder
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
        public StringBuilder Args { get; } = new();

        public static ToolCallBuilder Start(JsonElement item) => new()
        {
            Id = Str(item, "call_id") ?? "",
            Name = Str(item, "name") ?? "",
        };
    }
}
