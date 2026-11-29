using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using MoaiCode.Core.Messages;
using MoaiCode.Core.Tools;
using MoaiCode.Localization;
using MoaiCode.Tui;

namespace MoaiCode.Cli;

/// <summary>
/// stream-json 영속 모드용 확인 게이트. 확인이 필요한 툴 호출을 stdout 으로 permission_request
/// 이벤트로 내보내고, stdin 의 permission_response 를 기다린다(타임아웃 초과/응답 불가는 거부 — fail-closed).
/// AppBootstrap.ModeAwarePermissionGate 의 confirmer 슬롯에 연결된다.
/// </summary>
public sealed class StreamJsonPermissionGate : IPermissionGate, ICriticalConfirmGate
{
    /// <summary>승인 대기 상한(초). env MOAI_PERMISSION_TIMEOUT 으로 조정. 만료·stdin EOF 는 거부.</summary>
    public static int TimeoutSeconds()
    {
        var v = Environment.GetEnvironmentVariable("MOAI_PERMISSION_TIMEOUT");
        return int.TryParse(v, out var n) && n > 0 ? n : 300;
    }

    private readonly Action<JsonObject> _emit;
    private readonly Action<string>? _persistAllow;
    private readonly Action<string>? _sessionAllow;

    private sealed record Pending(TaskCompletionSource<bool> Tcs, string? Scope);

    // 진행 중인 승인 요청: request_id → 완료 콜백(+일반 확인 스코프). stdin 리더가 response 를 여기로 흘려준다.
    private readonly Dictionary<string, Pending> _pending = new();
    private readonly object _lock = new();

    public StreamJsonPermissionGate(Action<JsonObject>? emit = null, Action<string>? persistAllow = null,
        Action<string>? sessionAllow = null)
    {
        _emit = emit ?? StreamJsonRunner.Emit;
        _persistAllow = persistAllow;
        _sessionAllow = sessionAllow;
    }

    public ValueTask<bool> AllowAsync(ITool tool, ToolUseBlock call, CancellationToken ct) =>
        RequestAsync(tool, call, null, ct);

    /// <summary>
    /// 파괴적 명령 확인 — permission_request 에 destructive:true·reason 을 싣고 scope 는 싣지 않는다.
    /// 원격 클라이언트(텔레그램 브리지 등)가 위험한 요청을 일반 요청과 구분해 보여 줄 수 있게, 그리고 allow_always 로 넓히지 못하게.
    /// </summary>
    public ValueTask<bool> ConfirmCriticalAsync(ITool tool, ToolUseBlock call, string reason, CancellationToken ct) =>
        RequestAsync(tool, call, reason, ct);

    private async ValueTask<bool> RequestAsync(ITool tool, ToolUseBlock call, string? criticalReason, CancellationToken ct)
    {
        var requestId = Guid.NewGuid().ToString("N")[..12];
        var display = ToolDisplay.ForPrompt(tool.Name, call.Input);

        // 일반 확인만 스코프 선택을 허용한다. 스코프를 만들 수 없거나 파괴적이면 한 번/거부만 남긴다.
        var scope = criticalReason is null ? PermissionRule.TryScope(tool, call) : null;

        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_lock)
        {
            _pending[requestId] = new Pending(tcs, scope);
        }

        var req = new JsonObject
        {
            ["type"] = "permission_request",
            ["request_id"] = requestId,
            ["tool"] = tool.Name,
            ["display"] = display,
            ["timeout_seconds"] = TimeoutSeconds(),
        };
        if (scope is not null)
        {
            req["scope"] = scope;
            req["session_allow"] = _sessionAllow is not null;
            req["persistent_allow"] = _persistAllow is not null;
        }

        if (criticalReason is not null)
        {
            req["destructive"] = true;
            req["reason"] = criticalReason;
        }
        _emit(req);

        // 타임아웃·취소까지 통합: 응답/만료/EOF 중 먼저 도달하는 것. 어느 쪽이든 거부가 기본값(fail-closed).
        // 응답/타임아웃 중 먼저 도달하는 쪽. 어느 쪽이든 결과는 이미 fail-closed(false 기본).
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(TimeoutSeconds()));
        var timeout = Task.Delay(Timeout.InfiniteTimeSpan, timeoutCts.Token);
        try
        {
            var done = await Task.WhenAny(tcs.Task, timeout).ConfigureAwait(false);
            lock (_lock)
            {
                _pending.Remove(requestId);
            }

            if (ReferenceEquals(done, tcs.Task))
            {
                return tcs.Task.Result;   // 승인(true) 또는 명시적 거부(false)
            }

            // 타임아웃·취소 — 만료 사실을 상대에게도 알려 UI 가 정리되게 한다.
            _emit(new JsonObject
            {
                ["type"] = "permission_result",
                ["request_id"] = requestId,
                ["outcome"] = ct.IsCancellationRequested ? "canceled" : "timeout",
            });
            return false;
        }
        finally
        {
            timeoutCts.Cancel();
            lock (_lock)
            {
                _pending.Remove(requestId);
            }
        }
    }

    /// <summary>stdin 리더가 permission_response 한 줄을 전달한다. 알 수 없는 id 는 무시.</summary>
    public void HandleResponse(string requestId, string decision)
    {
        Pending? p;
        lock (_lock)
        {
            if (!_pending.Remove(requestId, out p))
            {
                return;
            }
        }

        switch (decision)
        {
            case "allow":
                p.Tcs.TrySetResult(true);
                break;
            case "allow_session" when p.Scope is not null && _sessionAllow is not null:
                try
                {
                    _sessionAllow(p.Scope);
                    p.Tcs.TrySetResult(true);
                }
                catch
                {
                    p.Tcs.TrySetResult(false);
                }
                break;
            case "allow_always" when p.Scope is not null && _persistAllow is not null:
                try
                {
                    _persistAllow(p.Scope);
                    p.Tcs.TrySetResult(true);
                }
                catch
                {
                    // 규칙 저장에 실패하면 영구 허용으로 간주하지 않는다.
                    p.Tcs.TrySetResult(false);
                }
                break;
            default:
                p.Tcs.TrySetResult(false);
                break;
        }
    }

    /// <summary>모든 대기 중 요청을 거부로 종료(stdin EOF·프로세스 종료 시). 턴이 승인 대기로 영구 멈추지 않게 한다.</summary>
    public void FailAllPending()
    {
        lock (_lock)
        {
            foreach (var p in _pending.Values)
            {
                p.Tcs.TrySetResult(false);
            }

            _pending.Clear();
        }
    }
}
