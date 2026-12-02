using System.Runtime.InteropServices;
using System.Security;
using MoaiCode.Config;
using MoaiCode.Core;
using MoaiCode.Core.Agent;
using MoaiCode.Core.Agent.Prompts;
using MoaiCode.Core.Memory;
using MoaiCode.Core.Messages;
using MoaiCode.Core.Security;
using MoaiCode.Core.Tools;
using MoaiCode.Mcp;
using MoaiCode.Mcp.Skills;
using MoaiCode.Localization;
using MoaiCode.Persistence;
using MoaiCode.Providers;
using MoaiCode.Tools;
using MoaiCode.Tools.Agent;
using MoaiCode.Tools.Bash;
using MoaiCode.Tools.Tasks;
using MoaiCode.Tui;
using MoaiCode.Tui.Commands;

namespace MoaiCode.Cli;

/// <summary>REPL/headless 양쪽이 공유하는 런타임 구성 결과. Mcp는 사용 후 dispose 필요.</summary>
public sealed record AppRuntime(
    McpManager Mcp,
    SlashContext Ctx,
    IReadOnlyList<ITool> Tools,
    IReadOnlyList<string> SkillNames,
    IReadOnlyList<McpServerConfig> McpConfigs,
    string ProviderDesc,
    Settings Settings,
    StreamJsonPermissionGate? PermissionGate = null);

/// <summary>프로바이더/툴/MCP/스킬/엔진을 조립 (TS의 cli 부트스트랩 대응).</summary>
public static class AppBootstrap
{


    public static async Task<AppRuntime> BuildAsync(bool interactive, bool verbose, CancellationToken ct)
        => await BuildAsync(interactive, verbose, streamJsonPermissions: false, ct).ConfigureAwait(false);

    /// <param name="streamJsonPermissions">
    /// stream-json 영속 모드(true)면 확인 게이트를 만들어 confirmer 로 연결하고 결과에도 실어 준다.
    /// 확인 필요 판정이 permission_request 이벤트로 나가고 permission_response 로 돌아온다.
    /// </param>
    /// <param name="modelOverride">실행 인자 --model. 저장된 모델보다 우선하되 이번 실행에만 쓴다.</param>
    /// <param name="ignoreConfirm">--ignore-confirm(배치 자동화). 비대화형에서만 쓴다 — 확인이 필요한 모든 지점을 자동 승인하고
    /// 감사 로그(~/.mate/logs/audit.jsonl)에 남긴다. 대화형에서는 무시한다(사람이 있으니 확인한다).</param>
    /// <param name="appendSystemPrompt">--append-system-prompt. 값이 있으면 조립된 시스템 프롬프트 맨 끝에 빈 줄 하나를 두고
    /// 그대로 덧붙인다(claude CLI 의 같은 이름 옵션과 동일 동작). 세션 저장 대상에서 시스템 프롬프트는 이미 제외되므로
    /// 덧붙인 문구는 파일에 남지 않고, --resume 으로 다시 띄울 때 이번 실행의 인자값이 다시 적용된다.</param>
    public static async Task<AppRuntime> BuildAsync(
        bool interactive, bool verbose, bool streamJsonPermissions, CancellationToken ct, string? modelOverride = null,
        bool ignoreConfirm = false, string? appendSystemPrompt = null)
    {
        var cwd = Directory.GetCurrentDirectory();

        // 1) 설정 머지 (user → project → env)
        var settings = SettingsLoader.Load(cwd);
        // settings.json 의 logLevel(trace…off). 예전엔 읽기만 하고 적용하지 않아 "off" 여도 INFO 가 기록됐다.
        MoaiLog.Configure(settings.LogLevel);
        L10n.SetLanguage(settings.Language);
        TuiTheme.Apply(settings.Theme);   // 시맨틱 테마 적용(6종, invalid→carbon-dark 폴백)
        ApplySettingsToEnv(settings);
        NetworkPolicy.Offline = settings.Offline;   // 인터넷이 필요한 툴을 숨긴다(망분리 사내 배포)

        ConfigureSandbox(settings, cwd);

        // 감사 로그: 보관일을 넘긴 줄 정리 + 툴 실행 결과(ok/error)를 승인 기록에 잇는다(하위 에이전트 엔진 포함).
        AuditLog.Trim(settings.AuditRetentionDays);
        ToolEvents.Completed = AuditLog.Complete;
        if (settings.ManagedPolicy)
        {
            MoaiLog.Info("settings: managed policy file applied");
        }

        if (ignoreConfirm && settings.DisableIgnoreConfirm)
        {
            // 중앙 정책이 확인 없는 배치 실행을 금지했다 — 옵션을 무시하고 평소 판정(사람 없으면 거부)으로 간다.
            Console.Error.WriteLine(L10n.Get("permission.ignoreConfirmManaged"));
            ignoreConfirm = false;
        }
        else if (ignoreConfirm && settings.Permission == PermissionMode.Deny)
        {
            // permission=deny 는 --ignore-confirm 보다 우선한다 — 확인 지점마다 자동 승인하면 deny 가 무의미해진다.
            Console.Error.WriteLine(L10n.Get("permission.ignoreConfirmDenyMode"));
            ignoreConfirm = false;
        }
        else if (ignoreConfirm && interactive)
        {
            Console.Error.WriteLine(L10n.Get("permission.ignoreConfirmInteractive"));
            ignoreConfirm = false;
        }
        else if (ignoreConfirm)
        {
            Console.Error.WriteLine(L10n.Get("permission.ignoreConfirmActive", AuditLog.FilePath));
            MoaiLog.Info("permission: --ignore-confirm active (batch automation)");
        }

        // 2) 프로바이더: /provider·/model 저장값 → 환경변수 → 기본값. 키는 credentials.json 우선.
        ResolveCredentials();
        var credentials = new FileCredentialStore();
        // Claude 구독(OAuth) 토큰 공급자 — Providers 는 Config 를 모르므로 여기서 건다(갱신 포함).
        ProviderFactory.ClaudeAccessTokenProvider = new ClaudeOAuthStore(credentials).AccessTokenProvider;
        ProviderFactory.CodexTokensProvider = new CodexOAuthStore(credentials).TokensProvider;
        var profile = ProviderResolver.Resolve(settings, credentials, modelOverride);
        ActiveProvider.Current = profile;

        // /provider 가 대화 중 프로바이더를 바꿀 수 있게 감싼다(엔진·하위 에이전트·분류기가 같은 인스턴스를 쥔다).
        var model = new SwitchableChatModel(ProviderFactory.Create(profile, out var providerDesc));

        // Bash + 백그라운드 셸(run_in_background) 조회/종료 — CLI 전용(GUI 는 Bash 자체를 제외).
        var bashTool = new BashTool();
        var capabilities = new CapabilityState();
        var toolList = new List<ITool>(ToolRegistry.BuiltIn)
        {
            bashTool, new BashOutputTool(), new KillShellTool(), new RequestCapabilityTool()
        };

        // 닫힌 Office 문서 생성/검증(Open XML) — 전 플랫폼.
        toolList.Add(new MoaiCode.Tools.OpenXml.DocxCreateTool());
        toolList.Add(new MoaiCode.Tools.OpenXml.DocxEditTool());   // 기존 docx 템플릿 채우기(텍스트 치환).
        toolList.Add(new MoaiCode.Tools.OpenXml.XlsxCreateTool());
        toolList.Add(new MoaiCode.Tools.OpenXml.XlsxEditTool());   // 기존 xlsx 템플릿 채우기(셀 값 설정).
        toolList.Add(new MoaiCode.Tools.OpenXml.PptxCreateTool());
        toolList.Add(new MoaiCode.Tools.OpenXml.OfficeDocInspectTool());

        // 로컬 문서 청킹(오프라인, 서버무관) — 청크 생성/가져오기/벡터 검색.
        toolList.Add(new MoaiCode.Tools.OpenXml.ChunkBuildTool());
        toolList.Add(new MoaiCode.Tools.OpenXml.ChunkFetchTool());
        toolList.Add(new MoaiCode.Tools.OpenXml.ChunkSearchTool());

        // COM Office 편집 툴('열려있는 문서 편집')은 CLI 에서 제외 — MoAI Desktop(GUI) 전용.
        // (닫힌 문서 생성/검증 Open XML 툴은 위에서 이미 등록되어 CLI 에도 유지.)

        // 3) MCP 서버 — 보안(SEC-001): 프로젝트(작업 디렉터리) .mcp.json 은 신뢰하지 않는 저장소가 시작 시
        // 임의 프로세스를 실행하는 통로다. 기본은 사용자 홈 설정만 로드하고, MOAI_ALLOW_PROJECT_MCP=1 로
        // 명시적으로 신뢰했을 때만 프로젝트 MCP 를 로드한다.
        // 코드 지도(최대 3초)는 MCP 서버 기동(수 초)을 기다리는 동안 함께 만든다 — 시작 대기가 둘의 합이 되지 않게.
        var repoMapTask = Task.Run(() => RepoMapBuilder.Build(cwd, settings.RepoMapTokens), ct);
        var allowProjectMcp = IsEnvTruthy("MOAI_ALLOW_PROJECT_MCP");
        if (!allowProjectMcp && McpConfigLoader.HasProjectConfig(cwd))
        {
            Console.Error.WriteLine(
                "mate: project MCP config (.mcp.json) found but not loaded (untrusted). " +
                "Set MOAI_ALLOW_PROJECT_MCP=1 to enable it for this project.");
        }
        var mcpConfigs = McpConfigLoader.Discover(cwd, includeProjectScope: allowProjectMcp);
        var mcp = new McpManager();
        if (mcpConfigs.Count > 0)
        {
            if (verbose)
            {
                Console.WriteLine($"connecting {mcpConfigs.Count} MCP server(s)…");
            }

            try
            {
                await mcp.ConnectAllAsync(mcpConfigs, ct).ConfigureAwait(false);
                toolList.AddRange(mcp.Tools);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"mcp error: failed to connect mcp servers: {ex.Message}");
            }

            if (verbose)
            {
                foreach (var err in mcp.Errors)
                {
                    Console.WriteLine($"  mcp warn: {err}");
                }
            }
        }

        // 4) 스킬 — 우선순위 user > plugin > bundled. 로컬 비활성(/skills)로 끈 스킬은 제외.
        // 상시(passive) 스킬은 켜졌을 때만 본문을 시스템 프롬프트에 넣고, Skill 툴 목록에는 넣지 않는다.
        BundledSkills.EnsureExtracted();

        var activeSkills = SkillCatalog.ActiveSkills(cwd);
        var skills = activeSkills.Where(s => !s.Passive).ToList();
        var alwaysOnSkills = SkillTool.AlwaysOnSection(activeSkills.Where(s => s.Passive));
        var skillTool = new SkillTool(skills);
        if (skills.Count > 0)
        {
            toolList.Add(skillTool);
        }

        // 4b) 서브에이전트용 툴 스냅샷 (재귀 방지 — Agent/Task 툴 추가 전에 캡처).
        // AgentTool 은 게이트가 만들어진 뒤(아래 5)에 생성한다 — 하위 에이전트가 부모 게이트를 쓰도록(SEC-004).
        var subTools = new List<ITool>(toolList);
        var taskStore = new TaskStore();
        var runState = new TaskRunState();
        toolList.Add(new PlanCreateTool(taskStore));
        toolList.Add(new TaskCreateTool(taskStore));
        toolList.Add(new TaskListTool(taskStore));
        toolList.Add(new TaskUpdateTool(taskStore));

        // 대화형에서만 사용자 선택 툴 제공 (헤드리스/파이프에선 물어볼 수 없음).
        if (interactive)
        {
            toolList.Add(new AskUserQuestionTool());
        }

        var state = new AgentRuntimeState();
        var checkpoints = new CheckpointStore(cwd);

        // 5) 권한 게이트 (설정 우선, ask는 대화형에서만 프롬프트)
        // 보안: 비대화형(헤드리스/파이프)에서 ask 는 물어볼 수 없다. 예전엔 조용히 전면 자동승인이라
        // 위험했다 → 이제 기본은 '거부'하고, 자동승인은 명시적 opt-in(MOAI_YES=1 등 / permission=auto)만.
        // 영속 권한 규칙(Claude Code permissions.allow/deny). "항상 허용" 선택 시 여기에 저장된다.
        var rules = PermissionRules.LoadDefault(settings);
        void PersistAllow(string pattern) => rules.AddAllow(pattern);
        void SessionAllow(string pattern) => rules.AddSessionAllow(pattern);

        // 확인 프롬프트(원격 실행/파괴적 명령/워크스페이스 밖 쓰기). 대화형이면 터미널 다이얼로그,
        // stream-json 영속 모드면 permission_request 이벤트 왕복, 그 외 비대화형이면 거부.
        // "항상 허용"은 명령 prefix 스코프(Bash(ssh moai-ec2))로만 저장되므로 무차별 통과가 되지 않는다.
        StreamJsonPermissionGate? streamGate = null;
        IPermissionGate? confirmer;
        if (interactive)
        {
            confirmer = new SpectrePermissionGate(persistAllow: PersistAllow, sessionAllow: SessionAllow);
        }
        else if (streamJsonPermissions)
        {
            streamGate = new StreamJsonPermissionGate(StreamJsonRunner.Emit, PersistAllow, SessionAllow);
            confirmer = streamGate;
        }
        else
        {
            confirmer = null;
        }

        var headlessApprove = HeadlessAutoApprove();
        IPermissionGate baseGate = settings.Permission switch
        {
            PermissionMode.Deny => new DenyAllGate(),   // permission=deny 는 --ignore-confirm 보다 우선한다
            _ when ignoreConfirm => new AutoApproveGate(),
            PermissionMode.Auto => new AutoApproveGate(),
            _ => interactive
                ? new SpectrePermissionGate(persistAllow: PersistAllow, sessionAllow: SessionAllow)
                : (headlessApprove
                    ? new AutoApproveGate()
                    : streamGate is not null ? streamGate : new DenyAllGate()),
        };
        if (!interactive && settings.Permission == PermissionMode.Ask && !headlessApprove && !ignoreConfirm)
        {
            Console.Error.WriteLine(L10n.Get("permission.headlessDenied"));
        }
        // 규칙이 모르는 위험을 맥락으로 판정. 자동 승인이 일어나는 경로에서만 호출된다.
        // MOAI_RISK_CLASSIFIER=0 으로 끌 수 있다(오프라인/지연 민감 환경).
        // --ignore-confirm 에서는 분류기를 쓰지 않는다 — 판정 결과가 어차피 '확인 → 자동 승인' 으로 이어진다.
        var classifier = RiskClassifierEnabled() && !ignoreConfirm ? new LlmRiskClassifier(model) : null;

        IPermissionGate gate = new ModeAwarePermissionGate(
            state, baseGate, cwd, settings.ConfineToWorkspace, confirmer, classifier, rules, ignoreConfirm,
            shellCwd: () => bashTool.CurrentDirectory,
            classifyLocalActions: string.Equals(settings.RiskClassifierScope, "all", StringComparison.OrdinalIgnoreCase));

        // 하위 에이전트가 부모와 동일한 게이트를 쓰도록 여기서 생성해 툴 목록에 추가(SEC-004).
        subTools.RemoveAll(t => IsDisabledTool(t.Name, settings.DisabledTools));
        toolList.Add(new AgentTool(model, subTools, gate: gate, extraInstructions: () => alwaysOnSkills));
        // 설정으로 끈 툴은 모델에게 주지 않는다(하위 에이전트 포함).
        var removedTools = toolList.RemoveAll(t => IsDisabledTool(t.Name, settings.DisabledTools));
        if (removedTools > 0)
        {
            MoaiLog.Info($"tools: {removedTools} disabled by settings");
        }

        var observer = new HarnessToolObserver(settings, checkpoints, runState);
        // 단일 툴 결과의 컨텍스트 유입 상한(거대 출력 → 잦은 컴팩션 방지). MOAI_MAX_TOOL_RESULT_CHARS 로 조정, 0/음수면 무제한.
        var maxToolResultChars =
            int.TryParse(Environment.GetEnvironmentVariable("MOAI_MAX_TOOL_RESULT_CHARS"), out var mtc) ? mtc : 16_000;

        var engine = new QueryEngine(
            model, toolList, gate, observer, settings.MaxTurns,
            // 컨텍스트 창: 명시 설정(contextWindow) > 모델 목록이 알려 준 값(/provider·/model 이 저장) > 모델별 표·프로바이더 기본값.
            contextWindowTokens: settings.ContextWindowTokens > 0
                ? settings.ContextWindowTokens
                : profile.EffectiveContextWindow,
            maxTurnExtensions: settings.MaxTurnExtensions,
            pendingTasks: () => taskStore.All().Any(t => t.Status != MoaiCode.Tools.Tasks.TaskStatus.Completed),
            maxToolResultChars: maxToolResultChars,
            harvestMemories: true,
            log: MoaiLog.Info,   // 턴/툴/한도 이벤트를 ~/.moai/logs/moai.log 에 기록(진단용).
            currentPhase: taskStore.CurrentPhase,   // 페이즈 경계에서 하베스트→압축→다음 안내
            capabilities: capabilities,
            runState: runState);
        var promptCtx = BuildPromptContext(cwd, settings, toolList, await repoMapTask.ConfigureAwait(false), capabilities);
        // 시스템 프롬프트 조립(상시 스킬 변화에도 같은 조각을 쓴다). --append-system-prompt 값이 있으면
        // 맨 끝에 빈 줄 하나를 두고 덧붙인다 — 기존 섹션 구성·순서는 그대로.
        string BuildSystemPrompt(string? alwaysOn) =>
            SystemPromptBuilder.Build(promptCtx with { AlwaysOnSkills = alwaysOn })
            + (string.IsNullOrEmpty(appendSystemPrompt) ? "" : "\n\n" + appendSystemPrompt);
        engine.Seed(new[] { new SystemMessage(BuildSystemPrompt(alwaysOnSkills)) });

        string CaptureSessionState() => SessionRuntimeStateCodec.Serialize(runState, taskStore.ExportState());
        void RestoreSessionState(string json)
            => SessionRuntimeStateCodec.Restore(json, runState, stateJson => _ = taskStore.ImportState(stateJson));

        var ctx = new SlashContext(
            engine,
            new SessionStore(
                // 세션도 메모리와 같은 프로젝트 디렉토리에 담는다 — /resume 가 다른 작업
                // 디렉토리의 세션까지 뒤섞어 보여주던 문제를 막는다.
                ProjectMemory.SessionsDir(cwd),
                retainCount: settings.SessionRetainCount,
                retainDays: settings.SessionRetainDays),
            new HistoryStore(),
            checkpoints,
            state,
            toolList.Select(t => t.Name).ToList(),
            activeSkills.Select(s => s.Name).ToList(),
            mcpConfigs.Select(c => c.Name).ToList(),
            providerDesc,
            // /model 로 라이브 전환. 저장·컨텍스트 창은 아래 ProviderSetup 이 맡는다.
            model as IModelControl,
            null,
            // /usage: 모델별 로컬 토큰 누적.
            new UsageStore(),
            null,  // AccountInfo는 현재 사용하지 않음 (서버 연동 제거).
            rules,
            settings.ReasoningEffort,
            effort =>
            {
                SettingsWriter.Set(new Dictionary<string, string?> { ["reasoningEffort"] = effort });
                Environment.SetEnvironmentVariable("MOAI_REASONING_EFFORT", effort);
            },
            settings.Language,
            language =>
            {
                L10n.SetLanguage(language);
                SettingsWriter.Set(new Dictionary<string, string?> { ["language"] = language });
                Environment.SetEnvironmentVariable("MOAI_LANGUAGE", language);
            },
            PersistTheme: theme =>
            {
                TuiTheme.Apply(theme);
                SettingsWriter.Set(new Dictionary<string, string?> { ["theme"] = theme });
                Environment.SetEnvironmentVariable("MOAI_THEME", theme);
            },            // /skills: 전체 스킬(이름·출처·현재 활성) 조회.
            GetSkillChoices: () =>
            {
                var dis = SkillState.LoadDisabled();
                var on = SkillState.LoadEnabled();
                return SkillCatalog.DiscoverAll(cwd)
                    .Select(x => (x.Skill.Name,
                        x.Skill.Passive ? $"{x.Source} · {L10n.Get("slash.skills.alwaysOn")}" : x.Source,
                        Enabled: SkillState.IsActive(x.Skill, dis, on)))
                    .ToList();
            },
            // /skills: 상태 저장 + 라이브 SkillTool 재적재. 상시 스킬이 바뀌면 시스템 프롬프트도 바로 교체.
            SetDisabledSkills: disabledNames =>
            {
                var all = SkillCatalog.DiscoverAll(cwd).Select(x => x.Skill).ToList();
                SkillState.Save(all, disabledNames);
                var active = SkillCatalog.ActiveSkills(cwd);
                skillTool.Reload(active.Where(s => !s.Passive).ToList());
                var section = SkillTool.AlwaysOnSection(active.Where(s => s.Passive));
                if (section != alwaysOnSkills)
                {
                    alwaysOnSkills = section;
                    engine.ReplaceSeed(new[] { new SystemMessage(BuildSystemPrompt(section)) });
                }

                return L10n.Get("slash.skills.toggleSaved", active.Count, all.Count - active.Count);
            },
            // /install·/uninstall: Windows 셸 통합(PATH + 탐색기 우클릭 메뉴).
            InstallIntegration: () => WindowsIntegration.Install(L10n.Get("slash.install.menuLabel")),
            UninstallIntegration: WindowsIntegration.Uninstall,
            // /license: 스킬별 라이선스(이름·출처·라이선스) 조회.
            GetSkillLicenses: () => SkillCatalog.DiscoverAll(cwd)
                .Select(x => (x.Skill.Name, x.Source, x.Skill.License))
                .ToList(),
            PlanTree: () => MoaiCode.Tools.Tasks.PlanRender.PlainTree(taskStore.Phases()),
            ProviderSetup: new CliProviderSetup(
                cwd, model, credentials, settings.ContextWindowTokens > 0 ? null : engine.SetContextWindow,
                settings.ContextWindowTokens > 0 ? settings.ContextWindowTokens : null),
            CaptureSessionState: CaptureSessionState,
            RestoreSessionState: RestoreSessionState);

        return new AppRuntime(
            mcp, ctx, toolList, activeSkills.Select(s => s.Name).ToList(), mcpConfigs, providerDesc, settings, streamGate);
    }

    // 홈 아래에서 격리 안 명령이 고치면 격리 밖으로 이어지는 곳: MATE 데이터·설정 레이어, 로그인 셸 시작 파일, ssh·gpg, 사용자 실행 경로.
    private static readonly string[] ProtectedHomeEntries =
    {
        ".claude", ".bashrc", ".bash_profile", ".bash_login", ".bash_logout", ".profile", ".zshrc", ".zprofile", ".zshenv",
        ".pam_environment", ".ssh", ".gnupg", ".gitconfig", ".config/git", ".config/systemd", ".config/autostart",
        ".config/environment.d", ".local/bin", "bin",
    };

    /// <summary>
    /// 쓰기 폴더 안에서 읽기 전용으로 되돌릴 경로. 쓰기 폴더마다 .git/hooks·.git/config(core.hooksPath·fsmonitor 도 명령이 된다),
    /// 그리고 쓰기 폴더 안에 든 MATE 데이터 폴더와 <see cref="ProtectedHomeEntries"/> — mate 를 홈에서 켰을 때 홈 전체가 쓰기 폴더가 된다.
    /// </summary>
    internal static List<string> SandboxReadOnly(IReadOnlyList<string> writable, string home)
    {
        static bool Inside(string path, string dir) =>
            path == dir || path.StartsWith(Path.TrimEndingDirectorySeparator(dir) + Path.DirectorySeparatorChar, StringComparison.Ordinal);

        var candidates = writable.SelectMany(w => new[] { Path.Combine(w, ".git", "hooks"), Path.Combine(w, ".git", "config") })
            .Append(AppPaths.Home)
            .Concat(ProtectedHomeEntries.Select(e => Path.Combine(home, e)));
        return candidates.Select(Path.GetFullPath)
            .Where(p => writable.Any(w => Inside(p, w)))
            .Distinct(StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>
    /// 끝난 세션의 격리용 /tmp 를 지운다. 폴더 이름 끝의 프로세스 번호가 아직 살아 있으면 오래 켜 둔 세션이므로 남긴다
    /// (최상위 수정 시각만으로는 하루 넘게 켜 둔 mate 의 /tmp 를 새 mate 가 지웠다). 지우지 못한 폴더는 건너뛴다.
    /// </summary>
    internal static void CleanupSandboxTmp(string root)
    {
        string[] dirs;
        try
        {
            Directory.CreateDirectory(root);
            dirs = Directory.GetDirectories(root, "tmp-*");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return;
        }

        foreach (var old in dirs)
        {
            try
            {
                var dash = old.LastIndexOf('-');
                var alive = int.TryParse(old[(dash + 1)..], out var pid) && ProcessAlive(pid);
                if (!alive && Directory.GetLastWriteTimeUtc(old) < DateTime.UtcNow.AddDays(-1))
                {
                    Directory.Delete(old, recursive: true);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                MoaiLog.Debug($"sandbox: old tmp kept ({ex.GetType().Name})");
            }
        }
    }

    private static bool ProcessAlive(int pid)
    {
        try
        {
            using var p = System.Diagnostics.Process.GetProcessById(pid);
            return !p.HasExited;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            return false;
        }
    }

    // 격리 실행 설정: 방식·사용 가능 여부(시험 실행)·쓰기 경로·이 세션 전용 /tmp. 시작할 때 한 번.
    /// <summary>disabledTools 항목과 맞는지 — 정확히 같거나, 끝이 * 이면 앞부분 일치.</summary>
    internal static bool IsDisabledTool(string name, IReadOnlyList<string> disabled)
    {
        foreach (var d in disabled)
        {
            if (d.EndsWith('*')
                    ? name.StartsWith(d[..^1], StringComparison.Ordinal)
                    : string.Equals(name, d, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static void ConfigureSandbox(Settings settings, string cwd)
    {
        SandboxPolicy.Mode = settings.Sandbox switch
        {
            "required" => SandboxMode.Required,
            "off" => SandboxMode.Off,
            _ => SandboxMode.Auto,
        };
        SandboxPolicy.Network = settings.SandboxNetwork;   // Probe 가 이 값까지 시험하므로 먼저 정한다
        SandboxPolicy.Available = SandboxPolicy.Mode != SandboxMode.Off && MoaiCode.Tools.Bash.Sandbox.Probe();

        var home = AppPaths.UserHome;
        string Expand(string p) => p == "~" ? home : p.StartsWith("~/", StringComparison.Ordinal) ? Path.Combine(home, p[2..]) : p;
        var writable = new List<string> { Path.GetFullPath(cwd) };
        writable.AddRange(settings.SandboxWritable.Select(Expand).Where(Path.IsPathRooted));
        // 빌드 도구의 내려받기 캐시 — 읽기 전용이면 npm·nuget·gradle 빌드가 실패한다. 실행 파일이 놓이는 곳(~/.dotnet 등)은 넣지 않는다.
        writable.AddRange(new[] { ".cache", ".npm", ".nuget/packages", ".gradle/caches", ".m2/repository", ".cargo/registry", ".local/share/pnpm" }
            .Select(d => Path.Combine(home, d)).Where(Directory.Exists));
        SandboxPolicy.Writable = writable.Distinct(StringComparer.Ordinal).ToList();
        SandboxPolicy.ReadOnly = SandboxReadOnly(SandboxPolicy.Writable, home);

        if (SandboxPolicy.Active)
        {
            // 호스트 /tmp 의 소켓(tmux·ssh-agent·X11)이 보이지 않게 이 세션 전용 /tmp 를 쓴다.
            var root = AppPaths.Combine("sandbox");
            CleanupSandboxTmp(root);
            try
            {
                var tmp = Path.Combine(root, $"tmp-{AuditLog.SessionId}-{Environment.ProcessId}");
                Directory.CreateDirectory(tmp);
                if (!OperatingSystem.IsWindows())
                {
                    File.SetUnixFileMode(tmp, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                }

                SandboxPolicy.TmpDir = tmp;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                MoaiLog.Warn($"sandbox: private tmp not created ({ex.GetType().Name})");
            }

            MoaiLog.Info(SandboxPolicy.Network ? "sandbox: active (bubblewrap)" : "sandbox: active (bubblewrap, network off)");
        }
        else if (SandboxPolicy.RequiredButUnavailable)
        {
            Console.Error.WriteLine(L10n.Get("permission.sandboxRequiredMissing"));
            MoaiLog.Warn("sandbox: required but unavailable");
        }
        else if (SandboxPolicy.Mode == SandboxMode.Auto && OperatingSystem.IsLinux())
        {
            MoaiLog.Info("sandbox: unavailable (bwrap missing or user namespaces disabled)");
        }
    }

    private static PromptContext BuildPromptContext(string cwd, Settings settings, IReadOnlyList<ITool> tools, string? repoMap, CapabilityState capabilities)
    {
        var platform = OperatingSystem.IsWindows() ? "windows"
            : OperatingSystem.IsMacOS() ? "macos"
            : OperatingSystem.IsLinux() ? "linux"
            : "unknown";

        var model = ActiveProvider.Current.Model;
        var modelDescription = string.IsNullOrEmpty(model)
            ? null
            : $"You are powered by the model {model}.";

        return new PromptContext
        {
            WorkingDirectory = cwd,
            IsGitRepo = Directory.Exists(Path.Combine(cwd, ".git")),
            Platform = platform,
            OsVersion = RuntimeInformation.OSDescription,
            CurrentDate = DateTimeOffset.Now.ToString("yyyy-MM-dd"),
            ModelDescription = modelDescription,
            ClaudeMd = LoadProjectInstructions(cwd),
            MemoryIndex = ProjectMemory.LoadIndex(cwd),
            RepoMap = repoMap,
            OutputStyle = settings.OutputStyle,
            // 프로바이더·오프라인 때문에 숨긴 툴은 목록에도 넣지 않는다(엔진도 요청마다 같은 기준으로 거른다).
            ToolNames = tools.Where(t => t is not IConditionalTool { IsAvailable: false })
                .Where(t => ToolCapabilityCatalog.IsVisible(t.Name, capabilities))
                .Select(t => t.Name).ToList(),
            Offline = NetworkPolicy.Offline,
            Sandboxed = SandboxPolicy.Active,
            SandboxNetworkOff = SandboxPolicy.Active && !SandboxPolicy.Network,
        };
    }

    // CLAUDE.md / AGENTS.md 수집 (cwd 우선, 그다음 사용자 홈). 총 길이 제한.
    private static string? LoadProjectInstructions(string cwd)
    {
        var home = AppPaths.UserHome;
        var candidates = new[]
        {
            Path.Combine(cwd, "CLAUDE.md"),
            Path.Combine(cwd, "AGENTS.md"),
            Path.Combine(cwd, ".claude", "CLAUDE.md"),
            AppPaths.Combine("CLAUDE.md"),
            Path.Combine(home, ".claude", "CLAUDE.md"),
        };

        var parts = new List<string>();
        var total = 0;
        // 12KB에서는 실제 프로젝트 CLAUDE.md 하나가 통째로 빠질 수 있었다. 지침은
        // 잘라서라도 전달하고 전체 상한만 둔다.
        const int cap = 32000;
        foreach (var path in candidates)
        {
            if (!File.Exists(path))
            {
                continue;
            }

            try
            {
                var text = File.ReadAllText(path).Trim();
                if (text.Length == 0 || total >= cap)
                {
                    continue;
                }

                var remaining = cap - total;
                const string truncationMarker = "\n\n[project instructions truncated by MATE Builder]";
                var included = text.Length <= remaining
                    ? text
                    : remaining <= truncationMarker.Length
                        ? truncationMarker[..remaining]
                        : SafeHead(text, remaining - truncationMarker.Length) + truncationMarker;
                parts.Add($"## {path}\n{included}");
                total += included.Length;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException or PathTooLongException)
            {
                // skip unreadable or restricted files safely
            }
        }

        return parts.Count == 0 ? null : string.Join("\n\n", parts);
    }

    // 지침 트렁케이션용 — 서로게이트 쌍(한글 등) 중간에서 자르면 직렬화에서 U+FFFD 로 치환된다.
    private static string SafeHead(string text, int maxChars)
    {
        if (text.Length <= maxChars)
        {
            return text;
        }

        var end = maxChars;
        if (end > 0 && char.IsLowSurrogate(text[end]))
        {
            end--;   // 쌍의 앞 절반에 걸리면 그 앞에서 자른다
        }

        return text[..end];
    }

    // 비대화형에서 위험 툴 자동 승인 opt-in. MOAI_YES / MOAI_APPROVE / MOAI_AUTO_APPROVE = 1/true/yes.
    // 위험 판정 분류기 on/off. 기본 켜짐 — MOAI_RISK_CLASSIFIER=0/false/off 로 끈다.
    // 환경변수가 "1/true/on/yes"(대소문자 무시)면 참. 미설정/그 외는 거짓.
    private static bool IsEnvTruthy(string name)
    {
        var v = Environment.GetEnvironmentVariable(name);
        return !string.IsNullOrEmpty(v)
            && (v.Equals("1", StringComparison.Ordinal)
                || v.Equals("true", StringComparison.OrdinalIgnoreCase)
                || v.Equals("on", StringComparison.OrdinalIgnoreCase)
                || v.Equals("yes", StringComparison.OrdinalIgnoreCase));
    }

    private static bool RiskClassifierEnabled()
    {
        var v = Environment.GetEnvironmentVariable("MOAI_RISK_CLASSIFIER");
        if (string.IsNullOrEmpty(v))
        {
            return true;
        }

        return !(v.Equals("0", StringComparison.Ordinal)
                 || v.Equals("false", StringComparison.OrdinalIgnoreCase)
                 || v.Equals("off", StringComparison.OrdinalIgnoreCase));
    }

    private static bool HeadlessAutoApprove()
    {
        foreach (var name in new[] { "MOAI_YES", "MOAI_APPROVE", "MOAI_AUTO_APPROVE" })
        {
            var v = Environment.GetEnvironmentVariable(name);
            if (!string.IsNullOrEmpty(v)
                && (v.Equals("1", StringComparison.Ordinal)
                    || v.Equals("true", StringComparison.OrdinalIgnoreCase)
                    || v.Equals("yes", StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }
        }

        return false;
    }

    private static void ApplySettingsToEnv(Settings s)
    {
        var effectiveEffort = s.CodingReasoningEffort ?? s.ReasoningEffort;
        if (!string.IsNullOrEmpty(effectiveEffort)
            && string.IsNullOrEmpty(Environment.GetEnvironmentVariable("MOAI_REASONING_EFFORT"))
            && string.IsNullOrEmpty(Environment.GetEnvironmentVariable("ZAI_REASONING_EFFORT"))
            && string.IsNullOrEmpty(Environment.GetEnvironmentVariable("MOAI_EFFORT")))
        {
            Environment.SetEnvironmentVariable("MOAI_REASONING_EFFORT", effectiveEffort);
            MoaiLog.Info($"reasoning effort: {effectiveEffort}{(s.CodingReasoningEffort is null ? "" : " (coding override)")}");
        }

        if (!string.IsNullOrEmpty(s.Theme)
            && string.IsNullOrEmpty(Environment.GetEnvironmentVariable("MOAI_THEME"))
            && string.IsNullOrEmpty(Environment.GetEnvironmentVariable("ZAI_THEME")))
        {
            Environment.SetEnvironmentVariable("MOAI_THEME", s.Theme);
        }
    }

    private static void ResolveCredentials()
    {
        // 환경변수(launcher 스크립트 등)가 우선. 비어 있을 때만 저장소(auth set)에서 복원.
        // 프로바이더 키는 ProviderResolver 가 저장소를 먼저 본다(여기서 환경변수로 옮기지 않는다).
        RestoreFromStore("GEMINI_API_KEY"); // WebSearch(Gemini) — auth set gemini 로 저장한 키
    }

    private static void RestoreFromStore(string name)
    {
        if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable(name)))
        {
            return;
        }

        var stored = new FileCredentialStore().Get(name);
        if (!string.IsNullOrEmpty(stored))
        {
            Environment.SetEnvironmentVariable(name, stored);
        }
    }
}
