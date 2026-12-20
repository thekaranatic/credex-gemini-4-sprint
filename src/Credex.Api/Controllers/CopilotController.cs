using Credex.Api.Models;
using Credex.Api.Services;
using Microsoft.AspNetCore.Mvc;

namespace Credex.Api.Controllers;

[ApiController]
[Route("api/[controller]")]
public class CopilotController(GeminiRiskService geminiService) : ControllerBase
{
    [HttpPost("chat")]
    public async Task<ActionResult<CopilotReplyResponse>> Chat(
        [FromBody] CopilotRequest? request,
        CancellationToken ct)
    {
        if (request is null || string.IsNullOrWhiteSpace(request.Message))
            return BadRequest(new { error = "Copilot message cannot be empty." });

        var stress = request.Stress ?? new StressParameters();
        var reply = await geminiService.AskCopilotAsync(request.Message, stress, ct);
        return Ok(reply);
    }
}
