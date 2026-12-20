import { Injectable, inject } from '@angular/core';
import { HttpClient, HttpParams } from '@angular/common/http';
import { Observable } from 'rxjs';
import {
  AddBorrowerResponse,
  BorrowerRiskResult,
  CopilotReplyResponse,
  ExtractedBorrowerSignals,
  IngestPdfResponse,
  MacroBriefResponse,
  PortfolioSummaryResponse,
  StressParameters
} from '../models/risk.models';

@Injectable({ providedIn: 'root' })
export class CredexApiService {
  private readonly http = inject(HttpClient);

  getPortfolio(stress: StressParameters): Observable<PortfolioSummaryResponse> {
    const params = new HttpParams()
      .set('rateShockBps', stress.interestRateShockBps)
      .set('receivableDelayFactor', stress.receivableDelayFactor)
      .set('collateralHaircutOverride', stress.collateralHaircutOverride);

    return this.http.get<PortfolioSummaryResponse>('/api/risk/portfolio', { params });
  }

  simulate(stress: StressParameters): Observable<PortfolioSummaryResponse> {
    return this.http.post<PortfolioSummaryResponse>('/api/risk/simulate', stress);
  }

  getBorrower(id: string, stress: StressParameters): Observable<BorrowerRiskResult> {
    const params = new HttpParams()
      .set('rateShockBps', stress.interestRateShockBps)
      .set('receivableDelayFactor', stress.receivableDelayFactor)
      .set('collateralHaircutOverride', stress.collateralHaircutOverride);

    return this.http.get<BorrowerRiskResult>(`/api/risk/borrowers/${encodeURIComponent(id)}`, { params });
  }

  addBorrower(signals: ExtractedBorrowerSignals): Observable<AddBorrowerResponse> {
    return this.http.post<AddBorrowerResponse>('/api/risk/borrowers', signals);
  }

  ingestPdf(file: File): Observable<IngestPdfResponse> {
    const formData = new FormData();
    formData.append('file', file);
    return this.http.post<IngestPdfResponse>('/api/ingest/pdf', formData);
  }

  getMacroStress(sector: string, query: string): Observable<MacroBriefResponse> {
    const params = new HttpParams().set('sector', sector).set('query', query);
    return this.http.post<MacroBriefResponse>('/api/stress/macro', null, { params });
  }

  askCopilot(message: string, stress: StressParameters): Observable<CopilotReplyResponse> {
    return this.http.post<CopilotReplyResponse>('/api/copilot/chat', { message, stress });
  }
}
