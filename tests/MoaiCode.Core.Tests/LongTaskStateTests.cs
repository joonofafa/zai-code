using MoaiCode.Core.Agent;
using MoaiCode.Core.Messages;
using MoaiCode.Persistence;
using MoaiCode.Tools.Tasks;
using Xunit;

namespace MoaiCode.Core.Tests;

public sealed class LongTaskStateTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "mate-state-" + Guid.NewGuid().ToString("n"));

    public void Dispose()
    {
        if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true);
    }

    [Fact]
    public async Task Session_roundtrip_restores_phase_verification_and_tasks()
    {
        var run = new TaskRunState();
        run.BeginRequest("implement feature");
        run.MarkExecuting("Edit");
        run.BeginVerification();
        run.MarkVerification(false, "test failed", "fix the failing test");
        var tasks = new TaskStore();
        tasks.SetPlan([new PhasePlan("build", ["edit", "verify"])]);
        tasks.Update("1", MoaiCode.Tools.Tasks.TaskStatus.InProgress);

        var store = new SessionStore(_dir);
        var state = SessionRuntimeStateCodec.Serialize(run, tasks.ExportState());
        await store.SaveAsync("s", [new UserMessage("implement feature")], CancellationToken.None, state);

        var restoredRun = new TaskRunState();
        var restoredTasks = new TaskStore();
        Assert.True(SessionRuntimeStateCodec.Restore(await store.LoadStateAsync("s"), restoredRun,
            stateJson => _ = restoredTasks.ImportState(stateJson)));
        Assert.Equal(TaskRunPhase.Blocked, restoredRun.Snapshot().Phase);
        Assert.Equal("fix the failing test", restoredRun.Snapshot().NextAction);
        var restoredItems = restoredTasks.All();
        Assert.Equal(2, restoredItems.Count);
        Assert.Equal(MoaiCode.Tools.Tasks.TaskStatus.InProgress, restoredItems[0].Status);
        Assert.Equal(1, restoredTasks.CurrentPhase());
    }

    [Fact]
    public void Resume_reminder_is_model_visible_and_names_the_next_action()
    {
        var run = new TaskRunState();
        run.BeginRequest("x");
        run.MarkBlocked("verification failed", "run tests again");
        Assert.Contains("phase=Blocked", run.ResumeReminder());
        Assert.Contains("run tests again", run.ResumeReminder());
    }
}
