import {
  AfterViewInit,
  Component,
  ElementRef,
  Input,
  OnChanges,
  OnDestroy,
  Output,
  EventEmitter,
  SimpleChanges,
  ViewChild
} from '@angular/core';
import * as echarts from 'echarts';

@Component({
  selector: 'app-echart',
  standalone: true,
  template: `<div #container class="echart-host" [style.height]="height"></div>`,
  styles: [`
    :host {
      display: block;
      width: 100%;
    }
    .echart-host {
      width: 100%;
      min-height: 220px;
    }
  `]
})
export class EChartComponent implements AfterViewInit, OnChanges, OnDestroy {
  @ViewChild('container', { static: true }) container!: ElementRef<HTMLDivElement>;

  @Input() option: echarts.EChartsCoreOption | null = null;
  @Input() height = '290px';
  @Output() chartClick = new EventEmitter<echarts.ECElementEvent>();

  private instance?: echarts.ECharts;
  private resizeObserver?: ResizeObserver;
  private resizeFrameId?: number;

  ngAfterViewInit(): void {
    this.initChart();
  }

  ngOnChanges(changes: SimpleChanges): void {
    if (changes['option'] && this.instance && this.option) {
      this.instance.setOption(this.option, { notMerge: true });
      this.scheduleResize();
    }
    if (changes['height'] && this.instance) {
      this.scheduleResize();
    }
  }

  ngOnDestroy(): void {
    if (this.resizeFrameId !== undefined) {
      cancelAnimationFrame(this.resizeFrameId);
    }
    this.resizeObserver?.disconnect();
    this.instance?.dispose();
    this.instance = undefined;
  }

  private initChart(): void {
    const el = this.container.nativeElement;
    this.instance = echarts.init(el);
    this.instance.on('click', (params) => this.chartClick.emit(params));

    if (this.option) {
      this.instance.setOption(this.option, { notMerge: true });
    }

    if (typeof ResizeObserver !== 'undefined') {
      this.resizeObserver = new ResizeObserver(() => this.scheduleResize());
      this.resizeObserver.observe(el);
    }
  }

  private scheduleResize(): void {
    if (this.resizeFrameId !== undefined) {
      cancelAnimationFrame(this.resizeFrameId);
    }
    this.resizeFrameId = requestAnimationFrame(() => {
      this.instance?.resize();
    });
  }
}
