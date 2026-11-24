using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using MoaiCode.Core.Agent;
using MoaiCode.Core.Messages;
using MoaiCode.Core.Tools;
using MoaiCode.Providers.OpenAi;
using Xunit;

namespace MoaiCode.Core.Tests;

/// <summary>
/// Deterministic contract tests for the GLM/vLLM deployment path.
/// They deliberately use an OpenAI-compatible fake SSE endpoint: a live model must not be
/// required for the normal test suite, while the exact wire contract remains regression-tested.
/// </summary>
public sealed class GlmVllmToolCallRegressionTests
{
    private sealed class CaptureHandler(string sse) : HttpMessageHandler
    {
        public string? RequestBody { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            RequestBody = await request.Content!.ReadAsStringAsync(ct).ConfigureAwait(false);
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(new MemoryStream(Encoding.UTF8.GetBytes(sse))),
            };
            response.Content.Headers.ContentType = new MediaTypeHeaderValue("text/event-stream");
            return response;
        }
    }

    private sealed class EditTool : ITool
    {
        public string Name => "Edit";
        public string Description => "Edit one file after reading it.";
        public bool IsReadOnly => false;
        public bool IsConcurrencySafe => true;
        public JsonElement InputSchema { get; } = JsonDocument.Parse(
            "{\"type\":\"object\",\"properties\":{\"path\":{\"type\":\"string\"},\"old_string\":{\"type\":\"string\"},\"new_string\":{\"type\":\"string\"}},\"required\":[\"path\",\"old_string\",\"new_string\"]}").RootElement.Clone();

        public IAsyncEnumerable<ToolProgress> ExecuteAsync(JsonElement input, ToolContext context, CancellationToken ct)
            => throw new NotSupportedException();
    }

    [Fact]
    public async Task Glm_vllm_wire_contract_keeps_tool_schema_and_required_arguments()
    {
        const string sse =
            "data: {\"choices\":[{\"delta\":{\"reasoning_content\":\"inspect first\",\"tool_calls\":[{\"index\":0,\"id\":\"call_edit\",\"function\":{\"name\":\"Edit\",\"arguments\":\"{\\\"path\\\":\\\"src/a.cs\\\",\"}}]},\"index\":0}]}\n\n" +
            "data: {\"choices\":[{\"delta\":{\"tool_calls\":[{\"index\":0,\"function\":{\"arguments\":\"\\\"old_string\\\":\\\"old\\\",\\\"new_string\\\":\\\"new\\\"}\"}}]},\"index\":0}]}\n\n" +
            "data: {\"choices\":[{\"delta\":{},\"finish_reason\":\"tool_calls\",\"index\":0}]}\n\n" +
            "data: [DONE]\n\n";
        var handler = new CaptureHandler(sse);
        var model = new OpenAiChatModel(new HttpClient(handler), "http://vllm.test/v1", "key", "glm-5.3");
        var tool = new EditTool();
        var events = new List<StreamEvent>();

        await foreach (var ev in model.StreamAsync([new UserMessage("edit the file")], [tool], default))
        {
            events.Add(ev);
        }

        using var request = JsonDocument.Parse(handler.RequestBody!);
        var root = request.RootElement;
        Assert.Equal("glm-5.3", root.GetProperty("model").GetString());
        var fn = root.GetProperty("tools")[0].GetProperty("function");
        Assert.Equal("Edit", fn.GetProperty("name").GetString());
        Assert.Contains("path", fn.GetProperty("parameters").GetProperty("required").EnumerateArray().Select(x => x.GetString()));
        var call = Assert.Single(events.OfType<ToolCallRequested>()).Block;
        Assert.Equal("src/a.cs", call.Input.GetProperty("path").GetString());
        Assert.Equal("old", call.Input.GetProperty("old_string").GetString());
        Assert.Equal("new", call.Input.GetProperty("new_string").GetString());
    }

    [Fact]
    public async Task Glm_reasoning_before_tool_call_does_not_turn_into_a_false_empty_answer()
    {
        const string sse =
            "data: {\"choices\":[{\"delta\":{\"reasoning_content\":\"think\",\"tool_calls\":[{\"index\":0,\"id\":\"call_1\",\"function\":{\"name\":\"Edit\",\"arguments\":\"{}\"}}]},\"index\":0}]}\n\n" +
            "data: {\"choices\":[{\"delta\":{},\"finish_reason\":\"tool_calls\",\"index\":0}]}\n\n" +
            "data: [DONE]\n\n";
        var model = new OpenAiChatModel(new HttpClient(new CaptureHandler(sse)), "http://vllm.test/v1", "key", "glm-5.3");
        var events = new List<StreamEvent>();
        await foreach (var ev in model.StreamAsync([new UserMessage("edit")], [new EditTool()], default)) events.Add(ev);

        Assert.Single(events.OfType<ToolCallRequested>());
        Assert.DoesNotContain(events, e => e is TextDelta);
        Assert.Equal("tool_calls", Assert.Single(events.OfType<TurnCompleted>()).StopReason);
    }
}
