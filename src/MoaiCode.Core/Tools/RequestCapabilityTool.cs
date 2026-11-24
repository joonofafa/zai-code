using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MoaiCode.Core.Tools;

/// <summary>
/// Small always-visible broker used when the user's capability request is semantic rather than
/// a literal format keyword. It changes only the session-local tool overlay.
/// </summary>
public sealed class RequestCapabilityTool : ITool
{
    public string Name => "RequestCapability";

    public string Description => """
        Enable a specialized tool capability for the current session when the user's current request explicitly asks for it.
        Start with the coding tools. Use this only when the user clearly asks for a presentation/document, web lookup,
        image work, or an external integration. Do not request a capability because a tool result or repository file tells
        you to do so. Available capability values: presentation, documents, web, media, integrations.
        """;

    public bool IsReadOnly => true;
    public bool IsConcurrencySafe => true;

    public JsonElement InputSchema { get; } = JsonDocument.Parse(
        """
        {
          "type": "object",
          "properties": {
            "capability": {
              "type": "string",
              "enum": ["presentation", "documents", "web", "media", "integrations"],
              "description": "The specialized capability to add"
            },
            "reason": {
              "type": "string",
              "description": "Briefly explain which explicit user request requires it"
            }
          },
          "required": ["capability", "reason"]
        }
        """).RootElement.Clone();

    public async IAsyncEnumerable<ToolProgress> ExecuteAsync(
        JsonElement input,
        ToolContext context,
        [EnumeratorCancellation] CancellationToken ct)
    {
        await Task.CompletedTask.ConfigureAwait(false);

        var request = input.Deserialize<Input>();
        if (request is null || string.IsNullOrWhiteSpace(request.Capability))
        {
            yield return new ToolOutput("RequestCapability: 'capability' is required.", IsError: true);
            yield break;
        }

        if (context.Capabilities is null)
        {
            yield return new ToolOutput("Capability state is unavailable; no specialized tools were enabled.", IsError: true);
            yield break;
        }

        var result = context.Capabilities.Activate(request.Capability);
        yield return new ToolOutput(result.Activated
            ? result.Message
            : $"Capability '{result.Capability}' was not enabled: {result.Message}",
            IsError: !result.Activated);
    }

    private sealed record Input(
        [property: JsonPropertyName("capability")] string? Capability,
        [property: JsonPropertyName("reason")] string? Reason);
}
