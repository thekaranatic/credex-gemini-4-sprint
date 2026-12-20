using Credex.Api.Models;
using Credex.Api.Services;
using Microsoft.AspNetCore.Mvc;

namespace Credex.Api.Controllers;

[ApiController]
[Route("api/[controller]")]
public class RiskController(DeterministicRiskEngine riskEngine) : ControllerBase
{
    [HttpGet("portfolio")]
    public async Task<ActionResult<PortfolioSummaryResponse>> GetPortfolio(
        [FromQuery] int rateShockBps = 0,
        [FromQuery] double receivableDelayFactor = 0.0,
        [FromQuery] double collateralHaircutOverride = -1.0,
        CancellationToken ct = default)
    {
        var stress = new StressParameters(rateShockBps, receivableDelayFactor, collateralHaircutOverride);
        return Ok(await riskEngine.EvaluatePortfolioAsync(stress, ct));
    }

    [HttpPost("simulate")]
    public async Task<ActionResult<PortfolioSummaryResponse>> Simulate(
        [FromBody] StressParameters? stress,
        CancellationToken ct = default)
    {
        if (stress is null)
            return BadRequest(new { error = "Stress parameters payload is required." });

        return Ok(await riskEngine.EvaluatePortfolioAsync(stress, ct));
    }

    [HttpGet("borrowers/{id}")]
    public async Task<ActionResult<BorrowerRiskResult>> GetBorrower(
        string id,
        [FromQuery] int rateShockBps = 0,
        [FromQuery] double receivableDelayFactor = 0.0,
        [FromQuery] double collateralHaircutOverride = -1.0,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(id))
            return BadRequest(new { error = "Borrower id is required." });

        var stress = new StressParameters(rateShockBps, receivableDelayFactor, collateralHaircutOverride);
        var result = await riskEngine.EvaluateSingleAsync(id, stress, ct);
        return result is null ? NotFound(new { error = "Borrower not found." }) : Ok(result);
    }

    [HttpPost("borrowers")]
    public async Task<ActionResult<object>> AddBorrower(
        [FromBody] ExtractedBorrowerSignals? signals,
        CancellationToken ct = default)
    {
        if (signals is null || string.IsNullOrWhiteSpace(signals.BorrowerName))
            return BadRequest(new { error = "Borrower signals with a valid borrowerName are required." });

        var id = await riskEngine.UpsertBorrowerAsync(signals, ct);
        return CreatedAtAction(nameof(GetBorrower), new { id }, new { id, status = "added" });
    }
}
