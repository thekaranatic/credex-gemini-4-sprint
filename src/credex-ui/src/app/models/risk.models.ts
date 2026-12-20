export interface ExtractedBorrowerSignals {
  borrowerName: string;
  sector: string;
  monthlyCashInflow: number;
  monthlyDebtObligation: number;
  overdueReceivablesRatio: number;
  drawnBalance: number;
  undrawnCreditLimit: number;
  collateralValue: number;
  collateralType: string;
}

export interface StressParameters {
  interestRateShockBps: number;
  receivableDelayFactor: number;
  collateralHaircutOverride: number;
}

export interface BorrowerRiskResult {
  id: string;
  borrowerName: string;
  sector: string;
  riskTier: 'Low' | 'Moderate' | 'High' | string;
  pd: number;
  lgd: number;
  ead: number;
  expectedLoss: number;
  stressedPd: number;
  stressedLgd: number;
  stressedEad: number;
  stressedExpectedLoss: number;
  signals: ExtractedBorrowerSignals;
}

export interface PortfolioSummaryResponse {
  totalEad: number;
  baselineExpectedLoss: number;
  stressedExpectedLoss: number;
  expectedLossDeltaPct: number;
  highRiskBorrowerCount: number;
  borrowers: BorrowerRiskResult[];
}

export interface IngestPdfResponse {
  borrowerId: string;
  signals: ExtractedBorrowerSignals;
  scored: BorrowerRiskResult;
}

export interface AddBorrowerResponse {
  id: string;
  status: string;
}

export interface MacroBriefResponse {
  sector: string;
  summary: string;
  suggestedStress: StressParameters;
}

export interface CopilotReplyResponse {
  reply: string;
  toolsInvoked: string[];
}
