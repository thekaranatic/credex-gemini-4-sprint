namespace Credex.Api.Models;

public record MacroBriefResponse(
    string Sector,
    string Summary,
    StressParameters SuggestedStress
);

public record CopilotRequest(
    string Message,
    StressParameters? Stress = null
);

public record CopilotReplyResponse(
    string Reply,
    List<string> ToolsInvoked
);