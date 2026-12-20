namespace Credex.Api.Models;

public record ExtractedBorrowerSignals(
    string BorrowerName,
    string Sector,
    decimal MonthlyCashInflow,
    decimal MonthlyDebtObligation,
    decimal OverdueReceivablesRatio, // 0.0 to 1.0 (e.g., 0.18 = 18%)
    decimal DrawnBalance,
    decimal UndrawnCreditLimit,
    decimal CollateralValue,
    string CollateralType // e.g., "Property", "Machinery", "Receivables"
);

public record StressParameters(
    int InterestRateShockBps = 0,       // e.g., +200 bps
    double ReceivableDelayFactor = 0.0, // e.g., 0.15 (+15% delay/stress)
    double CollateralHaircutOverride = -1.0 // -1 means use default by asset type
);

public record BorrowerRiskResult(
    string Id,
    string BorrowerName,
    string Sector,
    string RiskTier, // "Low", "Moderate", "High"
    decimal Pd,           // Probability of Default (0.0 to 1.0)
    decimal Lgd,          // Loss Given Default (0.0 to 1.0)
    decimal Ead,          // Exposure at Default
    decimal ExpectedLoss, // EL = PD * LGD * EAD
    decimal StressedPd,
    decimal StressedLgd,
    decimal StressedEad,
    decimal StressedExpectedLoss,
    ExtractedBorrowerSignals Signals
);

public record PortfolioSummaryResponse(
    decimal TotalEad,
    decimal BaselineExpectedLoss,
    decimal StressedExpectedLoss,
    decimal ExpectedLossDeltaPct,
    int HighRiskBorrowerCount,
    List<BorrowerRiskResult> Borrowers
);