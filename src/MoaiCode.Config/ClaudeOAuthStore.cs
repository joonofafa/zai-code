using System.Text.Json;
using MoaiCode.Core;
using MoaiCode.Localization;
using MoaiCode.Providers;

namespace MoaiCode.Config;

/// <summary>
/// Claude 구독(OAuth) 토큰의 저장·갱신. 토큰 묶음은 credentials.json(0600) 의 <see cref="CredentialKey"/> 항목에
/// JSON 으로 두고, 요청마다 유효한 액세스 토큰을 돌려준다(만료 임박이면 refresh 로 갱신해 되저장).
/// <see cref="ProviderFactory.ClaudeAccessTokenProvider"/> 에 <see cref="AccessTokenProvider"/> 를 걸어 쓴다.
/// </summary>
public sealed class ClaudeOAuthStore(ICredentialStore credentials, HttpClient? http = null)
{
    /// <summary>credentials.json 항목 이름. API 키(ANTHROPIC_API_KEY) 와는 따로 둔다.</summary>
    public const string CredentialKey = "CLAUDE_OAUTH";

    private static readonly HttpClient SharedHttp = new() { Timeout = TimeSpan.FromSeconds(30) };
    private readonly HttpClient _http = http ?? SharedHttp;
    private readonly SemaphoreSlim _gate = new(1, 1);

    /// <summary>저장된 토큰. 없으면 null.</summary>
    public ClaudeOAuth.Tokens? Load()
    {
        var raw = credentials.Get(CredentialKey);
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        try
        {
            var t = JsonSerializer.Deserialize<Saved>(raw);
            return t is null || string.IsNullOrEmpty(t.AccessToken) || string.IsNullOrEmpty(t.RefreshToken)
                ? null
                : new ClaudeOAuth.Tokens(t.AccessToken, t.RefreshToken, t.ExpiresAt);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public bool IsLoggedIn => Load() is not null;

    /// <summary>로그인 코드를 토큰으로 바꿔 저장한다. 실패하면 예외(이유는 메시지).</summary>
    public async Task<ClaudeOAuth.Tokens> LoginAsync(string code, ClaudeOAuth.Pkce pkce, CancellationToken ct)
    {
        var tokens = await ClaudeOAuth.ExchangeAsync(_http, code.Trim(), pkce, ct).ConfigureAwait(false);
        Save(tokens);
        return tokens;
    }

    public void Logout() => credentials.Set(CredentialKey, "");

    /// <summary>
    /// 요청에 쓸 액세스 토큰. 만료 임박(또는 forceRefresh)이면 갱신해 되저장한다. 로그인 안 했으면 null.
    /// 갱신에 실패하면(리프레시 토큰 만료 등) 저장값을 지우고 예외를 올린다 — 다시 로그인해야 한다.
    /// </summary>
    public async Task<string?> AccessTokenProvider(bool forceRefresh, CancellationToken ct)
    {
        var current = Load();
        if (current is null)
        {
            return null;
        }

        if (!forceRefresh && !ClaudeOAuth.IsExpired(current.ExpiresAt))
        {
            return current.AccessToken;
        }

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // 다른 요청이 먼저 갱신했을 수 있다 — 다시 읽고 그래도 필요할 때만 간다.
            current = Load();
            if (current is null)
            {
                return null;
            }

            if (!forceRefresh && !ClaudeOAuth.IsExpired(current.ExpiresAt))
            {
                return current.AccessToken;
            }

            var fresh = await ClaudeOAuth.RefreshAsync(_http, current.RefreshToken, ct).ConfigureAwait(false);
            Save(fresh);
            return fresh.AccessToken;
        }
        catch (ProviderException ex) when (ex.StatusCode is 400 or 401 or 403)
        {
            Logout();
            throw new ProviderException(L10n.Get("providers.claudeOAuth.refreshFailed", ex.Message), ErrorCategory.AuthInvalid, ex);
        }
        finally
        {
            _gate.Release();
        }
    }

    private void Save(ClaudeOAuth.Tokens t)
        => credentials.Set(CredentialKey, JsonSerializer.Serialize(new Saved(t.AccessToken, t.RefreshToken, t.ExpiresAt)));

    private sealed record Saved(string AccessToken, string RefreshToken, long ExpiresAt);
}
