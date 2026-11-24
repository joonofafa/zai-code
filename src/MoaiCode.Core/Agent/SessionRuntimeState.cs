using System.Text.Json;

namespace MoaiCode.Core.Agent;

/// <summary>대화 기록과 함께 저장하는 실행 상태. TaskStore 본문은 Tools 계층의 불투명 JSON으로 보관한다.</summary>
public sealed record SessionRuntimeSnapshot(TaskRunStateSnapshot Run, string? TaskStoreState);

public static class SessionRuntimeStateCodec
{
    public static string Serialize(TaskRunState runState, string? taskStoreState)
        => JsonSerializer.Serialize(new SessionRuntimeSnapshot(runState.Snapshot(), taskStoreState));

    public static bool Restore(string? json, TaskRunState runState, Action<string?> restoreTaskStore)
    {
        if (string.IsNullOrWhiteSpace(json)) return false;
        try
        {
            var snapshot = JsonSerializer.Deserialize<SessionRuntimeSnapshot>(json);
            if (snapshot?.Run is null) return false;
            runState.Restore(snapshot.Run);
            restoreTaskStore(snapshot.TaskStoreState);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }
}
