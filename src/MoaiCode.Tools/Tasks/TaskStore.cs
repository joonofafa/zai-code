using System.Text.Json;

namespace MoaiCode.Tools.Tasks;

public enum TaskStatus { Pending, InProgress, Completed }

/// <summary>페이즈 진행 상태 — Done(전부 완료) / Active(현재 진행 중인 페이즈) / Pending(아직 대기).</summary>
public enum PhaseStatus { Pending, Active, Done }

public sealed record TaskItem(string Id, string Subject, TaskStatus Status, int Phase = 0);

/// <summary>페이즈 단위 뷰(번호·제목·소속 태스크·상태). Phase==0 태스크(평면)는 페이즈에 포함하지 않는다.</summary>
public sealed record PhaseView(int Number, string Title, IReadOnlyList<TaskItem> Tasks, PhaseStatus Status);

/// <summary>PlanCreate 입력용 페이즈 정의(제목 + 태스크 제목 목록).</summary>
public sealed record PhasePlan(string Title, IReadOnlyList<string> Tasks);

/// <summary>세션 범위 인메모리 태스크 저장소. 평면 태스크(Phase=0) + 선형 페이즈(Phase>=1)를 지원.</summary>
public sealed class TaskStore
{
    private readonly object _lock = new();
    private readonly List<TaskItem> _items = new();
    private readonly Dictionary<int, string> _phaseTitles = new();
    private int _seq;

    private sealed record PersistedState(int Sequence, IReadOnlyList<TaskItem> Items, IReadOnlyDictionary<int, string> PhaseTitles);

    public TaskItem Add(string subject) => AddPhased(0, subject);

    public TaskItem AddPhased(int phase, string subject)
    {
        lock (_lock)
        {
            var item = new TaskItem((++_seq).ToString(), subject, TaskStatus.Pending, phase);
            _items.Add(item);
            return item;
        }
    }

    /// <summary>플랜 전체 교체: 기존 태스크/페이즈 제거 후 1..N 페이즈드 태스크로 적재.</summary>
    public void SetPlan(IReadOnlyList<PhasePlan> phases)
    {
        lock (_lock)
        {
            _items.Clear();
            _phaseTitles.Clear();
            _seq = 0;
            for (var p = 0; p < phases.Count; p++)
            {
                var num = p + 1;
                _phaseTitles[num] = phases[p].Title;
                foreach (var subject in phases[p].Tasks)
                {
                    _items.Add(new TaskItem((++_seq).ToString(), subject, TaskStatus.Pending, num));
                }
            }
        }
    }

    public IReadOnlyList<TaskItem> All()
    {
        lock (_lock)
        {
            return _items.ToList();
        }
    }

    public bool Update(string id, TaskStatus status)
    {
        lock (_lock)
        {
            var idx = _items.FindIndex(t => t.Id == id);
            if (idx < 0)
            {
                return false;
            }

            _items[idx] = _items[idx] with { Status = status };
            return true;
        }
    }

    /// <summary>장기 세션 재개용 태스크 스냅샷. 사용자 입력/모델 출력과 분리해 저장한다.</summary>
    public string ExportState()
    {
        lock (_lock)
        {
            return JsonSerializer.Serialize(new PersistedState(_seq, _items.ToList(),
                new Dictionary<int, string>(_phaseTitles)));
        }
    }

    public bool ImportState(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return false;
        try
        {
            var state = JsonSerializer.Deserialize<PersistedState>(json);
            if (state is null || state.Items is null || state.PhaseTitles is null) return false;
            lock (_lock)
            {
                _items.Clear();
                _items.AddRange(state.Items.Where(t => !string.IsNullOrWhiteSpace(t.Id) && !string.IsNullOrWhiteSpace(t.Subject)));
                _phaseTitles.Clear();
                foreach (var pair in state.PhaseTitles) _phaseTitles[pair.Key] = pair.Value;
                _seq = Math.Max(state.Sequence, _items.Select(t => int.TryParse(t.Id, out var n) ? n : 0).DefaultIfEmpty().Max());
            }
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>페이즈별 뷰(번호 오름차순). 현재 진행 페이즈=Active, 그 이전=Done, 이후=Pending.</summary>
    public IReadOnlyList<PhaseView> Phases()
    {
        lock (_lock)
        {
            var cur = CurrentPhaseLocked();
            var views = new List<PhaseView>();
            foreach (var g in _items.Where(t => t.Phase > 0).GroupBy(t => t.Phase).OrderBy(g => g.Key))
            {
                var tasks = g.ToList();
                var status = tasks.All(t => t.Status == TaskStatus.Completed)
                    ? PhaseStatus.Done
                    : (cur is not null && g.Key == cur ? PhaseStatus.Active : PhaseStatus.Pending);
                views.Add(new PhaseView(g.Key, _phaseTitles.GetValueOrDefault(g.Key, $"Phase {g.Key}"), tasks, status));
            }

            return views;
        }
    }

    /// <summary>완료되지 않은 태스크가 있는 가장 낮은 페이즈 번호(페이즈 없거나 전부 완료면 null).</summary>
    public int? CurrentPhase()
    {
        lock (_lock)
        {
            return CurrentPhaseLocked();
        }
    }

    private int? CurrentPhaseLocked()
    {
        var incomplete = _items
            .Where(t => t.Phase > 0 && t.Status != TaskStatus.Completed)
            .Select(t => t.Phase)
            .ToList();
        return incomplete.Count > 0 ? incomplete.Min() : null;
    }
}
