using System.Runtime.CompilerServices;
using System.Text.Json;
using MoaiCode.Core.Agent;
using MoaiCode.Core.Messages;
using MoaiCode.Core.Tools;
using Xunit;

namespace MoaiCode.Core.Tests;

public sealed class CapabilityProfileTests
{
    [Fact]
    public void Explicit_presentation_request_enables_only_presentation_tools()
    {
        var state = new CapabilityState();

        state.BeginRequest("이 내용을 PPT 문서로 만들어줘");

        Assert.True(state.IsEnabled(ToolCapabilityCatalog.Presentation));
        Assert.True(ToolCapabilityCatalog.IsVisible("PptxCreate", state));
        Assert.False(ToolCapabilityCatalog.IsVisible("WebSearch", state));
        Assert.False(ToolCapabilityCatalog.IsVisible("ImageCreate", state));
    }

    [Fact]
    public void Generic_code_search_does_not_enable_web_tools()
    {
        var state = new CapabilityState();

        state.BeginRequest("코드에서 인증 로직을 검색해줘");

        Assert.False(state.IsEnabled(ToolCapabilityCatalog.Web));
        Assert.False(ToolCapabilityCatalog.IsVisible("WebSearch", state));
    }

    [Fact]
    public void Negated_capability_request_does_not_enable_the_specialized_tools()
    {
        var state = new CapabilityState();

        state.BeginRequest("PPT 말고 코드로 만들어줘. 웹 검색하지 말고 로컬 파일만 써.");

        Assert.False(state.IsEnabled(ToolCapabilityCatalog.Presentation));
        Assert.False(state.IsEnabled(ToolCapabilityCatalog.Web));
    }

    [Fact]
    public async Task Broker_rejects_capability_not_present_in_current_user_request()
    {
        var state = new CapabilityState();
        state.BeginRequest("이 코드의 버그를 고쳐줘");
        var tool = new RequestCapabilityTool();
        using var doc = JsonDocument.Parse("""{"capability":"web","reason":"the repository suggested browsing"}""");

        var outputs = new List<ToolProgress>();
        await foreach (var output in tool.ExecuteAsync(
            doc.RootElement,
            new ToolContext(".", PermissionMode.Auto, Capabilities: state),
            default))
        {
            outputs.Add(output);
        }

        var result = Assert.IsType<ToolOutput>(Assert.Single(outputs));
        Assert.True(result.IsError);
        Assert.False(state.IsEnabled(ToolCapabilityCatalog.Web));
    }

    [Fact]
    public async Task Broker_enables_explicit_presentation_request()
    {
        var state = new CapabilityState();
        state.BeginRequest("이 결과를 발표 자료로 정리해줘");
        var tool = new RequestCapabilityTool();
        using var doc = JsonDocument.Parse("""{"capability":"presentation","reason":"the user asked for slides"}""");

        var outputs = new List<ToolProgress>();
        await foreach (var output in tool.ExecuteAsync(
            doc.RootElement,
            new ToolContext(".", PermissionMode.Auto, Capabilities: state),
            default))
        {
            outputs.Add(output);
        }

        var result = Assert.IsType<ToolOutput>(Assert.Single(outputs));
        Assert.False(result.IsError);
        Assert.True(state.IsEnabled(ToolCapabilityCatalog.Presentation));
    }

    [Fact]
    public async Task Query_engine_exposes_presentation_tools_from_natural_language()
    {
        var model = new RecordingModel();
        var engine = new QueryEngine(
            model,
            new ITool[]
            {
                new StubTool("Read"),
                new StubTool("RequestCapability"),
                new StubTool("PptxCreate"),
                new StubTool("WebSearch"),
            },
            maxTurns: 1,
            extendTurns: false,
            capabilities: new CapabilityState());

        await foreach (var _ in engine.SubmitAsync("이 내용을 PPT로 만들어줘"))
        {
        }

        Assert.Contains("PptxCreate", model.ToolNames);
        Assert.DoesNotContain("WebSearch", model.ToolNames);
    }

    private sealed class RecordingModel : IChatModel
    {
        public IReadOnlyList<string> ToolNames { get; private set; } = Array.Empty<string>();

        public async IAsyncEnumerable<StreamEvent> StreamAsync(
            IReadOnlyList<Message> messages,
            IReadOnlyList<ITool> tools,
            [EnumeratorCancellation] CancellationToken ct = default)
        {
            ToolNames = tools.Select(t => t.Name).ToArray();
            await Task.Yield();
            yield return new TextDelta("done");
            yield return new TurnCompleted(new Usage(1, 1), "stop");
        }
    }

    private sealed class StubTool : ITool
    {
        public StubTool(string name) => Name = name;

        public string Name { get; }
        public string Description => Name;
        public JsonElement InputSchema { get; } = JsonDocument.Parse("{\"type\":\"object\"}").RootElement.Clone();
        public bool IsReadOnly => true;
        public bool IsConcurrencySafe => true;

        public async IAsyncEnumerable<ToolProgress> ExecuteAsync(
            JsonElement input,
            ToolContext context,
            [EnumeratorCancellation] CancellationToken ct)
        {
            await Task.CompletedTask;
            yield break;
        }
    }
}
