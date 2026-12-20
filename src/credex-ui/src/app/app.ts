import {
  Component,
  OnDestroy,
  OnInit,
  computed,
  inject,
  signal
} from '@angular/core';
import { CommonModule } from '@angular/common';
import { FormsModule } from '@angular/forms';
import { DomSanitizer, SafeHtml } from '@angular/platform-browser';
import * as echarts from 'echarts';
import { Subject, debounceTime, switchMap, takeUntil } from 'rxjs';
import { CredexApiService } from './services/credex-api.service';
import { EChartComponent } from './components/echart.component';
import { formatMarkdown } from './utils/markdown.util';
import {
  BorrowerRiskResult,
  ExtractedBorrowerSignals,
  IngestPdfResponse,
  MacroBriefResponse,
  PortfolioSummaryResponse,
  StressParameters
} from './models/risk.models';

type SortKey =
  | 'borrowerName'
  | 'sector'
  | 'stressedEad'
  | 'stressedPd'
  | 'stressedLgd'
  | 'expectedLoss'
  | 'stressedExpectedLoss'
  | 'riskTier';

interface ChatMessage {
  id: number;
  role: 'user' | 'assistant';
  text: string;
  toolsInvoked?: string[];
}

interface ToastItem {
  id: number;
  message: string;
  isError: boolean;
}

@Component({
  selector: 'app-root',
  standalone: true,
  imports: [CommonModule, FormsModule, EChartComponent],
  templateUrl: './app.html',
  styleUrl: './app.css'
})
export class App implements OnInit, OnDestroy {
  private readonly api = inject(CredexApiService);
  private readonly sanitizer = inject(DomSanitizer);
  private readonly destroy$ = new Subject<void>();
  private readonly simulateTrigger$ = new Subject<StressParameters>();
  private nextId = 1;

  // Stress state sent directly to deterministic C# engine
  stress: StressParameters = {
    interestRateShockBps: 0,
    receivableDelayFactor: 0,
    collateralHaircutOverride: -1
  };
  macroSector = '';
  copilotPrompt = '';

  // Reactive signals
  activeTab = signal<'overview' | 'ledger'>('overview');
  portfolio = signal<PortfolioSummaryResponse | null>(null);
  loading = signal<boolean>(false);
  apiError = signal<string>('');
  activePreset = signal<string>('baseline');

  selectedSectorFilter = signal<string>('ALL');
  searchQuery = signal<string>('');
  sortKey = signal<SortKey>('stressedExpectedLoss');
  sortAsc = signal<boolean>(false);

  // Macro grounding state
  macroBrief = signal<MacroBriefResponse | null>(null);
  macroLoading = signal<boolean>(false);

  // PDF Ingestion Drawer state
  pdfDrawerOpen = signal<boolean>(false);
  dragOver = signal<boolean>(false);
  selectedFileName = signal<string>('');
  ingestLoading = signal<boolean>(false);
  ingestError = signal<string>('');
  showRawJson = signal<boolean>(false);
  lastIngested = signal<IngestPdfResponse | null>(null);
  draftSignals: ExtractedBorrowerSignals = this.createEmptySignals();

  // Borrower Drilldown & Copilot Drawer state
  copilotDrawerOpen = signal<boolean>(false);
  activeBorrowerId = signal<string | null>(null);
  chatMessages = signal<ChatMessage[]>([]);
  copilotLoading = signal<boolean>(false);

  // Toast notifications
  toasts = signal<ToastItem[]>([]);

  // Computed selectors
  availableSectors = computed(() => {
    const rows = this.portfolio()?.borrowers ?? [];
    return Array.from(new Set(rows.map((r) => r.sector))).sort();
  });

  filteredBorrowers = computed(() => {
    const rows = this.portfolio()?.borrowers ?? [];
    const sector = this.selectedSectorFilter();
    const q = this.searchQuery().trim().toLowerCase();
    const key = this.sortKey();
    const asc = this.sortAsc();

    return rows
      .filter((b) => sector === 'ALL' || b.sector === sector)
      .filter((b) => !q || b.borrowerName.toLowerCase().includes(q) || b.sector.toLowerCase().includes(q))
      .slice()
      .sort((a, b) => {
        const va = a[key];
        const vb = b[key];
        if (typeof va === 'string' && typeof vb === 'string') {
          return asc ? va.localeCompare(vb) : vb.localeCompare(va);
        }
        return asc ? Number(va) - Number(vb) : Number(vb) - Number(va);
      });
  });

  activeBorrower = computed(() => {
    const id = this.activeBorrowerId();
    if (!id) return null;
    return this.portfolio()?.borrowers.find((b) => b.id === id) ?? null;
  });

  copilotSuggestions = computed<Array<{ label: string; prompt: string }>>(() => {
    const b = this.activeBorrower();
    if (!b) return [];

    const asked = new Set(
      this.chatMessages()
        .filter((m) => m.role === 'user')
        .map((m) => m.text.trim().toLowerCase())
    );

    const dscr = this.borrowerDscr(b);
    const overduePct = Math.round(b.signals.overdueReceivablesRatio * 100);
    const lgdPct = Math.round(b.stressedLgd * 100);
    const candidates: Array<{ label: string; prompt: string }> = [];

    if (b.stressedExpectedLoss > b.expectedLoss + 1) {
      candidates.push({
        label: 'Why did EL jump?',
        prompt: `Inspect borrower ${b.id} and explain concisely why PD and Expected Loss moved under active stress.`
      });
    }

    if (dscr > 0 && dscr < 1.35) {
      candidates.push({
        label: `DSCR pressure (${dscr.toFixed(2)}x)`,
        prompt: `Analyze borrower ${b.id}'s cash flow coverage (DSCR ${dscr.toFixed(2)}x) and sensitivity to higher debt service.`
      });
    }

    if (overduePct >= 18) {
      candidates.push({
        label: `Overdue receivables (${overduePct}%)`,
        prompt: `How much risk is driven by borrower ${b.id}'s ${overduePct}% overdue receivables ratio, and what monitoring covenant fits?`
      });
    }

    if (lgdPct >= 60) {
      candidates.push({
        label: `${b.signals.collateralType} collateral gap`,
        prompt: `Evaluate borrower ${b.id}'s ${b.signals.collateralType} collateral coverage and why stressed LGD is ${lgdPct}%.`
      });
    }

    if (b.riskTier === 'High') {
      candidates.push({
        label: 'Mitigation plan',
        prompt: `Suggest prioritized credit mitigation steps for High-risk borrower ${b.id} to lower Expected Loss.`
      });
    }

    candidates.push(
      {
        label: 'Portfolio comparison',
        prompt: `Compare borrower ${b.id} against the rest of the portfolio and identify the highest stressed EL concentration.`
      },
      {
        label: 'Test +300 bps shock',
        prompt: `Evaluate how borrower ${b.id} and the overall portfolio respond to a +300 bps interest rate shock.`
      },
      {
        label: 'Covenant checklist',
        prompt: `Provide a tight 3-point credit monitoring checklist for ${b.borrowerName} (${b.id}).`
      }
    );

    return candidates
      .filter((c) => !asked.has(c.prompt.trim().toLowerCase()))
      .slice(0, 3);
  });

  incrementalLoss = computed(() => {
    const p = this.portfolio();
    if (!p) return 0;
    return Math.max(0, p.stressedExpectedLoss - p.baselineExpectedLoss);
  });

  avgLgdPct = computed(() => {
    const rows = this.portfolio()?.borrowers ?? [];
    if (rows.length === 0) return '0.0%';
    const avg = rows.reduce((sum, b) => sum + b.stressedLgd, 0) / rows.length;
    return `${(avg * 100).toFixed(1)}%`;
  });

  baselineElPct = computed(() => {
    const p = this.portfolio();
    if (!p || p.totalEad <= 0) return '0.00%';
    return `${((p.baselineExpectedLoss / p.totalEad) * 100).toFixed(2)}%`;
  });

  watchlistCount = computed(() => {
    const rows = this.portfolio()?.borrowers ?? [];
    return rows.filter((b) => b.stressedPd > 0.10).length;
  });

  deltaBadgeClass = computed(() => {
    const delta = this.portfolio()?.expectedLossDeltaPct ?? 0;
    if (delta > 25) return 'pill-high';
    if (delta > 0) return 'pill-mod';
    return 'pill-neutral';
  });

  // ECharts Options (purely reactive projections of backend C# outputs)
  barChartOption = computed<echarts.EChartsCoreOption | null>(() => {
    const rows = this.filteredBorrowers();
    if (rows.length === 0) return null;

    const sorted = rows.slice().sort((a, b) => b.stressedExpectedLoss - a.stressedExpectedLoss);
    const names = sorted.map((b) => b.borrowerName.split(' ').slice(0, 2).join(' '));
    const baseSeries = sorted.map((b) => Number((b.expectedLoss / 100000).toFixed(2)));
    const stressSeries = sorted.map((b) => Number((b.stressedExpectedLoss / 100000).toFixed(2)));

    return {
      tooltip: {
        trigger: 'axis',
        axisPointer: { type: 'shadow' },
        backgroundColor: '#161616',
        borderColor: '#393939',
        textStyle: { color: '#f4f4f4', fontFamily: 'IBM Plex Mono', fontSize: 12 },
        formatter: (params: unknown) => {
          const list = params as Array<{ dataIndex: number; value: number }>;
          if (!list?.length) return '';
          const b = sorted[list[0].dataIndex];
          return `
            <div style="font-weight:600;margin-bottom:4px;">${b.borrowerName}</div>
            <div>Baseline EL: ₹${list[0].value} L</div>
            <div style="color:#ff8389;">Stressed EL: ₹${list[1]?.value ?? 0} L</div>
            <div style="color:#c6c6c6;font-size:11px;margin-top:2px;">
              Stressed PD: ${(b.stressedPd * 100).toFixed(1)}% | LGD: ${(b.stressedLgd * 100).toFixed(1)}%
            </div>
          `;
        }
      },
      grid: { left: '3%', right: '3%', top: '12%', bottom: '18%', containLabel: true },
      xAxis: {
        type: 'category',
        data: names,
        axisLine: { lineStyle: { color: '#8d8d8d', width: 1 } },
        axisLabel: { color: '#525252', fontFamily: 'IBM Plex Sans', fontSize: 11, rotate: 16 }
      },
      yAxis: {
        type: 'value',
        name: '₹ Lakhs',
        nameTextStyle: { color: '#525252', fontFamily: 'IBM Plex Mono', fontSize: 11 },
        splitLine: { lineStyle: { color: '#e0e0e0', type: 'solid' } },
        axisLabel: { color: '#525252', fontFamily: 'IBM Plex Mono', fontSize: 11, formatter: '₹{value}L' }
      },
      series: [
        {
          name: 'Baseline EL',
          type: 'bar',
          data: baseSeries,
          itemStyle: { color: '#161616', borderRadius: 0 },
          barMaxWidth: 28
        },
        {
          name: 'Stressed EL',
          type: 'bar',
          data: stressSeries,
          itemStyle: { color: '#da1e28', borderRadius: 0 },
          barMaxWidth: 28
        }
      ]
    };
  });

  scatterChartOption = computed<echarts.EChartsCoreOption | null>(() => {
    const rows = this.filteredBorrowers();
    if (rows.length === 0) return null;

    const scatterData = rows.map((b) => {
      const color = b.riskTier === 'High' ? '#da1e28' : b.riskTier === 'Moderate' ? '#f1c21b' : '#198038';
      return {
        borrowerId: b.id,
        name: b.borrowerName,
        value: [
          Number((b.stressedPd * 100).toFixed(2)),
          Number((b.stressedEad / 100000).toFixed(2)),
          Number((b.stressedLgd * 100).toFixed(1)),
          b.stressedExpectedLoss
        ],
        itemStyle: {
          color,
          borderColor: '#161616',
          borderWidth: 1,
          opacity: 0.9
        }
      };
    });

    return {
      tooltip: {
        backgroundColor: '#161616',
        borderColor: '#393939',
        textStyle: { color: '#f4f4f4', fontFamily: 'IBM Plex Mono', fontSize: 12 },
        formatter: (params: unknown) => {
          const d = (params as { data: { name: string; value: number[] } }).data;
          if (!d) return '';
          return `
            <div style="font-weight:600;margin-bottom:4px;">${d.name}</div>
            <div>Stressed PD: ${d.value[0]}%</div>
            <div>Stressed EAD: ₹${d.value[1]} L</div>
            <div>Stressed LGD: ${d.value[2]}%</div>
            <div style="color:#78a9ff;">Stressed EL: ${this.formatINR(d.value[3])}</div>
          `;
        }
      },
      grid: { left: '4%', right: '8%', top: '12%', bottom: '16%', containLabel: true },
      xAxis: {
        type: 'value',
        name: 'Stressed PD (%)',
        nameLocation: 'middle',
        nameGap: 24,
        nameTextStyle: { color: '#525252', fontFamily: 'IBM Plex Sans', fontSize: 11, fontWeight: 500 },
        splitLine: { lineStyle: { color: '#e0e0e0', type: 'solid' } },
        axisLine: { lineStyle: { color: '#8d8d8d', width: 1 } },
        axisLabel: { color: '#525252', fontFamily: 'IBM Plex Mono', fontSize: 11, formatter: '{value}%' }
      },
      yAxis: {
        type: 'value',
        name: 'EAD (₹ Lakhs)',
        nameTextStyle: { color: '#525252', fontFamily: 'IBM Plex Sans', fontSize: 11, fontWeight: 500 },
        splitLine: { lineStyle: { color: '#e0e0e0', type: 'solid' } },
        axisLine: { lineStyle: { color: '#8d8d8d', width: 1 } },
        axisLabel: { color: '#525252', fontFamily: 'IBM Plex Mono', fontSize: 11, formatter: '₹{value}L' }
      },
      series: [
        {
          type: 'scatter',
          symbolSize: (val: number[]) => Math.max(18, val[2] * 0.68),
          data: scatterData,
          markLine: {
            silent: true,
            symbol: 'none',
            lineStyle: { color: '#b28600', type: 'dashed', width: 1.5 },
            label: { formatter: '15% Moderate', fontFamily: 'IBM Plex Mono', fontSize: 10, color: '#684e00' },
            data: [{ xAxis: 15 }]
          }
        }
      ]
    };
  });

  ngOnInit(): void {
    this.simulateTrigger$
      .pipe(
        debounceTime(120),
        switchMap((s) => this.api.simulate(this.normalizeStress(s))),
        takeUntil(this.destroy$)
      )
      .subscribe({
        next: (data) => {
          this.apiError.set('');
          this.portfolio.set(data);
        },
        error: () => {
          this.apiError.set('Unable to run stress simulation. Please try again.');
          this.pushToast('Stress simulation failed.', true);
        }
      });

    this.refreshPortfolio();
  }

  ngOnDestroy(): void {
    this.destroy$.next();
    this.destroy$.complete();
  }

  refreshPortfolio(): void {
    this.loading.set(true);
    this.api.getPortfolio(this.normalizeStress(this.stress)).subscribe({
      next: (data) => {
        this.loading.set(false);
        this.apiError.set('');
        this.portfolio.set(data);
      },
      error: () => {
        this.loading.set(false);
        this.apiError.set('Unable to load portfolio data. Ensure the backend service is running.');
      }
    });
  }

  onSliderInput(): void {
    this.activePreset.set('custom');
    this.simulateTrigger$.next({ ...this.stress });
  }

  applyPreset(key: 'baseline' | 'repo' | 'receivable' | 'severe'): void {
    const map: Record<string, StressParameters> = {
      baseline: { interestRateShockBps: 0, receivableDelayFactor: 0, collateralHaircutOverride: -1 },
      repo: { interestRateShockBps: 200, receivableDelayFactor: 0.05, collateralHaircutOverride: -1 },
      receivable: { interestRateShockBps: 75, receivableDelayFactor: 0.2, collateralHaircutOverride: -1 },
      severe: { interestRateShockBps: 250, receivableDelayFactor: 0.35, collateralHaircutOverride: 0.55 }
    };
    this.stress = { ...map[key] };
    this.activePreset.set(key);
    this.simulateTrigger$.next({ ...this.stress });
  }

  fetchMacroHeadwinds(): void {
    const sector = this.macroSector.trim();
    if (!sector) {
      this.pushToast('Enter a sector or industry name first.', true);
      return;
    }
    this.macroLoading.set(true);
    this.api.getMacroStress(sector, 'interest rates, supply chain delays, credit conditions').subscribe({
      next: (brief) => {
        this.macroLoading.set(false);
        this.macroBrief.set(brief);
        this.pushToast(`Macro grounding brief loaded for ${brief.sector}.`);
      },
      error: (err) => {
        this.macroLoading.set(false);
        const msg = err?.error?.error || 'Macro grounding request failed.';
        this.pushToast(msg, true);
      }
    });
  }

  applySuggestedStress(suggested: StressParameters): void {
    this.stress = { ...suggested };
    this.activePreset.set('custom');
    this.simulateTrigger$.next({ ...this.stress });
    this.pushToast('Applied grounded macro stress parameters.');
  }

  // Table sorting
  sortBy(key: SortKey): void {
    if (this.sortKey() === key) {
      this.sortAsc.set(!this.sortAsc());
    } else {
      this.sortKey.set(key);
      this.sortAsc.set(key === 'borrowerName' || key === 'sector' || key === 'riskTier');
    }
  }

  sortGlyph(key: SortKey): string {
    if (this.sortKey() !== key) return '↕';
    return this.sortAsc() ? '↑' : '↓';
  }

  // Chart interactions
  onBarChartClick(event: echarts.ECElementEvent): void {
    const sorted = this.filteredBorrowers().slice().sort((a, b) => b.stressedExpectedLoss - a.stressedExpectedLoss);
    const target = sorted[event.dataIndex];
    if (target) this.openCopilotDrawer(target.id);
  }

  onScatterChartClick(event: echarts.ECElementEvent): void {
    const data = event.data as { borrowerId?: string } | undefined;
    if (data?.borrowerId) this.openCopilotDrawer(data.borrowerId);
  }

  // PDF Ingestion Drawer
  openPdfDrawer(): void {
    this.ingestError.set('');
    this.lastIngested.set(null);
    this.selectedFileName.set('');
    this.showRawJson.set(false);
    this.draftSignals = this.createEmptySignals();
    this.pdfDrawerOpen.set(true);
  }

  closePdfDrawer(): void {
    this.pdfDrawerOpen.set(false);
  }

  onDragOver(event: DragEvent): void {
    event.preventDefault();
    this.dragOver.set(true);
  }

  onDrop(event: DragEvent): void {
    event.preventDefault();
    this.dragOver.set(false);
    const file = event.dataTransfer?.files?.[0];
    if (file) this.uploadPdfFile(file);
  }

  onFileSelected(event: Event): void {
    const input = event.target as HTMLInputElement;
    const file = input.files?.[0];
    if (file) {
      this.uploadPdfFile(file);
      input.value = '';
    }
  }

  private uploadPdfFile(file: File): void {
    this.selectedFileName.set(file.name);
    this.ingestError.set('');
    this.ingestLoading.set(true);

    this.api.ingestPdf(file).subscribe({
      next: (res) => {
        this.ingestLoading.set(false);
        this.lastIngested.set(res);
        this.draftSignals = { ...res.signals };
        this.pushToast(`Ingested "${res.signals.borrowerName}" into portfolio.`);
        this.refreshPortfolio();
      },
      error: (err) => {
        this.ingestLoading.set(false);
        const msg = err?.error?.error || 'PDF ingestion failed. Verify the file is a valid PDF.';
        this.ingestError.set(msg);
        this.pushToast(msg, true);
      }
    });
  }

  submitDraftBorrower(): void {
    if (this.lastIngested()) {
      this.closePdfDrawer();
      return;
    }
    if (!this.draftSignals.borrowerName.trim()) return;
    this.ingestLoading.set(true);
    this.api.addBorrower({ ...this.draftSignals }).subscribe({
      next: (res) => {
        this.ingestLoading.set(false);
        this.pushToast(`Saved "${this.draftSignals.borrowerName}" (${res.id}) to portfolio.`);
        this.closePdfDrawer();
        this.refreshPortfolio();
      },
      error: (err) => {
        this.ingestLoading.set(false);
        const msg = err?.error?.error || 'Failed to add borrower to portfolio.';
        this.ingestError.set(msg);
        this.pushToast(msg, true);
      }
    });
  }

  // Borrower Drilldown & Copilot Drawer
  openCopilotDrawer(borrowerId: string): void {
    this.activeBorrowerId.set(borrowerId);
    this.copilotDrawerOpen.set(true);
    const b = this.portfolio()?.borrowers.find((item) => item.id === borrowerId);
    if (b) {
      this.chatMessages.set([
        {
          id: this.nextId++,
          role: 'assistant',
          text: `Loaded profile for **${b.borrowerName}** (\`${b.id}\`). Current stressed EL is **${this.formatINR(b.stressedExpectedLoss)}** (PD ${(b.stressedPd * 100).toFixed(1)}%). Pick a topic below or ask a question.`
        }
      ]);
    }
  }

  closeCopilotDrawer(): void {
    this.copilotDrawerOpen.set(false);
  }

  sendQuickCopilot(prompt: string): void {
    this.copilotPrompt = prompt;
    this.submitCopilot();
  }

  formatReply(text: string): SafeHtml {
    return this.sanitizer.bypassSecurityTrustHtml(formatMarkdown(text));
  }

  submitCopilot(): void {
    const text = this.copilotPrompt.trim();
    if (!text) return;
    this.copilotPrompt = '';

    this.chatMessages.update((list) => [...list, { id: this.nextId++, role: 'user', text }]);
    this.copilotLoading.set(true);

    this.api.askCopilot(text, this.normalizeStress(this.stress)).subscribe({
      next: (res) => {
        this.copilotLoading.set(false);
        this.chatMessages.update((list) => [
          ...list,
          { id: this.nextId++, role: 'assistant', text: res.reply, toolsInvoked: res.toolsInvoked }
        ]);
      },
      error: (err) => {
        this.copilotLoading.set(false);
        const msg = err?.error?.error || 'Copilot request failed. Please try again.';
        this.chatMessages.update((list) => [
          ...list,
          { id: this.nextId++, role: 'assistant', text: msg }
        ]);
        this.pushToast(msg, true);
      }
    });
  }

  // Formatting & Helpers
  borrowerDscr(b: BorrowerRiskResult): number {
    if (!b.signals.monthlyDebtObligation || b.signals.monthlyDebtObligation <= 0) return 0;
    return b.signals.monthlyCashInflow / b.signals.monthlyDebtObligation;
  }

  tierBadgeClass(tier: string): string {
    if (tier === 'High') return 'pill-high';
    if (tier === 'Moderate') return 'pill-mod';
    return 'pill-low';
  }

  formatINR(value: number): string {
    return '₹' + Math.round(value).toLocaleString('en-IN');
  }

  formatLakhs(value: number): string {
    return '₹' + (value / 100000).toFixed(2) + ' L';
  }

  private normalizeStress(s: StressParameters): StressParameters {
    return {
      interestRateShockBps: Number(s.interestRateShockBps) || 0,
      receivableDelayFactor: Number(s.receivableDelayFactor) || 0,
      collateralHaircutOverride: s.collateralHaircutOverride < 0 ? -1 : Number(s.collateralHaircutOverride)
    };
  }

  private createEmptySignals(): ExtractedBorrowerSignals {
    return {
      borrowerName: '',
      sector: '',
      monthlyCashInflow: 0,
      monthlyDebtObligation: 0,
      overdueReceivablesRatio: 0,
      drawnBalance: 0,
      undrawnCreditLimit: 0,
      collateralValue: 0,
      collateralType: 'Machinery'
    };
  }

  private pushToast(message: string, isError = false): void {
    const id = this.nextId++;
    this.toasts.update((list) => [...list, { id, message, isError }]);
    setTimeout(() => {
      this.toasts.update((list) => list.filter((t) => t.id !== id));
    }, 3400);
  }
}
