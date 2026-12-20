using Credex.Api.Data;
using Credex.Api.Models;
using Microsoft.EntityFrameworkCore;

namespace Credex.Api.Services;

public class DeterministicRiskEngine(CredexDbContext db)
{
    public async Task<string> UpsertBorrowerAsync(ExtractedBorrowerSignals signals, CancellationToken ct = default)
    {
        var sanitized = SanitizeSignals(signals);
        var baseSlug = BuildSlug(sanitized.BorrowerName, 20);

        var id = string.IsNullOrWhiteSpace(baseSlug)
            ? Guid.NewGuid().ToString("N")[..8]
            : $"{baseSlug}-{Guid.NewGuid().ToString("N")[..4]}";

        var entity = BorrowerEntity.FromSignals(id, sanitized);
        db.Borrowers.Add(entity);
        await db.SaveChangesAsync(ct);

        return id;
    }

    public async Task<PortfolioSummaryResponse> EvaluatePortfolioAsync(StressParameters? stress, CancellationToken ct = default)
    {
        var safeStress = SanitizeStress(stress);
        var entities = await db.Borrowers
            .AsNoTracking()
            .ToListAsync(ct);

        var results = entities
            .Select(e => ScoreBorrower(e.Id, e.ToSignals(), safeStress))
            .OrderByDescending(r => r.StressedExpectedLoss)
            .ToList();

        var totalEad = results.Sum(r => r.StressedEad);
        var baselineEl = results.Sum(r => r.ExpectedLoss);
        var stressedEl = results.Sum(r => r.StressedExpectedLoss);
        var deltaPct = baselineEl > 0m
            ? Math.Round(((stressedEl - baselineEl) / baselineEl) * 100m, 2)
            : 0m;

        var highRiskCount = results.Count(r => r.RiskTier == "High");

        return new PortfolioSummaryResponse(
            TotalEad: Math.Round(totalEad, 2),
            BaselineExpectedLoss: Math.Round(baselineEl, 2),
            StressedExpectedLoss: Math.Round(stressedEl, 2),
            ExpectedLossDeltaPct: deltaPct,
            HighRiskBorrowerCount: highRiskCount,
            Borrowers: results
        );
    }

    public async Task<BorrowerRiskResult?> EvaluateSingleAsync(string? id, StressParameters? stress, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(id)) return null;
        var safeStress = SanitizeStress(stress);
        var trimmed = id.Trim();

        var entity = await db.Borrowers
            .AsNoTracking()
            .FirstOrDefaultAsync(b => b.Id == trimmed, ct);

        return entity is null
            ? null
            : ScoreBorrower(entity.Id, entity.ToSignals(), safeStress);
    }

    public static ExtractedBorrowerSignals SanitizeSignals(ExtractedBorrowerSignals? raw, string? fallbackName = null)
    {
        var safeName = string.IsNullOrWhiteSpace(raw?.BorrowerName)
            ? (string.IsNullOrWhiteSpace(fallbackName) ? "Unnamed SME Borrower" : fallbackName.Trim())
            : raw.BorrowerName.Trim();

        var safeSector = string.IsNullOrWhiteSpace(raw?.Sector)
            ? "Unclassified"
            : raw.Sector.Trim();

        var collateralType = (raw?.CollateralType ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            "property" or "real estate" or "land" or "building" => "Property",
            "machinery" or "equipment" or "plant" => "Machinery",
            "receivables" or "inventory" or "stock" => "Receivables",
            _ => "Machinery"
        };

        return new ExtractedBorrowerSignals(
            BorrowerName: safeName,
            Sector: safeSector,
            MonthlyCashInflow: Math.Max(0m, raw?.MonthlyCashInflow ?? 0m),
            MonthlyDebtObligation: Math.Max(0m, raw?.MonthlyDebtObligation ?? 0m),
            OverdueReceivablesRatio: Clamp01(raw?.OverdueReceivablesRatio ?? 0m),
            DrawnBalance: Math.Max(0m, raw?.DrawnBalance ?? 0m),
            UndrawnCreditLimit: Math.Max(0m, raw?.UndrawnCreditLimit ?? 0m),
            CollateralValue: Math.Max(0m, raw?.CollateralValue ?? 0m),
            CollateralType: collateralType
        );
    }

    public static StressParameters SanitizeStress(StressParameters? stress)
    {
        if (stress is null) return new StressParameters();

        var bps = Math.Clamp(stress.InterestRateShockBps, 0, 1000);
        var delay = double.IsFinite(stress.ReceivableDelayFactor)
            ? Math.Clamp(stress.ReceivableDelayFactor, 0.0, 1.0)
            : 0.0;
        var haircut = double.IsFinite(stress.CollateralHaircutOverride) && stress.CollateralHaircutOverride >= 0.0
            ? Math.Clamp(stress.CollateralHaircutOverride, 0.0, 0.95)
            : -1.0;

        return new StressParameters(bps, delay, haircut);
    }

    private static BorrowerRiskResult ScoreBorrower(string id, ExtractedBorrowerSignals s, StressParameters stress)
    {
        // --- Baseline Deterministic Metrics ---
        var baseCcf = 0.35m;
        var baseEad = s.DrawnBalance + (baseCcf * s.UndrawnCreditLimit);

        var baseHaircut = GetDefaultHaircut(s.CollateralType);
        var recoverableBase = Math.Max(0m, s.CollateralValue * (1m - baseHaircut));
        var baseLgd = baseEad > 0m
            ? Clamp01(1m - (recoverableBase / baseEad))
            : 0.50m;

        var debtBurdenRatio = s.MonthlyCashInflow > 0m
            ? s.MonthlyDebtObligation / s.MonthlyCashInflow
            : 1.25m;

        var basePd = ClampRange(
            0.03m + (debtBurdenRatio * 0.14m) + (s.OverdueReceivablesRatio * 0.25m),
            0.01m,
            0.85m
        );

        var baseEl = basePd * baseLgd * baseEad;

        // --- Stressed Deterministic Metrics ---
        var rateShockMultiplier = 1m + (stress.InterestRateShockBps / 10_000m) * 4m;
        var stressedObligation = s.MonthlyDebtObligation * rateShockMultiplier;
        var stressedDebtBurden = s.MonthlyCashInflow > 0m
            ? stressedObligation / s.MonthlyCashInflow
            : 1.50m;

        var delayMultiplier = 1m + (decimal)Math.Max(0.0, stress.ReceivableDelayFactor);
        var stressedReceivablesRatio = Clamp01(s.OverdueReceivablesRatio * delayMultiplier);

        var stressedCcf = Clamp01(baseCcf + (decimal)Math.Max(0.0, stress.ReceivableDelayFactor) * 0.35m);
        var stressedEad = s.DrawnBalance + (stressedCcf * s.UndrawnCreditLimit);

        var effectiveHaircut = stress.CollateralHaircutOverride >= 0.0
            ? Clamp01((decimal)stress.CollateralHaircutOverride)
            : Clamp01(baseHaircut + (decimal)Math.Max(0.0, stress.ReceivableDelayFactor) * 0.20m);

        var recoverableStressed = Math.Max(0m, s.CollateralValue * (1m - effectiveHaircut));
        var stressedLgd = stressedEad > 0m
            ? Clamp01(1m - (recoverableStressed / stressedEad))
            : 0.65m;

        var stressedPd = ClampRange(
            0.03m + (stressedDebtBurden * 0.16m) + (stressedReceivablesRatio * 0.28m),
            0.01m,
            0.95m
        );

        // Core deterministic formula: EL = PD * LGD * EAD
        var stressedEl = stressedPd * stressedLgd * stressedEad;

        var tier = stressedPd >= 0.30m || stressedLgd >= 0.65m
            ? "High"
            : stressedPd >= 0.15m
                ? "Moderate"
                : "Low";

        return new BorrowerRiskResult(
            Id: id,
            BorrowerName: s.BorrowerName,
            Sector: s.Sector,
            RiskTier: tier,
            Pd: Math.Round(basePd, 4),
            Lgd: Math.Round(baseLgd, 4),
            Ead: Math.Round(baseEad, 2),
            ExpectedLoss: Math.Round(baseEl, 2),
            StressedPd: Math.Round(stressedPd, 4),
            StressedLgd: Math.Round(stressedLgd, 4),
            StressedEad: Math.Round(stressedEad, 2),
            StressedExpectedLoss: Math.Round(stressedEl, 2),
            Signals: s
        );
    }

    private static string BuildSlug(string value, int maxLen)
    {
        var raw = new string(value
            .ToLowerInvariant()
            .Select(ch => char.IsLetterOrDigit(ch) ? ch : '-')
            .ToArray());

        while (raw.Contains("--", StringComparison.Ordinal))
            raw = raw.Replace("--", "-", StringComparison.Ordinal);

        raw = raw.Trim('-');
        return raw.Length <= maxLen ? raw : raw[..maxLen].Trim('-');
    }

    private static decimal GetDefaultHaircut(string collateralType) =>
        collateralType.Trim().ToLowerInvariant() switch
        {
            "property" or "real estate" => 0.20m,
            "machinery" or "equipment" => 0.45m,
            "receivables" or "inventory" => 0.50m,
            _ => 0.35m
        };

    private static decimal Clamp01(decimal value) => ClampRange(value, 0m, 1m);

    private static decimal ClampRange(decimal value, decimal min, decimal max) =>
        value < min ? min : (value > max ? max : value);
}
