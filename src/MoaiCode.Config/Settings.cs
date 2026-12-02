using MoaiCode.Core.Tools;

namespace MoaiCode.Config;

/// <summary>
/// 병합된 설정 (3-tier: user → project → env, 뒤로 갈수록 우선).
/// 로딩/머지는 SettingsLoader. 설계 근거: ../../CSHARP_PORT_PLAN.md 4.6.
/// </summary>
public sealed record Settings
{
    public PermissionMode Permission { get; init; } = PermissionMode.Ask;

    /// <summary>예전 최상위 model 키(z.ai 시절 /model 이 저장하던 곳). providers.zai.model 이 없을 때만 z.ai 모델로 쓴다.</summary>
    public string? Model { get; init; }

    /// <summary>대화 프로바이더 id(zai|openai|anthropic|openrouter|vllm). 없으면 zai. /provider 가 저장한다.</summary>
    public string? ActiveProvider { get; init; }

    /// <summary>프로바이더별 선택값(주소·모델·이미지 분석 모델). 키는 여기가 아니라 credentials.json 에 둔다.</summary>
    public IReadOnlyDictionary<string, ProviderSettings> Providers { get; init; } =
        new Dictionary<string, ProviderSettings>(StringComparer.OrdinalIgnoreCase);

    /// <summary>사용자 인터페이스 언어(ko|en). 기본(base)은 영어. 한국어 사용자는 명시적으로 ko 로 설정한다(한국어권 배포본은 이 값을 포함).</summary>
    public string Language { get; init; } = "en";

    /// <summary>TUI 색 테마 id(dark: carbon-dark|violet-dark|zen-dark, light: paper-light|solar-light|ivory-light).
    /// 알 수 없는 값은 TuiTheme 가 carbon-dark 로 정규화한다. env MOAI_THEME 로도 지정 가능.</summary>
    public string Theme { get; init; } = "carbon-dark";

    /// <summary>추론 강도 passthrough (예: low|medium|high). OpenAI 호환 chat/completions의 reasoning_effort로 전달.</summary>
    public string? ReasoningEffort { get; init; }

    /// <summary>코딩 세션용 추론 강도 실험값. 비어 있으면 ReasoningEffort를 그대로 쓴다.</summary>
    public string? CodingReasoningEffort { get; init; }

    /// <summary>자동 승인 LLM 위험 분류 범위. external(기본)은 MCP 등 외부 경계만, all은 로컬 쓰기/실행까지 분류한다.</summary>
    public string RiskClassifierScope { get; init; } = "external";

    /// <summary>파일 로그 최소 레벨(trace|debug|info|warn|error|fatal|off). 기본 info. ~/.moai/logs/moai.log 로 기록.</summary>
    public string? LogLevel { get; init; }

    /// <summary>HTTP(S) 프록시 서버 (예: http://proxy.corp:8080). 사내망용. 비번은 credentials(PROXY_PASSWORD).</summary>
    public string? ProxyUrl { get; init; }

    /// <summary>프록시 인증 사용자 (선택). 비번은 credentials 저장소의 PROXY_PASSWORD.</summary>
    public string? ProxyUser { get; init; }

    /// <summary>프록시 우회 호스트(쉼표구분). LLM 게이트웨이(BaseUrl 호스트)는 항상 자동 우회된다
    /// — 사내 프록시의 장기 SSE 연결 타임아웃(예: 60초 컷)을 피하기 위함. NO_PROXY 환경변수도 병합.</summary>
    public string? ProxyBypass { get; init; }

    /// <summary>영속 권한 규칙(Claude Code permissions.allow). 예: "Bash(ssh moai-ec2)".</summary>
    public IReadOnlyList<string> AllowRules { get; init; } = Array.Empty<string>();

    /// <summary>영속 권한 거부 규칙(permissions.deny). deny 가 allow 를 이긴다.</summary>
    public IReadOnlyList<string> DenyRules { get; init; } = Array.Empty<string>();

    // 다단계 에이전트 작업(문서 검색→요약→생성 등)을 완주하기 충분한 기본값. 검색이 많은 모델은
    // 12로는 툴턴 예산이 모자라 마지막 쓰기 단계 전에 소진된다. MOAI_MAX_TURNS 로 조정 가능.
    public int MaxTurns { get; init; } = 40;

    /// <summary>
    /// maxTurns 소진 시 압축 후 턴을 연장할 수 있는 최대 횟수. 총 턴 예산은 maxTurns × (1 + 이 값).
    /// 기본 3(=40×4=160턴). 긴 다단계 작업이 한도에 걸려 멈추는 것이 싫으면 올린다. MOAI_MAX_TURN_EXTENSIONS 로도 조정 가능.
    /// 음수는 0으로 취급(연장 없음 — maxTurns 도달 시 곧장 최종 답변).
    /// </summary>
    public int MaxTurnExtensions { get; init; } = 3;
    public string? OutputStyle { get; init; }
    public string? LintCommand { get; init; }
    public string? TestCommand { get; init; }
    public bool AutoLint { get; init; }
    public bool AutoTest { get; init; }

    /// <summary>
    /// 종료 관문: 파일을 고친 뒤에는 <see cref="TestCommand"/> 가 통과해야 작업을 끝낸다. 실패하면 결과를 모델에 돌려주고
    /// 계속하게 한다(한 요청에 최대 2회). 테스트 명령이 없으면 아무것도 하지 않는다.
    /// </summary>
    public bool TestGate { get; init; }
    public int RepoMapTokens { get; init; } = 1200;

    /// <summary>세션 트랜스크립트 보존: 최근 N개만 유지(그 밖은 저장 시 삭제). 0=무제한(정리 안 함).
    /// 기본 99는 목록 노출 상한(ListInfosAsync)과 정합 — UI 에서 접근도 안 되는 잉여 파일을 정리한다.</summary>
    public int SessionRetainCount { get; init; } = 99;

    /// <summary>세션 트랜스크립트 보존: N일 초과 파일을 저장 시 삭제. 0=사용 안 함(나이 기준 정리 없음).</summary>
    public int SessionRetainDays { get; init; }

    /// <summary>비-읽기전용 툴 실행 전 workspace 체크포인트 자동 생성 (끄면 git 오버헤드 제거).</summary>
    public bool Checkpoints { get; init; } = true;

    /// <summary>오프라인 모드 — 인터넷이 필요한 툴을 숨기고 거절한다(<c>NetworkPolicy</c>). 망분리 사내 배포용.</summary>
    public bool Offline { get; init; }

    /// <summary>감사 로그(~/.mate/logs/audit.jsonl) 보관일. 시작할 때 이보다 오래된 줄을 지운다. 0 = 지우지 않음. 기본 90(오피스챗과 같음).</summary>
    /// <summary>
    /// 모델에게 주지 않을 툴 이름. 끝의 <c>*</c> 는 앞부분 일치(<c>mcp__db__*</c>). 작은 사내 모델은 툴이 많을수록 호출이 흔들리므로
    /// 쓰지 않는 툴을 끄는 데 쓴다. 중앙 정책 파일에 적으면 조직 차원에서 툴을 뺄 수 있다. 프로젝트 레이어에서도 받는다(줄이는 쪽이라 안전).
    /// </summary>
    public IReadOnlyList<string> DisabledTools { get; init; } = Array.Empty<string>();

    public int AuditRetentionDays { get; init; } = 90;

    /// <summary>중앙 정책 파일(<see cref="SettingsLoader.ManagedSettingsPath"/>)을 읽었는지. 그 파일의 값은 사용자 설정·환경변수보다 우선한다.</summary>
    public bool ManagedPolicy { get; init; }

    /// <summary>--ignore-confirm(확인 없는 배치 실행)을 금지한다. 중앙 정책 파일에서만 읽는다.</summary>
    public bool DisableIgnoreConfirm { get; init; }

    /// <summary>
    /// 격리 실행(bubblewrap): "auto"(기본, 쓸 수 있으면 켬) / "required"(반드시 — 못 쓰면 사람이 모든 명령을 승인) / "off".
    /// 사람이 직접 승인하지 않은 셸 명령을 작업 폴더 밖은 읽기 전용인 격리 환경에서 돌린다(<c>SandboxPolicy</c>).
    /// </summary>
    public string Sandbox { get; init; } = "auto";

    /// <summary>격리 안에서 추가로 쓸 수 있게 할 폴더(절대 경로, ~ 허용). 작업 폴더·전용 /tmp·기본 캐시 폴더는 따로 들어간다.</summary>
    public IReadOnlyList<string> SandboxWritable { get; init; } = Array.Empty<string>();

    /// <summary>격리된 셸 명령의 네트워크(기본 true). false 면 격리 안에서 어떤 호스트에도 닿지 못한다 — 사용자 레이어·중앙 정책에서만 읽는다.</summary>
    public bool SandboxNetwork { get; init; } = true;

    /// <summary>
    /// 워크스페이스(작업 디렉토리) 밖의 절대경로 Write/Edit 는 권한 모드(auto/auto-act)와 무관하게
    /// 항상 확인받는다. 비대화형이면 거부. 실수로 시스템/홈 파일을 건드리는 사고 방지.
    /// </summary>
    public bool ConfineToWorkspace { get; init; } = true;

    /// <summary>
    /// 모델 컨텍스트 창(토큰). 컴팩션/복구 임계선의 기준 — 약 70%에서 선제 컴팩션.
    /// 0(기본) = 자동: 현재 모델 id 로 ZaiEndpoint 스펙 테이블을 조회한다(glm-5.3 → 1M).
    /// 모델별 실측과 다르면 이 키로 명시 오버라이드.
    /// </summary>
    public int ContextWindowTokens { get; init; }

    public static Settings Default { get; } = new();
}

/// <summary>settings.json 의 providers.&lt;id&gt; 항목.</summary>
/// <param name="VisionModel">이미지 분석 모델. 빈 문자열은 "사용 안 함"(null 은 기본값).</param>
/// <param name="ContextWindow">모델 목록이 알려 준 컨텍스트 창(모델을 고를 때 함께 저장).</param>
/// <param name="ClaudeOAuth">Claude 를 구독(OAuth) 로그인으로 쓰는지. null 이면 API 키. Claude 에만 뜻이 있다.</param>
/// <param name="CodexOAuth">OpenAI 를 ChatGPT 구독(OAuth) 로그인으로 쓰는지. null 이면 API 키. OpenAI 에만 뜻이 있다.</param>
public sealed record ProviderSettings(
    string? BaseUrl, string? Model, string? VisionModel, int? ContextWindow = null, bool? ClaudeOAuth = null, bool? CodexOAuth = null);
