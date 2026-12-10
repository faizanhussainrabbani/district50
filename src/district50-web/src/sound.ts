/**
 * Lightweight zero-asset procedural Web Audio cozy soundscape for District 50.
 * Muted by default until the player clicks the speaker toggle in the top bar.
 */
class CozyAudioEngine {
  private ctx: AudioContext | null = null;
  private enabled = false;

  get isEnabled(): boolean {
    return this.enabled;
  }

  toggle(): boolean {
    this.enabled = !this.enabled;
    if (this.enabled) {
      this.ensureContext();
      this.playChime();
    }
    return this.enabled;
  }

  private ensureContext(): AudioContext | null {
    if (!this.enabled) return null;
    if (!this.ctx && typeof window !== 'undefined' && 'AudioContext' in window) {
      this.ctx = new AudioContext();
    }
    if (this.ctx?.state === 'suspended') {
      void this.ctx.resume();
    }
    return this.ctx;
  }

  private tone(freq: number, startOffset: number, duration: number, type: OscillatorType = 'sine', gainPeak = 0.06): void {
    const ctx = this.ensureContext();
    if (!ctx) return;
    const now = ctx.currentTime + startOffset;
    const osc = ctx.createOscillator();
    const gain = ctx.createGain();
    osc.type = type;
    osc.frequency.setValueAtTime(freq, now);
    gain.gain.setValueAtTime(0.0001, now);
    gain.gain.exponentialRampToValueAtTime(gainPeak, now + 0.015);
    gain.gain.exponentialRampToValueAtTime(0.0001, now + duration);
    osc.connect(gain);
    gain.connect(ctx.destination);
    osc.start(now);
    osc.stop(now + duration + 0.02);
  }

  playTap(): void {
    this.tone(420, 0, 0.07, 'triangle', 0.045);
  }

  playChime(): void {
    this.tone(523.25, 0, 0.16, 'sine', 0.055);
    this.tone(659.25, 0.07, 0.2, 'sine', 0.05);
  }

  playCelebrate(): void {
    this.tone(523.25, 0, 0.18, 'triangle', 0.055);
    this.tone(659.25, 0.08, 0.18, 'triangle', 0.055);
    this.tone(783.99, 0.16, 0.28, 'sine', 0.06);
  }

  playPop(): void {
    this.tone(587.33, 0, 0.09, 'sine', 0.045);
    this.tone(783.99, 0.05, 0.12, 'sine', 0.04);
  }
}

export const sound = new CozyAudioEngine();
