using System.Net;
using System.Text;
using System.Text.Json;
using MoaiCode.Config;
using MoaiCode.Core.Agent;
using MoaiCode.Core.Messages;
using MoaiCode.Core.Tools;
using MoaiCode.Localization;
using MoaiCode.Providers;
using MoaiCode.Providers.OpenAi;
using Xunit;

namespace MoaiCode.Core.Tests;

/// <summary>ChatGPT subscription (Codex OAuth) — PKCE, token exchange, store refresh, and Responses API auth.</summary>
[Collection("EnvMutating")]
public sealed class CodexOAuthTests
{
    private const string TokenJson = """{"access_token":"at_1","refresh_token":"rt_1","expires_in":3600,"account_id":"acc_1"}""";

    private sealed class ScriptedHandler(params (HttpStatusCode Status, string Body)[] replies) : HttpMessageHandler
    {
        private int _next;
        public List<(string Body, HttpRequestMessage Req)> Requests { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Add((request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct), request));
            var (status, body) = replies[Math.Min(_next++, replies.Length - 1)];
            var resp = new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8) };
            if (status == HttpStatusCode.OK && body.StartsWith("event:"))
            {
                resp.Content.Headers.ContentType = new("text/event-stream");
            }

            return resp;
        }
    }

    private sealed class MemoryCredentials : ICredentialStore
    {
        private readonly Dictionary<string, string> _map = new();

        public string? Get(string key) => _map.TryGetValue(key, out var v) ? v : null;
        public void Set(string key, string value) => _map[key] = value;
        public IReadOnlyList<string> Keys() => _map.Keys.ToList();
    }

    private const string TextTurn =
        "event: response.output_text.delta\ndata: {\"type\":\"response.output_text.delta\",\"delta\":\"hi\"}\n\n" +
        "event: response.completed\ndata: {\"type\":\"response.completed\",\"response\":{\"status\":\"completed\",\"usage\":{\"input_tokens\":3,\"output_tokens\":1,\"input_tokens_details\":{\"cached_tokens\":2}}}}\n\n";

    private const string ToolTurn =
        "event: response.output_item.added\ndata: {\"type\":\"response.output_item.added\",\"output_index\":0,\"item\":{\"type\":\"function_call\",\"call_id\":\"call_1\",\"name\":\"read_file\"}}\n\n" +
        "event: response.function_call_arguments.delta\ndata: {\"type\":\"response.function_call_arguments.delta\",\"output_index\":0,\"delta\":\"{\\\"path\\\":\"}\n\n" +
        "event: response.function_call_arguments.delta\ndata: {\"type\":\"response.function_call_arguments.delta\",\"output_index\":0,\"delta\":\"\\\"a.txt\\\"}\"}\n\n" +
        "event: response.function_call_arguments.done\ndata: {\"type\":\"response.function_call_arguments.done\",\"output_index\":0,\"arguments\":\"{\\\"path\\\":\\\"a.txt\\\"}\"}\n\n" +
        "event: response.completed\ndata: {\"type\":\"response.completed\",\"response\":{\"status\":\"completed\",\"usage\":{\"input_tokens\":5,\"output_tokens\":2}}}\n\n";

    [Fact]
    public void Pkce_challenge_is_S256_of_the_verifier_and_the_authorize_url_carries_it()
    {
        var pkce = CodexOAuth.NewPkce();
        var expected = Convert.ToBase64String(System.Security.Cryptography.SHA256.HashData(Encoding.ASCII.GetBytes(pkce.Verifier)))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');
        Assert.Equal(expected, pkce.Challenge);
        Assert.DoesNotContain("=", pkce.Challenge);

        var url = CodexOAuth.BuildAuthorizeUrl(pkce, "st");
        Assert.StartsWith(CodexOAuth.AuthorizeUrl + "?", url);
        Assert.Contains("response_type=code", url);
        Assert.Contains("code_challenge_method=S256", url);
        Assert.Contains("code_challenge=" + Uri.EscapeDataString(pkce.Challenge), url);
        Assert.Contains("state=st", url);
        Assert.Contains("client_id=" + Uri.EscapeDataString(CodexOAuth.ClientId), url);
        Assert.Contains("redirect_uri=" + Uri.EscapeDataString(CodexOAuth.RedirectUrl), url);
        Assert.Contains("scope=" + Uri.EscapeDataString(CodexOAuth.DefaultScopes), url);
    }

    [Fact]
    public async Task Exchange_sends_the_verifier_and_parses_account_id()
    {
        var http = new ScriptedHandler((HttpStatusCode.OK, TokenJson));
        var pkce = CodexOAuth.NewPkce();

        var tokens = await CodexOAuth.ExchangeAsync(new HttpClient(http), "code#1", pkce, default);

        Assert.Equal("at_1", tokens.AccessToken);
        Assert.Equal("rt_1", tokens.RefreshToken);
        Assert.Equal("acc_1", tokens.AccountId);
        Assert.True(tokens.ExpiresAt > DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + 3_000_000);

        var req = Assert.Single(http.Requests);
        Assert.Equal(CodexOAuth.TokenUrl, req.Req.RequestUri!.ToString());
        var form = Form(req.Body);
        Assert.Equal("authorization_code", form["grant_type"]);
        Assert.Equal("code#1", form["code"]);
        Assert.Equal(pkce.Verifier, form["code_verifier"]);
        Assert.Equal(CodexOAuth.RedirectUrl, form["redirect_uri"]);
        Assert.Equal(CodexOAuth.ClientId, form["client_id"]);
        Assert.False(form.ContainsKey("client_secret"));
    }

    [Fact]
    public async Task Refresh_sends_the_refresh_token_with_scopes()
    {
        var http = new ScriptedHandler((HttpStatusCode.OK, TokenJson));

        await CodexOAuth.RefreshAsync(new HttpClient(http), "rt_9", default);

        var req = Assert.Single(http.Requests);
        var form = Form(req.Body);
        Assert.Equal("refresh_token", form["grant_type"]);
        Assert.Equal("rt_9", form["refresh_token"]);
        Assert.Equal(CodexOAuth.ClientId, form["client_id"]);
        Assert.Equal(CodexOAuth.DefaultScopes, form["scope"]);
    }

    [Fact]
    public void ParseTokens_defaults_expires_in_and_tolerates_a_missing_account_id()
    {
        var t = CodexOAuth.ParseTokens("""{"access_token":"a","refresh_token":"r"}""");
        Assert.Null(t.AccountId);
        Assert.True(t.ExpiresAt > DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + 3_500_000);

        Assert.Throws<JsonException>(() => CodexOAuth.ParseTokens("""{"access_token":"a"}"""));
    }

    [Fact]
    public void Expired_is_true_inside_the_refresh_margin()
    {
        var now = DateTimeOffset.FromUnixTimeMilliseconds(1_700_000_000_000);
        Assert.False(CodexOAuth.IsExpired(now.AddHours(1).ToUnixTimeMilliseconds(), now));
        Assert.True(CodexOAuth.IsExpired(now.AddMinutes(4).ToUnixTimeMilliseconds(), now));
        Assert.True(CodexOAuth.IsExpired(now.AddMinutes(-1).ToUnixTimeMilliseconds(), now));
    }

    [Fact]
    public void AddAuth_sets_bearer_account_header_and_codex_originator()
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, CodexResponsesChatModel.ResponsesUrl);
        CodexOAuth.AddAuth(req, "tok", "acc_1");
        Assert.Equal("Bearer", req.Headers.Authorization!.Scheme);
        Assert.Equal("tok", req.Headers.Authorization!.Parameter);
        Assert.Equal("acc_1", Assert.Single(req.Headers.GetValues("chatgpt-account-id")));
        Assert.Equal("codex_cli_rs", Assert.Single(req.Headers.GetValues("originator")));

        using var noAccount = new HttpRequestMessage(HttpMethod.Post, CodexResponsesChatModel.ResponsesUrl);
        CodexOAuth.AddAuth(noAccount, "tok", null);
        Assert.False(noAccount.Headers.Contains("chatgpt-account-id"));
    }

    [Fact]
    public async Task Responses_request_uses_subscription_auth_and_retries_once_on_401()
    {
        var h = new ScriptedHandler((HttpStatusCode.Unauthorized, """{"detail":"token expired"}"""), (HttpStatusCode.OK, TextTurn));
        var asked = new List<bool>();
        var model = new CodexResponsesChatModel(
            new HttpClient(h), "gpt-6.1-terra",
            (force, _) => { asked.Add(force); return Task.FromResult<CodexOAuth.Tokens?>(force ? NewTokens("at_2") : NewTokens("at_1")); });

        var events = new List<StreamEvent>();
        await foreach (var ev in model.StreamAsync([new UserMessage("hi")], [], default))
        {
            events.Add(ev);
        }

        Assert.Equal("hi", string.Concat(events.OfType<TextDelta>().Select(t => t.Text)));
        Assert.Equal([false, true], asked);

        Assert.Equal(2, h.Requests.Count);
        Assert.All(h.Requests, r =>
        {
            Assert.Equal(CodexResponsesChatModel.ResponsesUrl, r.Req.RequestUri!.ToString());
            Assert.Equal("Bearer", r.Req.Headers.Authorization!.Scheme);
            Assert.False(r.Req.Headers.Contains("api-key"));
            Assert.Equal("acc_1", Assert.Single(r.Req.Headers.GetValues("chatgpt-account-id")));
        });
        Assert.Equal("at_1", h.Requests[0].Req.Headers.Authorization!.Parameter);
        Assert.Equal("at_2", h.Requests[1].Req.Headers.Authorization!.Parameter);

        var done = events.OfType<TurnCompleted>().Single();
        Assert.Equal(3, done.Usage.InputTokens);
        Assert.Equal(1, done.Usage.OutputTokens);
        Assert.Equal(2, done.Usage.CacheReadTokens);
        Assert.Equal("end_turn", done.StopReason);
    }

    [Fact]
    public async Task Responses_request_builds_codex_input_and_emits_tool_calls()
    {
        var h = new ScriptedHandler((HttpStatusCode.OK, ToolTurn));
        var model = new CodexResponsesChatModel(new HttpClient(h), "gpt-6.1-terra", (_, _) => Task.FromResult<CodexOAuth.Tokens?>(NewTokens("at_1")));

        var events = new List<StreamEvent>();
        await foreach (var ev in model.StreamAsync(
            [new SystemMessage("sys"), new UserMessage("read it"), new ToolResultMessage("call_1", "contents", false)], [], default))
        {
            events.Add(ev);
        }

        using var doc = JsonDocument.Parse(Assert.Single(h.Requests).Body);
        var root = doc.RootElement;
        Assert.Equal("gpt-6.1-terra", root.GetProperty("model").GetString());
        Assert.Equal("sys", root.GetProperty("instructions").GetString());
        Assert.False(root.GetProperty("store").GetBoolean());
        Assert.True(root.GetProperty("stream").GetBoolean());
        // effort 는 MOAI_REASONING_EFFORT/MOAI_EFFORT 환경변수를 따른다(기본 medium).
        var effort = (Environment.GetEnvironmentVariable("MOAI_REASONING_EFFORT") ?? Environment.GetEnvironmentVariable("MOAI_EFFORT"))?.Trim().ToLowerInvariant();
        Assert.Equal(effort is "minimal" or "low" or "medium" or "high" or "xhigh" ? effort : "medium",
            root.GetProperty("reasoning").GetProperty("effort").GetString());

        var input = root.GetProperty("input").EnumerateArray().ToList();
        Assert.Equal("user", input[0].GetProperty("role").GetString());
        Assert.Equal("read it", input[0].GetProperty("content")[0].GetProperty("text").GetString());
        Assert.Equal("function_call_output", input[1].GetProperty("type").GetString());
        Assert.Equal("call_1", input[1].GetProperty("call_id").GetString());

        var call = events.OfType<ToolCallRequested>().Single();
        Assert.Equal("call_1", call.Block.Id);
        Assert.Equal("read_file", call.Block.Name);
        Assert.Equal("a.txt", call.Block.Input.GetProperty("path").GetString());
        Assert.Equal("tool_calls", events.OfType<TurnCompleted>().Single().StopReason);
    }

    [Fact]
    public async Task Responses_request_drops_a_rejected_optional_field_and_retries()
    {
        var h = new ScriptedHandler(
            (HttpStatusCode.BadRequest, """{"detail":"Unsupported value: 'text' does not support 'verbosity'"}"""),
            (HttpStatusCode.OK, TextTurn));
        var model = new CodexResponsesChatModel(new HttpClient(h), "gpt-6.1-terra", (_, _) => Task.FromResult<CodexOAuth.Tokens?>(NewTokens("at_1")));
        ITool tool = new StubTool();

        await foreach (var _ in model.StreamAsync([new UserMessage("hi")], [tool], default)) { }

        Assert.Equal(2, h.Requests.Count);
        Assert.True(JsonDocument.Parse(h.Requests[0].Body).RootElement.TryGetProperty("text", out _));
        Assert.False(JsonDocument.Parse(h.Requests[1].Body).RootElement.TryGetProperty("text", out _));
    }

    [Fact]
    public async Task Responses_request_throws_when_not_logged_in()
    {
        var h = new ScriptedHandler((HttpStatusCode.OK, TextTurn));
        var model = new CodexResponsesChatModel(new HttpClient(h), "gpt-6.1-terra", (_, _) => Task.FromResult<CodexOAuth.Tokens?>(null));

        var ex = await Assert.ThrowsAsync<ProviderException>(() => Drain(model.StreamAsync([new UserMessage("hi")], [], default)));

        Assert.Equal(ErrorCategory.AuthInvalid, ex.Category);
        Assert.Empty(h.Requests);
    }

    [Fact]
    public async Task ListModels_returns_slugs_and_sends_account_header()
    {
        var h = new ScriptedHandler((HttpStatusCode.OK, """[{"slug":"gpt-6.1-terra"},{"slug":"gpt-6.2-sol"},{"slug":"gpt-reserve","visibility":"hidden"}]"""));
        var model = new CodexResponsesChatModel(new HttpClient(h), "gpt-6.1-terra", (_, _) => Task.FromResult<CodexOAuth.Tokens?>(NewTokens("at_1")));

        var models = await model.ListModelsAsync(default);

        Assert.Equal(["gpt-6.1-terra", "gpt-6.2-sol", "gpt-reserve"], models);
        var req = Assert.Single(h.Requests).Req;
        Assert.Equal(CodexResponsesChatModel.ModelsUrl, req.RequestUri!.ToString());
        Assert.Equal(HttpMethod.Get, req.Method);
        Assert.Equal("acc_1", Assert.Single(req.Headers.GetValues("chatgpt-account-id")));
    }

    [Fact]
    public async Task Store_returns_a_fresh_token_and_refreshes_a_stale_one()
    {
        var h = new ScriptedHandler((HttpStatusCode.OK, TokenJson));
        var creds = new MemoryCredentials();
        var store = new CodexOAuthStore(creds, new HttpClient(h));

        creds.Set(CodexOAuthStore.CredentialKey, JsonSerializer.Serialize(new { AccessToken = "at_1", RefreshToken = "rt_1", ExpiresAt = 1 }));
        Assert.True(store.IsLoggedIn);
        var fresh = await store.TokensProvider(false, default);
        Assert.Equal("at_1", fresh!.AccessToken);
        Assert.Equal("acc_1", fresh.AccountId);

        var req = Assert.Single(h.Requests);
        var form = Form(req.Body);
        Assert.Equal("refresh_token", form["grant_type"]);
        Assert.Equal("rt_1", form["refresh_token"]);

        Assert.Equal("at_1", (await store.TokensProvider(false, default))!.AccessToken);
        Assert.Single(h.Requests);

        Assert.Equal("at_1", (await store.TokensProvider(true, default))!.AccessToken);
        Assert.Equal(2, h.Requests.Count);
    }

    [Fact]
    public async Task Store_keeps_account_id_when_the_refresh_response_omits_it()
    {
        var h = new ScriptedHandler((HttpStatusCode.OK, """{"access_token":"at_3","refresh_token":"rt_3","expires_in":3600}"""));
        var creds = new MemoryCredentials();
        var store = new CodexOAuthStore(creds, new HttpClient(h));
        creds.Set(CodexOAuthStore.CredentialKey, JsonSerializer.Serialize(new { AccessToken = "at_1", RefreshToken = "rt_1", ExpiresAt = 1, AccountId = "acc_keep" }));

        var fresh = await store.TokensProvider(false, default);

        Assert.Equal("acc_keep", fresh!.AccountId);
        Assert.Equal("acc_keep", store.Load()!.AccountId);
    }

    [Fact]
    public async Task Store_clears_the_login_when_the_refresh_token_is_rejected()
    {
        var h = new ScriptedHandler((HttpStatusCode.BadRequest, """{"error_description":"refresh token expired"}"""));
        var creds = new MemoryCredentials();
        var store = new CodexOAuthStore(creds, new HttpClient(h));
        creds.Set(CodexOAuthStore.CredentialKey, JsonSerializer.Serialize(new { AccessToken = "at_1", RefreshToken = "rt_1", ExpiresAt = 1 }));

        var ex = await Assert.ThrowsAsync<ProviderException>(() => store.TokensProvider(false, default));

        Assert.Equal(ErrorCategory.AuthInvalid, ex.Category);
        Assert.Contains("refresh token expired", ex.Message);
        Assert.False(store.IsLoggedIn);
    }

    [Fact]
    public async Task Store_login_saves_tokens_and_logout_clears_them()
    {
        var h = new ScriptedHandler((HttpStatusCode.OK, TokenJson));
        var creds = new MemoryCredentials();
        var store = new CodexOAuthStore(creds, new HttpClient(h));
        Assert.False(store.IsLoggedIn);
        Assert.Null(await store.TokensProvider(false, default));

        await store.LoginAsync(" code#1 ", CodexOAuth.NewPkce(), default);

        Assert.True(store.IsLoggedIn);
        Assert.Equal("at_1", store.Load()!.AccessToken);
        Assert.Equal("acc_1", store.Load()!.AccountId);
        Assert.Equal("at_1", (await store.TokensProvider(false, default))!.AccessToken);

        store.Logout();
        Assert.False(store.IsLoggedIn);
    }

    [Fact]
    public void ProviderFactory_builds_the_codex_model_only_when_the_token_provider_is_hooked()
    {
        var prior = ProviderFactory.CodexTokensProvider;
        try
        {
            ProviderFactory.CodexTokensProvider = null;
            ProviderFactory.Create(Profile(), out var echoDescription);
            Assert.StartsWith("EchoChatModel", echoDescription);
            Assert.Contains(L10n.Get("providers.codexOAuth.noProvider"), echoDescription);

            ProviderFactory.CodexTokensProvider = (_, _) => Task.FromResult<CodexOAuth.Tokens?>(NewTokens("at_1"));
            ProviderFactory.Create(Profile(), out var description);
            Assert.Equal("OpenAI · gpt-6.1-terra @ https://chatgpt.com/backend-api/codex/responses", description);
        }
        finally
        {
            ProviderFactory.CodexTokensProvider = prior;
        }
    }

    [Fact]
    public void ProviderResolver_marks_an_openai_profile_with_codexOAuth_as_usesCodexOAuth()
    {
        var settings = SettingsLoader.ApplyJson(Settings.Default, """{ "activeProvider": "openai", "providers": { "openai": { "model": "gpt-6.1-terra", "codexOAuth": true } } }""");
        var creds = new MemoryCredentials();
        creds.Set(CodexOAuthStore.CredentialKey, JsonSerializer.Serialize(new { AccessToken = "at_1", RefreshToken = "rt_1", ExpiresAt = 1 }));

        var resolved = ProviderResolver.Resolve(settings, creds);

        Assert.True(resolved.UsesCodexOAuth);
        Assert.Equal(CodexResponsesChatModel.ResponsesUrl, resolved.BaseUrl);
        Assert.Equal("gpt-6.1-terra", resolved.Model);
        Assert.True(resolved.IsUsable);

        creds.Set(CodexOAuthStore.CredentialKey, "");
        Assert.False(ProviderResolver.Resolve(settings, creds).UsesCodexOAuth);
    }

    private static CodexOAuth.Tokens NewTokens(string access)
        => new(access, "rt_1", DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeMilliseconds(), "acc_1");

    private static ProviderProfile Profile()
        => new(ProviderKind.OpenAI, CodexResponsesChatModel.ResponsesUrl, "oauth", "gpt-6.1-terra", null, 500_000, UsesCodexOAuth: true);

    // 폼 인코딩 디코딩 — '+' 는 공백(Uri.UnescapeDataString 은 안 푼다).
    private static Dictionary<string, string> Form(string body)
        => body.Split('&').Select(p => p.Split('=', 2))
            .ToDictionary(p => p[0], p => Uri.UnescapeDataString(p[1].Replace('+', ' ')), StringComparer.Ordinal);

    private static async Task Drain(IAsyncEnumerable<StreamEvent> events)
    {
        await foreach (var _ in events) { }
    }

    private sealed class StubTool : ITool
    {
        public string Name => "stub_tool";
        public string Description => "stub";
        public JsonElement InputSchema => JsonDocument.Parse("""{"type":"object","properties":{}}""").RootElement.Clone();
        public bool IsReadOnly => true;
        public bool IsConcurrencySafe => true;
        public IAsyncEnumerable<ToolProgress> ExecuteAsync(JsonElement input, ToolContext context, CancellationToken ct)
            => throw new NotSupportedException();
    }
}
