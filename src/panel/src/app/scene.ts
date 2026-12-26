import { Component, input } from '@angular/core';

/** Everything behind the ships: sky, moon or sun, island, lighthouse and the far wave. Colours and motion are in styles.css. */
@Component({
  selector: 'app-sky',
  template: `
  <svg class="sky" viewBox="0 0 1280 430" preserveAspectRatio="xMinYMax slice" aria-hidden="true">
    <path class="sky-1" d="M0 0H1280V430H0Z" /><path class="sky-2" d="M0 150C300 110 620 190 1280 120V430H0Z" /><path class="sky-3" d="M0 220C360 180 760 250 1280 190V430H0Z" />
    <g class="stars">@for (s of stars; track $index) { <circle [attr.cx]="s[0]" [attr.cy]="s[1]" [attr.r]="s[2]" [style.animation-delay.s]="-$index * 1.3" /> }</g>
  </svg>
  <svg class="orb moon" viewBox="0 0 88 88" aria-hidden="true"><circle class="halo" cx="44" cy="44" r="43" /><circle cx="44" cy="44" r="44" fill="#f7ecd0" /><circle cx="30" cy="34" r="8" fill="#e6d7b0" /><circle cx="57" cy="56" r="11" fill="#e6d7b0" /></svg>
  <svg class="orb sun" viewBox="0 0 88 88" aria-hidden="true"><circle class="halo" cx="44" cy="44" r="43" /><circle cx="44" cy="44" r="44" fill="#ffd23f" /></svg>
  <svg class="cloud one" viewBox="0 0 200 60" aria-hidden="true"><path d="M30 56C4 56 4 30 28 30C30 8 66 2 78 20C94 6 122 14 122 32C150 24 172 34 168 56Z" /></svg>
  <svg class="cloud two" viewBox="0 0 200 60" aria-hidden="true"><path d="M30 56C4 56 4 30 28 30C30 8 66 2 78 20C94 6 122 14 122 32C150 24 172 34 168 56Z" /></svg>
  <i class="falling"></i>
  <svg class="sky" viewBox="0 0 1280 430" preserveAspectRatio="xMinYMax slice" aria-hidden="true">
    <defs><linearGradient id="light"><stop offset="0" stop-color="#ffd48a" stop-opacity=".34" /><stop offset=".55" stop-color="#ffd48a" stop-opacity=".14" /><stop offset="1" stop-color="#ffd48a" stop-opacity="0" /></linearGradient></defs>
    <path class="beam" fill="url(#light)" d="M168 177L1500 196V330L168 190Z" />
    <path class="hill" d="M0 430V236C40 214 78 226 104 238C130 214 190 214 226 250C262 286 300 300 352 330C400 356 460 384 520 430Z" />
    <path d="M150 238L157 186H179L186 238Z" fill="#f3efe4" /><path d="M153 218H183L181 203H155Z" fill="#d8573f" /><rect class="lantern" x="154" y="170" width="28" height="16" /><path d="M150 170L168 154L186 170Z" fill="#d8573f" />
    <path d="M44 262V240H70V262ZM74 266V248H98V266ZM212 274V256H238V274Z" fill="#f3efe4" /><path class="lantern" d="M52 247H58V255H52ZM83 254H88V261H83ZM221 262H226V269H221Z" />
  </svg>
  <svg class="wave far" viewBox="0 0 2560 120" preserveAspectRatio="none" aria-hidden="true"><path d="M0 18C107 -2 213 38 320 18C427 4 533 32 640 18C747 -4 853 40 960 18C1067 2 1173 34 1280 18C1387 -2 1493 38 1600 18C1707 4 1813 32 1920 18C2027 -4 2133 40 2240 18C2347 2 2453 34 2560 18V120H0Z" /></svg>
  <svg class="glint" viewBox="0 0 120 60" aria-hidden="true"><path d="M20 6H100" /><path d="M34 20H92" /><path d="M10 34H84" /><path d="M42 48H104" /></svg>`,
})
export class Sky {
  stars = [[90, 100, 1.6], [210, 60, 1.2], [300, 140, 1.8], [420, 82, 1.3], [505, 150, 1.1], [590, 64, 1.9], [690, 120, 1.2], [770, 80, 1.5], [1010, 78, 1.4], [1150, 130, 1.7], [1225, 90, 1.2], [360, 40, 1.1], [860, 40, 1.3], [1090, 44, 1.1]];
}

/** The waves in front of the hulls. Each one repeats itself after half its width, so it can slide for ever. */
@Component({
  selector: 'app-waves',
  template: `<svg class="wave near" viewBox="0 0 2560 96" preserveAspectRatio="none" aria-hidden="true"><path d="M0 18C85 0 171 36 256 18C341 -6 427 42 512 18C597 3 683 33 768 18C853 -3 939 39 1024 18C1109 1 1195 35 1280 18C1365 0 1451 36 1536 18C1621 -6 1707 42 1792 18C1877 3 1963 33 2048 18C2133 -3 2219 39 2304 18C2389 1 2475 35 2560 18V96H0Z" /></svg>
    <svg class="wave shore" viewBox="0 0 2560 40" preserveAspectRatio="none" aria-hidden="true"><path d="M0 24C107 8 213 40 320 24C427 13 533 35 640 24C747 6 853 42 960 24C1067 12 1173 36 1280 24C1387 8 1493 40 1600 24C1707 13 1813 35 1920 24C2027 6 2133 42 2240 24C2347 12 2453 36 2560 24V40H0Z" /></svg>`,
})
export class Waves {}

@Component({
  selector: 'app-ship',
  template: `<svg viewBox="0 0 132 150" aria-hidden="true">
    <path d="M58 2V112" stroke="#0d1730" stroke-width="5" /><path d="M64 6C122 28 122 76 64 98Z" [attr.fill]="kind() === 'arriving' ? '#ffb84d' : '#f3efe4'" /><path d="M53 16C18 38 16 72 53 92Z" [attr.fill]="kind() === 'arriving' ? '#e8943a' : '#cfd9e4'" />
    @if (kind() === 'moored') { <path d="M66 46H107V58H66Z" [style.fill]="color()" /> }
    @if (kind() === 'distress') { <path d="M58 2L22 12L58 22Z" fill="#e2543c" /> }
    <path d="M0 110H128C120 138 106 146 88 146H38C18 146 6 134 0 110Z" fill="#0d1730" />
    @if (kind() === 'arriving') { <circle class="lamp" cx="122" cy="101" r="7" fill="#fff0c2" /> }</svg>`,
})
export class Ship { kind = input.required<'moored' | 'arriving' | 'distress'>(); color = input('#fff'); }

@Component({
  selector: 'app-theme',
  template: `<button type="button" class="theme" (click)="flip()" [attr.aria-label]="light ? 'Switch to dark mode' : 'Switch to light mode'" [title]="light ? 'Dark mode' : 'Light mode'">
    <svg viewBox="0 0 24 24" aria-hidden="true">@if (light) { <path d="M20 14.5A8.5 8.5 0 0 1 9.5 4A8.5 8.5 0 1 0 20 14.5Z" /> } @else { <circle cx="12" cy="12" r="4.2" /><path d="M12 2.5V5M12 19V21.5M2.5 12H5M19 12H21.5M5.3 5.3L7 7M17 17L18.7 18.7M18.7 5.3L17 7M7 17L5.3 18.7" /> }</svg></button>`,
})
export class ThemeSwitch {
  light = document.documentElement.dataset['theme'] === 'light';
  flip() {
    this.light = !this.light; const theme = this.light ? 'light' : 'dark';
    document.documentElement.dataset['theme'] = theme;
    try { localStorage.setItem('theme', theme); } catch { /* private window: it lasts until the page closes */ }
  }
}
