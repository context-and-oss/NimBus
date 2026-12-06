// Simulated traffic, run by this app's API (GET/PUT /api/admin/traffic). The API's background
// generator plays users against its own routes following a usage pattern, so the traffic keeps
// going with no browser open. This module polls its status for the Traffic panel and the header.

import { useSyncExternalStore } from 'react';
import { api } from './api';

export type TrafficPattern = 'BusinessDay' | 'Bursts' | 'BatchImport';

export interface TrafficSettings {
  pattern: TrafficPattern;
  peakPerMinute: number;
  /** Business day: real minutes per simulated 24-hour day. */
  cycleMinutes: number;
  burstEveryMinutes: number;
  burstSeconds: number;
  /** Bursts: the rate between bursts as a share of the peak, 0 to 1. */
  backgroundShare: number;
  batchSize: number;
  batchEveryMinutes: number;
  /** CRM only: some accounts get a mistyped country that ERP rejects. */
  sloppy: boolean;
}

export interface TrafficStatus {
  running: boolean;
  settings: TrafficSettings;
  startedAt: string | null;
  actions: number;
  failures: number;
  currentPerMinute: number;
  phase: string;
  lastAction: string | null;
  lastError: string | null;
  /** The pattern over one cycle, 48 points. */
  preview: number[];
  /** Where now is in the cycle, 0 to 1. */
  cyclePosition: number;
}

export const MIN_PEAK_PER_MINUTE = 10;
export const MAX_PEAK_PER_MINUTE = 300;

export const PATTERNS: ReadonlyArray<{ id: TrafficPattern; label: string; description: string }> = [
  { id: 'BusinessDay', label: 'Business day', description: 'A working day squeezed into a short cycle: quiet night, morning peak, lunch dip, afternoon peak.' },
  { id: 'Bursts', label: 'Bursts', description: 'A low background rate with a burst at the peak rate at the start of every cycle.' },
  { id: 'BatchImport', label: 'Batch import', description: 'A batch of creates at the peak rate at the start of every cycle, then nothing, like a nightly import.' },
];

export function patternLabel(pattern: TrafficPattern): string {
  return PATTERNS.find((p) => p.id === pattern)?.label ?? pattern;
}

const POLL_MS = 3000;

class TrafficStore {
  private status: TrafficStatus | null = null;
  private listeners = new Set<() => void>();
  private timer: ReturnType<typeof setInterval> | null = null;

  subscribe = (listener: () => void): (() => void) => {
    this.listeners.add(listener);
    if (this.listeners.size === 1) {
      void this.refresh();
      this.timer = setInterval(() => void this.refresh(), POLL_MS);
    }
    return () => {
      this.listeners.delete(listener);
      if (this.listeners.size === 0 && this.timer) {
        clearInterval(this.timer);
        this.timer = null;
      }
    };
  };

  getSnapshot = (): TrafficStatus | null => this.status;

  async refresh(): Promise<void> {
    try {
      this.publish(await api.getTraffic());
    } catch {
      // Keep the last status; the next poll tries again.
    }
  }

  async update(running: boolean, settings: TrafficSettings): Promise<void> {
    this.publish(await api.setTraffic({ running, settings }));
  }

  private publish(status: TrafficStatus): void {
    this.status = status;
    this.listeners.forEach((l) => l());
  }
}

export const traffic = new TrafficStore();

/** The latest traffic status, polled while any component shows it. Null until the first answer. */
export function useTraffic(): TrafficStatus | null {
  return useSyncExternalStore(traffic.subscribe, traffic.getSnapshot);
}
