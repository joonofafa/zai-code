using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace MoaiCode.Providers;

/// <summary>
/// Claude 구독(Claude Code 와 같은 OAuth 클라이언트)으로 Messages API 를 쓰기 위한 토큰 계산·교환.
/// 상수는 Claude Code 2.1.332 바이너리에서 확인했다(CLIENT_ID·authorize/token URL·S256·beta). 공개 문서가 아니라
/// 바뀔 수 있으니 — 로그인이 4xx 로 실패하면 먼저 이 값을 의심한다.
/// </summary>
public static class ClaudeOAuth
{
    public const string ClientId = "9d1c250a-e61b-44d9-88ed-5944d1962f5e";
    public const string AuthorizeUrl = "https://platform.claude.com/oauth/authorize";
    public const string TokenUrl = "https://platform.claude.com/v1/oauth/token";

    /// <summary>코드를 붙여넣는 방식의 콜백 주소. Claude Code 의 MANUAL_REDIRECT_URL 과 같다.</summary>
    public const string ManualRedirectUrl = "https://platform.claude.com/oauth/code/callback";

    /// <summary>구독 토큰으로 Messages API 를 호출할 때 필요한 beta.</summary>
    public const string OauthBeta = "oauth-2025-04-20";

    /// <summary>Claude Code 기본 scopes.</summary>
    public const string DefaultScopes = "user:profile user:sessions:claude_code";

    /// <summary>만료 이 전에 갱신을 시작하는 여유.</summary>
    private static readonly TimeSpan RefreshMargin = TimeSpan.FromMinutes(5);

    /// <summary>PKCE 쌍. verifier 는 교환 때까지 보관한다.</summary>
    public sealed record Pkce(string Verifier, string Challenge);

    /// <summary>토큰 교환·갱신 응답. expiresAt 는 밀리초 epoch.</summary>
    public sealed record Tokens(string AccessToken, string RefreshToken, long ExpiresAt);

    public static Pkce NewPkce()
    {
        var verifier = Base64Url(RandomNumberGenerator.GetBytes(32));
        return new Pkce(verifier, Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier))));
    }

    /// <summary>state — 요청을 가로채 다른 코드를 갖다 붙이는 공격을 막는 난수.</summary>
    public static string NewState() => Base64Url(RandomNumberGenerator.GetBytes(16));

    /// <summary>브라우저로 열어 로그인하는 주소. 로그인이 끝나면 화면에 코드가 표시된다.</summary>
    public static string BuildAuthorizeUrl(Pkce pkce, string state) =>
        AuthorizeUrl + "?code=true" +
        "&client_id=" + Uri.EscapeDataString(ClientId) +
        "&response_type=code" +
        "&redirect_uri=" + Uri.EscapeDataString(ManualRedirectUrl) +
        "&scopes=" + Uri.EscapeDataString(DefaultScopes) +
        "&code_challenge=" + Uri.EscapeDataString(pkce.Challenge) +
        "&code_challenge_method=S256" +
        "&state=" + Uri.EscapeDataString(state);

    public static bool IsExpired(long expiresAtMs, DateTimeOffset? now = null)
        => DateTimeOffset.FromUnixTimeMilliseconds(expiresAtMs) - (now ?? DateTimeOffset.UtcNow) <= RefreshMargin;

    /// <summary>로그인 코드로 첫 토큰을 받는다.</summary>
    public static Task<Tokens> ExchangeAsync(HttpClient http, string code, Pkce pkce, CancellationToken ct)
        => PostAsync(http, new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code",
            ["code"] = code,
            ["redirect_uri"] = ManualRedirectUrl,
            ["code_verifier"] = pkce.Verifier,
            ["client_id"] = ClientId,
        }, ct);

    /// <summary>refresh token 으로 액세스 토큰을 새로 받는다. Claude Code 와 같이 scope 도 함께 보낸다.</summary>
    public static Task<Tokens> RefreshAsync(HttpClient http, string refreshToken, CancellationToken ct)
        => PostAsync(http, new Dictionary<string, string>
        {
            ["grant_type"] = "refresh_token",
            ["client_id"] = ClientId,
            ["refresh_token"] = refreshToken,
            ["scope"] = DefaultScopes,
        }, ct);

    /// <summary>Messages API 요청에 구독 토큰 인증 헤더(Authorization·x-app)를 단다. anthropic-version·beta 는 호출자가 합쳐 담는다.</summary>
    public static void AddAuth(HttpRequestMessage req, string accessToken)
    {
        req.Headers.TryAddWithoutValidation("Authorization", "Bearer " + accessToken);
        req.Headers.TryAddWithoutValidation("x-app", "cli");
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

    /// <summary>토큰 응답 JSON → Tokens. expires_in 은 초.</summary>
    public static Tokens ParseTokens(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var r = doc.RootElement;
        var access = Str(r, "access_token") ?? throw new JsonException("access_token missing");
        var refresh = Str(r, "refresh_token") ?? throw new JsonException("refresh_token missing");
        var expiresIn = 3600L;
        if (r.TryGetProperty("expires_in", out var e) && e.ValueKind == JsonValueKind.Number && e.TryGetInt64(out var secs))
        {
            expiresIn = secs;
        }

        return new Tokens(access, refresh, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + expiresIn * 1000);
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
