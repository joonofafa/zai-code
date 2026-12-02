using MoaiCode.Core;
using MoaiCode.Localization;

namespace MoaiCode.Tui.Commands;

/// <summary>
/// /provider·/model 이 쓰는 프로바이더 설정 창구. 저장(settings·credentials)과 라이브 모델 교체는 Cli 가 구현한다
/// (Tui 는 Config·Providers 를 참조하지 않는다).
/// </summary>
public interface IProviderSetup
{
    /// <summary>지금 대화에 쓰는 프로바이더.</summary>
    ProviderProfile Current { get; }

    /// <summary>그 프로바이더로 바꾼다면 쓰일 값(저장값 → 환경변수 → 기본값).</summary>
    ProviderProfile Effective(ProviderKind kind);

    /// <summary>키가 credentials.json 에 저장돼 있는지(아니면 환경변수에서 온 키이거나 없음).</summary>
    bool HasStoredKey(ProviderKind kind);

    /// <summary>접속 확인 겸 모델 목록 조회. 실패하면 Error 에 이유.</summary>
    Task<(IReadOnlyList<string> Models, string? Error)> ListModelsAsync(ProviderProfile candidate, CancellationToken ct);

    /// <summary>저장하고 대화 모델을 바꾼다. <paramref name="newKey"/> 가 null 이면 키는 그대로 둔다. 반환은 프로바이더 설명.</summary>
    string Apply(ProviderProfile profile, string? newKey);

    /// <summary>
    /// 현재 프로바이더의 대화 모델을 바꾸고 저장한다(/model). 컨텍스트 창은 <paramref name="contextWindow"/>,
    /// null 이면 모델 목록이 알려 준 값(없으면 프로바이더 기본값).
    /// </summary>
    void SetModel(string model, int? contextWindow = null);

    /// <summary>마지막 모델 목록 조회가 알려 준 그 모델의 컨텍스트 창(토큰). 모르면 null.</summary>
    int? ListedContextWindow(string model);

    /// <summary>settings.json 최상위 contextWindow 로 고정한 값 — 이때는 /provider·/model 에서 묻지 않는다. 고정하지 않았으면 null.</summary>
    int? FixedContextWindow { get; }

    /// <summary>현재 프로바이더의 이미지 분석 모델을 저장·적용한다. 빈 문자열은 "사용 안 함".</summary>
    void SetVisionModel(string visionModel);

    /// <summary>Claude 구독(OAuth) 토큰이 저장돼 있는지.</summary>
    bool HasClaudeOAuth { get; }

    /// <summary>
    /// Claude 구독 로그인을 시작한다. 반환 URL 을 브라우저로 연다 — 로그인이 끝나면 화면에 코드가 표시된다.
    /// <paramref name="handle"/> 는 <see cref="CompleteClaudeLoginAsync"/> 로 그대로 넘긴다.
    /// </summary>
    (string Url, object Handle) StartClaudeLogin();

    /// <summary>로그인 코드를 토큰으로 교환·저장한다. 실패하면 예외(메시지가 이유).</summary>
    Task CompleteClaudeLoginAsync(object handle, string code, CancellationToken ct);

    /// <summary>저장된 구독 토큰을 지운다. Claude 가 구독 모드면 API 키(있으면) 또는 Echo 로 돌아간다.</summary>
    void LogoutClaude();

    /// <summary>ChatGPT 구독(Codex OAuth) 토큰이 저장돼 있는지.</summary>
    bool HasCodexOAuth { get; }

    /// <summary>
    /// ChatGPT 구독 로그인: 반환 URL 을 브라우저로 연 다음 <paramref name="openUrl"/> 로 알리고, 로컬 콜백(localhost:1455)에서
    /// 코드를 받아 토큰으로 교환·저장할 때까지 기다린다. 성공·실패·취소는 메시지로 돌아온다.
    /// </summary>
    Task<string> LoginCodexAsync(Action<string> openUrl, CancellationToken ct);

    /// <summary>저장된 ChatGPT 구독 토큰을 지운다. OpenAI 가 구독 모드면 API 키(있으면) 또는 Echo 로 돌아간다.</summary>
    void LogoutCodex();
}

/// <summary>/provider — 프로바이더 선택 → API 키(붙여넣기·마스킹) → (vLLM 주소) → 접속 확인 → 모델·이미지 분석 모델·컨텍스트 창 → 저장.</summary>
internal sealed class ProviderCommand : ISlashCommand
{
    public string Name => "provider";
    public string Description => L10n.Get("slash.provider.description");

    public async Task<SlashResult> ExecuteAsync(SlashContext ctx, string[] args, CancellationToken ct)
    {
        if (ctx.ProviderSetup is null)
        {
            return new SlashResult(L10n.Get("slash.provider.unsupported"));
        }

        if (Console.IsInputRedirected)
        {
            return new SlashResult(L10n.Get("slash.provider.noSelectNonInteractive"));
        }

        return new SlashResult(await ProviderFlow.RunAsync(PromptIo.Terminal, ctx.ProviderSetup, ct).ConfigureAwait(false));
    }
}

/// <summary>/provider 대화 흐름 본체. 접속 확인에 성공하고 모델까지 골라야 저장한다 — 중간에 취소하거나 실패하면 아무것도 바꾸지 않는다.</summary>
internal static class ProviderFlow
{
    public static async Task<string> RunAsync(PromptIo io, IProviderSetup setup, CancellationToken ct)
    {
        var current = setup.Current;
        var kinds = ProviderCatalog.All;
        var items = kinds.Select(k => Label(setup, current, k)).ToList();
        var pick = io.Select(L10n.Get("slash.provider.pickTitle"), items, Math.Max(0, IndexOf(kinds, current.Kind)));
        if (pick < 0)
        {
            return L10n.Get("common.unchanged");
        }

        var kind = kinds[pick];
        var effective = setup.Effective(kind);

        // 1) 인증 — Claude·OpenAI 는 구독 로그인(OAuth) 또는 API 키, 나머지는 API 키만. Enter 는 지금 값 유지.
        string? newKey;
        string? key;
        string? authError;
        bool authOk;
        if (kind == ProviderKind.Anthropic)
        {
            authOk = TryPickClaudeAuth(io, setup, effective, out var usesOAuth, out newKey, out key, out authError);
            effective = effective with { UsesClaudeOAuth = usesOAuth };
        }
        else if (kind == ProviderKind.OpenAI)
        {
            authOk = TryPickOpenAiAuth(io, setup, effective, out var usesCodex, out newKey, out key, out authError);
            effective = effective with { UsesCodexOAuth = usesCodex };
        }
        else
        {
            authOk = TryReadApiKey(io, kind, effective, out newKey, out key, out authError);
        }

        if (!authOk)
        {
            return authError ?? L10n.Get("common.unchanged");
        }

        // 2) 서버 주소 — vLLM 만 묻는다(나머지는 공식 주소).
        var baseUrl = effective.BaseUrl;
        if (kind == ProviderKind.Vllm)
        {
            var typedUrl = io.ReadLine(baseUrl is null
                ? L10n.Get("slash.provider.urlPrompt")
                : L10n.Get("slash.provider.urlPromptKeep", baseUrl));
            if (typedUrl is null)
            {
                return L10n.Get("common.unchanged");
            }

            if (typedUrl.Trim().Length > 0)
            {
                baseUrl = ProviderCatalog.NormalizeBaseUrl(kind, typedUrl);
                if (baseUrl is null)
                {
                    return L10n.Get("slash.provider.badUrl", typedUrl.Trim());
                }
            }

            if (baseUrl is null)
            {
                return L10n.Get("slash.provider.urlRequired");
            }
        }

        // 3) 접속 확인 = 모델 목록 조회. 실패하면 저장하지 않는다.
        var candidate = effective with { ApiKey = key, BaseUrl = effective.UsesCodexOAuth ? effective.BaseUrl : baseUrl };
        io.Info(L10n.Get("slash.provider.connecting", ProviderCatalog.DisplayName(kind)));
        var (models, error) = await setup.ListModelsAsync(candidate, ct).ConfigureAwait(false);
        if (error is not null)
        {
            return L10n.Get("slash.provider.connectFailed", ProviderCatalog.DisplayName(kind), error);
        }

        // 4) 모델 · 이미지 분석 모델.
        var model = ModelPicker.Pick(io, models, effective.Model);
        if (model is null)
        {
            return L10n.Get("common.unchanged");
        }

        var vision = ModelPicker.PickVision(io, models, effective.VisionModel);
        if (vision is null)
        {
            return L10n.Get("common.unchanged");
        }

        // 5) 컨텍스트 창 — 서버가 한도를 알려 주지 않는 사내 vLLM 등에서 직접 맞춘다. Enter = 제안값.
        if (!ModelPicker.AskContextWindow(io, setup, effective, model, out var window))
        {
            return L10n.Get("common.unchanged");
        }

        try
        {
            var description = setup.Apply(
                candidate with { Model = model, VisionModel = vision.Length == 0 ? null : vision, ContextWindow = window },
                candidate.UsesClaudeOAuth || candidate.UsesCodexOAuth ? null : newKey);
            return L10n.Get("slash.provider.switched", description);
        }
        catch (InvalidOperationException ex)   // settings.json 이 깨져 덮어쓰기를 거부한 경우 등
        {
            return L10n.Get("slash.provider.saveFailed", ex.Message);
        }
    }

    // API 키 입력 — Enter 는 지금 키 유지. 취소면 false.
    private static bool TryReadApiKey(
        PromptIo io, ProviderKind kind, ProviderProfile effective, out string? newKey, out string? key, out string? error)
    {
        newKey = null;
        key = null;
        error = null;
        var keyLabel = effective.ApiKey is { } existing
            ? L10n.Get("slash.provider.keyPromptKeep", SecretMask.Mask(existing))
            : ProviderCatalog.RequiresKey(kind)
                ? L10n.Get("slash.provider.keyPrompt")
                : L10n.Get("slash.provider.keyPromptOptional");
        var typed = io.ReadSecret(keyLabel);
        if (typed is null)
        {
            return false;
        }

        newKey = typed.Length == 0 ? null : typed;
        key = newKey ?? effective.ApiKey;
        if (key is null && ProviderCatalog.RequiresKey(kind))
        {
            error = L10n.Get("slash.provider.keyRequired", ProviderCatalog.DisplayName(kind));
        }

        return error is null;
    }

    /// <summary>
    /// Claude 인증 방식: 구독 로그인(OAuth) → 브라우저 URL 안내 → 코드 붙여넣기 → 토큰 저장. 또는 API 키.
    /// 취소면 false. 구독이면 <paramref name="key"/> 는 "oauth"(실제 토큰은 요청 시점에 저장소가 공급).
    /// </summary>
    private static bool TryPickClaudeAuth(
        PromptIo io, IProviderSetup setup, ProviderProfile effective, out bool usesOAuth, out string? newKey, out string? key,
        out string? error)
    {
        usesOAuth = false;
        newKey = null;
        key = null;
        error = null;

        var items = new List<string>();
        var reuseSaved = setup.HasClaudeOAuth;
        if (reuseSaved)
        {
            items.Add(L10n.Get("slash.provider.claude.authSubscriptionSaved"));
        }

        var newLogin = items.Count;
        items.Add(L10n.Get("slash.provider.claude.authSubscription"));
        var apiKey = items.Count;
        items.Add(L10n.Get(effective.ApiKey is null || effective.UsesClaudeOAuth
            ? "slash.provider.claude.authApiKey"
            : "slash.provider.claude.authApiKeySaved"));
        var logout = items.Count;
        if (reuseSaved)
        {
            items.Add(L10n.Get("slash.provider.claude.authLogout"));
        }

        var authPick = io.Select(
            L10n.Get("slash.provider.claude.authTitle"), items,
            effective.UsesClaudeOAuth ? 0 : apiKey);
        if (authPick < 0)
        {
            return false;
        }

        if (authPick == apiKey)
        {
            // 구독 모드에서 넘어온 경우 ApiKey 자리는 "oauth" placeholder — 마스킹 프롬프트에 보이지 않게 비운다.
            return TryReadApiKey(
                io, ProviderKind.Anthropic, effective.UsesClaudeOAuth ? effective with { ApiKey = null } : effective,
                out newKey, out key, out error);
        }

        // 로그아웃: 토큰을 지우고 API 키 입력으로 진행한다.
        if (reuseSaved && authPick == logout)
        {
            setup.LogoutClaude();
            io.Info(L10n.Get("slash.provider.claude.loggedOut"));
            return TryReadApiKey(io, ProviderKind.Anthropic, effective with { ApiKey = null }, out newKey, out key, out error);
        }

        if (authPick == newLogin && !LoginClaude(io, setup))
        {
            return false;
        }

        usesOAuth = true;
        key = "oauth";
        return true;
    }

    /// <summary>브라우저 URL 안내 → 코드 붙여넣기 → 토큰 저장. 성공해야 true.</summary>
    private static bool LoginClaude(PromptIo io, IProviderSetup setup)
    {
        var (url, handle) = setup.StartClaudeLogin();
        io.Info(L10n.Get("slash.provider.claude.loginUrl", url));
        var code = io.ReadLine(L10n.Get("slash.provider.claude.codePrompt"));
        if (code is null)
        {
            return false;
        }

        if (code.Trim().Length == 0)
        {
            io.Info(L10n.Get("slash.provider.claude.loginCancelled"));
            return false;
        }

        try
        {
            setup.CompleteClaudeLoginAsync(handle, code, CancellationToken.None).GetAwaiter().GetResult();
            io.Info(L10n.Get("slash.provider.claude.loginOk"));
            return true;
        }
        catch (Exception ex)   // Providers 계층 예외는 Tui 가 참조하지 않는다 — 계약상 "실패하면 예외(메시지가 이유)".
        {
            io.Info(L10n.Get("slash.provider.claude.loginFailed", ex.Message));
            return false;
        }
    }

    /// <summary>
    /// OpenAI 인증 방식: ChatGPT 구독 로그인(Codex OAuth) 또는 API 키. 취소면 false.
    /// 구독이면 <paramref name="key"/> 는 "oauth"(실제 토큰은 요청 시점에 저장소가 공급).
    /// </summary>
    private static bool TryPickOpenAiAuth(
        PromptIo io, IProviderSetup setup, ProviderProfile effective, out bool usesCodex, out string? newKey, out string? key,
        out string? error)
    {
        usesCodex = false;
        newKey = null;
        key = null;
        error = null;

        var items = new List<string>();
        var reuseSaved = setup.HasCodexOAuth;
        if (reuseSaved)
        {
            items.Add(L10n.Get("slash.provider.codex.authSubscriptionSaved"));
        }

        var newLogin = items.Count;
        items.Add(L10n.Get("slash.provider.codex.authSubscription"));
        var apiKey = items.Count;
        items.Add(L10n.Get(effective.ApiKey is null || effective.UsesCodexOAuth
            ? "slash.provider.codex.authApiKey"
            : "slash.provider.codex.authApiKeySaved"));
        var logout = items.Count;
        if (reuseSaved)
        {
            items.Add(L10n.Get("slash.provider.codex.authLogout"));
        }

        var authPick = io.Select(
            L10n.Get("slash.provider.codex.authTitle"), items,
            effective.UsesCodexOAuth ? 0 : apiKey);
        if (authPick < 0)
        {
            return false;
        }

        if (authPick == apiKey)
        {
            // 구독 모드에서 넘어온 경우 ApiKey 자리는 "oauth" placeholder — 마스킹 프롬프트에 보이지 않게 비운다.
            return TryReadApiKey(
                io, ProviderKind.OpenAI, effective.UsesCodexOAuth ? effective with { ApiKey = null } : effective,
                out newKey, out key, out error);
        }

        // 로그아웃: 토큰을 지우고 API 키 입력으로 진행한다.
        if (reuseSaved && authPick == logout)
        {
            setup.LogoutCodex();
            io.Info(L10n.Get("slash.provider.codex.loggedOut"));
            return TryReadApiKey(io, ProviderKind.OpenAI, effective with { ApiKey = null }, out newKey, out key, out error);
        }

        if (authPick == newLogin)
        {
            io.Info(L10n.Get("slash.provider.codex.loginUrl"));
            var result = setup.LoginCodexAsync(
                url => io.Info(L10n.Get("slash.provider.codex.loginOpenUrl", url)), CancellationToken.None)
                .GetAwaiter().GetResult();
            io.Info(result);
            if (setup.HasCodexOAuth is false)
            {
                return false;
            }
        }

        usesCodex = true;
        key = "oauth";
        return true;
    }

    // "OpenRouter  (current · key sk-or-v1****)" — 지금 쓰는 것과 키 보유 여부를 목록에서 바로 보이게.
    private static string Label(IProviderSetup setup, ProviderProfile current, ProviderKind kind)
    {
        var notes = new List<string>();
        if (kind == current.Kind)
        {
            notes.Add(L10n.Get("slash.provider.current"));
        }

        if (kind == ProviderKind.Anthropic && setup.HasClaudeOAuth)
        {
            notes.Add(L10n.Get("slash.provider.claude.saved"));
        }
        else if (kind == ProviderKind.OpenAI && setup.HasCodexOAuth)
        {
            notes.Add(L10n.Get("slash.provider.codex.saved"));
        }
        else if (setup.HasStoredKey(kind))
        {
            notes.Add(L10n.Get("slash.provider.keySaved"));
        }

        var name = ProviderCatalog.DisplayName(kind);
        return notes.Count == 0 ? name : $"{name}  ({string.Join(" · ", notes)})";
    }

    private static int IndexOf(IReadOnlyList<ProviderKind> kinds, ProviderKind kind)
    {
        for (var i = 0; i < kinds.Count; i++)
        {
            if (kinds[i] == kind)
            {
                return i;
            }
        }

        return -1;
    }
}
