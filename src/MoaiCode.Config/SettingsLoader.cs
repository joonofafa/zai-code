using System.Text.Json;
using MoaiCode.Core;
using MoaiCode.Core.Tools;
using MoaiCode.Localization;

namespace MoaiCode.Config;

/// <summary>
/// 3-tier 설정 로더. user(~/.claude, ~/.moai) → project(./.claude) → env 순으로
/// 머지하며 뒤 레이어가 앞을 덮어씀. JSONC(주석/trailing comma) 허용.
/// </summary>
public static class SettingsLoader
{
    private static readonly JsonDocumentOptions JsonOptions = new()
    {
        CommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    /// <summary>
    /// 중앙 정책 파일 — 관리자(보안 담당)가 배포하고 사용자는 고칠 수 없는 자리에 둔다
    /// (Linux·macOS <c>/etc/mate/managed-settings.json</c>, Windows <c>%ProgramData%\MATE Builder\managed-settings.json</c>).
    /// 다른 모든 레이어와 환경변수 뒤에 적용되므로 여기 적힌 키는 사용자가 바꿀 수 없다(적지 않은 키는 사용자 몫).
    /// 경로를 환경변수로 바꾸는 길은 두지 않는다 — 빈 파일을 가리켜 정책을 벗을 수 있기 때문이다. 테스트만 이 속성을 바꾼다.
    /// </summary>
    public static string ManagedSettingsPath { get; set; } = OperatingSystem.IsWindows()
        ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "MATE Builder", "managed-settings.json")
        : "/etc/mate/managed-settings.json";

    public static Settings Load(string workingDirectory)
    {
        var home = AppPaths.UserHome;

        var settings = Settings.Default;
        // ~/.claude 는 Claude Code(별개 제품)의 설정 파일 — 공유 설정은 받되 model 은 상속하지 않는다
        // (Claude Code 모델명 "opus[1m]" 등이 moai 게이트웨이로 새어 404 나던 문제 방지). 모델은 ~/.moai + env 만.
        // 권한 allow 규칙도 받지 않는다(deny 만) — Claude Code 에 걸어 둔 `Bash(pkill:*)`·`Bash(sudo chown:*)` 가
        // mate 에서 조용히 자동 승인되던 문제(2026-11-03 검토). 막는 규칙은 어디서 왔든 지킨다.
        settings = ApplyLayer(
            settings,
            Path.Combine(home, ".claude", "settings.json"),
            allowSensitive: true,
            allowAutomation: true,
            allowPermissionRules: false,
            allowModel: false);
        settings = ApplyLayer(
            settings,
            AppPaths.Combine("settings.json"),
            allowSensitive: true,
            allowAutomation: true,
            allowPermissionRules: true,
            allowModel: true);

        // 보안: 프로젝트 레이어는 민감/실행/권한 관련 키를 덮어쓰지 못한다. 프로젝트 .claude 도 model 미상속.
        settings = ApplyLayer(
            settings,
            Path.Combine(workingDirectory, ".claude", "settings.json"),
            allowSensitive: false,
            allowAutomation: false,
            allowPermissionRules: false,
            allowModel: false);

        settings = ApplyEnv(settings);
        return File.Exists(ManagedSettingsPath) ? ApplyManagedJson(settings, File.ReadAllText(ManagedSettingsPath)) : settings;
    }

    /// <summary>중앙 정책 레이어를 머지한다 — 모든 키를 받고, 중앙 전용 키(disableIgnoreConfirm)도 여기서만 읽는다.</summary>
    public static Settings ApplyManagedJson(Settings baseline, string json)
    {
        var merged = ApplyJson(baseline, json, allowSensitive: true, allowAutomation: true, allowPermissionRules: true, allowModel: true, managed: true);
        return merged with { ManagedPolicy = true };
    }

    /// <summary>JSON 한 레이어를 머지 (없는 키는 기존 값 유지). 순수 함수 — 테스트 용이.</summary>
    public static Settings ApplyJson(Settings baseline, string json)
        => ApplyJson(baseline, json, allowSensitive: true, allowAutomation: true, allowPermissionRules: true);

    /// <summary>레이어별 게이트를 명시하는 머지 — 프로젝트 레이어(신뢰 불가) 검증용 테스트가 쓴다.</summary>
    public static Settings ApplyJson(
        Settings baseline,
        string json,
        bool allowSensitive,
        bool allowAutomation,
        bool allowPermissionRules)
        => ApplyJson(baseline, json, allowSensitive, allowAutomation, allowPermissionRules, allowModel: true);

    private static Settings ApplyJson(
        Settings baseline,
        string json,
        bool allowSensitive,
        bool allowAutomation,
        bool allowPermissionRules,
        bool allowModel = true,
        bool managed = false)
    {
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(json, JsonOptions);
        }
        catch (JsonException)
        {
            return baseline;
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return baseline;
            }

            return baseline with
            {
                // 모델은 moai 전용 네임스페이스(게이트웨이 모델명)라 ~/.claude(Claude Code 설정)에서
                // 상속하지 않는다. Claude Code 의 model(예: "opus[1m]")이 새어들어와 게이트웨이 404 를
                // 내던 문제 방지 — moai 는 ~/.moai + env(+/model) 에서만 모델을 받는다.
                Model = allowModel ? GetString(root, "model", "model_id") ?? baseline.Model : baseline.Model,
                // 프로바이더 선택·주소는 키가 실려 나가는 곳을 정한다 — 사용자 레이어(~/.mate)에서만 받는다.
                // 예전 최상위 provider/baseUrl 키(upstream 서버 시절 잔재)는 읽지 않는다.
                ActiveProvider = allowSensitive && allowModel
                    ? GetString(root, "activeProvider") ?? baseline.ActiveProvider
                    : baseline.ActiveProvider,
                Providers = allowSensitive && allowModel
                    ? MergeProviders(baseline.Providers, root)
                    : baseline.Providers,
                Language = L10n.NormalizeLanguage(GetString(root, "language", "locale", "uiLanguage", "ui_language"))
                           ?? baseline.Language,
                Theme = GetString(root, "theme") ?? baseline.Theme,
                ReasoningEffort = NormalizeEffort(GetString(root, "reasoningEffort", "reasoning_effort", "effort"))
                                  ?? baseline.ReasoningEffort,
                CodingReasoningEffort = allowSensitive
                    ? NormalizeEffort(GetString(root, "codingReasoningEffort", "coding_reasoning_effort")) ?? baseline.CodingReasoningEffort
                    : baseline.CodingReasoningEffort,
                RiskClassifierScope = allowSensitive
                    ? NormalizeRiskClassifierScope(GetString(root, "riskClassifierScope", "risk_classifier_scope")) ?? baseline.RiskClassifierScope
                    : baseline.RiskClassifierScope,
                ProxyUrl = allowSensitive ? GetString(root, "proxyUrl", "proxy_url", "proxy") ?? baseline.ProxyUrl : baseline.ProxyUrl,
                ProxyUser = allowSensitive ? GetString(root, "proxyUser", "proxy_user") ?? baseline.ProxyUser : baseline.ProxyUser,
                ProxyBypass = allowSensitive ? GetString(root, "proxyBypass", "proxy_bypass", "noProxy") ?? baseline.ProxyBypass : baseline.ProxyBypass,
                Permission = allowSensitive
                    ? ParsePermission(GetString(root, "permission", "permissionMode")) ?? baseline.Permission
                    : baseline.Permission,
                LogLevel = allowSensitive ? GetString(root, "logLevel", "log_level") ?? baseline.LogLevel : baseline.LogLevel,
                MaxTurns = GetInt(root, "maxTurns", "max_turns") ?? baseline.MaxTurns,
                MaxTurnExtensions = Math.Max(0, GetInt(root, "maxTurnExtensions", "max_turn_extensions") ?? baseline.MaxTurnExtensions),
                OutputStyle = GetString(root, "outputStyle", "output_style") ?? baseline.OutputStyle,
                LintCommand = allowAutomation
                    ? GetString(root, "lintCommand", "lint_cmd", "lintCmd") ?? baseline.LintCommand
                    : baseline.LintCommand,
                TestCommand = allowAutomation
                    ? GetString(root, "testCommand", "test_cmd", "testCmd") ?? baseline.TestCommand
                    : baseline.TestCommand,
                AutoLint = allowAutomation
                    ? GetBool(root, "autoLint", "auto_lint") ?? baseline.AutoLint
                    : baseline.AutoLint,
                AutoTest = allowAutomation
                    ? GetBool(root, "autoTest", "auto_test") ?? baseline.AutoTest
                    : baseline.AutoTest,
                TestGate = allowAutomation
                    ? GetBool(root, "testGate", "test_gate") ?? baseline.TestGate
                    : baseline.TestGate,
                RepoMapTokens = GetInt(root, "repoMapTokens", "repo_map_tokens") ?? baseline.RepoMapTokens,
                // 세션 보존 임계값은 settings.json 전용(env 미노출 — 런타임 설정 방침).
                SessionRetainCount = allowSensitive
                    ? GetInt(root, "sessionRetainCount", "session_retain_count") ?? baseline.SessionRetainCount
                    : baseline.SessionRetainCount,
                SessionRetainDays = allowSensitive
                    ? GetInt(root, "sessionRetainDays", "session_retain_days") ?? baseline.SessionRetainDays
                    : baseline.SessionRetainDays,
                // 체크포인트·워크스페이스 탈출 제한은 안전장치다 — 신뢰할 수 없는 프로젝트
                // 레이어가 끄게 두면 롤백 불능·임의 경로 접근이 무확인으로 풀린다.
                Checkpoints = allowSensitive
                    ? GetBool(root, "checkpoints", "autoCheckpoint", "auto_checkpoint") ?? baseline.Checkpoints
                    : baseline.Checkpoints,
                ConfineToWorkspace = allowSensitive
                    ? GetBool(root, "confineToWorkspace", "confine_to_workspace", "confine") ?? baseline.ConfineToWorkspace
                    : baseline.ConfineToWorkspace,
                // 오프라인도 운영 정책이다 — 저장소가 몰래 끄지 못하게 사용자 레이어에서만 읽는다.
                Offline = allowSensitive
                    ? GetBool(root, "offline") ?? baseline.Offline
                    : baseline.Offline,
                ContextWindowTokens = GetInt(root, "contextWindow", "context_window", "contextWindowTokens")
                                      ?? baseline.ContextWindowTokens,
                // 규칙은 사용자 레이어에서만 수용한다. 프로젝트 레이어는 권한 승격 방지.
                AllowRules = allowPermissionRules ? MergeRules(baseline.AllowRules, GetRuleList(root, "allow")) : baseline.AllowRules,
                // deny 는 막는 쪽이라 어느 레이어든 받는다 — ~/.claude, 프로젝트 .claude 의 금지 목록도 지킨다.
                DenyRules = MergeRules(baseline.DenyRules, GetRuleList(root, "deny")),
                // 격리 설정도 운영 정책 — 사용자 레이어에서만(저장소가 끄거나 쓰기 경로를 넓히지 못하게).
                Sandbox = allowSensitive
                    ? NormalizeSandbox(GetString(root, "sandbox") ?? (GetBool(root, "sandbox") is { } sb ? (sb ? "auto" : "off") : null)) ?? baseline.Sandbox
                    : baseline.Sandbox,
                SandboxWritable = allowSensitive && root.TryGetProperty("sandboxWritable", out var sw) && sw.ValueKind == JsonValueKind.Array
                    ? ReadStringArray(sw)
                    : baseline.SandboxWritable,
                SandboxNetwork = allowSensitive
                    ? GetBool(root, "sandboxNetwork", "sandbox_network") ?? baseline.SandboxNetwork
                    : baseline.SandboxNetwork,
                AuditRetentionDays = allowSensitive
                    ? GetInt(root, "auditRetentionDays", "audit_retention_days") ?? baseline.AuditRetentionDays
                    : baseline.AuditRetentionDays,
                DisabledTools = root.TryGetProperty("disabledTools", out var dt) && dt.ValueKind == JsonValueKind.Array
                    ? MergeRules(baseline.DisabledTools, ReadStringArray(dt))
                    : baseline.DisabledTools,
                DisableIgnoreConfirm = managed
                    ? GetBool(root, "disableIgnoreConfirm", "disable_ignore_confirm") ?? baseline.DisableIgnoreConfirm
                    : baseline.DisableIgnoreConfirm,
            };
        }
    }

    private static Settings ApplyLayer(
        Settings baseline,
        string path,
        bool allowSensitive,
        bool allowAutomation,
        bool allowPermissionRules,
        bool allowModel = true)
        // deny 규칙은 모든 레이어에서 받는다(저장소가 금지 목록을 함께 배포할 수 있게). allow 는 allowPermissionRules 일 때만.
    {
        if (!File.Exists(path))
        {
            return baseline;
        }

        return ApplyJson(
            baseline,
            File.ReadAllText(path),
            allowSensitive,
            allowAutomation,
            allowPermissionRules,
            allowModel);
    }

    public static Settings ApplyEnv(Settings baseline)
    {
        var language = L10n.NormalizeLanguage(Environment.GetEnvironmentVariable("MOAI_LANGUAGE"));
        var theme = Environment.GetEnvironmentVariable("MOAI_THEME")
                    ?? Environment.GetEnvironmentVariable("ZAI_THEME");
        var effort = NormalizeEffort(Environment.GetEnvironmentVariable("MOAI_REASONING_EFFORT")
                                     ?? Environment.GetEnvironmentVariable("ZAI_REASONING_EFFORT")
                                     ?? Environment.GetEnvironmentVariable("MOAI_EFFORT"));
        var codingEffort = NormalizeEffort(Environment.GetEnvironmentVariable("MOAI_CODING_REASONING_EFFORT"));
        var riskScope = NormalizeRiskClassifierScope(Environment.GetEnvironmentVariable("MOAI_RISK_CLASSIFIER_SCOPE"));
        var proxy = Environment.GetEnvironmentVariable("MOAI_PROXY")
                    ?? Environment.GetEnvironmentVariable("HTTPS_PROXY")
                    ?? Environment.GetEnvironmentVariable("https_proxy")
                    ?? Environment.GetEnvironmentVariable("HTTP_PROXY")
                    ?? Environment.GetEnvironmentVariable("http_proxy");
        var perm = ParsePermission(Environment.GetEnvironmentVariable("MOAI_PERMISSION"));
        var lint = Environment.GetEnvironmentVariable("MOAI_LINT_CMD");
        var test = Environment.GetEnvironmentVariable("MOAI_TEST_CMD");
        var autoLint = ParseBool(Environment.GetEnvironmentVariable("MOAI_AUTO_LINT"));
        var autoTest = ParseBool(Environment.GetEnvironmentVariable("MOAI_AUTO_TEST"));
        var checkpoints = ParseBool(Environment.GetEnvironmentVariable("MOAI_CHECKPOINTS"));
        var confine = ParseBool(Environment.GetEnvironmentVariable("MOAI_CONFINE_WORKSPACE"));
        var offline = ParseBool(Environment.GetEnvironmentVariable("MOAI_OFFLINE"));
        var sandbox = NormalizeSandbox(Environment.GetEnvironmentVariable("MOAI_SANDBOX"));
        var maxTurns = ParseInt(Environment.GetEnvironmentVariable("MOAI_MAX_TURNS"));
        var maxTurnExtensions = ParseInt(Environment.GetEnvironmentVariable("MOAI_MAX_TURN_EXTENSIONS"));

        return baseline with
        {
            Language = language ?? baseline.Language,
            Theme = theme ?? baseline.Theme,
            ReasoningEffort = effort ?? baseline.ReasoningEffort,
            CodingReasoningEffort = codingEffort ?? baseline.CodingReasoningEffort,
            RiskClassifierScope = riskScope ?? baseline.RiskClassifierScope,
            ProxyUrl = proxy ?? baseline.ProxyUrl,
            Permission = perm ?? baseline.Permission,
            LintCommand = lint ?? baseline.LintCommand,
            TestCommand = test ?? baseline.TestCommand,
            AutoLint = autoLint ?? baseline.AutoLint,
            AutoTest = autoTest ?? baseline.AutoTest,
            Checkpoints = checkpoints ?? baseline.Checkpoints,
            ConfineToWorkspace = confine ?? baseline.ConfineToWorkspace,
            Offline = offline ?? baseline.Offline,
            Sandbox = sandbox ?? baseline.Sandbox,
            MaxTurns = maxTurns ?? baseline.MaxTurns,
            MaxTurnExtensions = maxTurnExtensions is { } ext ? Math.Max(0, ext) : baseline.MaxTurnExtensions,
        };
    }

    // providers.<id>.{baseUrl, model, visionModel} — 레이어 사이에는 프로바이더 항목 단위로 덮어쓴다.
    private static IReadOnlyDictionary<string, ProviderSettings> MergeProviders(
        IReadOnlyDictionary<string, ProviderSettings> baseline, JsonElement root)
    {
        if (!root.TryGetProperty("providers", out var providers) || providers.ValueKind != JsonValueKind.Object)
        {
            return baseline;
        }

        var merged = new Dictionary<string, ProviderSettings>(baseline, StringComparer.OrdinalIgnoreCase);
        foreach (var p in providers.EnumerateObject())
        {
            if (p.Value.ValueKind != JsonValueKind.Object || ProviderCatalog.Parse(p.Name) is not { } kind)
            {
                continue;
            }

            // visionModel 은 빈 문자열("사용 안 함")도 값이라 GetString(빈 값 무시)을 쓰지 않는다.
            var vision = p.Value.TryGetProperty("visionModel", out var v) && v.ValueKind == JsonValueKind.String
                ? v.GetString()
                : null;
            var claudeOAuth = p.Value.TryGetProperty("claudeOAuth", out var o) && o.ValueKind is JsonValueKind.True or JsonValueKind.False
                ? o.GetBoolean()
                : (bool?)null;
            var codexOAuth = p.Value.TryGetProperty("codexOAuth", out var c) && c.ValueKind is JsonValueKind.True or JsonValueKind.False
                ? c.GetBoolean()
                : (bool?)null;
            merged[ProviderCatalog.Id(kind)] = new ProviderSettings(
                GetString(p.Value, "baseUrl"), GetString(p.Value, "model"), vision, GetInt(p.Value, "contextWindow"), claudeOAuth, codexOAuth);
        }

        return merged;
    }

    private static string? GetString(JsonElement obj, params string[] keys)
    {
        foreach (var key in keys)
        {
            if (obj.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String)
            {
                var s = v.GetString();
                if (!string.IsNullOrEmpty(s))
                {
                    return s;
                }
            }
        }

        return null;
    }

    // permissions.{allow|deny} 배열(Claude Code 형식) 우선, 없으면 top-level {allow|deny}.
    // "auto"/"required"/"off" (true → auto, false → off). 모르는 값은 null(앞 레이어 유지).
    private static string? NormalizeSandbox(string? v) => v?.Trim().ToLowerInvariant() switch
    {
        "auto" or "on" or "true" or "1" or "yes" => "auto",
        "required" or "require" or "strict" => "required",
        "off" or "false" or "0" or "no" => "off",
        _ => null,
    };

    private static IReadOnlyList<string> GetRuleList(JsonElement root, string key)
    {
        if (root.TryGetProperty("permissions", out var perms) &&
            perms.ValueKind == JsonValueKind.Object &&
            perms.TryGetProperty(key, out var arr) &&
            arr.ValueKind == JsonValueKind.Array)
        {
            return ReadStringArray(arr);
        }

        if (root.TryGetProperty(key, out var top) && top.ValueKind == JsonValueKind.Array)
        {
            return ReadStringArray(top);
        }

        return Array.Empty<string>();
    }

    private static IReadOnlyList<string> ReadStringArray(JsonElement arr)
    {
        var list = new List<string>();
        foreach (var e in arr.EnumerateArray())
        {
            if (e.ValueKind == JsonValueKind.String && e.GetString() is { Length: > 0 } s)
            {
                list.Add(s);
            }
        }

        return list;
    }

    private static IReadOnlyList<string> MergeRules(IReadOnlyList<string> baseline, IReadOnlyList<string> added)
    {
        if (added.Count == 0)
        {
            return baseline;
        }

        var seen = new HashSet<string>(baseline, StringComparer.Ordinal);
        var merged = new List<string>(baseline);
        foreach (var r in added)
        {
            if (seen.Add(r))
            {
                merged.Add(r);
            }
        }

        return merged;
    }

    private static int? GetInt(JsonElement obj, params string[] keys)
    {
        foreach (var key in keys)
        {
            if (obj.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.Number
                && v.TryGetInt32(out var n))
            {
                return n;
            }
        }

        return null;
    }

    private static bool? GetBool(JsonElement obj, params string[] keys)
    {
        foreach (var key in keys)
        {
            if (!obj.TryGetProperty(key, out var v))
            {
                continue;
            }

            if (v.ValueKind is JsonValueKind.True)
            {
                return true;
            }

            if (v.ValueKind is JsonValueKind.False)
            {
                return false;
            }
        }

        return null;
    }

    private static PermissionMode? ParsePermission(string? value) => value?.ToLowerInvariant() switch
    {
        "ask" => PermissionMode.Ask,
        "auto" => PermissionMode.Auto,
        "deny" => PermissionMode.Deny,
        _ => null,
    };

    private static bool? ParseBool(string? value) => value?.ToLowerInvariant() switch
    {
        "1" or "true" or "yes" or "on" => true,
        "0" or "false" or "no" or "off" => false,
        _ => null,
    };

    private static int? ParseInt(string? value) =>
        int.TryParse(value, out var n) && n > 0 ? n : null;

    private static string? NormalizeEffort(string? value)
    {
        var v = value?.Trim().ToLowerInvariant();
        return v is "low" or "medium" or "high" ? v : null;
    }

    private static string? NormalizeRiskClassifierScope(string? value)
    {
        var v = value?.Trim().ToLowerInvariant();
        return v is "external" or "all" ? v : null;
    }
}
