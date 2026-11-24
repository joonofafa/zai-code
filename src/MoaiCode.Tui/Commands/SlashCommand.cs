using MoaiCode.Core.Agent;
using MoaiCode.Core.Tools;
using MoaiCode.Localization;
using MoaiCode.Persistence;

namespace MoaiCode.Tui.Commands;

// 순환 순서: Act → AutoAct → Plan. AutoAct 는 권한 자동 승인(자율 실행).
public enum AgentMode { Act, AutoAct, Plan, Analysis }

public sealed class AgentRuntimeState
{
    public AgentMode Mode { get; set; } = AgentMode.Act;

    /// <summary>이번 턴의 사용자 원문 요청. 위험 판정 분류기가 "이 명령이 요청된 일인가"를 볼 때 쓴다.</summary>
    public string? LastUserRequest { get; set; }

    /// <summary>브레인스토밍 모드: 화두를 Q&A로 구체화 → 에이전트가 플랜을 생성. /brainstorming 로 토글.</summary>
    public bool Brainstorming { get; set; }

    /// <summary>브레인스토밍 남은 Q&A 턴. 0 이하가 되면 다음 턴에 플랜을 강제 마무리한다.</summary>
    public int BrainstormTurnsLeft { get; set; }

    /// <summary>브레인스토밍 시작 시점의 플랜 트리 스냅샷(새 플랜 생성 감지용).</summary>
    public string? BrainstormBasePlan { get; set; }
}

/// <summary>/usage 표시용 계정 정보 (현재는 사용하지 않음).</summary>
public sealed record AccountInfo(string? Email = null);

/// <summary>슬래시 명령 실행에 필요한 컨텍스트.</summary>
public sealed record SlashContext(
    QueryEngine Engine,
    SessionStore Sessions,
    HistoryStore History,
    CheckpointStore Checkpoints,
    AgentRuntimeState State,
    IReadOnlyList<string> ToolNames,
    IReadOnlyList<string> SkillNames,
    IReadOnlyList<string> McpServers,
    string ProviderDesc,
    // 런타임 모델 전환(/model). 지원 모델이면 non-null. PersistModel 은 선택한 모델을
    // settings/env 에 저장하는 콜백(Cli 가 주입 — Tui→Config 결합 회피).
    IModelControl? Models = null,
    Action<string>? PersistModel = null,
    // /usage: 모델별 로컬 토큰 사용량 + 로그인 계정/시각.
    UsageStore? Usage = null,
    AccountInfo? Account = null,  // 현재는 사용하지 않음. 하위 호환성용으로 유지.
    // /permissions: 영속 allow/deny 규칙 조회·편집.
    IPermissionRuleStore? Rules = null,
    // /effort: 추론 강도(low|medium|high) 조회·변경. PersistEffort는 선택값을 settings/env에 저장.
    string? ReasoningEffort = null,
    Action<string>? PersistEffort = null,
    // /language: UI 언어를 즉시 바꾸고 사용자 설정에 저장.
    string Language = L10n.DefaultLanguage,
    Action<string>? PersistLanguage = null,
    // /skills: 로컬 활성/비활성 토글. GetSkillChoices=전체 스킬(이름·출처·현재 활성),
    // SetDisabledSkills=비활성 이름 목록을 저장하고 라이브 SkillTool 재적재 후 상태 메시지 반환.
    Func<IReadOnlyList<(string Name, string Source, bool Enabled)>>? GetSkillChoices = null,
    Func<IReadOnlyList<string>, string>? SetDisabledSkills = null,
    // /install·/uninstall: Windows 셸 통합(PATH + 탐색기 우클릭 메뉴) 설치/제거.
    Func<string>? InstallIntegration = null,
    Func<string>? UninstallIntegration = null,
    // /license: 스킬별 라이선스 조회(이름·출처·라이선스). Cli가 SkillCatalog 기반으로 주입.
    Func<IReadOnlyList<(string Name, string Source, string? License)>>? GetSkillLicenses = null,
    // /plan: 현재 실행 계획(Phase 트리) 평문 렌더를 반환. Cli 가 taskStore 기반으로 주입(Tui→Tools 결합 회피).
    Func<string>? PlanTree = null,
    // /theme: TUI 색 테마 즉시 적용 + 사용자 설정에 저장. PersistTheme는 선택한 테마 id를
    // settings/env 에 저장하는 콜백(Cli 가 주입 — /language 와 동일 패턴).
    string? Theme = null,
    Action<string>? PersistTheme = null,
    // /provider: 프로바이더·키·모델 저장과 라이브 교체(Cli 가 구현). /model 의 이미지 분석 모델 저장도 여기로 간다.
    IProviderSetup? ProviderSetup = null,
    // 장기 세션 재개: 대화 외 실행 단계·태스크 상태를 별도 상태 파일에 보관.
    Func<string?>? CaptureSessionState = null,
    Action<string>? RestoreSessionState = null);

/// <summary>
/// 슬래시 명령 실행 결과. Output은 호출측이 렌더, Quit이면 REPL 종료.
/// SubmitPrompt가 있으면 호출측이 그 프롬프트로 에이전트 턴을 실행 (프롬프트형 커맨드: /init, /review).
/// </summary>
public sealed record SlashResult(string Output, bool Quit = false, string? SubmitPrompt = null);

/// <summary>슬래시 명령 계약 (TS slash command 대응, 확장 가능 레지스트리).</summary>
public interface ISlashCommand
{
    string Name { get; }
    string Description { get; }
    Task<SlashResult> ExecuteAsync(SlashContext ctx, string[] args, CancellationToken ct);
}
