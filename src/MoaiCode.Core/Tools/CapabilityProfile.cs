namespace MoaiCode.Core.Tools;

/// <summary>
/// Task-scoped tool capabilities. The coding set is always visible; specialized tools are
/// exposed only after an explicit user request or a validated RequestCapability call.
/// </summary>
public static class ToolCapabilityCatalog
{
    public const string Presentation = "presentation";
    public const string Documents = "documents";
    public const string Web = "web";
    public const string Media = "media";
    public const string Integrations = "integrations";

    private static readonly IReadOnlyDictionary<string, string> ToolCapabilities =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["PptxCreate"] = Presentation,
            ["DocxCreate"] = Documents,
            ["DocxEdit"] = Documents,
            ["XlsxCreate"] = Documents,
            ["XlsxEdit"] = Documents,
            ["OfficeDocInspect"] = Documents,
            ["ChunkBuild"] = Documents,
            ["ChunkFetch"] = Documents,
            ["ChunkSearch"] = Documents,
            ["WebFetch"] = Web,
            ["WebSearch"] = Web,
            ["ImageCreate"] = Media,
            ["ImageFetch"] = Media,
            ["ImageAnalysis"] = Media,
        };

    private static readonly IReadOnlyDictionary<string, string[]> RequestMarkers =
        new Dictionary<string, string[]>(StringComparer.Ordinal)
        {
            [Presentation] = new[]
            {
                "ppt", "pptx", "powerpoint", "파워포인트", "프레젠테이션", "발표자료", "발표 자료", "슬라이드", "deck"
            },
            [Documents] = new[]
            {
                "docx", "word", "워드", "xlsx", "excel", "엑셀", "spreadsheet", "스프레드시트", "오피스 문서", "office document", "보고서 파일"
            },
            [Web] = new[]
            {
                "웹에서", "웹 검색", "인터넷에서", "인터넷 검색", "온라인에서", "최신 정보", "최신 문서", "공식 문서 찾아", "search the web", "search online", "look up", "latest information"
            },
            [Media] = new[]
            {
                "image", "이미지", "그림", "사진", "png", "jpg", "jpeg", "아이콘", "로고"
            },
            [Integrations] = new[]
            {
                "mcp", "외부 서비스 연동", "서비스 연동", "integration"
            },
        };

    public static string? RequiredCapability(string toolName)
    {
        if (ToolCapabilities.TryGetValue(toolName, out var capability))
        {
            return capability;
        }

        return toolName.StartsWith("mcp__", StringComparison.Ordinal) ? Integrations : null;
    }

    public static bool IsVisible(string toolName, CapabilityState state)
    {
        var capability = RequiredCapability(toolName);
        return capability is null || state.IsEnabled(capability);
    }

    public static bool IsKnown(string capability) => RequestMarkers.ContainsKey(capability);

    public static bool IsExplicitlyRequested(string capability, string userRequest)
    {
        if (!RequestMarkers.TryGetValue(capability, out var markers)
            || string.IsNullOrWhiteSpace(userRequest))
        {
            return false;
        }

        var normalized = userRequest.Trim().ToLowerInvariant();
        return markers.Any(marker =>
        {
            var index = normalized.IndexOf(marker, StringComparison.Ordinal);
            if (index < 0)
            {
                return false;
            }

            // A capability mentioned as something to avoid is not an activation request:
            // "PPT 말고 코드로", "don't use the web", "웹 검색하지 말고".
            var start = Math.Max(0, index - 24);
            var end = Math.Min(normalized.Length, index + marker.Length + 24);
            var window = normalized[start..end];
            return !window.Contains("말고", StringComparison.Ordinal)
                && !window.Contains("하지 말", StringComparison.Ordinal)
                && !window.Contains("하지마", StringComparison.Ordinal)
                && !window.Contains("don't", StringComparison.Ordinal)
                && !window.Contains("do not", StringComparison.Ordinal)
                && !window.Contains("without", StringComparison.Ordinal)
                && !window.Contains("avoid", StringComparison.Ordinal);
        });
    }

    public static IReadOnlyList<string> AllCapabilities => RequestMarkers.Keys.ToArray();
}

/// <summary>Session-local capability overlay. It is deliberately not persisted to project instructions.</summary>
public sealed class CapabilityState
{
    private readonly object _sync = new();
    private readonly HashSet<string> _enabled = new(StringComparer.Ordinal);
    private string _currentUserRequest = string.Empty;

    public string CurrentUserRequest
    {
        get
        {
            lock (_sync)
            {
                return _currentUserRequest;
            }
        }
    }

    public IReadOnlyList<string> Enabled
    {
        get
        {
            lock (_sync)
            {
                return _enabled.OrderBy(x => x, StringComparer.Ordinal).ToArray();
            }
        }
    }

    public bool IsEnabled(string capability)
    {
        lock (_sync)
        {
            return _enabled.Contains(capability);
        }
    }

    public void BeginRequest(string userRequest)
    {
        lock (_sync)
        {
            _currentUserRequest = userRequest ?? string.Empty;
            foreach (var capability in ToolCapabilityCatalog.AllCapabilities)
            {
                if (ToolCapabilityCatalog.IsExplicitlyRequested(capability, _currentUserRequest))
                {
                    _enabled.Add(capability);
                }
            }
        }
    }

    public CapabilityActivation Activate(string capability)
    {
        var normalized = capability.Trim().ToLowerInvariant();
        lock (_sync)
        {
            if (!ToolCapabilityCatalog.IsKnown(normalized))
            {
                return CapabilityActivation.Rejected(normalized, "Unknown capability. No tools were enabled.");
            }

            if (_enabled.Contains(normalized))
            {
                return CapabilityActivation.Accepted(normalized, alreadyEnabled: true);
            }

            if (!ToolCapabilityCatalog.IsExplicitlyRequested(normalized, _currentUserRequest))
            {
                return CapabilityActivation.Rejected(normalized,
                    "The current user request does not explicitly ask for this capability. No tools were enabled.");
            }

            _enabled.Add(normalized);
            return CapabilityActivation.Accepted(normalized, alreadyEnabled: false);
        }
    }

    public void Reset()
    {
        lock (_sync)
        {
            _enabled.Clear();
            _currentUserRequest = string.Empty;
        }
    }
}

public sealed record CapabilityActivation(
    string Capability,
    bool Activated,
    bool AlreadyEnabled,
    string Message)
{
    public static CapabilityActivation Accepted(string capability, bool alreadyEnabled) =>
        new(capability, true, alreadyEnabled,
            alreadyEnabled
                ? $"Capability '{capability}' is already enabled for this session."
                : $"Capability '{capability}' enabled for this session. The specialized tools are available on the next model turn.");

    public static CapabilityActivation Rejected(string capability, string message) =>
        new(capability, false, false, message);
}
