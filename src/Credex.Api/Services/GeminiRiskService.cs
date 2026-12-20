using System.Diagnostics;
using System.Text.Json;
using Credex.Api.Models;
using Google.GenAI;
using Google.GenAI.Types;

namespace Credex.Api.Services;

public sealed class GeminiNotConfiguredException(string message) : Exception(message);

public class GeminiRiskService
{
    private readonly Client? _client;
    private readonly DeterministicRiskEngine _riskEngine;
    private readonly ILogger<GeminiRiskService> _logger;
    private readonly (string Primary, string Fallback) _extractionModels;
    private readonly (string Primary, string Fallback) _macroBriefModels;
    private readonly (string Primary, string Fallback) _copilotModels;
    private readonly TimeSpan _timeout;
    private readonly int _maxRetries;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    public GeminiRiskService(
        IConfiguration configuration,
        DeterministicRiskEngine riskEngine,
        ILogger<GeminiRiskService> logger)
    {
        _riskEngine = riskEngine;
        _logger = logger;

        var defaultPrimary = configuration["Gemini:Model"] ?? "gemini-helium";
        var defaultFallback = configuration["Gemini:FallbackModel"] ?? "gemini-3.5-flash-lite";

        _extractionModels = (
            configuration["Gemini:Extraction:Model"] ?? defaultPrimary,
            configuration["Gemini:Extraction:FallbackModel"] ?? defaultFallback);
        _macroBriefModels = (
            configuration["Gemini:MacroBrief:Model"] ?? "gemini-3.5-flash-lite",
            configuration["Gemini:MacroBrief:FallbackModel"] ?? defaultPrimary);
        _copilotModels = (
            configuration["Gemini:Copilot:Model"] ?? "gemini-4-neon",
            configuration["Gemini:Copilot:FallbackModel"] ?? defaultPrimary);

        var timeoutSeconds = Math.Clamp(configuration.GetValue("Gemini:TimeoutSeconds", 25), 5, 120);
        _timeout = TimeSpan.FromSeconds(timeoutSeconds);
        _maxRetries = Math.Clamp(configuration.GetValue("Gemini:MaxRetries", 1), 0, 3);

        var apiKey = configuration["Gemini:ApiKey"]
            ?? System.Environment.GetEnvironmentVariable("GEMINI_API_KEY");

        if (!string.IsNullOrWhiteSpace(apiKey))
        {
            try
            {
                _client = new Client(apiKey: apiKey.Trim());
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to initialize Gemini client.");
                _client = null;
            }
        }
        else
        {
            _logger.LogInformation("GEMINI_API_KEY is not configured; live AI endpoints will return 503 until configured.");
        }
    }

    public async Task<ExtractedBorrowerSignals> ExtractSignalsFromPdfAsync(
        byte[] pdfBytes,
        string fileName,
        CancellationToken ct = default)
    {
        EnsureConfigured();

        var fallbackName = Path.GetFileNameWithoutExtension(fileName)
            .Replace('_', ' ')
            .Replace('-', ' ')
            .Trim();

        var prompt = $"""
            Extract borrower financial signals from the attached PDF ({fileName}) for credit underwriting.
            Return ONLY JSON matching the requested schema. If a value is missing, use a conservative
            non-negative number and set CollateralType to one of: Property, Machinery, Receivables.
            Ensure overdueReceivablesRatio is expressed as a decimal between 0.0 and 1.0.
            """;

        var contents = new List<Content>
        {
            new()
            {
                Role = "user",
                Parts =
                [
                    new Part { Text = prompt },
                    new Part
                    {
                        InlineData = new Blob
                        {
                            MimeType = "application/pdf",
                            Data = pdfBytes
                        }
                    }
                ]
            }
        };

        var config = new GenerateContentConfig
        {
            ResponseMimeType = "application/json",
            ResponseSchema = BuildExtractionSchema(),
            Temperature = 0.1f
        };

        var response = await GenerateWithFallbackAsync(_extractionModels, contents, config, ct);
        var jsonText = ExtractText(response);
        if (string.IsNullOrWhiteSpace(jsonText))
        {
            throw new InvalidOperationException("Gemini returned an empty extraction payload.");
        }

        var parsed = JsonSerializer.Deserialize<ExtractedBorrowerSignals>(jsonText, JsonOptions)
            ?? throw new InvalidOperationException("Failed to deserialize borrower signals from Gemini.");

        return DeterministicRiskEngine.SanitizeSignals(parsed, fallbackName);
    }

    public async Task<MacroBriefResponse> GetMacroStressBriefAsync(
        string sector,
        string query,
        CancellationToken ct = default)
    {
        EnsureConfigured();

        var safeSector = string.IsNullOrWhiteSpace(sector) ? "SME Manufacturing" : sector.Trim();
        var safeQuery = string.IsNullOrWhiteSpace(query)
            ? "interest rates, supply chain delays, credit conditions"
            : query.Trim();

        var prompt = $$"""
            Use Google Search to find current macroeconomic and credit headwinds specifically for the "{{safeSector}}" sector in India.
            Focus on: {{safeQuery}}.
            If "{{safeSector}}" is not a real, recognizable industry or business sector, say so plainly in 1-2 sentences and set all stress parameters to neutral (0, 0.0, -1).
            Otherwise, write a concise 3-4 sentence briefing grounded in real sector-specific drivers (demand, input costs, margins, receivables, or regulatory shifts) — avoid generic boilerplate.
            Derive realistic stress parameters tailored to the severity of the findings for "{{safeSector}}":
            - interestRateShockBps: integer between 0 and 400 (0 for neutral, higher for rate-sensitive or highly leveraged sectors)
            - receivableDelayFactor: decimal between 0.00 and 0.60 (reflecting actual working-capital/payment-cycle stress in this sector)
            - collateralHaircutOverride: -1 to keep asset defaults, or 0.15 to 0.80 only if collateral liquidation values face acute sector-specific pressure
            On the very last line, append ONLY a compact JSON tag with your derived values (no markdown fences):
            STRESS_JSON:{"interestRateShockBps":<int>,"receivableDelayFactor":<number>,"collateralHaircutOverride":<number>}
            """;

        var contents = new List<Content>
        {
            new() { Role = "user", Parts = [new Part { Text = prompt }] }
        };

        var config = new GenerateContentConfig
        {
            Tools = [new Tool { GoogleSearch = new GoogleSearch() }],
            Temperature = 0.2f
        };

        var response = await GenerateWithFallbackAsync(_macroBriefModels, contents, config, ct);
        var rawText = ExtractText(response);
        if (string.IsNullOrWhiteSpace(rawText))
        {
            throw new InvalidOperationException("Gemini returned an empty macro briefing.");
        }

        var (summary, suggested) = ParseMacroStressOutput(rawText);
        return new MacroBriefResponse(safeSector, summary, DeterministicRiskEngine.SanitizeStress(suggested));
    }

    public async Task<CopilotReplyResponse> AskCopilotAsync(
        string message,
        StressParameters activeStress,
        CancellationToken ct = default)
    {
        EnsureConfigured();

        var safeStress = DeterministicRiskEngine.SanitizeStress(activeStress);
        var toolsUsed = new List<string>();
        var toolDeclarations = new Tool
        {
            FunctionDeclarations =
            [
                new FunctionDeclaration
                {
                    Name = "get_portfolio_summary",
                    Description = "Computes deterministic baseline and stressed ECL metrics across all borrowers in PostgreSQL.",
                    Parameters = new Schema
                    {
                        Type = Google.GenAI.Types.Type.Object,
                        Properties = new Dictionary<string, Schema>
                        {
                            ["rateShockBps"] = new() { Type = Google.GenAI.Types.Type.Integer },
                            ["receivableDelayFactor"] = new() { Type = Google.GenAI.Types.Type.Number },
                            ["collateralHaircutOverride"] = new() { Type = Google.GenAI.Types.Type.Number }
                        }
                    }
                },
                new FunctionDeclaration
                {
                    Name = "inspect_borrower_risk",
                    Description = "Returns deterministic PD, LGD, EAD, and Expected Loss for a single borrower ID.",
                    Parameters = new Schema
                    {
                        Type = Google.GenAI.Types.Type.Object,
                        Properties = new Dictionary<string, Schema>
                        {
                            ["borrowerId"] = new() { Type = Google.GenAI.Types.Type.String }
                        },
                        Required = ["borrowerId"]
                    }
                }
            ]
        };

        var chatHistory = new List<Content>
        {
            new()
            {
                Role = "user",
                Parts = [new Part { Text = message.Trim() }]
            }
        };

        var config = new GenerateContentConfig
        {
            SystemInstruction = new Content
            {
                Parts =
                [
                    new Part
                    {
                        Text = "You are Credex Risk Copilot. Always call the provided deterministic C# tools before citing PD, LGD, EAD, or Expected Loss numbers. Never invent arithmetic."
                    }
                ]
            },
            Tools = [toolDeclarations],
            Temperature = 0.2f
        };

        for (var step = 0; step < 3; step++)
        {
            var response = await GenerateWithFallbackAsync(_copilotModels, chatHistory, config, ct);
            var candidate = response.Candidates?.FirstOrDefault();
            var parts = candidate?.Content?.Parts ?? [];
            var functionCalls = parts
                .Where(p => p.FunctionCall is not null)
                .Select(p => p.FunctionCall!)
                .ToList();

            if (functionCalls.Count == 0)
            {
                return new CopilotReplyResponse(
                    Reply: ExtractText(response),
                    ToolsInvoked: toolsUsed
                );
            }

            chatHistory.Add(new Content { Role = "model", Parts = parts });

            var responseParts = new List<Part>();
            foreach (var call in functionCalls)
            {
                var toolName = call.Name ?? "unknown";
                toolsUsed.Add(toolName);

                object payload = toolName switch
                {
                    "get_portfolio_summary" => await _riskEngine.EvaluatePortfolioAsync(ReadStressArgs(call.Args, safeStress), ct),
                    "inspect_borrower_risk" => await _riskEngine.EvaluateSingleAsync(ReadStringArg(call.Args, "borrowerId"), safeStress, ct)
                        ?? (object)new { error = "Borrower not found" },
                    _ => new { error = $"Unknown tool: {toolName}" }
                };

                responseParts.Add(new Part
                {
                    FunctionResponse = new FunctionResponse
                    {
                        Name = toolName,
                        Response = new Dictionary<string, object>
                        {
                            ["result"] = JsonSerializer.Serialize(payload)
                        }
                    }
                });
            }

            chatHistory.Add(new Content { Role = "user", Parts = responseParts });
        }

        return new CopilotReplyResponse(
            Reply: "Tool execution limit reached while evaluating portfolio risk.",
            ToolsInvoked: toolsUsed
        );
    }

    private void EnsureConfigured()
    {
        if (_client is null)
        {
            throw new GeminiNotConfiguredException(
                "GEMINI_API_KEY is not configured. Set the GEMINI_API_KEY environment variable or dotnet user-secrets to enable live Gemini calls.");
        }
    }

    private async Task<GenerateContentResponse> GenerateWithFallbackAsync(
        (string Primary, string Fallback) modelPair,
        List<Content> contents,
        GenerateContentConfig config,
        CancellationToken ct)
    {
        var models = new List<string> { modelPair.Primary };
        if (!string.Equals(modelPair.Fallback, modelPair.Primary, StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrWhiteSpace(modelPair.Fallback))
        {
            models.Add(modelPair.Fallback);
        }

        Exception? lastException = null;

        foreach (var model in models)
        {
            for (var attempt = 0; attempt <= _maxRetries; attempt++)
            {
                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeoutCts.CancelAfter(_timeout);

                var startedAt = Stopwatch.GetTimestamp();
                try
                {
                    var response = await _client!.Models.GenerateContentAsync(
                        model: model,
                        contents: contents,
                        config: config,
                        cancellationToken: timeoutCts.Token);

                    var latencyMs = (long)Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds;
                    var fallbackUsed = !string.Equals(model, modelPair.Primary, StringComparison.OrdinalIgnoreCase);
                    var usage = response.UsageMetadata;

                    _logger.LogInformation(
                        "Gemini telemetry: model={Model} fallbackUsed={FallbackUsed} attempt={Attempt} latencyMs={LatencyMs} promptTokens={PromptTokens} outputTokens={OutputTokens} totalTokens={TotalTokens}",
                        model,
                        fallbackUsed,
                        attempt + 1,
                        latencyMs,
                        usage?.PromptTokenCount,
                        usage?.CandidatesTokenCount,
                        usage?.TotalTokenCount);

                    return response;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    lastException = ex;
                    var latencyMs = (long)Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds;
                    var isRateLimit = IsRateLimitException(ex);

                    _logger.LogWarning(
                        ex,
                        "Gemini request failed on model {Model} (attempt {Attempt}/{MaxAttempts}, latencyMs={LatencyMs}, rateLimited={IsRateLimit}).",
                        model,
                        attempt + 1,
                        _maxRetries + 1,
                        latencyMs,
                        isRateLimit);

                    // Fail over immediately to the fallback model's separate quota bucket on 429 / RESOURCE_EXHAUSTED
                    if (isRateLimit)
                    {
                        break;
                    }

                    if (attempt < _maxRetries)
                    {
                        var delayMs = (int)Math.Min(1500, 350 * Math.Pow(2, attempt));
                        await Task.Delay(delayMs, ct);
                    }
                }
            }
        }

        throw lastException ?? new InvalidOperationException("Gemini generation failed across all configured models.");
    }

    private static bool IsRateLimitException(Exception ex)
    {
        var message = ex.Message;
        return message.Contains("429", StringComparison.OrdinalIgnoreCase)
            || message.Contains("RESOURCE_EXHAUSTED", StringComparison.OrdinalIgnoreCase)
            || message.Contains("quota", StringComparison.OrdinalIgnoreCase)
            || message.Contains("rate limit", StringComparison.OrdinalIgnoreCase);
    }

    private static (string Summary, StressParameters Suggested) ParseMacroStressOutput(string rawText)
    {
        var defaultSuggested = new StressParameters();
        var markerIndex = rawText.IndexOf("STRESS_JSON:", StringComparison.OrdinalIgnoreCase);
        if (markerIndex < 0)
        {
            return (rawText.Trim(), defaultSuggested);
        }

        var summary = rawText[..markerIndex].Trim();
        var jsonPart = rawText[(markerIndex + "STRESS_JSON:".Length)..].Trim();
        var braceEnd = jsonPart.IndexOf('}');
        if (braceEnd >= 0)
        {
            jsonPart = jsonPart[..(braceEnd + 1)];
        }

        try
        {
            var parsed = JsonSerializer.Deserialize<StressParameters>(jsonPart, JsonOptions);
            return (string.IsNullOrWhiteSpace(summary) ? rawText.Trim() : summary, parsed ?? defaultSuggested);
        }
        catch
        {
            return (string.IsNullOrWhiteSpace(summary) ? rawText.Trim() : summary, defaultSuggested);
        }
    }

    private static Schema BuildExtractionSchema() => new()
    {
        Type = Google.GenAI.Types.Type.Object,
        Properties = new Dictionary<string, Schema>
        {
            ["borrowerName"] = new() { Type = Google.GenAI.Types.Type.String },
            ["sector"] = new() { Type = Google.GenAI.Types.Type.String },
            ["monthlyCashInflow"] = new() { Type = Google.GenAI.Types.Type.Number },
            ["monthlyDebtObligation"] = new() { Type = Google.GenAI.Types.Type.Number },
            ["overdueReceivablesRatio"] = new() { Type = Google.GenAI.Types.Type.Number },
            ["drawnBalance"] = new() { Type = Google.GenAI.Types.Type.Number },
            ["undrawnCreditLimit"] = new() { Type = Google.GenAI.Types.Type.Number },
            ["collateralValue"] = new() { Type = Google.GenAI.Types.Type.Number },
            ["collateralType"] = new() { Type = Google.GenAI.Types.Type.String }
        },
        Required =
        [
            "borrowerName", "sector", "monthlyCashInflow", "monthlyDebtObligation",
            "overdueReceivablesRatio", "drawnBalance", "undrawnCreditLimit",
            "collateralValue", "collateralType"
        ]
    };

    private static StressParameters ReadStressArgs(IDictionary<string, object>? args, StressParameters fallback)
    {
        if (args is null) return fallback;

        var bps = TryReadInt(args, "rateShockBps", fallback.InterestRateShockBps);
        var delay = TryReadDouble(args, "receivableDelayFactor", fallback.ReceivableDelayFactor);
        var haircut = TryReadDouble(args, "collateralHaircutOverride", fallback.CollateralHaircutOverride);

        return DeterministicRiskEngine.SanitizeStress(new StressParameters(bps, delay, haircut));
    }

    private static int TryReadInt(IDictionary<string, object> args, string key, int fallback)
    {
        if (!args.TryGetValue(key, out var val) || val is null) return fallback;
        if (val is JsonElement el)
        {
            if (el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out var i)) return i;
            if (el.ValueKind == JsonValueKind.String && int.TryParse(el.GetString(), out var si)) return si;
            if (el.ValueKind == JsonValueKind.Number && el.TryGetDouble(out var d)) return (int)Math.Round(d);
            return fallback;
        }
        return int.TryParse(val.ToString(), out var parsed) ? parsed : fallback;
    }

    private static double TryReadDouble(IDictionary<string, object> args, string key, double fallback)
    {
        if (!args.TryGetValue(key, out var val) || val is null) return fallback;
        if (val is JsonElement el)
        {
            if (el.ValueKind == JsonValueKind.Number && el.TryGetDouble(out var d)) return d;
            if (el.ValueKind == JsonValueKind.String && double.TryParse(el.GetString(), out var sd)) return sd;
            return fallback;
        }
        return double.TryParse(val.ToString(), out var parsed) ? parsed : fallback;
    }

    private static string ReadStringArg(IDictionary<string, object>? args, string key)
    {
        if (args is null || !args.TryGetValue(key, out var val) || val is null) return string.Empty;
        if (val is JsonElement el)
        {
            return el.ValueKind == JsonValueKind.String ? (el.GetString() ?? string.Empty) : el.ToString();
        }
        return val.ToString() ?? string.Empty;
    }

    private static string ExtractText(GenerateContentResponse? response) =>
        string.Join("", response?.Candidates?
            .FirstOrDefault()?.Content?.Parts?
            .Where(p => !string.IsNullOrEmpty(p.Text))
            .Select(p => p.Text) ?? []);
}
