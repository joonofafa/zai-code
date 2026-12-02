using System.Net;
using System.Text;
using System.Text.Json;
using MoaiCode.Config;
using MoaiCode.Core.Agent;
using MoaiCode.Core.Messages;
using MoaiCode.Localization;
using MoaiCode.Providers;
using MoaiCode.Providers.Anthropic;
using Xunit;

namespace MoaiCode.Core.Tests;

/// <summary>Claude 구독(OAuth) 로그인 — PKCE·토큰 교환·저장·갱신, 그리고 Messages API 의 Bearer 인증.</summary>
[Collection("EnvMutating")]
public sealed class ClaudeOAuthTests
{
    private const string TokenJson = """{"access_token":"at_1","refresh_token":"rt_1","expires_in":3600}""";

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

    private static readonly string TextTurn =
        "event: message_start\ndata: {\"type\":\"message_start\",\"message\":{\"id\":\"msg_1\",\"usage\":{\"input_tokens\":1,\"output_tokens\":1}}}\n\n" +
        "event: content_block_start\ndata: {\"type\":\"content_block_start\",\"index\":0,\"content_block\":{\"type\":\"text\",\"text\":\"\"}}\n\n" +
        "event: content_block_delta\ndata: {\"type\":\"content_block_delta\",\"index\":0,\"delta\":{\"type\":\"text_delta\",\"text\":\"hi\"}}\n\n" +
        "event: content_block_stop\ndata: {\"type\":\"content_block_stop\",\"index\":0}\n\n" +
        "event: message_delta\ndata: {\"type\":\"message_delta\",\"delta\":{\"stop_reason\":\"end_turn\"},\"usage\":{\"output_tokens\":1}}\n\n" +
        "event: message_stop\ndata: {\"type\":\"message_stop\"}\n\n";

    [Fact]
    public void Pkce_challenge_is_S256_of_the_verifier_and_the_authorize_url_carries_it()
    {
        var pkce = ClaudeOAuth.NewPkce();
        var expected = Convert.ToBase64String(System.Security.Cryptography.SHA256.HashData(Encoding.ASCII.GetBytes(pkce.Verifier)))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');
        Assert.Equal(expected, pkce.Challenge);
        Assert.DoesNotContain("+", pkce.Challenge);
        Assert.DoesNotContain("=", pkce.Challenge);

        var url = ClaudeOAuth.BuildAuthorizeUrl(pkce, "st");
        Assert.StartsWith(ClaudeOAuth.AuthorizeUrl + "?", url);
        Assert.Contains("code_challenge_method=S256", url);
        Assert.Contains("code_challenge=" + Uri.EscapeDataString(pkce.Challenge), url);
        Assert.Contains("state=st", url);
        Assert.Contains("client_id=" + Uri.EscapeDataString(ClaudeOAuth.ClientId), url);
    }

    [Fact]
    public async Task Exchange_sends_the_verifier_and_parses_tokens()
    {
        var http = new ScriptedHandler((HttpStatusCode.OK, TokenJson));
        var pkce = ClaudeOAuth.NewPkce();

        var tokens = await ClaudeOAuth.ExchangeAsync(new HttpClient(http), "code#1", pkce, default);

        Assert.Equal("at_1", tokens.AccessToken);
        Assert.Equal("rt_1", tokens.RefreshToken);
        Assert.True(tokens.ExpiresAt > DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + 3_000_000);

        var req = Assert.Single(http.Requests);
        Assert.Equal(ClaudeOAuth.TokenUrl, req.Req.RequestUri!.ToString());
        var form = req.Body.Split('&').Select(p => p.Split('=', 2)).ToDictionary(p => p[0], p => Uri.UnescapeDataString(p[1]));
        Assert.Equal("authorization_code", form["grant_type"]);
        Assert.Equal("code#1", form["code"]);
        Assert.Equal(pkce.Verifier, form["code_verifier"]);
        Assert.Equal(ClaudeOAuth.ManualRedirectUrl, form["redirect_uri"]);
        Assert.Equal(ClaudeOAuth.ClientId, form["client_id"]);
        Assert.False(form.ContainsKey("client_secret"));
    }

    [Fact]
    public void Expired_is_true_inside_the_refresh_margin()
    {
        var now = DateTimeOffset.FromUnixTimeMilliseconds(1_700_000_000_000);
        Assert.False(ClaudeOAuth.IsExpired(now.AddHours(1).ToUnixTimeMilliseconds(), now));
        Assert.True(ClaudeOAuth.IsExpired(now.AddMinutes(4).ToUnixTimeMilliseconds(), now));
        Assert.True(ClaudeOAuth.IsExpired(now.AddMinutes(-1).ToUnixTimeMilliseconds(), now));
    }

    [Fact]
    public async Task Messages_request_uses_bearer_instead_of_x_api_key_and_retries_once_on_401()
    {
        var h = new ScriptedHandler((HttpStatusCode.Unauthorized, """{"type":"error","error":{"type":"authentication_error","message":"expired"}}"""), (HttpStatusCode.OK, TextTurn));
        var asked = new List<bool>();
        var model = new AnthropicChatModel(
            new HttpClient(h), "https://api.anthropic.com/v1", "oauth", "claude-x",
            (force, _) => { asked.Add(force); return Task.FromResult<string?>(force ? "at_2" : "at_1"); });
        Assert.True(model.UsesOAuth);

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
            Assert.Equal("Bearer", r.Req.Headers.Authorization!.Scheme);
            Assert.False(r.Req.Headers.Contains("x-api-key"));
            Assert.Equal("cli", Assert.Single(r.Req.Headers.GetValues("x-app")));
            Assert.Contains(ClaudeOAuth.OauthBeta, Assert.Single(r.Req.Headers.GetValues("anthropic-beta")));
        });
        Assert.Equal("at_1", h.Requests[0].Req.Headers.Authorization!.Parameter);
        Assert.Equal("at_2", h.Requests[1].Req.Headers.Authorization!.Parameter);
    }

    [Fact]
    public async Task Api_key_mode_never_calls_the_token_provider()
    {
        var h = new ScriptedHandler((HttpStatusCode.OK, TextTurn));
        var model = new AnthropicChatModel(new HttpClient(h), "https://api.anthropic.com/v1", "sk-ant-test", "claude-x");
        Assert.False(model.UsesOAuth);

        await foreach (var _ in model.StreamAsync([new UserMessage("hi")], [], default)) { }

        var req = Assert.Single(h.Requests).Req;
        Assert.Equal("sk-ant-test", Assert.Single(req.Headers.GetValues("x-api-key")));
        Assert.Null(req.Headers.Authorization);
    }

    [Fact]
    public async Task Store_returns_a_fresh_token_and_refreshes_a_stale_one()
    {
        var h = new ScriptedHandler((HttpStatusCode.OK, """{"access_token":"at_2","refresh_token":"rt_2","expires_in":3600}"""));
        var creds = new MemoryCredentials();
        var store = new ClaudeOAuthStore(creds, new HttpClient(h));
        var tokens = ClaudeOAuth.ParseTokens(TokenJson);
        Assert.NotNull(tokens);

        // 만료된 토큰을 저장해 두면 → refresh 호출 → 새 토큰 되저장.
        creds.Set(ClaudeOAuthStore.CredentialKey, JsonSerializer.Serialize(new { AccessToken = "at_1", RefreshToken = "rt_1", ExpiresAt = 1 }));
        Assert.True(store.IsLoggedIn);
        Assert.Equal("at_2", await store.AccessTokenProvider(false, default));

        var req = Assert.Single(h.Requests);
        var form = req.Body.Split('&').Select(p => p.Split('=', 2)).ToDictionary(p => p[0], p => Uri.UnescapeDataString(p[1]));
        Assert.Equal("refresh_token", form["grant_type"]);
        Assert.Equal("rt_1", form["refresh_token"]);
        Assert.Equal(ClaudeOAuth.ClientId, form["client_id"]);

        // 갱신된 토큰이 유효하면 refresh 없이 그대로 돌려준다.
        Assert.Equal("at_2", await store.AccessTokenProvider(false, default));
        Assert.Single(h.Requests);

        // forceRefresh 면 유효해도 갱신한다.
        Assert.Equal("at_2", await store.AccessTokenProvider(true, default));
        Assert.Equal(2, h.Requests.Count);
    }

    [Fact]
    public async Task Store_clears_the_login_when_the_refresh_token_is_rejected()
    {
        var h = new ScriptedHandler((HttpStatusCode.BadRequest, """{"error_description":"refresh token expired"}"""));
        var creds = new MemoryCredentials();
        var store = new ClaudeOAuthStore(creds, new HttpClient(h));
        creds.Set(ClaudeOAuthStore.CredentialKey, JsonSerializer.Serialize(new { AccessToken = "at_1", RefreshToken = "rt_1", ExpiresAt = 1 }));

        var ex = await Assert.ThrowsAsync<ProviderException>(() => store.AccessTokenProvider(false, default));

        Assert.Equal(ErrorCategory.AuthInvalid, ex.Category);
        Assert.Contains("refresh token expired", ex.Message);
        Assert.False(store.IsLoggedIn);
    }

    [Fact]
    public async Task Store_login_saves_tokens_and_logout_clears_them()
    {
        var h = new ScriptedHandler((HttpStatusCode.OK, TokenJson));
        var creds = new MemoryCredentials();
        var store = new ClaudeOAuthStore(creds, new HttpClient(h));
        Assert.False(store.IsLoggedIn);
        Assert.Null(await store.AccessTokenProvider(false, default));

        await store.LoginAsync(" code#1 ", ClaudeOAuth.NewPkce(), default);

        Assert.True(store.IsLoggedIn);
        Assert.Equal("at_1", store.Load()!.AccessToken);
        Assert.Equal("at_1", await store.AccessTokenProvider(false, default));

        store.Logout();
        Assert.False(store.IsLoggedIn);
    }

    [Fact]
    public void AddAuth_sets_bearer_and_x_app_only()
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, "https://api.anthropic.com/v1/messages");
        ClaudeOAuth.AddAuth(req, "tok");
        Assert.Equal("Bearer", req.Headers.Authorization!.Scheme);
        Assert.Equal("tok", req.Headers.Authorization!.Parameter);
        Assert.Equal("cli", Assert.Single(req.Headers.GetValues("x-app")));
        Assert.False(req.Headers.Contains("anthropic-beta"));
    }
}
