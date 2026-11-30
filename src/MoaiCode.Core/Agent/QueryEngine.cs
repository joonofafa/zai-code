using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using MoaiCode.Core.Agent.Prompts;
using MoaiCode.Core.Memory;
using MoaiCode.Core.Messages;
using MoaiCode.Core.Tools;

namespace MoaiCode.Core.Agent;

/// <summary>
/// 상태를 가진 대화 엔진 (TS QueryEngine 대응 — 메시지 스토어 소유).
/// 모델 스트리밍 → 권한 게이트 → 툴 디스패치 → 결과 주입 → 재진입(멀티턴).
/// 복구 분기(reactive compact / provider fallback 등)는 후속 상태머신화.
/// 설계 근거: ../../CSHARP_PORT_PLAN.md 4.1.
/// </summary>
public sealed class QueryEngine
{
    private readonly IChatModel _model;
    private readonly IReadOnlyList<ITool> _tools;
    private readonly IPermissionGate _gate;
    private readonly IToolObserver _observer;
    private readonly int _maxTurns;
    private readonly string _workingDirectory;
    private readonly CapabilityState? _capabilities;
    private readonly TaskRunState? _runState;

    // 컨텍스트 관리: 누적 토큰이 이 선을 넘으면 선제 컴팩션 (창의 약 70%).
    private int _compactTokens;
    private const int MaxContextRecoveries = 3;

    // 페이즈 경계 컴팩션 게이트: 경계 도달 시에도 토큰 사용이 이 선(창의 30%) 미만이면
    // 컨텍스트가 작아 압축 손실/비용이 이득보다 크다 — 하베스트·압축을 건너뛰고 턴 예산 리셋만.
    private int _phaseCompactFloorTokens;

    // 스트림이 응답 도중에 끊겼을 때(transient), 부분 응답을 버리고 같은 요청을 재전송하는 최대 횟수.
    // (RetryingChatModel 은 아직 아무것도 출력 안 된 pre-yield 끊김만 재시도하므로, mid-stream 은 여기서.)
    private const int MaxStreamRetries = 3;

    // 단일 툴 결과가 컨텍스트에 들어갈 때의 문자 상한. 거대한 grep/bash/read 출력이 창을 폭주시켜
    // 잦은(손실 있는) 컴팩션을 유발하는 것을 막는다. <=0 이면 무제한. UI 표시는 원문 그대로.
    private readonly int _maxToolResultChars;

    // max_turns 도달 시 곧장 멈추지 않고, 압축 후 턴을 연장할 수 있는 최대 횟수.
    // 설정(Settings.MaxTurnExtensions, MOAI_MAX_TURN_EXTENSIONS)이 없을 때의 기본값.
    private const int DefaultMaxTurnExtensions = 3;

    // max_turns 도달 시 압축 후 연장할지. 메인 에이전트는 true(긴 작업 지속),
    // 서브에이전트는 false(빠른 보조 — 무한정 길어지면 안 됨).
    private readonly bool _extendTurns;

    // 턴 연장 상한(설정값, 없으면 DefaultMaxTurnExtensions).
    private readonly int _maxTurnExtensions;

    private readonly List<Message> _seed = new();
    private readonly List<Message> _messages = new();
    private readonly ReadTracker _reads = new();

    // 이번 SubmitAsync 의 원래 사용자 요청 — 컴팩션/연장 후 표류 방지를 위해 다시 고정(re-anchor).
    private string _goal = string.Empty;

    // 미완료 작업이 남아있는지(task list). 모델이 일을 남긴 채 종료하려 하면 완료를 독려하는 데 사용.
    private readonly Func<bool>? _pendingTasks;

    // 선제 압축 시 durable 사실을 자동으로 메모리에 저장할지 (main 세션만 true; 서브에이전트/기타는 false).
    private readonly bool _harvestMemories;

    // 턴/툴/한도 이벤트 진단 로그 싱크(ASCII 메타데이터만). Core 는 Config(MoaiLog)를 참조할 수 없어
    // (순환), CLI 가 MoaiLog.Info 를 주입한다. null 이면 no-op.
    private readonly Action<string> _log;

    // 페이즈드 플랜의 현재 진행 페이즈 번호(완료·미사용이면 null). Core 는 Tools.Tasks 를 참조할 수 없어
    // CLI 가 taskStore.CurrentPhase 를 콜백으로 주입한다. 페이즈가 완료되어 다음으로 넘어가면
    // (경계) 하베스트 → 압축 → 다음 페이즈 안내를 순서대로 수행한다.
    private readonly Func<int?>? _currentPhase;
    private int? _lastSeenPhase;

    public QueryEngine(
        IChatModel model,
        IReadOnlyList<ITool> tools,
        IPermissionGate? gate = null,
        IToolObserver? observer = null,
        int maxTurns = 12,
        string? workingDirectory = null,
        int contextWindowTokens = 200_000,
        bool extendTurns = true,
        int maxTurnExtensions = DefaultMaxTurnExtensions,
        Func<bool>? pendingTasks = null,
        int maxToolResultChars = 16_000,
        bool harvestMemories = false,
        Action<string>? log = null,
        Func<int?>? currentPhase = null,
        MoaiCode.Core.Diff.FileChangeJournal? fileChanges = null,
        CapabilityState? capabilities = null,
        TaskRunState? runState = null)
    {
        FileChanges = fileChanges ?? new MoaiCode.Core.Diff.FileChangeJournal();
        _ownsFileChanges = fileChanges is null;
        _model = model;
        _tools = tools;
        _gate = gate ?? new AutoApproveGate();
        _observer = observer ?? NullToolObserver.Instance;
        _maxTurns = maxTurns;
        _workingDirectory = workingDirectory ?? Directory.GetCurrentDirectory();
        _capabilities = capabilities;
        _runState = runState;
        _compactTokens = Math.Max(1_000, contextWindowTokens * 70 / 100);
        _phaseCompactFloorTokens = Math.Max(500, contextWindowTokens * 30 / 100);
        _extendTurns = extendTurns;
        _maxTurnExtensions = Math.Max(0, maxTurnExtensions);
        _pendingTasks = pendingTasks;
        _maxToolResultChars = maxToolResultChars;
        _harvestMemories = harvestMemories;
        _log = log ?? (_ => { });
        _currentPhase = currentPhase;
    }

    public IReadOnlyList<Message> Messages => _messages;

    /// <summary>설정된 컨텍스트 창(토큰). 상태줄 Context % 의 분모.</summary>
    public int ContextWindowTokens => _compactTokens * 100 / 70;   // _compactTokens = 70% 지점에서 역산

    /// <summary>컨텍스트 창을 바꾼다(/provider·/model 로 모델이 바뀌었을 때). 다음 요청의 컴팩션 판단부터 반영.</summary>
    public void SetContextWindow(int contextWindowTokens)
    {
        _compactTokens = Math.Max(1_000, contextWindowTokens * 70 / 100);
        _phaseCompactFloorTokens = Math.Max(500, contextWindowTokens * 30 / 100);
    }

    /// <summary>현재 대화의 추정 컨텍스트 토큰(chars/4). 컴팩션 판정과 같은 추정치.</summary>
    // 상태줄이 입력 감시 스레드에서 읽는다 — 엔진 스레드가 목록을 고치는 중이면(Clear/AddRange 등) 열거가 깨지니
    // 직전 값을 보여 준다(표시용 추정치라 한 박자 늦어도 된다).
    public int EstimatedContextTokens
    {
        get
        {
            try
            {
                return _lastEstimate = EstimateTokens(_messages);
            }
            catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or IndexOutOfRangeException)
            {
                return _lastEstimate;
            }
        }
    }

    private volatile int _lastEstimate;

    /// <summary>세션 누적 토큰 사용량 (/cost 표시용).</summary>
    public Usage CumulativeUsage { get; private set; } = new(0, 0);

    /// <summary>초기 메시지(시스템 프롬프트 등) 설정. /clear 시 이 상태로 복원.</summary>
    public void Seed(IEnumerable<Message> initial)
    {
        _seed.Clear();
        _seed.AddRange(initial);
        Reset();
    }

    /// <summary>
    /// 대화는 유지한 채 시스템 프롬프트(seed)만 바꾼다 — /skills 로 상시 스킬을 켜고 끌 때.
    /// 대화 앞머리는 언제나 seed 다(Reset·Restore·압축이 그 자리를 지킨다).
    /// </summary>
    public void ReplaceSeed(IEnumerable<Message> initial)
    {
        var old = _seed.Count;
        _seed.Clear();
        _seed.AddRange(initial);
        _messages.RemoveRange(0, Math.Min(old, _messages.Count));
        _messages.InsertRange(0, _seed);
    }

    /// <summary>/diff 턴별 변경 기록. 서브에이전트 엔진은 부모의 것을 받아 같은 턴에 쌓는다.</summary>
    public MoaiCode.Core.Diff.FileChangeJournal FileChanges { get; }

    // 받은 기록부(서브에이전트)는 부모 것이다 — Seed/Reset 이 비우면 부모의 /diff 턴 기록이 사라진다.
    private readonly bool _ownsFileChanges;

    public void Reset()
    {
        _messages.Clear();
        _messages.AddRange(_seed);
        _capabilities?.Reset();
        _runState?.Reset();
        if (_ownsFileChanges)
        {
            FileChanges.Clear();
        }
    }

    /// <summary>저장된 세션 메시지로 대화 상태를 교체 (/resume).</summary>
    public void Restore(IReadOnlyList<Message> messages)
    {
        _messages.Clear();
        _capabilities?.Reset();
        if (_capabilities is not null && messages.OfType<UserMessage>().LastOrDefault()?.Text is { } lastUserRequest)
        {
            _capabilities.BeginRequest(lastUserRequest);
        }

        // 저장된 세션의 첫 줄에는 '그때의' 시스템 프롬프트가 들어 있다. 그대로 복원하면 이후 개선된
        // 지침·현재 환경(cwd/툴/날짜)이 아니라 과거 스냅샷으로 계속 돌게 된다 → 저장분의 시스템
        // 메시지는 버리고 현재 seed 를 다시 적용한다(대화 내용은 그대로 유지).
        _messages.AddRange(_seed);
        _messages.AddRange(messages.Where(m => m is not SystemMessage));
        if (_runState is not null && _runState.Snapshot().Phase is not TaskRunPhase.Planning)
        {
            _messages.Add(new UserMessage(_runState.ResumeReminder()));
        }

        // 복원된 대화에서 이미 Read/Write/Edit 한 파일 경로를 ReadTracker 에 재등록한다.
        // ReadTracker 는 메모리 상태라 /resume 후 비어 있어, 모델은 "이미 읽었다"고 믿는데 write 전
        // read 가드가 막아 Write 를 무한 재시도하는 루프가 생긴다 — 그걸 방지.
        foreach (var m in messages)
        {
            if (m is not AssistantMessage a)
            {
                continue;
            }

            foreach (var tu in a.Content.OfType<ToolUseBlock>())
            {
                if (tu.Name is not ("Read" or "Write" or "Edit"))
                {
                    continue;
                }

                if (tu.Input.ValueKind == JsonValueKind.Object
                    && tu.Input.TryGetProperty("path", out var pe)
                    && pe.ValueKind == JsonValueKind.String
                    && pe.GetString() is { Length: > 0 } path)
                {
                    var full = Path.IsPathRooted(path) ? path : Path.Combine(_workingDirectory, path);
                    _reads.MarkRead(full);
                }
            }
        }
    }

    /// <summary>
    /// 대화에 시스템 리마인더(사용자 역할로 래핑)를 주입. 모드 전환 등 상태 변화를
    /// 모델에 알리는 용도. 다음 SubmitAsync 호출 시 모델이 보게 된다.
    /// </summary>
    public void AddSystemReminder(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return;
        }

        var msg = new UserMessage($"<system-reminder>\n{text.Trim()}\n</system-reminder>");
        lock (_reminderLock)
        {
            // 요청 처리 중에는 다른 스레드(턴 중 Shift+Tab → 모드 안내)에서 들어올 수 있다 — 엔진 스레드가 목록을
            // 고치는 중에 Add 하면 열거가 깨지거나 tool_use/tool_result 사이에 끼어 400 이 난다. 큐에 두었다가
            // 엔진이 안전한 지점(루프 시작)에서 넣는다.
            if (_inRequest)
            {
                _pendingReminders.Enqueue(msg);
            }
            else
            {
                _messages.Add(msg);
            }
        }
    }

    private readonly object _reminderLock = new();
    private readonly Queue<UserMessage> _pendingReminders = new();
    private bool _inRequest;   // _reminderLock 보호

    // 요청 중 들어온 리마인더를 기록에 넣는다(엔진 스레드, 툴 결과 짝이 다 맞춰진 지점에서만). 끝이면 요청 상태를 푼다.
    private void DrainReminders(bool endRequest = false)
    {
        lock (_reminderLock)
        {
            while (_pendingReminders.TryDequeue(out var m))
            {
                _messages.Add(m);
            }

            if (endRequest)
            {
                _inRequest = false;
            }
        }
    }

    public async IAsyncEnumerable<StreamEvent> SubmitAsync(
        string userInput,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        lock (_reminderLock)
        {
            _inRequest = true;
        }

        try
        {
            await foreach (var ev in SubmitCoreAsync(userInput, ct).ConfigureAwait(false))
            {
                yield return ev;
            }
        }
        finally
        {
            DrainReminders(endRequest: true);
        }
    }

    private async IAsyncEnumerable<StreamEvent> SubmitCoreAsync(
        string userInput,
        [EnumeratorCancellation] CancellationToken ct)
    {
        _capabilities?.BeginRequest(userInput);
        _runState?.BeginRequest(userInput);
        _messages.Add(new UserMessage(userInput));
        _goal = userInput;

        // 요청 경계 마커(ASCII만 — 요청 원문은 로그에 넣지 않고 길이만).
        _log($"submit start: requestChars={userInput.Length} maxTurns={_maxTurns}");

        // 페이즈 진행 상태를 이 요청 시작 시점으로 동기화(요청 중 발생하는 페이즈 전환만 경계로 감지).
        _lastSeenPhase = _currentPhase?.Invoke();

        // 서브에이전트(Agent 툴)가 쓴 토큰을 이 엔진의 누적치에 더한다(/cost·헤드리스 usage).
        var toolContext = new ToolContext(_workingDirectory, PermissionMode.Auto, _reads,
            ReportUsage: u => CumulativeUsage = AddUsage(CumulativeUsage, u), Changes: FileChanges,
            Capabilities: _capabilities);
        var failureCounts = new Dictionary<string, int>(StringComparer.Ordinal);
        var successCounts = new Dictionary<string, int>(StringComparer.Ordinal);
        var dupNudged = new HashSet<string>(StringComparer.Ordinal);
        var continuationNudges = 0;
        // 출력 한도 컷은 '연속' 횟수로 센다 — 긴 자율 작업에서 드문드문 나는 컷까지 합산하면 4번째 컷부터
        // 복구 없이 잘린 응답이 그대로 이어졌다. 정상 응답이 오면 0 으로 돌아간다.
        var consecutiveCuts = 0;
        var boostNext = false;   // 추론만 하다 잘림 → 다음 '본' 요청의 출력 한도를 최대로(IOutputBoost)
        // 이전 요청이 컷 상한·ESC·예외로 끝나 이어받기 원문(최대 10만 자)이 남았으면 여기서 접는다 — 남겨 두면
        // 새 질문마다 실리고 "멈춘 곳에서 이어 하라"는 안내가 모델을 옛 작업으로 끌어당겼다.
        ReleaseCarriedReasoning(_carriedReasoningIds);

        // 본 요청(대화 기록 + 툴)의 스트림을 연다. 확대는 이 호출에만 걸린다 — 컴팩션·서브에이전트 요청은 가져가지 못한다.
        IAsyncEnumerator<StreamEvent> OpenStream()
        {
            if (boostNext)
            {
                (_model as IOutputBoost)?.BoostNextRequest();
            }

            return _model.StreamAsync(_messages, VisibleTools(), ct).GetAsyncEnumerator(ct);
        }
        var toolCallRetries = 0;
        var announceNudges = 0;
        var stopGateBlocks = 0;
        var goalNudges = 0;
        var turn = 0;
        var extensions = 0;

        while (true)
        {
            DrainReminders();

            // 세그먼트(maxTurns)를 소진하면, 상한 내에서 컨텍스트를 압축하고 턴을 연장한다.
            // 그냥 멈추지 않고 긴 작업을 이어가되, 무한 루프는 _maxTurnExtensions로 막는다.
            if (turn >= _maxTurns)
            {
                if (!_extendTurns || extensions >= _maxTurnExtensions)
                {
                    _log($"max turns reached (maxTurns={_maxTurns} extensions={extensions}) -> final answer");
                    // 빈손으로 멈추지 않는다: 툴을 끄고 마지막 답변을 한 번 받아 결과를 돌려준다.
                    // (그냥 max_turns 로 끊으면 토큰만 쓰고 답이 없다.)
                    await foreach (var ev in StreamFinalAnswerAsync(ct).ConfigureAwait(false))
                    {
                        yield return ev;
                    }

                    yield break;
                }

                extensions++;
                turn = 0;
                _log($"turn limit extended ({extensions}/{_maxTurnExtensions}), compacting and continuing");
                await ForceCompactAsync(ct).ConfigureAwait(false);
                _messages.Add(new UserMessage(Reminders.MaxTurnsExtended));
                // 압축으로 희석된 원래 의도를 다시 고정 — 검증/탐색으로 표류하지 않게.
                var anchor = GoalReminder();
                if (anchor.Length > 0)
                {
                    _messages.Add(new UserMessage(anchor));
                }
            }

            turn++;
            _log($"turn {turn}/{_maxTurns}" + (extensions > 0 ? $" (ext {extensions})" : ""));

            // 선제 컴팩션이 실제로 일어났으면, 요약에 묻힌 원래 의도를 다시 고정한다(표류 방지).
            if (await MaybeCompactAsync(ct).ConfigureAwait(false))
            {
                var ga = GoalReminder();
                if (ga.Length > 0)
                {
                    _messages.Add(new UserMessage(ga));
                }
            }

            var assistantText = new StringBuilder();
            var toolCalls = new List<ToolUseBlock>();
            var reasoning = new List<ReasoningBlock>();   // 되돌려 보낼 추론 블록(Claude) — 메시지 앞에 붙인다
            var stopReason = "end_turn";
            Usage lastUsage = new(0, 0);
            string? cutReasoning = null;   // stop=length 응답의 추론 원문(프로바이더가 넘겨줌)

            // 모델에 보내기 전 tool_use ↔ tool_result 짝을 보증한다. 실패-루프 가드가 툴 처리 도중
            // 턴을 끊거나, 손상된 세션을 /resume 하면 tool_result 없는 tool_use(고아)가 남아 Anthropic 등
            // 엄격한 API 가 400을 낸다("tool_use ids were found without tool_result blocks").
            EnsureToolResultsPaired();

            // 모델 스트림을 '시작'할 때 컨텍스트 초과(400)면 응급 컴팩션 후 재시도한다.
            // iterator 메서드는 try/catch 안에서 yield 할 수 없으므로, 예외가 나는 지점(첫 MoveNext)만
            // try로 감싸고 — 컨텍스트 초과 400은 토큰이 흘러나오기 전에 즉시 떨어진다 — 소비는 그 밖에서 한다.
            _log($"model request: turn={turn} msgs={_messages.Count} tools={VisibleTools().Count}");
            var stream = OpenStream();
            var hasNext = false;
            for (var attempt = 0; ; attempt++)
            {
                IModelException? overflow = null;
                try
                {
                    hasNext = await stream.MoveNextAsync().ConfigureAwait(false);
                }
                catch (Exception ex) when (
                    ex is IModelException { IsContextOverflow: true } m && attempt < MaxContextRecoveries)
                {
                    overflow = m;
                }

                if (overflow is null)
                {
                    break; // 정상 시작 (또는 컨텍스트 초과가 아닌 예외 → 그대로 전파됨)
                }

                await stream.DisposeAsync().ConfigureAwait(false);
                _log($"stream-start context overflow -> force-compact (attempt={attempt})");
                if (!await ForceCompactAsync(ct).ConfigureAwait(false))
                {
                    _log("force-compact could not reduce further -> surfacing overflow error");
                    throw (Exception)overflow; // 더 줄일 게 없으면 원래 오류를 사용자에게 노출
                }

                // 다른 컴팩션 경로와 같이 요약에 묻힌 원래 요청을 다시 고정한다(표류 방지).
                var overflowAnchor = GoalReminder();
                if (overflowAnchor.Length > 0)
                {
                    _messages.Add(new UserMessage(overflowAnchor));
                }

                stream = OpenStream();
            }

            var streamRetries = 0;
            try
            {
                while (hasNext)
                {
                    var ev = stream.Current;
                    switch (ev)
                    {
                        case TextDelta d:
                            if (assistantText.Length == 0)
                            {
                                _log($"model streaming: first token (turn={turn})");
                            }

                            assistantText.Append(d.Text);
                            yield return ev;
                            break;
                        case ToolCallRequested t:
                            toolCalls.Add(t.Block);
                            yield return ev;
                            break;
                        case ReasoningCaptured r:
                            reasoning.Add(r.Block);
                            break;
                        case TurnCompleted c:
                            stopReason = c.StopReason;
                            lastUsage = c.Usage;
                            cutReasoning = c.Reasoning;
                            _log($"model response: stop={c.StopReason} inTok={c.Usage.InputTokens} outTok={c.Usage.OutputTokens} cacheRd={c.Usage.CacheReadTokens} textChars={assistantText.Length} toolCalls={toolCalls.Count}");
                            break;
                    }

                    // 다음 이벤트로 진행. 응답 도중 스트림이 끊기면(transient) 부분 응답을 버리고 같은 요청을
                    // 재전송한다(최대 MaxStreamRetries). iterator 제약상 yield 는 try/catch 밖에서 한다.
                    var retried = false;
                    while (true)
                    {
                        IModelException? transient = null;
                        try
                        {
                            hasNext = await stream.MoveNextAsync().ConfigureAwait(false);
                        }
                        catch (Exception ex) when (
                            ex is IModelException { IsTransient: true, IsContextOverflow: false } m
                            && streamRetries < MaxStreamRetries)
                        {
                            transient = m;
                        }

                        if (transient is null)
                        {
                            break; // 정상 진행 (또는 재시도 불가 예외 → 그대로 전파)
                        }

                        streamRetries++;
                        retried = true;
                        _log($"stream transient drop -> retry {streamRetries}/{MaxStreamRetries} (turn={turn})");
                        await stream.DisposeAsync().ConfigureAwait(false);
                        // 이미 흘려보낸 부분 응답을 폐기(중복/불완전 tool_call 방지) 후 새 스트림으로 재요청.
                        assistantText.Clear();
                        toolCalls.Clear();
                        reasoning.Clear();
                        stopReason = "end_turn";
                        cutReasoning = null;
                        stream = OpenStream();
                    }

                    if (retried)
                    {
                        yield return new StreamNotice(
                            $"connection dropped mid-response — retrying ({streamRetries}/{MaxStreamRetries})");
                    }
                }
            }
            finally
            {
                await stream.DisposeAsync().ConfigureAwait(false);
            }

            CumulativeUsage = AddUsage(CumulativeUsage, lastUsage);

            // 모델이 content 에 섞은 추론(<think>...</think>)은 저장 전에 제거 (히스토리/세션/컴팩션 오염 방지).
            var cleanText = ThinkFilter.Strip(assistantText.ToString());

            var blocks = new List<ContentBlock>();
            if (cleanText.Length > 0)
            {
                blocks.Add(new TextBlock(cleanText));
            }

            // 출력 토큰 한도로 잘림(stop=length): 툴 호출까지 잘렸다면 인자가 불완전하다(예: Write 의 path 누락).
            // 잘린 툴 호출은 디스패치하지 말고 버린 뒤, 작게 나눠 이어쓰도록 유도한다. 툴콜 유무와 무관하게
            // 먼저 처리하는 게 핵심 — 예전엔 toolCalls.Count==0 일 때만 체크해, 잘린 Write 가 그대로 디스패치돼
            // 'path required' 로 실패·반복됐다(큰 단일 파일 생성 시).
            if (IsOutputTruncated(stopReason))
            {
                consecutiveCuts++;
                if (blocks.Count > 0)
                {
                    _messages.Add(new AssistantMessage(WithReasoning(reasoning, blocks)));   // 텍스트만 보존(잘린 툴콜은 제외)
                }

                boostNext = cleanText.Length == 0 && toolCalls.Count == 0;
                if (consecutiveCuts <= MaxConsecutiveOutputCuts)
                {
                    // 추론만 하다 잘림(본문·툴콜 없음): 잘린 추론을 다음 요청 한 번에 넘긴다. 그냥 "이어서 하라"고 하면
                    // 추론이 기록에 없어(OpenAI 호환 경로는 reasoning_content 를 기록에 넣지 않는다) 처음부터 다시
                    // 생각하다 같은 한도에 또 걸렸다(벤치마크 실측: 응답 6번이 전부 추론만으로 끝남).
                    if (cleanText.Length == 0 && toolCalls.Count == 0 && !string.IsNullOrEmpty(cutReasoning))
                    {
                        var (carried, headCut) = KeepTail(cutReasoning, MaxCarriedReasoningChars);
                        var carry = new UserMessage(Reminders.ReasoningCutRecovery(carried, headCut));
                        _carriedReasoningIds.Add(carry.Id);
                        _messages.Add(carry);
                        _log($"output limit hit while reasoning -> carrying {carried.Length} chars of reasoning " +
                             $"(cut {consecutiveCuts}/{MaxConsecutiveOutputCuts})");
                    }
                    else
                    {
                        _messages.Add(new UserMessage(Reminders.OutputLimitRecovery));
                    }

                    continue;
                }

                // 연속 컷 상한 초과: 잘린 툴 호출은 인자가 불완전하므로 절대 실행하지 않고 턴을 끝낸다
                // (예전엔 상한을 넘기면 잘린 툴콜이 그대로 기록·디스패치되는 경로로 떨어졌다).
                _log($"output limit hit {consecutiveCuts} times in a row -> stopping turn " +
                     $"(dropped {toolCalls.Count} truncated tool calls)");
                ReleaseCarriedReasoning(_carriedReasoningIds);
                yield return new StreamNotice(
                    $"the model hit its output token limit {consecutiveCuts} times in a row — stopping this turn");
                _log($"done: stop={stopReason} turns={turn} ext={extensions}");
                yield return new TurnCompleted(lastUsage, stopReason);
                yield break;
            }

            // 잘리지 않은 응답 — 연속 컷을 다시 세고, 이어받기용으로 실었던 추론 원문은 짧은 표시로 바꿔
            // 이후 요청에 계속 실리지 않게 한다("한 번만" 넘기기 — 평소의 토큰 절약 유지).
            consecutiveCuts = 0;
            boostNext = false;
            ReleaseCarriedReasoning(_carriedReasoningIds);

            // 툴 호출을 function-call 이 아니라 본문 텍스트 마크업으로 뱉는 글리치(GLM 계열):
            //   Bash<arg_key>command</arg_key><arg_value>ls -la …</arg_value></tool_call>
            // stop=stop 으로 끝나므로 아래 tool_calls 가드(누락/글리치)에 걸리지 않고, 예고문도
            // 아니라서 announce 넛지에도 안 걸린다. 그대로 두면 툴이 실행되지 않은 채 최종 답변으로
            // 나가고, 다음 턴에 모델이 '실행한 적 없는 결과'를 지어낸다(실제 사고).
            // 마크업 텍스트는 히스토리에 남기지 않는다 — 자기 출력을 보고 같은 형식을 반복한다.
            if (toolCalls.Count == 0
                && LooksLikeRawToolCallMarkup(cleanText)
                && toolCallRetries < 2)
            {
                toolCallRetries++;
                _log($"tool call glitch: raw markup as text ({cleanText.Length} chars, stop={stopReason}) " +
                     $"— discarding and retrying ({toolCallRetries}/2)");
                _messages.Add(new UserMessage(Reminders.RawToolCallMarkup));
                continue;
            }

            blocks.AddRange(toolCalls);
            if (blocks.Count > 0)
            {
                _messages.Add(new AssistantMessage(WithReasoning(reasoning, blocks)));
            }

            if (toolCalls.Count == 0)
            {
                // 모델이 tool_calls 로 턴을 끝냈는데 파싱된 툴콜이 0개 → 누락/글리치.
                // 이어서 진행하도록 재요청 (상한). 이대로 종료하면 작업이 중간에 멈춘다.
                if (string.Equals(stopReason, "tool_calls", StringComparison.OrdinalIgnoreCase)
                    && toolCallRetries < 2)
                {
                    toolCallRetries++;
                    _messages.Add(new UserMessage(Reminders.MissingToolCall));
                    continue;
                }

                // 액션을 말로만 예고하고("~하겠습니다"/"I'll …") 툴은 안 부른 채 정상 종료한 경우:
                // 실제로 하라고 1회 재촉 (루프 방지로 1회 상한).
                if (announceNudges < 1
                    && IsNormalStop(stopReason)
                    && LooksLikeAnnouncedAction(cleanText))
                {
                    announceNudges++;
                    _messages.Add(new UserMessage(Reminders.MissingToolCall));
                    continue;
                }

                // 빈 응답(추론 제거 후 텍스트도 툴호출도 없음)이면 한 번 더 진행을 유도 (최대 2회).
                if (cleanText.Length == 0 && continuationNudges < 2)
                {
                    continuationNudges++;
                    _messages.Add(new UserMessage(Reminders.ContinuationNudge));
                    continue;
                }

                // 미완료 task 를 남긴 채 종료하려 하면 완료를 독려 (상한 2회). 자율 루프가 아니라,
                // 모델이 만든 task list 가 끝나지 않았을 때만 한 번 더 진행을 유도하는 안전한 넛지.
                if (_pendingTasks?.Invoke() == true && goalNudges < 2 && IsNormalStop(stopReason))
                {
                    goalNudges++;
                    _messages.Add(new UserMessage(Reminders.UnfinishedTasks));
                    var ga = GoalReminder();
                    if (ga.Length > 0)
                    {
                        _messages.Add(new UserMessage(ga));
                    }

                    continue;
                }

                // 빈 응답(추론만 흐르고 content 없음)이 넛지에도 계속되면 여기서 종료된다.
                // 조용히 끝내면 화면에는 스피너 잔상만 남고 사용자는 멈춘 줄 모른다(실제 사고) —
                // 눈에 보이는 안내를 남긴다.
                if (cleanText.Length == 0 && continuationNudges >= 2)
                {
                    yield return new StreamNotice(
                        "model returned an empty response — retry with a shorter message");
                }

                // 종료 관문: 관찰자가 끝내면 안 된다고 하면(고친 뒤 테스트가 실패 중) 그 결과를 주고 계속하게 한다.
                // 상한을 넘겨도 실패 중이면 끝내되, 통과하지 못했다는 것을 사용자에게 알린다.
                var stopBlocked = false;
                if (IsNormalStop(stopReason)
                    && await _observer.BeforeStopAsync(toolContext, ct).ConfigureAwait(false) is { Length: > 0 } stopGate)
                {
                    _runState?.MarkBlocked("verification failed", "fix the failure and run verification again");
                    if (stopGateBlocks < MaxStopGateBlocks)
                    {
                        stopGateBlocks++;
                        _log($"stop gate: verification failing -> continuing ({stopGateBlocks}/{MaxStopGateBlocks})");
                        _messages.Add(new UserMessage(stopGate));
                        continue;
                    }

                    _log("stop gate: verification still failing after the limit -> stopping");
                    stopBlocked = true;
                    yield return new StreamNotice("verification is still failing — stopping without a passing run");
                }

                if (IsNormalStop(stopReason) && !stopBlocked)
                {
                    _runState?.MarkCompleted();
                }

                _log($"done: stop={stopReason} turns={turn} ext={extensions}");
                yield return new TurnCompleted(lastUsage, stopReason);
                yield break;
            }

            // 관찰 메시지는 한 턴의 모든 tool_result를 추가한 뒤에야 주입한다.
            // (어시스턴트의 tool_calls에 대한 tool_result들 사이에 user 메시지가 끼면
            //  OpenAI 호환 API에서 tool_use/tool_result 쌍이 깨져 400이 날 수 있다.)
            var pendingObservations = new List<string>();

            foreach (var call in toolCalls)
            {
                var tool = _tools.FirstOrDefault(t =>
                    string.Equals(t.Name, call.Name, StringComparison.Ordinal));

                if (tool is null)
                {
                    var msg = $"Unknown tool: {call.Name}";
                    _log($"tool unknown: {call.Name}");
                    _messages.Add(new ToolResultMessage(call.Id, msg, true));
                    yield return new ToolExecuted(call.Name, call.Id, msg, true);
                    continue;
                }

                if (!IsVisible(tool))
                {
                    const string msg = "This tool is not enabled for the current task. Ask for the required capability using RequestCapability first.";
                    _log($"tool capability unavailable: {call.Name}");
                    _messages.Add(new ToolResultMessage(call.Id, msg, true));
                    yield return new ToolExecuted(call.Name, call.Id, msg, true);
                    continue;
                }

                if (ToolArguments.IsInvalid(call.Input))
                {
                    _log($"tool args invalid: {call.Name}");
                    _messages.Add(new ToolResultMessage(call.Id, Reminders.InvalidToolArguments, true));
                    yield return new ToolExecuted(call.Name, call.Id, Reminders.InvalidToolArguments, true);
                    continue;
                }

                // 필수 인자가 빠진 호출은 실행 전에 무엇이 빠졌는지 짚어 돌려준다(작은 모델이 인자 이름을 지어내는 경우).
                if (ToolArguments.Violation(tool.InputSchema, call.Input) is { } violation)
                {
                    _log($"tool args incomplete: {call.Name}");
                    _messages.Add(new ToolResultMessage(call.Id, violation, true));
                    yield return new ToolExecuted(call.Name, call.Id, violation, true);
                    continue;
                }

                // 읽기 전용 툴은 확인을 거치지 않되, 명시적 deny 규칙(IReadOnlyToolGate)은 지킨다.
                var allowed = tool.IsReadOnly
                    ? !(_gate is IReadOnlyToolGate ro && ro.DeniesReadOnly(tool, call))
                    : await _gate.AllowAsync(tool, call, ct).ConfigureAwait(false);
                if (!allowed)
                {
                    _log($"permission denied: {call.Name}");
                    var deniedText = (_gate as IDeniedMessageSource)?.TakeDeniedMessage(call.Id) ?? Reminders.PermissionDenied;
                    _messages.Add(new ToolResultMessage(call.Id, deniedText, true));
                    yield return new ToolExecuted(call.Name, call.Id, deniedText, true);
                    continue;
                }

                // ASCII 메타데이터만 로깅(원문/인자 미기록 — 비-ASCII 경로·텍스트가 로그를 깨뜨리지 않게).
                _log($"tool call: {call.Name} inputBytes={call.Input.GetRawText().Length}");
                var callContext = toolContext with { ToolUseId = call.Id };
                _runState?.MarkExecuting(call.Name);
                await _observer.BeforeToolAsync(tool, call, callContext, ct).ConfigureAwait(false);
                var (output, isError, images) = await ExecuteToolAsync(tool, call, callContext, ct).ConfigureAwait(false);
                _log($"tool done: {call.Name} error={isError} outputChars={output.Length}");
                // 실패 시 에러 본문(ASCII 정규화 + 상한)을 남긴다 — outputChars 만으론 사후 디버깅 불가.
                if (isError)
                {
                    var sanitized = new string(output.Where(char.IsAscii).ToArray());
                    if (sanitized.Length > 300)
                    {
                        sanitized = sanitized[..300] + "…";
                    }

                    _log($"tool failed: {call.Name} detail: {sanitized}");
                }
                // 컨텍스트(모델)로 가는 결과만 상한을 건다 — UI(ToolExecuted)와 관찰자엔 원문 유지.
                _messages.Add(new ToolResultMessage(call.Id, CapToolOutput(output, _maxToolResultChars), isError));
                yield return new ToolExecuted(call.Name, call.Id, output, isError) { Images = images };

                var observation = await _observer
                    .AfterToolAsync(tool, call, callContext, output, isError, ct)
                    .ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(observation))
                {
                    pendingObservations.Add(observation!);
                }

                // 동일 호출(툴+인자)이 연속 3회 실패하면 루프로 보고 멈춘다 (toolFailureLoopGuard).
                // 키를 툴 이름이 아니라 인자까지 포함해야, 서로 다른 경로/패턴을 탐색하다 몇 번 실패한 것을
                // "루프"로 오인해 세션을 끊지 않는다 (진짜 루프 = 같은 호출 반복).
                var sig = call.Name + "\0" + call.Input.GetRawText();
                if (isError)
                {
                    var n = failureCounts.TryGetValue(sig, out var c) ? c + 1 : 1;
                    failureCounts[sig] = n;
                    if (n >= 3)
                    {
                        foreach (var obs in pendingObservations)
                        {
                            _messages.Add(new UserMessage(obs));
                        }

                        _log($"tool failure loop: {call.Name} failed x{n}, stopping");
                        var stop = Reminders.ToolFailureLoop(call.Name, n);
                        _messages.Add(new UserMessage(stop));
                        yield return new TurnCompleted(lastUsage, "tool_failure_loop");
                        yield break;
                    }
                }
                else
                {
                    failureCounts[sig] = 0;

                    // 성공한 '동일' 읽기 호출(Grep/Glob/Read 등)을 반복하면 한 번만 부드럽게 막는다.
                    // (이미 결과가 위에 있는데 같은 호출을 또 하는 제자리걸음 방지.)
                    // 주의: 여기서 _messages 에 직접 user 메시지를 넣으면 tool_result 들 사이에 끼어들어
                    // tool_use/tool_result 연속성이 깨진다(Anthropic 400). 관찰과 함께 '전부 뒤'로 미룬다.
                    var sc = successCounts.TryGetValue(sig, out var s) ? s + 1 : 1;
                    successCounts[sig] = sc;
                    if (sc >= 2 && tool.IsReadOnly && dupNudged.Add(sig))
                    {
                        pendingObservations.Add(Reminders.DuplicateToolCall(call.Name));
                    }
                }
            }

            // 모든 tool_result가 추가된 뒤 per-tool 관찰 + 턴 종료 검증(lint/test 디바운스)을 주입.
            foreach (var obs in pendingObservations)
            {
                _messages.Add(new UserMessage(obs));
            }

            var turnObservation = await _observer.AfterTurnAsync(toolContext, ct).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(turnObservation))
            {
                _messages.Add(new UserMessage(turnObservation!));
            }

            // 페이즈 경계: 현재 페이즈가 완료되어 다음(또는 종료)으로 넘어갔으면
            // 하베스트 → 세션 압축 → 다음 페이즈 안내 순으로 수행(긴 phased 실행의 컨텍스트 폭증 방지).
            var curPhase = _currentPhase?.Invoke();
            if (_lastSeenPhase is not null && curPhase != _lastSeenPhase)
            {
                _log($"phase boundary: {_lastSeenPhase} -> {(curPhase?.ToString() ?? "done")}");
                // 게이트: 토큰 사용이 낮으면 압축·하베스트(각 모델 호출 1회 + 문맥 손실)가 이득보다
                // 손해다 — 예산 리셋만 하고 문맥은 그대로 보존해 다음 페이즈가 직전 결정사항을 잇게 한다.
                var phaseCompact = EstimateTokens(_messages) >= _phaseCompactFloorTokens;
                if (phaseCompact)
                {
                    if (_harvestMemories)
                    {
                        await HarvestMemoriesAsync(ct).ConfigureAwait(false);
                    }

                    await CompactCoreAsync(8, ct).ConfigureAwait(false);
                }
                else
                {
                    _log($"phase boundary: context {EstimateTokens(_messages)} tok < floor {_phaseCompactFloorTokens} tok -> skip compact/harvest");
                }

                if (curPhase is not null)
                {
                    // 다음 페이즈는 새 턴 예산으로 시작한다(멀티페이즈 빌드가 한 요청의 maxTurns 로 중간에
                    // 끊기지 않게). 페이즈 수는 플랜으로 고정돼 있어 무한정 늘지 않는다.
                    turn = 0;
                    _messages.Add(new UserMessage(Reminders.PhaseAdvanced));
                    var ga = GoalReminder();
                    if (ga.Length > 0)
                    {
                        _messages.Add(new UserMessage(ga));
                    }

                    yield return new StreamNotice(
                        phaseCompact
                            ? $"Phase {_lastSeenPhase} complete — memory harvested, context compacted, turn budget reset. Starting phase {curPhase}."
                            : $"Phase {_lastSeenPhase} complete — context still small ({EstimateTokens(_messages)} tok), kept intact. Turn budget reset. Starting phase {curPhase}.");
                }
            }

            _lastSeenPhase = curPhase;
        }
    }

    // 모델 전송 전 tool_use ↔ tool_result 짝을 '양방향'으로 정규화한다(Anthropic 등 엄격 API 대응).
    // 규칙: assistant 의 각 tool_use 바로 뒤에, 같은 순서로, 대응 tool_result 만 연속 배치되어야 한다.
    //  - 결과 없는 tool_use → 합성 결과 삽입   (400: "tool_use ids ... without tool_result")
    //  - 대응 tool_use 없는/중복 tool_result → 제거 (400: "unexpected tool_use_id ... in tool_result")
    //  - tool_result 사이에 끼어든 user 메시지(리마인더 등) → 전부 tool_result 뒤로 재배치
    // 실패-루프 중단·손상된 /resume 세션도 이 단계에서 자가치유된다.
    private void EnsureToolResultsPaired()
    {
        var fixedUp = new List<Message>(_messages.Count);

        for (var i = 0; i < _messages.Count; i++)
        {
            var m = _messages[i];

            if (m is AssistantMessage a && a.Content.OfType<ToolUseBlock>().Any())
            {
                fixedUp.Add(a);
                var ids = a.Content.OfType<ToolUseBlock>().Select(t => t.Id).ToList();
                var wanted = new HashSet<string>(ids, StringComparer.Ordinal);

                // 다음 assistant 전까지의 구간에서 tool_result 를 모으고, 그 외(user 리마인더 등)는 뒤로 미룬다.
                var j = i + 1;
                var found = new Dictionary<string, ToolResultMessage>(StringComparer.Ordinal);
                var deferred = new List<Message>();
                while (j < _messages.Count && _messages[j] is not AssistantMessage)
                {
                    if (_messages[j] is ToolResultMessage tr)
                    {
                        if (wanted.Contains(tr.ToolUseId))
                        {
                            found.TryAdd(tr.ToolUseId, tr);   // 첫 번째만 채택 (중복은 버림)
                        }

                        // 대응 tool_use 가 없는 고아 tool_result 는 버린다.
                    }
                    else
                    {
                        deferred.Add(_messages[j]);
                    }

                    j++;
                }

                // tool_use 순서대로 결과를 '바로 뒤'에 연속 배치(없으면 합성).
                foreach (var id in ids)
                {
                    fixedUp.Add(found.TryGetValue(id, out var tr)
                        ? tr
                        : new ToolResultMessage(id, "Tool call was interrupted; no result was produced.", true));
                }

                fixedUp.AddRange(deferred);   // 끼어 있던 user/리마인더는 tool_result 뒤로
                i = j - 1;
                continue;
            }

            if (m is ToolResultMessage)
            {
                continue;   // 앞에 대응 assistant tool_use 가 없는 고아 tool_result → 버림
            }

            fixedUp.Add(m);
        }

        _messages.Clear();
        _messages.AddRange(fixedUp);
    }

    // 원래 사용자 요청을 다시 고정하는 system-reminder. 컴팩션/연장으로 의도가 희석되는 것을 막아
    // "일단 다 검증/탐색" 으로 표류하지 않게 한다. 너무 길면 잘라낸다.
    private string GoalReminder()
    {
        var g = _goal.Trim();
        if (g.Length == 0)
        {
            return string.Empty;
        }

        if (g.Length > 600)
        {
            g = g[..600] + "…";
        }

        return "<system-reminder>\n" +
               "Stay focused on the user's ORIGINAL request below. Do exactly what it asks and then conclude. " +
               "Do not drift into unrelated verification, re-reading, or exploration beyond what the request needs.\n\n" +
               "Original request: " + g + "\n" +
               "</system-reminder>";
    }

    /// <summary>
    /// max_turns 를 끝내 소진했을 때의 강제 마무리: 툴을 빼고 모델을 한 번 더 호출해
    /// 지금까지 모은 정보로 최종 답을 받아낸다. 빈손(0 tok · stop=max_turns) 종료를 방지.
    /// </summary>
    private async IAsyncEnumerable<StreamEvent> StreamFinalAnswerAsync(
        [EnumeratorCancellation] CancellationToken ct)
    {
        // 마지막 호출 전 공간 확보 (컨텍스트 초과로 마무리조차 못 하는 일을 줄임).
        await ForceCompactAsync(ct).ConfigureAwait(false);
        var anchor = GoalReminder();
        if (anchor.Length > 0)
        {
            _messages.Add(new UserMessage(anchor));
        }

        _messages.Add(new UserMessage(Reminders.MaxTurnsFinalAnswer));

        Usage lastUsage = new(0, 0);
        EnsureToolResultsPaired(); // 손상된 짝(고아 tool_use)이 있어도 마무리 호출이 400 나지 않게.

        // 빈 응답 재시도: glm 계열은 reasoning 이 먼저 흐르는데 출력 한도(length)로 content 도달 전에
        // 잘리면 TextDelta 가 0개다(78ca7a7 가드가 잘린 reasoning 노출을 막음 — 정확한 동작). 메인 루프라면
        // OutputLimitRecovery 로 이어받지만 이 경로엔 그 회복이 없어 "최대 턴 끝나면 답 없이 멈춤"이 됐다.
        // 최종 답변은 툴이 없으므로 빈 텍스트 = 실패 — 짧게 다시 쓰라고 재요청한다(상한 3회).
        const int MaxFinalAnswerRetries = 3;
        for (var attempt = 0; ; attempt++)
        {
            var assistantText = new StringBuilder();
            var stopReason = "end_turn";

            // 툴 미제공 → 모델은 텍스트로만 마무리한다.
            await foreach (var ev in _model.StreamAsync(_messages, Array.Empty<ITool>(), ct)
                               .WithCancellation(ct).ConfigureAwait(false))
            {
                switch (ev)
                {
                    case TextDelta d:
                        assistantText.Append(d.Text);
                        yield return ev;
                        break;
                    case TurnCompleted c:
                        lastUsage = c.Usage;
                        stopReason = c.StopReason;
                        break;
                }
            }

            var cleanText = ThinkFilter.Strip(assistantText.ToString());
            if (cleanText.Length > 0)
            {
                _messages.Add(new AssistantMessage(new List<ContentBlock> { new TextBlock(cleanText) }));
                break;
            }

            _log($"final answer empty (attempt={attempt + 1}/{MaxFinalAnswerRetries} stop={stopReason})");
            if (attempt >= MaxFinalAnswerRetries - 1)
            {
                break;
            }

            _messages.Add(new UserMessage(Reminders.MaxTurnsFinalAnswerRetry));
        }

        CumulativeUsage = AddUsage(CumulativeUsage, lastUsage);
        yield return new TurnCompleted(lastUsage, "max_turns");
    }

    /// <summary>
    /// 선제 컴팩션: 누적 토큰 추정치가 임계선(창의 ~70%)을 넘으면 오래된 구간을 요약으로 대체.
    /// 메시지 개수가 아니라 토큰을 보므로 거대한 단일 메시지 하나도 트리거된다.
    /// </summary>
    private async Task<bool> MaybeCompactAsync(CancellationToken ct)
    {
        if (EstimateTokens(_messages) < _compactTokens)
        {
            return false;
        }

        // 1단계: 오래된 툴 결과만 비운다 — 모델 호출 없이 끝나고 대화(요청·답·무슨 툴을 불렀는지)는 그대로 남는다.
        // 긴 작업의 맥락은 대개 예전 파일 내용·명령 출력이 차지한다. 이것으로 충분히 줄면 요약(2단계)은 하지 않는다.
        var freed = ClearOldToolResults();
        if (freed > 0)
        {
            var after = EstimateTokens(_messages);
            _log($"context: cleared old tool results ({freed} chars), now ~{after} tok");
            if (after < _compactTokens * 80 / 100)
            {
                return false;   // 대화가 그대로라 원래 의도를 다시 고정할 필요가 없다
            }
        }

        var did = await CompactCoreAsync(12, ct).ConfigureAwait(false);

        // 선제 압축으로 오래된 문맥이 요약돼 사라지기 직전 — durable 사실을 메모리에 자동 저장(main 세션만).
        if (did && _harvestMemories)
        {
            await HarvestMemoriesAsync(ct).ConfigureAwait(false);
        }

        return did;
    }

    // 압축 직후 문맥(요약 + 최근)에서 세션을 넘겨 기억할 durable 사실을 추출해 저장한다.
    // 별도 1-shot 모델 호출(비용 1회). 실패는 non-fatal — 압축/세션을 막지 않는다.
    private async Task HarvestMemoriesAsync(CancellationToken ct)
    {
        try
        {
            var span = _messages.Skip(_seed.Count).ToList();
            if (span.Count == 0)
            {
                return;
            }

            var index = ProjectMemory.LoadIndex(_workingDirectory) ?? "(none yet)";
            var userMsg = "# Already-known memory index\n" + index +
                          "\n\n# Conversation to harvest durable facts from\n" + RenderSpan(span);
            var oneShot = new List<Message>
            {
                new SystemMessage(Prompts.CompactionPrompts.MemoryHarvest),
                new UserMessage(userMsg),
            };

            var sb = new StringBuilder();
            await foreach (var ev in _model.StreamAsync(oneShot, Array.Empty<ITool>(), ct).WithCancellation(ct))
            {
                if (ev is TextDelta d)
                {
                    sb.Append(d.Text);
                }
                else if (ev is TurnCompleted c)
                {
                    CumulativeUsage = AddUsage(CumulativeUsage, c.Usage);   // 메모리 수집 호출 토큰도 센다
                }
            }

            SaveHarvestedMemories(sb.ToString());
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            // non-fatal.
        }
    }

    // <memories> 블록의 'name | type | description | content' 라인들을 저장(최대 6건).
    private void SaveHarvestedMemories(string output)
    {
        const string open = "<memories>";
        const string close = "</memories>";
        var s = output.IndexOf(open, StringComparison.OrdinalIgnoreCase);
        var e = output.IndexOf(close, StringComparison.OrdinalIgnoreCase);
        if (s < 0 || e <= s)
        {
            return;
        }

        var body = output.Substring(s + open.Length, e - s - open.Length);
        var saved = 0;
        foreach (var raw in body.Split('\n'))
        {
            if (saved >= 6)
            {
                break;
            }

            var line = raw.Trim();
            if (line.Length == 0 || line.Equals("NONE", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var parts = line.Split('|');
            if (parts.Length < 4)
            {
                continue;
            }

            var name = parts[0].Trim();
            var type = parts[1].Trim();
            var desc = parts[2].Trim();
            var content = string.Join("|", parts.Skip(3)).Trim();
            if (name.Length == 0 || content.Length == 0)
            {
                continue;
            }

            try
            {
                ProjectMemory.Save(_workingDirectory, name, desc, type, content);
                saved++;
            }
            catch
            {
                // 개별 저장 실패는 무시하고 계속.
            }
        }
    }

    /// <summary>
    /// 반응형 컴팩션: provider가 컨텍스트 초과를 던졌을 때의 최후 복구.
    /// 보존 구간을 점점 줄여가며 한 번이라도 실제로 줄이면 true.
    /// </summary>
    private async Task<bool> ForceCompactAsync(CancellationToken ct)
    {
        foreach (var keepRecent in new[] { 8, 4, 2 })
        {
            if (await CompactCoreAsync(keepRecent, ct).ConfigureAwait(false))
            {
                return true;
            }
        }

        return false;
    }

    private const int ClearKeepRecentMessages = 12;
    private const int ClearMinChars = 400;
    internal const string ClearedToolResultPrefix = "[Old tool output cleared to save context";

    /// <summary>
    /// 최근 <see cref="ClearKeepRecentMessages"/>개보다 오래된 툴 결과 중 큰 것을 한 줄 표식으로 바꾼다. tool_use/tool_result 쌍과
    /// 오류 여부는 그대로 둔다(메시지를 빼지 않는다). 비운 글자 수를 돌려준다.
    /// </summary>
    private int ClearOldToolResults()
    {
        var end = Math.Max(_seed.Count, _messages.Count - ClearKeepRecentMessages);
        var freed = 0;
        for (var i = _seed.Count; i < end; i++)
        {
            if (_messages[i] is ToolResultMessage tr && tr.Output.Length > ClearMinChars
                && !tr.Output.StartsWith(ClearedToolResultPrefix, StringComparison.Ordinal))
            {
                var stub = $"{ClearedToolResultPrefix}: {tr.Output.Length} chars. Run the tool again if you need this output.]";
                freed += tr.Output.Length - stub.Length;
                _messages[i] = tr with { Output = stub };
            }
        }

        return freed;
    }

    /// <summary>
    /// 컴팩션 본체 (contextCollapse 이식). 안전 경계: seed(시스템) 앞쪽과 최근 keepRecent개는
    /// 보존하고, 잘리는 꼬리는 반드시 UserMessage에서 시작하도록 해 tool_use/tool_result 쌍이
    /// 쪼개지지 않게 한다. 실제로 요약·치환했으면 true.
    /// </summary>
    private async Task<bool> CompactCoreAsync(int keepRecent, CancellationToken ct)
    {
        var keepFront = _seed.Count;
        var tailStart = Math.Max(keepFront, _messages.Count - keepRecent);
        while (tailStart < _messages.Count && _messages[tailStart] is not UserMessage)
        {
            tailStart++;
        }

        // 요약할 구간이 너무 작으면 스킵.
        if (tailStart - keepFront < 4)
        {
            return false;
        }

        var span = _messages.GetRange(keepFront, tailStart - keepFront);
        string summary;
        try
        {
            summary = await SummarizeSpanAsync(span, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return false; // 요약 실패 시 컴팩션 생략 (대화 보존)
        }

        if (string.IsNullOrWhiteSpace(summary))
        {
            return false;
        }

        var rebuilt = new List<Message>(_messages.Count);
        rebuilt.AddRange(_messages.GetRange(0, keepFront));
        rebuilt.Add(new UserMessage("[Summary of earlier conversation]\n" + summary.Trim()));
        rebuilt.AddRange(_messages.GetRange(tailStart, _messages.Count - tailStart));
        _messages.Clear();
        _messages.AddRange(rebuilt);
        return true;
    }

    /// <summary>
    /// 컨텍스트로 들어가는 툴 결과를 상한 이내로 자른다. 넘치면 앞(70%)+뒤(30%)를 남기고 가운데를
    /// 생략 표식으로 대체한다(오류는 흔히 끝에 있으므로 꼬리 보존). maxChars &lt;= 0 이면 원문 그대로.
    /// </summary>
    public static string CapToolOutput(string text, int maxChars)
    {
        if (maxChars <= 0 || text.Length <= maxChars)
        {
            return text;
        }

        var head = maxChars * 7 / 10;
        var tail = maxChars - head;
        var omitted = text.Length - head - tail;
        return text[..head]
            + $"\n\n… [tool output truncated to protect context: {omitted} of {text.Length} chars omitted. "
            + "Narrow the query/range, or write large output to a file and read a summary.] …\n\n"
            + text[^tail..];
    }

    /// <summary>대략적 토큰 추정 (chars/4). 임계선 근처에서만 정확하면 되므로 휴리스틱으로 충분.</summary>
    private static int EstimateTokens(IReadOnlyList<Message> messages)
    {
        long chars = 0;
        foreach (var m in messages)
        {
            switch (m)
            {
                case UserMessage u:
                    chars += u.Text.Length;
                    break;
                case SystemMessage s:
                    chars += s.Text.Length;
                    break;
                case ToolResultMessage tr:
                    chars += tr.Output.Length;
                    break;
                case AssistantMessage a:
                    foreach (var b in a.Content)
                    {
                        if (b is TextBlock t)
                        {
                            chars += t.Text.Length;
                        }
                        else if (b is ToolUseBlock tu)
                        {
                            chars += tu.Name.Length + tu.Input.GetRawText().Length;
                        }
                    }

                    break;
            }
        }

        return (int)(chars / 4);
    }

    private async Task<string> SummarizeSpanAsync(IReadOnlyList<Message> span, CancellationToken ct)
    {
        var rendered = RenderSpan(span);
        var oneShot = new List<Message>
        {
            new SystemMessage(Prompts.CompactionPrompts.BaseCompact),
            new UserMessage(rendered),
        };

        var sb = new StringBuilder();
        await foreach (var ev in _model.StreamAsync(oneShot, Array.Empty<ITool>(), ct).WithCancellation(ct))
        {
            if (ev is TextDelta d)
            {
                sb.Append(d.Text);
            }
            else if (ev is TurnCompleted c)
            {
                CumulativeUsage = AddUsage(CumulativeUsage, c.Usage);   // 요약 호출 토큰도 /cost 에 센다
            }
        }

        return ExtractSummary(sb.ToString());
    }

    // BASE_COMPACT 출력에서 &lt;summary&gt; 블록만 보존 (&lt;analysis&gt; 작업용 블록은 버림).
    private static string ExtractSummary(string text)
    {
        const string openTag = "<summary>";
        const string closeTag = "</summary>";
        var start = text.IndexOf(openTag, StringComparison.OrdinalIgnoreCase);
        var end = text.IndexOf(closeTag, StringComparison.OrdinalIgnoreCase);
        if (start >= 0 && end > start)
        {
            return text[(start + openTag.Length)..end].Trim();
        }

        // 폴백: <analysis>..</analysis> 만 제거.
        var aStart = text.IndexOf("<analysis>", StringComparison.OrdinalIgnoreCase);
        var aEnd = text.IndexOf("</analysis>", StringComparison.OrdinalIgnoreCase);
        if (aStart >= 0 && aEnd > aStart)
        {
            return (text[..aStart] + text[(aEnd + "</analysis>".Length)..]).Trim();
        }

        return text.Trim();
    }

    private static string RenderSpan(IReadOnlyList<Message> span)
    {
        var sb = new StringBuilder();
        foreach (var m in span)
        {
            switch (m)
            {
                case UserMessage u:
                    sb.Append("User: ").AppendLine(u.Text);
                    break;
                case AssistantMessage a:
                    var text = string.Concat(a.Content.OfType<TextBlock>().Select(t => t.Text));
                    if (text.Length > 0)
                    {
                        sb.Append("Assistant: ").AppendLine(text);
                    }

                    foreach (var tu in a.Content.OfType<ToolUseBlock>())
                    {
                        sb.Append("Assistant tool call: ").AppendLine(tu.Name);
                    }

                    break;
                case ToolResultMessage tr:
                    var preview = tr.Output.Length > 500 ? tr.Output[..500] + "…" : tr.Output;
                    sb.Append("Tool result: ").AppendLine(preview);
                    break;
                case SystemMessage s:
                    sb.Append("System: ").AppendLine(s.Text);
                    break;
            }
        }

        return sb.ToString();
    }

    private static bool IsNormalStop(string stopReason) =>
        string.Equals(stopReason, "stop", StringComparison.OrdinalIgnoreCase)
        || string.Equals(stopReason, "end_turn", StringComparison.OrdinalIgnoreCase);

    // 툴 호출이 function-call 로 안 오고 본문 텍스트로 새어나온 경우인지.
    // 여는 <tool_call> 이 잘려나가고 "Bash<arg_key>…" 부터 시작하는 사례가 있어
    // 각 마커를 독립적으로 본다(하나만 걸려도 글리치로 간주).
    private static bool LooksLikeRawToolCallMarkup(string text) =>
        text.Contains("<arg_key>", StringComparison.OrdinalIgnoreCase)
        || text.Contains("<arg_value>", StringComparison.OrdinalIgnoreCase)
        || text.Contains("<tool_call>", StringComparison.OrdinalIgnoreCase)
        || text.Contains("</tool_call>", StringComparison.OrdinalIgnoreCase);

    // "말로만 예고하고 멈춘" 응답 추정 — 끝이 한국어 의도형(~겠습니다/할게요)이거나
    // 끝부분에 영어 의도(I'll/Let me/I will) 가 있는 경우. (정밀하게: 텍스트 '끝' 기준)
    private static bool LooksLikeAnnouncedAction(string text)
    {
        var t = text.TrimEnd().TrimEnd('.', '!', '?', '。', '~', ' ', '\n', '\r', '"', ')', ']');
        if (t.Length == 0)
        {
            return false;
        }

        // 의도형 어미(~겠습니다/할게요): 모든 "~하겠습니다" 류 포함.
        if (t.EndsWith("겠습니다", StringComparison.Ordinal)
            || t.EndsWith("겠다", StringComparison.Ordinal)
            || t.EndsWith("할게요", StringComparison.Ordinal)
            || t.EndsWith("할게", StringComparison.Ordinal)
            || t.EndsWith("보겠어요", StringComparison.Ordinal))
        {
            return true;
        }

        // 현재형 선언 어미(~합니다/~것입니다): 일반 설명과 헷갈리지 않게 '행동 동사'에 한정.
        // 예: "Redraw 함수를 수정합니다", "...구현합니다", "...추가합니다", "...것입니다".
        string[] actionEndings =
        {
            "수정합니다", "고칩니다", "구현합니다", "추가합니다", "제거합니다", "삭제합니다",
            "변경합니다", "작성합니다", "생성합니다", "적용합니다", "진행합니다", "실행합니다",
            "교체합니다", "만듭니다", "정리합니다", "수정할게요", "것입니다", "하겠음", "할 것입니다",
        };
        foreach (var e in actionEndings)
        {
            if (t.EndsWith(e, StringComparison.Ordinal))
            {
                return true;
            }
        }

        // 영어: 마지막 ~60자에 의도 표현.
        var tail = t.Length <= 60 ? t : t[^60..];
        var lower = tail.ToLowerInvariant();
        return lower.Contains("i'll ") || lower.Contains("i will ")
            || lower.Contains("let me ") || lower.Contains("let's ")
            || lower.Contains("i'm going to ") || lower.Contains("going to ");
    }

    // 출력이 토큰 한도로 잘렸는지 (OpenAI: length, Anthropic: max_tokens).
    private const int MaxConsecutiveOutputCuts = 3;
    private const int MaxStopGateBlocks = 2;

    // 이어받기로 넘길 추론의 최대 길이(문자). 넘치면 앞을 버리고 끝부분(결론·계획이 있는 쪽)을 남긴다.
    private const int MaxCarriedReasoningChars = 100_000;

    private static (string Text, bool HeadCut) KeepTail(string text, int maxChars)
    {
        if (text.Length <= maxChars)
        {
            return (text, false);
        }

        var start = text.Length - maxChars;
        if (char.IsLowSurrogate(text[start]))
        {
            start++;   // 서로게이트 쌍 중간에서 자르지 않는다
        }

        return (text[start..], true);
    }

    // 추론 이어받기로 실은 안내 메시지 id(이어받기가 끝나면 짧은 표시로 바꾼다). 요청을 넘어 유지한다 —
    // 컷 상한·ESC·예외로 요청이 끝나면 다음 SubmitAsync 시작 때 접는다.
    private readonly List<string> _carriedReasoningIds = new();

    private void ReleaseCarriedReasoning(List<string> ids)
    {
        foreach (var id in ids)
        {
            var i = _messages.FindIndex(m => m.Id == id);   // 컴팩션으로 사라졌으면 -1
            if (i >= 0)
            {
                _messages[i] = new UserMessage(Reminders.ReasoningCutRecoveryDone);
            }
        }

        ids.Clear();
    }

    // 지금 쓸 수 없는 툴(프로바이더에 따라 다름)은 모델에게 보이지 않는다 — 프로바이더를 바꾸면 다음 요청부터 반영.
    private IReadOnlyList<ITool> VisibleTools()
        => _tools.Where(IsVisible).ToList();

    private bool IsVisible(ITool tool) =>
        tool is not IConditionalTool { IsAvailable: false }
        && (_capabilities is null || ToolCapabilityCatalog.IsVisible(tool.Name, _capabilities));

    // 추론 블록은 본문(텍스트·툴 호출)이 있을 때만, 그 앞에 붙인다 — 추론만 있는 어시스턴트 메시지는 보내지 않는다.
    private static List<ContentBlock> WithReasoning(List<ReasoningBlock> reasoning, List<ContentBlock> blocks)
    {
        if (reasoning.Count == 0)
        {
            return blocks;
        }

        var all = new List<ContentBlock>(reasoning.Count + blocks.Count);
        all.AddRange(reasoning);
        all.AddRange(blocks);
        return all;
    }

    private static bool IsOutputTruncated(string stopReason) =>
        string.Equals(stopReason, "length", StringComparison.OrdinalIgnoreCase)
        || string.Equals(stopReason, "max_tokens", StringComparison.OrdinalIgnoreCase);

    private static Usage AddUsage(Usage a, Usage b) => new(
        a.InputTokens + b.InputTokens,
        a.OutputTokens + b.OutputTokens,
        a.CacheReadTokens + b.CacheReadTokens,
        a.CacheCreationTokens + b.CacheCreationTokens);

    private static async Task<(string Output, bool IsError, IReadOnlyList<(string Base64, string MediaType)>? Images)> ExecuteToolAsync(
        ITool tool, ToolUseBlock call, ToolContext context, CancellationToken ct)
    {
        var sb = new StringBuilder();
        var isError = false;
        IReadOnlyList<(string Base64, string MediaType)>? images = null;
        try
        {
            await foreach (var progress in tool.ExecuteAsync(call.Input, context, ct).WithCancellation(ct))
            {
                switch (progress)
                {
                    case ToolOutput o:
                        sb.Append(o.Text);
                        if (o.IsError)
                        {
                            isError = true;
                        }

                        if (o.Images is { Count: > 0 })
                        {
                            images = images is null ? o.Images : images.Concat(o.Images).ToList();
                        }

                        break;
                    case ToolStatus:
                        break;
                }
            }
        }
        catch (OperationCanceledException)
        {
            ToolEvents.Completed?.Invoke(call.Id, true);
            throw;
        }
        catch (Exception ex)
        {
            ToolEvents.Completed?.Invoke(call.Id, true);
            return ($"Tool '{call.Name}' failed: {ex.Message}", true, null);
        }

        ToolEvents.Completed?.Invoke(call.Id, isError);
        return (sb.ToString(), isError, images);
    }
}
