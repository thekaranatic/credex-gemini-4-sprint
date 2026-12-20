using Credex.Api.Models;
using Credex.Api.Services;
using Microsoft.AspNetCore.Mvc;

namespace Credex.Api.Controllers;

[ApiController]
[Route("api")]
public class IngestionController(
    GeminiRiskService geminiService,
    DeterministicRiskEngine riskEngine) : ControllerBase
{
    [HttpPost("ingest/pdf")]
    [RequestSizeLimit(25_000_000)]
    public async Task<ActionResult<object>> IngestPdf(IFormFile? file, CancellationToken ct)
    {
        if (file is null || file.Length == 0)
            return BadRequest(new { error = "Upload a non-empty PDF file." });

        if (!string.Equals(Path.GetExtension(file.FileName), ".pdf", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(file.ContentType, "application/pdf", StringComparison.OrdinalIgnoreCase))
        {
            return BadRequest(new { error = "Only PDF files (.pdf) are supported." });
        }

        using var ms = new MemoryStream();
        await file.CopyToAsync(ms, ct);
        var bytes = ms.ToArray();

        if (bytes.Length < 4 || bytes[0] != '%' || bytes[1] != 'P' || bytes[2] != 'D' || bytes[3] != 'F')
            return BadRequest(new { error = "The uploaded file is not a valid PDF document." });

        var signals = await geminiService.ExtractSignalsFromPdfAsync(bytes, file.FileName, ct);
        var borrowerId = await riskEngine.UpsertBorrowerAsync(signals, ct);
        var scored = await riskEngine.EvaluateSingleAsync(borrowerId, new StressParameters(), ct);

        return Ok(new { borrowerId, signals, scored });
    }

    [HttpPost("stress/macro")]
    public async Task<ActionResult<MacroBriefResponse>> MacroStress(
        [FromQuery] string? sector = null,
        [FromQuery] string query = "interest rates, supply chain delays, credit conditions",
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(sector))
            return BadRequest(new { error = "Sector or industry name is required." });

        var brief = await geminiService.GetMacroStressBriefAsync(sector, query, ct);
        return Ok(brief);
    }
}
