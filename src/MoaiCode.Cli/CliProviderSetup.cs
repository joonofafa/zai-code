using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using MoaiCode.Config;
using MoaiCode.Core;
using MoaiCode.Localization;
using MoaiCode.Providers;
using MoaiCode.Providers.OpenAi;
using MoaiCode.Tui.Commands;

namespace MoaiCode.Cli;

/// <summary>
/// /provider·/model 의 저장·교체 구현. 키는 credentials.json(0600)에 프로바이더별로, 선택값은 settings.json 의
/// providers.&lt;id&gt; 에 두고, 대화 모델은 <see cref="SwitchableChatModel"/> 의 안쪽만 바꿔 다음 요청부터 반영한다.
/// 모델 목록이 알려 준 컨텍스트 창은 고른 모델과 함께 저장하고 엔진에 바로 적용한다.
/// </summary>
/// <param name="applyContextWindow">엔진 컨텍스트 창 변경. 설정에 contextWindow 를 고정했으면 null(바꾸지 않음).</param>
/// <param name="fixedContextWindow">settings.json 최상위 contextWindow 로 고정한 값(없으면 null).</param>
internal sealed class CliProviderSetup(
    string workingDirectory, SwitchableChatModel model, ICredentialStore credentials, Action<int>? applyContextWindow = null,
    int? fixedContextWindow = null)
    : IProviderSetup
{
    // 마지막 모델 목록 조회가 알려 준 모델별 컨텍스트 창 — Apply·SetModel 이 고른 모델의 값을 찾는다.
    private IReadOnlyDictionary<string, int> _windows = new Dictionary<string, int>();

    private readonly ClaudeOAuthStore oauth = new(credentials);
    private readonly CodexOAuthStore codexOauth = new(credentials);

    // ChatGPT 구독 모델의 컨텍스트 창 — 구독자 모델 목록은 창 크기를 알려 주지 않아 Codex CLI 의 캐시(2026-12) 값으로 쓴다.
    private static readonly IReadOnlyDictionary<string, int> CodexContextWindows = new Dictionary<string, int>(StringComparer.Ordinal)
    {
        ["gpt-6.2-sol"] = 500_000, ["gpt-6.1-terra"] = 500_000, ["gpt-6.1-sol"] = 500_000,
        ["gpt-6.2-astra"] = 272_000, ["gpt-6-astra"] = 272_000, ["gpt-6-sol"] = 272_000, ["gpt-6-luna"] = 272_000,
        ["gpt-5.6-sol"] = 272_000, ["gpt-5.6-terra"] = 272_000, ["gpt-5.6-luna"] = 272_000,
    };

    public ProviderProfile Current => ActiveProvider.Current;

    public int? FixedContextWindow => fixedContextWindow;

    public int? ListedContextWindow(string modelId) => WindowOf(modelId);

    public ProviderProfile Effective(ProviderKind kind)
        => kind == Current.Kind
            ? Current
            : ProviderResolver.Resolve(
                SettingsLoader.Load(workingDirectory) with { ActiveProvider = ProviderCatalog.Id(kind) }, credentials);

    public bool HasStoredKey(ProviderKind kind)
        => !string.IsNullOrEmpty(credentials.Get(ProviderCatalog.KeyName(kind)));

    public bool HasClaudeOAuth => oauth.IsLoggedIn;

    public bool HasCodexOAuth => codexOauth.IsLoggedIn;

    /// <summary>
    /// ChatGPT 구독 로그인. Codex 콜백은 localhost:1455 고정이라 로컬 HttpListener 로 받는다(코드 붙여넣기 불가).
    /// 리스너는 다른 Codex 인스턴스가 이미 쓰고 있을 수 있다 — 그때는 실패 메시지로 돌아간다.
    /// </summary>
    public async Task<string> LoginCodexAsync(Action<string> openUrl, CancellationToken ct)
    {
        var pkce = CodexOAuth.NewPkce();
        var state = CodexOAuth.NewState();
        var prefix = new Uri(CodexOAuth.RedirectUrl).GetLeftPart(UriPartial.Authority);
        HttpListener listener;
        try
        {
            listener = new HttpListener();
            listener.Prefixes.Add(prefix + "/");
            listener.Start();
        }
        catch (HttpListenerException ex)
        {
            return L10n.Get("slash.provider.codex.callbackBusy", ex.Message);
        }

        using (listener)
        {
            try
            {
                openUrl(CodexOAuth.BuildAuthorizeUrl(pkce, state));
                var ctxTask = listener.GetContextAsync();
                var done = await Task.WhenAny(ctxTask, Task.Delay(TimeSpan.FromMinutes(10), ct)).ConfigureAwait(false);
                if (done != ctxTask)
                {
                    return L10n.Get("slash.provider.codex.loginCancelled");
                }

                var ctx = await ctxTask.ConfigureAwait(false);
                var query = ctx.Request.Url?.Query ?? string.Empty;
                var code = QueryValue(query, "code");
                var returnedState = QueryValue(query, "state");
                var ok = code is not null && returnedState == state;
                var body = ok
                    ? "<html><body><p>Login complete. You can close this window.</p></body></html>"
                    : "<html><body><p>Login failed (missing code or state mismatch).</p></body></html>";
                var buffer = Encoding.UTF8.GetBytes(body);
                ctx.Response.ContentType = "text/html; charset=utf-8";
                ctx.Response.ContentLength64 = buffer.Length;
                await ctx.Response.OutputStream.WriteAsync(buffer, ct).ConfigureAwait(false);
                ctx.Response.Close();
                if (!ok)
                {
                    return L10n.Get("slash.provider.codex.loginFailed", "callback missing code or state mismatch");
                }

                await codexOauth.LoginAsync(code, pkce, ct).ConfigureAwait(false);
                return L10n.Get("slash.provider.codex.loginOk");
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && ex is not OperationCanceledException)
            {
                return L10n.Get("slash.provider.codex.loginFailed", ex.Message);
            }
        }
    }

    private static string? QueryValue(string query, string name)
    {
        foreach (var part in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var kv = part.Split('=', 2);
            if (kv.Length == 2 && kv[0] == name)
            {
                return Uri.UnescapeDataString(kv[1]);
            }
        }

        return null;
    }

    /// <summary>PKCE 로그인 시작. 반환 URL 을 브라우저로 연다 — 사용자가 로그인하면 코드가 표시된다.</summary>
    public (string Url, object Handle) StartClaudeLogin()
    {
        var pkce = ClaudeOAuth.NewPkce();
        return (ClaudeOAuth.BuildAuthorizeUrl(pkce, ClaudeOAuth.NewState()), pkce);
    }

    /// <summary>로그인 코드를 토큰으로 교환·저장. 실패하면 예외(메시지가 이유).</summary>
    public Task CompleteClaudeLoginAsync(object handle, string code, CancellationToken ct)
        => handle is ClaudeOAuth.Pkce pkce
            ? oauth.LoginAsync(code, pkce, ct)
            : Task.FromException(new InvalidOperationException(L10n.Get("providers.claudeOAuth.noLoginHandle")));

    /// <summary>저장된 구독 토큰을 지운다. 다음 요청부터는 API 키(있으면) 또는 Echo.</summary>
    public void LogoutClaude()
    {
        oauth.Logout();
        SettingsWriter.SetProvider(ProviderCatalog.Id(ProviderKind.Anthropic), new Dictionary<string, JsonNode?>
        {
            ["claudeOAuth"] = null,   // null = 필드 삭제
        });
        if (Current.Kind == ProviderKind.Anthropic && Current.UsesClaudeOAuth)
        {
            var apiKey = credentials.Get(ProviderCatalog.KeyName(ProviderKind.Anthropic));
            ActiveProvider.Current = Current with
            {
                UsesClaudeOAuth = false,
                ApiKey = string.IsNullOrWhiteSpace(apiKey) ? null : apiKey,
            };
            model.Inner = ProviderFactory.Create(ActiveProvider.Current, out _);
        }
    }

    /// <summary>저장된 ChatGPT 구독 토큰을 지운다. 다음 요청부터는 API 키(있으면) 또는 Echo.</summary>
    public void LogoutCodex()
    {
        codexOauth.Logout();
        SettingsWriter.SetProvider(ProviderCatalog.Id(ProviderKind.OpenAI), new Dictionary<string, JsonNode?>
        {
            ["codexOAuth"] = null,
        });
        if (Current.Kind == ProviderKind.OpenAI && Current.UsesCodexOAuth)
        {
            var apiKey = credentials.Get(ProviderCatalog.KeyName(ProviderKind.OpenAI));
            ActiveProvider.Current = Current with
            {
                UsesCodexOAuth = false,
                BaseUrl = ProviderCatalog.NormalizeBaseUrl(ProviderKind.OpenAI, null) ?? ProviderCatalog.DefaultBaseUrl(ProviderKind.OpenAI),
                ApiKey = string.IsNullOrWhiteSpace(apiKey) ? null : apiKey,
            };
            model.Inner = ProviderFactory.Create(ActiveProvider.Current, out _);
        }
    }

    public async Task<(IReadOnlyList<string> Models, string? Error)> ListModelsAsync(
        ProviderProfile candidate, CancellationToken ct)
    {
        // 구독 후보는 ApiKey 자리에 진짜 액세스 토큰을 넣어 조회한다(만료면 저장소가 갱신한다).
        if (candidate.UsesClaudeOAuth)
        {
            var token = await oauth.AccessTokenProvider(forceRefresh: false, ct).ConfigureAwait(false);
            if (token is null)
            {
                return ([], L10n.Get("providers.claudeOAuth.loginRequired"));
            }

            candidate = candidate with { ApiKey = token };
        }

        // ChatGPT 구독(Codex): Responses API 의 모델 목록. 토큰이 없으면(로그아웃) 실패로 돌아간다.
        if (candidate.UsesCodexOAuth)
        {
            var tokens = await codexOauth.TokensProvider(forceRefresh: false, ct).ConfigureAwait(false);
            if (tokens is null)
            {
                return ([], L10n.Get("providers.codexOAuth.loginRequired"));
            }

            var listed = await new CodexResponsesChatModel(
                new HttpClient { Timeout = TimeSpan.FromSeconds(30) }, candidate.Model ?? "gpt-5.6-sol", codexOauth.TokensProvider)
                .ListModelsAsync(ct).ConfigureAwait(false);
            _windows = CodexContextWindows;
            return (listed, null);
        }

        var result = await ModelDirectory.ListAsync(candidate, ct).ConfigureAwait(false);
        _windows = result.ContextWindows ?? new Dictionary<string, int>();
        return (result.Models, result.Error);
    }

    public string Apply(ProviderProfile profile, string? newKey)
    {
        // 사용자가 정한 창 크기(/provider 마지막 단계)가 우선, 없으면 목록이 알려 준 값.
        profile = profile with { ContextWindow = profile.ContextWindow ?? WindowOf(profile.Model) };

        // 설정을 먼저 쓴다 — 깨진 settings.json 이라 거부되면 아무것도 바꾸지 않은 채 예외가 올라간다.
        var fields = new Dictionary<string, JsonNode?>
        {
            ["model"] = profile.Model,
            ["visionModel"] = profile.VisionModel ?? string.Empty,   // 빈 문자열 = 사용 안 함(기본값과 구분)
        };
        SetWindowField(fields, profile.ContextWindow);
        if (profile.Kind == ProviderKind.Vllm)
        {
            fields["baseUrl"] = profile.BaseUrl;
        }

        // Claude 인증 방식: 구독이면 true, API 키면 필드를 지운다(null). 다른 프로바이더는 건드리지 않는다.
        if (profile.Kind == ProviderKind.Anthropic)
        {
            fields["claudeOAuth"] = profile.UsesClaudeOAuth ? JsonValue.Create(true) : null;
        }

        // OpenAI 인증 방식: ChatGPT 구독(Codex)이면 true, API 키면 필드를 지운다(null).
        if (profile.Kind == ProviderKind.OpenAI)
        {
            fields["codexOAuth"] = profile.UsesCodexOAuth ? JsonValue.Create(true) : null;
        }

        SettingsWriter.SetProvider(ProviderCatalog.Id(profile.Kind), fields, activate: true);
        if (newKey is not null)
        {
            credentials.Set(ProviderCatalog.KeyName(profile.Kind), newKey);
        }

        ActiveProvider.Current = profile;
        model.Inner = ProviderFactory.Create(profile, out var description);
        applyContextWindow?.Invoke(profile.EffectiveContextWindow);
        return description;
    }

    public void SetModel(string chosen, int? contextWindow = null)
    {
        var current = Current with { Model = chosen, ContextWindow = contextWindow ?? WindowOf(chosen) };
        var fields = new Dictionary<string, JsonNode?> { ["model"] = chosen };
        SetWindowField(fields, current.ContextWindow);
        SettingsWriter.SetProvider(ProviderCatalog.Id(current.Kind), fields);
        ActiveProvider.Current = current;
        model.CurrentModel = chosen;
        applyContextWindow?.Invoke(current.EffectiveContextWindow);
    }

    private int? WindowOf(string? modelId)
        => modelId is not null && _windows.TryGetValue(modelId, out var w) ? w : null;

    // 목록이 창 크기를 알려 주지 않은 모델이면 예전 모델의 값이 남지 않게 지운다(null = 필드 삭제).
    private static void SetWindowField(Dictionary<string, JsonNode?> fields, int? window)
        => fields["contextWindow"] = window is { } w ? JsonValue.Create(w) : null;

    public void SetVisionModel(string visionModel)
    {
        var current = Current;
        SettingsWriter.SetProvider(
            ProviderCatalog.Id(current.Kind), new Dictionary<string, JsonNode?> { ["visionModel"] = visionModel });
        ActiveProvider.Current = current with { VisionModel = visionModel.Length == 0 ? null : visionModel };
    }
}
