using System.Diagnostics;
using System.Text;
using System.Text.Json;
using MoaiCode.Config;
using MoaiCode.Core.Agent;
using MoaiCode.Core.Messages;
using MoaiCode.Core.Tools;
using MoaiCode.Persistence;
using MoaiCode.Tools.Bash;

namespace MoaiCode.Cli;

public sealed class HarnessToolObserver : IToolObserver
{
    private const int MaxOutput = 12000;
    private readonly Settings _settings;
    private readonly CheckpointStore _checkpoints;
    private readonly TaskRunState? _runState;

    // 이번 턴에 파일 수정(Edit/Write)이 있었는지. 검증을 매 편집마다가 아니라 턴당 1회만 돌리기 위한 플래그.
    private bool _dirty;

    // 마지막으로 테스트가 통과한 뒤 파일 수정이 있었는지(종료 관문용).
    private bool _editedSinceGreen;

    public HarnessToolObserver(Settings settings, CheckpointStore checkpoints, TaskRunState? runState = null)
    {
        _settings = settings;
        _checkpoints = checkpoints;
        _runState = runState;
    }

    public async ValueTask BeforeToolAsync(
        ITool tool,
        ToolUseBlock call,
        ToolContext context,
        CancellationToken ct)
    {
        if (tool.IsReadOnly || !_settings.Checkpoints)
        {
            return;
        }

        try
        {
            await _checkpoints.CreateAsync($"before {tool.Name}", ct).ConfigureAwait(false);
        }
        catch
        {
            // Checkpoints are a safety net. Tool execution should not fail just because
            // git is unavailable or checkpoint initialization times out.
        }
    }

    public ValueTask<string?> AfterToolAsync(
        ITool tool,
        ToolUseBlock call,
        ToolContext context,
        string output,
        bool isError,
        CancellationToken ct)
    {
        // 검증은 AfterTurnAsync에서 턴당 1회 수행한다. 여기서는 수정 발생 여부만 기록.
        if (!isError && MayModifyWorkspace(tool, call))
        {
            _dirty = true;
            _editedSinceGreen = true;
        }

        return ValueTask.FromResult<string?>(null);
    }

    // Edit/Write 는 명시적으로 추적하고, Bash 는 확실한 조회 명령만 제외한다.
    // 보수적으로 빌드·테스트·git 명령도 dirty 로 잡아 Bash 내부 편집을 놓치지 않는다.
    private static bool MayModifyWorkspace(ITool tool, ToolUseBlock call)
    {
        if (tool.Name is "Edit" or "Write")
        {
            return true;
        }

        if (!string.Equals(tool.Name, "Bash", StringComparison.Ordinal)
            || !call.Input.TryGetProperty("command", out var commandValue)
            || commandValue.ValueKind != JsonValueKind.String)
        {
            return false;
        }

        var command = commandValue.GetString();
        return !string.IsNullOrWhiteSpace(command)
            && (!BashSecurity.IsReadOnlyCommand(command)
                || PermissionRule.HasShellOperators(command)
                || PermissionRules.WritesOrExecutes(command));
    }

    public async ValueTask<string?> AfterTurnAsync(ToolContext context, CancellationToken ct)
    {
        if (!_dirty)
        {
            return null;
        }

        _dirty = false;
        _runState?.BeginVerification();

        var observations = new List<string>();
        if (_settings.AutoLint && !string.IsNullOrWhiteSpace(_settings.LintCommand))
        {
            observations.Add((await RunVerificationAsync("lint", _settings.LintCommand!, context.WorkingDirectory, ct)
                .ConfigureAwait(false)).Text);
        }

        if (_settings.AutoTest && !string.IsNullOrWhiteSpace(_settings.TestCommand))
        {
            var (text, passed) = await RunVerificationAsync("test", _settings.TestCommand!, context.WorkingDirectory, ct)
                .ConfigureAwait(false);
            observations.Add(text);
            if (passed)
            {
                _editedSinceGreen = false;
                _runState?.MarkVerification(true, "passed", "continue with the next planned step");
            }
            else
            {
                _runState?.MarkVerification(false, text, "fix the failing test before completing the task");
            }
        }

        observations = observations.Where(s => !string.IsNullOrWhiteSpace(s)).ToList();
        if (observations.Count == 0)
        {
            return null;
        }

        return "<system-reminder>\n" +
               "Automatic verification ran after the file edits in this turn. Use these results before deciding " +
               "whether the task is complete. If verification failed, fix the failure or report it clearly.\n\n" +
               string.Join("\n\n", observations) +
               "\n</system-reminder>";
    }

    public async ValueTask<string?> BeforeStopAsync(ToolContext context, CancellationToken ct)
    {
        if (!_settings.TestGate || string.IsNullOrWhiteSpace(_settings.TestCommand) || !_editedSinceGreen)
        {
            return null;
        }

        _runState?.BeginVerification("run the configured test command");
        var (text, passed) = await RunVerificationAsync("test", _settings.TestCommand!, context.WorkingDirectory, ct)
            .ConfigureAwait(false);
        if (passed)
        {
            _editedSinceGreen = false;
            _runState?.MarkVerification(true, "passed", "none");
            return null;
        }

        _runState?.MarkVerification(false, text, "fix the failing test before completing the task");

        return "<system-reminder>\n" +
               "The task cannot be finished yet: files were edited and the test command does not pass. " +
               "Fix the failure and make it pass. If it cannot pass for a reason outside this task, say exactly why.\n\n" +
               text +
               "\n</system-reminder>";
    }

    private static async Task<(string Text, bool Passed)> RunVerificationAsync(
        string label,
        string command,
        string workingDirectory,
        CancellationToken ct)
    {
        var psi = new ProcessStartInfo(ResolveShell())
        {
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        // Unix 는 인자를 목록으로 넘긴다 — 문자열로 감싸 따옴표 처리하면 .NET 인자 파서가 역슬래시를 그대로 두어
        // `printf '%s\n' 'a\.b'` 같은 명령의 역슬래시가 두 배가 됐다. cmd.exe 는 자체 규칙이라 원문을 그대로 넘긴다.
        if (OperatingSystem.IsWindows())
        {
            psi.Arguments = "/c " + command;
        }
        else
        {
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add(command);
        }

        using var p = Process.Start(psi);
        if (p is null)
        {
            return ($"{label}: failed to start `{command}`", false);
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromMinutes(5));

        try
        {
            var stdoutTask = p.StandardOutput.ReadToEndAsync(timeout.Token);
            var stderrTask = p.StandardError.ReadToEndAsync(timeout.Token);
            await p.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            var text = (await stdoutTask.ConfigureAwait(false)) +
                       (await stderrTask.ConfigureAwait(false));
            text = Truncate(text.Trim());
            return ($"{label}: `{command}` exited {p.ExitCode}\n{text}", p.ExitCode == 0);
        }
        catch (OperationCanceledException)
        {
            // 타임아웃이든 사용자 중단(ESC)이든 실행 중인 lint/test 를 남기지 않는다.
            try
            {
                p.Kill(entireProcessTree: true);
            }
            catch
            {
                // best-effort
            }

            if (ct.IsCancellationRequested)
            {
                throw;
            }

            return ($"{label}: `{command}` timed out after 300000ms", false);
        }
    }

    private static string ResolveShell()
        => OperatingSystem.IsWindows() ? "cmd.exe" : BashTool.ShellPath;

    private static string Truncate(string s)
        => s.Length <= MaxOutput ? s : s[..MaxOutput] + $"\n... (truncated, {s.Length - MaxOutput} more chars)";
}
