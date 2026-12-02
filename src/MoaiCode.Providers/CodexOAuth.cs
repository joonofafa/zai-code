using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace MoaiCode.Providers;

/// <summary>
/// ChatGPT 구독(Codex CLI 와 같은 OAuth 클라이언트)으로 Responses API 를 쓰기 위한 토큰 계산·교환.
/// 상수는 Codex CLI 0.172.0 바이너리에서 확인했다(CLIENT_ID·authorize/token URL·S256·scopes·콜백 포트). 공개 문서가
/// 아니라 바뀔 수 있으니 — 로그인이 4xx 로 실패하면 먼저 이 값을 의심한다.
/// </summary>
public static class CodexOAuth
{
    public const string ClientId = "app_EMoamEEZ73f0CkXaXp7hran";
    public const string AuthorizeUrl = "https://auth.openai.com/oauth/authorize";
    public const string TokenUrl = "https://auth.openai.com/oauth/token";

    /// <summary>Codex CLI 의 기본 로그인 콜백. 로컬 리스너가 코드를 받아야 한다(붙여넣기 방식이 아니다).</summary>
    public const string RedirectUrl = "http://localhost:1455/auth/callback";

    /// <summary>Codex CLI 기본 scopes.</summary>
    public const string DefaultScopes = "openid profile email offline_access";

    /// <summary>만료 이 전에 갱신을 시작하는 여유.</summary>
    private static readonly TimeSpan RefreshMargin = TimeSpan.FromMinutes(5);

    /// <summary>PKCE 쌍. verifier 는 교환 때까지 보관한다.</summary>
    public sealed record Pkce(string Verifier, string Challenge);

    /// <summary>토큰 교환·갱신 응답. expiresAt 는 밀리초 epoch. accountId 는 요청 헤더 chatgpt-account-id 값.</summary>
    public sealed record Tokens(string AccessToken, string RefreshToken, long ExpiresAt, string? AccountId);

    public static Pkce NewPkce()
    {
        var verifier = Base64Url(RandomNumberGenerator.GetBytes(32));
        return new Pkce(verifier, Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier))));
    }

    /// <summary>state — 요청을 가로채 다른 코드를 갖다 붙이는 공격을 막는 난수.</summary>
    public static string NewState() => Base64Url(RandomNumberGenerator.GetBytes(16));

    /// <summary>브라우저로 열어 로그인하는 주소. 로그인이 끝나면 redirect_uri 로 코드가 돌아온다.</summary>
    public static string BuildAuthorizeUrl(Pkce pkce, string state) =>
        AuthorizeUrl + "?" +
        "response_type=code" +
        "&client_id=" + Uri.EscapeDataString(ClientId) +
        "&redirect_uri=" + Uri.EscapeDataString(RedirectUrl) +
        "&scope=" + Uri.EscapeDataString(DefaultScopes) +
        "&code_challenge=" + Uri.EscapeDataString(pkce.Challenge) +
        "&code_challenge_method=S256" +
        "&id_token_add_organizations=true" +
        "&codex_cli_simplified_flow=true" +
        "&state=" + Uri.EscapeDataString(state);

    public static bool IsExpired(long expiresAtMs, DateTimeOffset? now = null)
        => DateTimeOffset.FromUnixTimeMilliseconds(expiresAtMs) - (now ?? DateTimeOffset.UtcNow) <= RefreshMargin;

    /// <summary>로그인 코드로 첫 토큰을 받는다. public client 라 secret 은 없다.</summary>
    public static Task<Tokens> ExchangeAsync(HttpClient http, string code, Pkce pkce, CancellationToken ct)
        => PostAsync(http, new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code",
            ["code"] = code,
            ["redirect_uri"] = RedirectUrl,
            ["code_verifier"] = pkce.Verifier,
            ["client_id"] = ClientId,
        }, ct);

    /// <summary>refresh token 으로 액세스 토큰을 새로 받는다. Codex CLI 와 같이 scope 도 함께 보낸다.</summary>
    public static Task<Tokens> RefreshAsync(HttpClient http, string refreshToken, CancellationToken ct)
        => PostAsync(http, new Dictionary<string, string>
        {
            ["grant_type"] = "refresh_token",
            ["client_id"] = ClientId,
            ["refresh_token"] = refreshToken,
            ["scope"] = DefaultScopes,
        }, ct);

    /// <summary>Responses API 요청에 구독 토큰 인증 헤더를 단다. account_id 는 토큰 응답에 있을 때만 보낸다(빈 헤더는 거절된다).</summary>
    public static void AddAuth(HttpRequestMessage req, string accessToken, string? accountId)
    {
        req.Headers.TryAddWithoutValidation("Authorization", "Bearer " + accessToken);
        if (!string.IsNullOrEmpty(accountId))
        {
            req.Headers.TryAddWithoutValidation("chatgpt-account-id", accountId);
        }

        req.Headers.TryAddWithoutValidation("originator", "codex_cli_rs");
        req.Headers.TryAddWithoutValidation("User-Agent", "codex_cli_rs/0.172.0");
        req.Headers.TryAddWithoutValidation("OpenAI-Beta", "responses=experimental");
    }

    private static async Task<Tokens> PostAsync(HttpClient http, Dictionary<string, string> form, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, TokenUrl)
        {
            Content = new FormUrlEncodedContent(form),
        };
        using var resp = await http.SendAsync(req, ct).ConfigureAwait(false);
        var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
        {
            throw new ProviderException((int)resp.StatusCode, ParseError(body) ?? $"HTTP {(int)resp.StatusCode}");
        }

        return ParseTokens(body);
    }

    /// <summary>토큰 응답 JSON → Tokens. expires_in 은 초. account_id 는 Codex CLI auth.json 의 tokens.account_id 와 같은 값이다.</summary>
    public static Tokens ParseTokens(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var r = doc.RootElement;
        var access = Str(r, "access_token") ?? throw new JsonException("access_token missing");
        var refresh = Str(r, "refresh_token") ?? throw new JsonException("refresh_token missing");
        long expiresIn = 3600;
        if (r.TryGetProperty("expires_in", out var e) && e.ValueKind == JsonValueKind.Number && e.TryGetInt64(out var secs))
        {
            expiresIn = secs;
        }

        return new Tokens(access, refresh, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + expiresIn * 1000, Str(r, "account_id"));
    }

    private static string? ParseError(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            var r = doc.RootElement;
            return Str(r, "error_description") ?? Str(r, "message") ?? Str(r, "error");
        }
        catch (JsonException)
        {
            return body.Length <= 200 ? body : body[..200] + "…";
        }
    }

    private static string? Str(JsonElement e, string name)
        => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString()
            : null;

    private static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
