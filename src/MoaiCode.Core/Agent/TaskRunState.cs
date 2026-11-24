using System.Text.Json;

namespace MoaiCode.Core.Agent;

/// <summary>현재 사용자 요청이 어느 실행 단계에 있는지에 대한 durable 상태.</summary>
public enum TaskRunPhase
{
    Planning,
    Executing,
    Verifying,
    Completed,
    Blocked,
}

public sealed record TaskRunStateSnapshot(
    string Goal,
    TaskRunPhase Phase,
    string Verification,
    string NextAction,
    DateTimeOffset UpdatedAt);

/// <summary>
/// 모델의 자연어 계획에 의존하지 않고, 도구 실행·검증 경계를 기록하는 세션 상태.
/// 잠금으로 TUI 상태 표시와 에이전트 루프의 동시 읽기를 안전하게 한다.
/// </summary>
public sealed class TaskRunState
{
    private readonly object _lock = new();
    private TaskRunStateSnapshot _current = NewSnapshot(string.Empty, TaskRunPhase.Planning, "", "");

    public TaskRunStateSnapshot Snapshot()
    {
        lock (_lock) return _current;
    }

    public string ResumeReminder()
    {
        var s = Snapshot();
        return $"<system-reminder>Resumed harness state: phase={s.Phase}; verification={Safe(s.Verification)}; " +
               $"next action={Safe(s.NextAction)}. Re-check the task list and continue from this state; do not claim completion " +
               "without verification.</system-reminder>";
    }

    public void BeginRequest(string goal)
        => Set(goal, TaskRunPhase.Planning, "not started", "create or confirm a plan, then execute the first concrete step");

    public void Reset()
        => Set(string.Empty, TaskRunPhase.Planning, "not started", "none");

    public void MarkExecuting(string nextAction)
        => SetCurrent(TaskRunPhase.Executing, "not verified", nextAction);

    public void BeginVerification(string nextAction = "inspect the verification result")
        => SetCurrent(TaskRunPhase.Verifying, "running", nextAction);

    public void MarkVerification(bool passed, string detail, string nextAction)
        => SetCurrent(passed ? TaskRunPhase.Executing : TaskRunPhase.Blocked,
            passed ? "passed" : "failed: " + Safe(detail), nextAction);

    public void MarkCompleted(string detail = "passed")
        => SetCurrent(TaskRunPhase.Completed, detail, "none");

    public void MarkBlocked(string detail, string nextAction)
        => SetCurrent(TaskRunPhase.Blocked, detail, nextAction);

    public void Restore(TaskRunStateSnapshot snapshot)
    {
        if (snapshot is null) return;
        lock (_lock) _current = snapshot;
    }

    public string Serialize()
        => JsonSerializer.Serialize(Snapshot());

    public bool TryRestore(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return false;
        try
        {
            var snapshot = JsonSerializer.Deserialize<TaskRunStateSnapshot>(json);
            if (snapshot is null || !Enum.IsDefined(snapshot.Phase)) return false;
            Restore(snapshot);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private void Set(string goal, TaskRunPhase phase, string verification, string nextAction)
    {
        lock (_lock)
        {
            _current = NewSnapshot(goal, phase, verification, nextAction);
        }
    }

    private void SetCurrent(TaskRunPhase phase, string verification, string nextAction)
    {
        lock (_lock)
        {
            _current = _current with
            {
                Phase = phase,
                Verification = verification,
                NextAction = nextAction,
                UpdatedAt = DateTimeOffset.UtcNow,
            };
        }
    }

    private static TaskRunStateSnapshot NewSnapshot(string goal, TaskRunPhase phase, string verification, string nextAction)
        => new(goal, phase, verification, nextAction, DateTimeOffset.UtcNow);

    private static string Safe(string value)
    {
        var text = (value ?? string.Empty).Replace("<", "(").Replace(">", ")");
        return text.Length <= 1000 ? text : text[..1000] + "…";
    }
}
