(function () {
  'use strict';

  const BAR_COUNT = 96;
  const RING_COUNT = 120;

  const state = {
    color: '#12121a',
    accent: '#2b3a67',
    playing: false,
    // 由宿主推送的真实频谱（0~1 数组）；为空时使用待机波形
    spectrum: null,
    options: { background: '', snow: true, snowDensity: 0.5, spectrum: true }
  };

  const root = document.documentElement;
  const clockEl = document.getElementById('clock');
  const titleEl = document.getElementById('title');
  const lyricEl = document.getElementById('lyric');
  const coverEl = document.getElementById('cover');
  const bgImgEl = document.getElementById('bgImg');
  const snowCanvas = document.getElementById('snow');
  const ringCanvas = document.getElementById('ring');
  const topCanvas = document.getElementById('spectrumTop');
  const bottomCanvas = document.getElementById('spectrumBottom');

  // ---------------- 时钟 ----------------
  function updateClock() {
    const d = new Date();
    const p = (n) => String(n).padStart(2, '0');
    clockEl.textContent = p(d.getHours()) + ':' + p(d.getMinutes()) + ':' + p(d.getSeconds());
  }
  updateClock();
  setInterval(updateClock, 1000);

  // ---------------- 消息接收 ----------------
  function applyTrack(m) {
    if (m.title) titleEl.textContent = m.title;
    if (m.artist) titleEl.textContent = m.title ? m.title + ' · ' + m.artist : m.artist;

    if (m.lyric !== undefined) {
      lyricEl.classList.add('fade');
      setTimeout(() => {
        lyricEl.textContent = m.lyric || '';
        lyricEl.classList.remove('fade');
      }, 180);
    }

    if (m.color) { state.color = m.color; root.style.setProperty('--color', m.color); }
    if (m.accent) { state.accent = m.accent; root.style.setProperty('--accent', m.accent); }

    if (m.cover) {
      coverEl.classList.remove('loaded');
      coverEl.onload = () => coverEl.classList.add('loaded');
      coverEl.src = m.cover;
    }
  }

  function applyOptions(values) {
    if (!values) return;
    Object.assign(state.options, values);
    const o = state.options;

    bgImgEl.style.backgroundImage = o.background ? 'url("' + o.background + '")' : 'none';
    bgImgEl.classList.toggle('active', !!o.background);

    const disp = o.spectrum ? '' : 'none';
    topCanvas.style.display = disp;
    bottomCanvas.style.display = disp;
    ringCanvas.style.display = disp;

    initSnow();
  }

  if (window.chrome && window.chrome.webview) {
    window.chrome.webview.addEventListener('message', function (e) {
      const m = e.data;
      if (!m) return;
      if (m.type === 'track') applyTrack(m);
      else if (m.type === 'playback') {
        state.playing = !!m.playing;
        document.body.classList.toggle('playing', state.playing);
      }
      else if (m.type === 'spectrum' && Array.isArray(m.values)) {
        // 全零帧视为无信号（暂停/静音/设备消失），回退到待机波形
        let max = 0;
        for (const v of m.values) if (v > max) max = v;
        state.spectrum = max > 0.01 ? m.values : null;
      }
      else if (m.type === 'options') applyOptions(m.options);
    });
  }

  // ---------------- 尺寸自适应 ----------------
  function fitCanvas(canvas) {
    const dpr = window.devicePixelRatio || 1;
    const w = canvas.clientWidth, h = canvas.clientHeight;
    if (canvas.width !== Math.floor(w * dpr) || canvas.height !== Math.floor(h * dpr)) {
      canvas.width = Math.floor(w * dpr);
      canvas.height = Math.floor(h * dpr);
    }
    return { ctx: canvas.getContext('2d'), w, h, dpr };
  }

  // ---------------- 频谱 ----------------
  const smoothTop = new Float32Array(BAR_COUNT);
  const smoothBottom = new Float32Array(BAR_COUNT);
  const smoothRing = new Float32Array(RING_COUNT);

  function targetBars(t, count) {
    const out = new Array(count);
    if (state.spectrum && state.spectrum.length) {
      for (let i = 0; i < count; i++) {
        const src = Math.floor(i / count * state.spectrum.length);
        out[i] = Math.max(0, Math.min(1, state.spectrum[src] || 0));
      }
      return out;
    }
    // 待机波形：缓慢起伏，保证画面始终有生命感；暂停时明显减弱
    const amp = state.playing ? 1 : 0.4;
    for (let i = 0; i < count; i++) {
      const x = i / count;
      out[i] = (0.18 + 0.16 * Math.sin(t * 1.4 + x * 9) * Math.sin(t * 0.7 + x * 3.1) + 0.10 * Math.sin(t * 2.3 + x * 21)) * amp;
    }
    return out;
  }

  // 帧间平滑：目标值指数趋近，避免柱状图逐帧跳变
  function ease(arr, targets, k) {
    for (let i = 0; i < arr.length; i++) {
      const v = (targets[i] || 0) - arr[i];
      arr[i] += v * k;
    }
    return arr;
  }

  function roundRectPath(ctx, x, y, w, h, r) {
    r = Math.min(r, w / 2, h / 2);
    ctx.beginPath();
    ctx.moveTo(x + r, y);
    ctx.arcTo(x + w, y, x + w, y + h, r);
    ctx.arcTo(x + w, y + h, x, y + h, r);
    ctx.arcTo(x, y + h, x, y, r);
    ctx.arcTo(x, y, x + w, y, r);
    ctx.closePath();
  }

  function drawSpectrum(canvas, t, smoothArr) {
    const { ctx, w, h, dpr } = fitCanvas(canvas);
    ctx.clearRect(0, 0, canvas.width, canvas.height);

    const bars = ease(smoothArr, targetBars(t, BAR_COUNT), 0.22);

    // 底部主色、顶端提亮的渐变
    const grad = ctx.createLinearGradient(0, h * dpr, 0, 0);
    grad.addColorStop(0, state.accent);
    grad.addColorStop(1, 'rgba(255, 255, 255, .85)');
    ctx.fillStyle = grad;

    const gap = 2 * dpr;
    const barW = (w * dpr - gap * (BAR_COUNT - 1)) / BAR_COUNT;
    for (let i = 0; i < BAR_COUNT; i++) {
      const bh = Math.max(2 * dpr, bars[i] * h * dpr * 0.92);
      const x = i * (barW + gap);
      ctx.globalAlpha = 0.45 + 0.5 * bars[i];
      roundRectPath(ctx, x, h * dpr - bh, barW, bh, Math.min(barW / 2, 3 * dpr));
      ctx.fill();
    }
    ctx.globalAlpha = 1;
  }

  // ---------------- 封面环形频谱 ----------------
  function drawRing(t) {
    const { ctx, w, h, dpr } = fitCanvas(ringCanvas);
    ctx.clearRect(0, 0, ringCanvas.width, ringCanvas.height);

    const cx = ringCanvas.width / 2, cy = ringCanvas.height / 2;
    const radius = Math.min(w, h) * dpr * 0.5 - 4 * dpr;
    const bars = ease(smoothRing, targetBars(t * 1.3, RING_COUNT), 0.25);
    const rot = t * 0.05;

    ctx.strokeStyle = state.accent;
    ctx.lineCap = 'round';

    for (let i = 0; i < RING_COUNT; i++) {
      const a = (i / RING_COUNT) * Math.PI * 2 - Math.PI / 2 + rot;
      const len = (5 + bars[i] * 30) * dpr * (state.playing ? 1 : 0.6);
      ctx.lineWidth = (2.2 + bars[i] * 2.2) * dpr;
      ctx.globalAlpha = 0.25 + 0.6 * bars[i];
      ctx.beginPath();
      ctx.moveTo(cx + Math.cos(a) * radius, cy + Math.sin(a) * radius);
      ctx.lineTo(cx + Math.cos(a) * (radius + len), cy + Math.sin(a) * (radius + len));
      ctx.stroke();
    }
    ctx.globalAlpha = 1;
  }

  // ---------------- 雪花（分层视差） ----------------
  const flakes = [];
  function initSnow() {
    flakes.length = 0;
    if (!state.options.snow) return;
    const density = Math.max(0, Math.min(1, Number(state.options.snowDensity) || 0));
    const base = 220 * (window.innerWidth * window.innerHeight) / (1920 * 1080);
    const count = Math.round(base * (0.2 + density * 0.8));
    for (let i = 0; i < count; i++) {
      const depth = Math.random(); // 景深：越大越近，越快、越大、越亮
      flakes.push({
        x: Math.random(), y: Math.random(),
        depth,
        r: 0.6 + depth * 2.6,
        vy: 0.0001 + depth * 0.00032,
        vx: (Math.random() - 0.5) * 0.00012,
        a: 0.15 + depth * 0.6,
        phase: Math.random() * Math.PI * 2
      });
    }
  }

  function drawSnow(t) {
    if (!state.options.snow || !flakes.length) return;
    const { ctx, w, h, dpr } = fitCanvas(snowCanvas);
    ctx.clearRect(0, 0, snowCanvas.width, snowCanvas.height);
    ctx.fillStyle = '#ffffff';

    for (const f of flakes) {
      f.y += f.vy;
      f.x += f.vx + Math.sin(t * 0.7 + f.phase) * 0.0001 * (0.3 + f.depth);
      if (f.y > 1.02) { f.y = -0.02; f.x = Math.random(); }
      if (f.x > 1.02) f.x = -0.02;
      if (f.x < -0.02) f.x = 1.02;

      ctx.globalAlpha = f.a;
      ctx.beginPath();
      ctx.arc(f.x * w * dpr, f.y * h * dpr, f.r * dpr, 0, Math.PI * 2);
      ctx.fill();
    }
    ctx.globalAlpha = 1;
  }

  initSnow();

  // ---------------- 主循环 ----------------
  let start = performance.now();
  function frame(now) {
    const t = (now - start) / 1000;
    drawSnow(t);
    if (state.options.spectrum) {
      drawSpectrum(topCanvas, t, smoothTop);
      drawSpectrum(bottomCanvas, t, smoothBottom);
      drawRing(t);
    }
    requestAnimationFrame(frame);
  }
  requestAnimationFrame(frame);

  window.addEventListener('resize', initSnow);

  // 通知宿主页面已就绪（就绪握手，宿主收到后补发排队消息）
  if (window.chrome && window.chrome.webview) {
    window.chrome.webview.postMessage({ type: 'ready' });
  }
})();
