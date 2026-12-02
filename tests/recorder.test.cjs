'use strict';

// Tests execute the shipped single-file app. Browser mocks model capture and media
// events; the GIF encoder and decoder are the real inlined implementations.
const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');

const html = fs.readFileSync(path.join(__dirname, '..', 'index.html'), 'utf8');
const script = html.match(/<script>([\s\S]*?)<\/script>/)[1];
const plain = value => JSON.parse(JSON.stringify(value));
const settle = () => new Promise(resolve => setImmediate(resolve));
const deferred = () => {
  let resolve, reject;
  const promise = new Promise((yes, no) => { resolve = yes; reject = no; });
  return { promise, resolve, reject };
};

function makeEnvironment(options = {}) {
  const elements = new Map(), recordings = [], captureCalls = [], revoked = [], draws = [], logs = [];
  const timers = new Map();
  let clock = 0, timerId = 0, objectId = 0, focused = true;
  let capture = options.capture || (async () => makeStream(options.surface || 'window'));
  const sourceWidth = options.sourceWidth || 1920, sourceHeight = options.sourceHeight || 1080;

  class Element {
    constructor(id = '', tag = 'div') {
      this.id = id; this.tagName = tag.toUpperCase(); this.listeners = new Map();
      this.style = {}; this.dataset = {}; this.value = ''; this.textContent = '';
      this.disabled = false; this.hidden = false; this.paused = true;
      this.videoWidth = tag === 'video' ? (options.decodeWidth || 8) : 0;
      this.videoHeight = tag === 'video' ? (options.decodeHeight || 6) : 0;
      this.duration = options.decodeDuration ?? Infinity; this.readyState = tag === 'video' ? 2 : 0;
      this._currentTime = 0; this._srcObject = null;
      this.box = { left: 100, top: 200, width: 800, height: 600 };
      const classes = new Set();
      this.classList = {
        add: (...names) => names.forEach(name => classes.add(name)),
        remove: (...names) => names.forEach(name => classes.delete(name)),
        contains: name => classes.has(name),
        toggle: (name, force) => {
          const on = force === undefined ? !classes.has(name) : force;
          if (on) classes.add(name); else classes.delete(name);
          return on;
        }
      };
    }
    addEventListener(type, callback, config = {}) {
      if (!this.listeners.has(type)) this.listeners.set(type, []);
      this.listeners.get(type).push({ callback, once: config.once });
    }
    removeEventListener(type, callback) {
      this.listeners.set(type, (this.listeners.get(type) || []).filter(item => item.callback !== callback));
    }
    fire(type, event = {}) {
      const payload = { target: this, preventDefault() {}, ...event };
      for (const item of [...(this.listeners.get(type) || [])]) {
        if (item.once) this.removeEventListener(type, item.callback);
        item.callback.call(this, payload);
      }
    }
    click() { if (!this.disabled) this.fire('click'); }
    querySelectorAll(selector) {
      if (this.id === 'recOptions' && selector === 'input,select') return [element('recFps'), element('recWidth')];
      return [];
    }
    closest(selector) { return selector === '.rec-sel' && (this.id === 'recSel' || this.dataset.handle) ? element('recSel') : null; }
    getBoundingClientRect() { return this.box; }
    setPointerCapture(id) { this.capturedPointer = id; }
    setAttribute(name, value) { this[name] = value; }
    removeAttribute(name) { if (name === 'src') this.src = ''; else delete this[name]; }
    scrollIntoView() {}
    async play() { this.paused = false; }
    pause() { this.paused = true; }
    load() { if (this.src) queueMicrotask(() => this.fire(options.decodeError ? 'error' : 'loadeddata')); }
    get currentTime() { return this._currentTime; }
    set currentTime(value) { this._currentTime = value; queueMicrotask(() => this.fire('seeked')); }
    get srcObject() { return this._srcObject; }
    set srcObject(stream) {
      this._srcObject = stream;
      if (stream) { this.videoWidth = stream.width; this.videoHeight = stream.height; this.readyState = 2; }
    }
    getContext() {
      const canvas = this;
      return this.context ||= {
        drawImage(...args) { this.lastDraw = args; draws.push(args); },
        getImageData(x, y, width, height) {
          const data = new Uint8ClampedArray(width * height * 4);
          // Two colors, including single-pixel details, through the real quantizer.
          for (let i = 0; i < width * height; i++) data.set(i % 2 ? [255, 255, 255, 255] : [240, 32, 96, 255], i * 4);
          return { data, width, height };
        },
        canvas
      };
    }
    toDataURL(type) { return `data:${type};base64,c25hcHNob3Q=`; }
  }

  // Read values from the page, so a default-resolution regression is visible.
  for (const match of html.matchAll(/<([a-z][a-z0-9-]*)\b[^>]*?\sid="([^"]+)"[^>]*>/gi)) {
    const el = new Element(match[2], match[1]);
    const value = match[0].match(/\bvalue="([^"]*)"/);
    if (value) el.value = value[1];
    const classes = match[0].match(/\bclass="([^"]*)"/);
    if (classes) el.classList.add(...classes[1].split(/\s+/));
    if (match[1].toLowerCase() === 'select') {
      const rest = html.slice(match.index + match[0].length).split('</select>')[0];
      el.value = rest.match(/<option\b[^>]*\bvalue="([^"]*)"/)[1];
    }
    elements.set(el.id, el);
  }
  function element(id) {
    assert.ok(elements.has(id), `The app references a missing element: ${id}`);
    return elements.get(id);
  }
  const document = new Element('document');
  document.getElementById = element;
  document.querySelectorAll = () => [];
  document.querySelector = () => null;
  document.createElement = tag => new Element('', tag);
  document.documentElement = new Element('html'); document.body = new Element('body');
  document.hidden = false; document.hasFocus = () => focused;

  function makeStream(surface = 'window', width = sourceWidth, height = sourceHeight) {
    const track = new Element('track');
    track.readyState = 'live'; track.stopCount = 0;
    track.getSettings = () => ({ displaySurface: surface, width, height });
    track.stop = () => { track.stopCount++; track.readyState = 'ended'; };
    track.end = () => { track.readyState = 'ended'; track.fire('ended'); };
    return { width, height, track, getTracks: () => [track], getVideoTracks: () => [track] };
  }
  class MediaRecorder {
    static isTypeSupported(type) { return type === 'video/webm;codecs=vp9'; }
    constructor(stream, settings = {}) {
      this.stream = stream; this.settings = settings; this.state = 'inactive';
      this.mimeType = settings.mimeType || 'video/webm'; this.startCalls = []; this.stopCount = 0;
      recordings.push(this);
    }
    start(interval) { this.startCalls.push(interval); this.state = 'recording'; }
    emitData() { this.ondataavailable?.({ data: new Blob(['captured-video'], { type: this.mimeType }) }); }
    stop() {
      this.stopCount++; this.state = 'inactive';
      queueMicrotask(() => { this.emitData(); this.onstop?.(); });
    }
    stopSpontaneously() { this.state = 'inactive'; this.emitData(); this.onstop?.(); }
    fail() { this.onerror?.({ error: new Error('device failed') }); }
    failAfterInactivation() {
      // W3C fatal-error sequence: inactive -> error -> final data -> stop.
      this.state = 'inactive'; this.fail(); this.emitData(); this.onstop?.();
    }
  }
  const browser = new Element('window');
  const context = {
    document, console: { warn: (...args) => logs.push(args), error: (...args) => logs.push(args), log() {} },
    Blob, Uint8Array, Uint8ClampedArray, Uint32Array, Int32Array, ArrayBuffer,
    navigator: { mediaDevices: { getDisplayMedia: settings => { captureCalls.push(settings); return capture(settings); } } },
    MediaRecorder, performance: { now: () => clock },
    URL: { createObjectURL: () => `blob:test-${++objectId}`, revokeObjectURL: url => revoked.push(url) },
    setTimeout: (callback, delay = 0) => { timers.set(++timerId, { callback, due: clock + delay, interval: 0 }); return timerId; },
    clearTimeout: id => timers.delete(id),
    setInterval: (callback, delay) => { timers.set(++timerId, { callback, due: clock + delay, interval: delay }); return timerId; },
    clearInterval: id => timers.delete(id),
    addEventListener: browser.addEventListener.bind(browser),
    alert(message) { throw new Error(`Unexpected alert: ${message}`); }
  };
  context.window = context;
  vm.createContext(context);
  vm.runInContext(script, context, { filename: 'index.html' });
  // Awaiting the real MessageChannel is unrelated to capture/GIF correctness.
  context.recYield = async () => {};
  if (!options.realEncode) context.recEncode = async blob => {
    context.encodedBlob = blob;
    context.recOutSize = { w: context.recRegion.sw, h: context.recRegion.sh };
    context.recFrames = 1; context.recGifDurMs = context.recMeasuredDur * 1000;
    return new Blob(['GIF89a'], { type: 'image/gif' });
  };
  return {
    context, element, document, browser, makeStream, recordings, captureCalls, timers, revoked, draws, logs,
    setCapture(fn) { capture = fn; },
    setFocused(value) { focused = value; },
    async advance(ms) {
      const end = clock + ms;
      while (true) {
        const next = [...timers.entries()].filter(([, t]) => t.due <= end).sort((a, b) => a[1].due - b[1].due)[0];
        if (!next) break;
        const [id, timer] = next; clock = timer.due;
        if (timer.interval) timer.due += timer.interval; else timers.delete(id);
        timer.callback(); await settle();
      }
      clock = end; await settle();
    },
    point(x, y, extra = {}) {
      const r = context.recDisplayRect();
      return { clientX: r.box.left + r.x + x * r.scale, clientY: r.box.top + r.y + y * r.scale,
        pointerId: 7, button: 0, isPrimary: true, ...extra };
    }
  };
}

test('direct recording starts immediately after permission, at native resolution and HD bitrate', async () => {
  const app = makeEnvironment({ sourceWidth: 3840, sourceHeight: 2160 });
  app.element('recFullBtn').click(); await settle();
  assert.equal(app.context.recPhase, 'recording');
  assert.equal(app.recordings.length, 1);
  assert.deepEqual(app.recordings[0].startCalls, [250]);
  assert.equal(app.context.recOpts.width, 0);
  assert.equal(app.context.recOpts.fps, 20);
  assert.equal(app.context.recOpts.colors, 256);
  assert.deepEqual(plain(app.context.recRegion), { sx: 0, sy: 0, sw: 3840, sh: 2160 });
  assert.ok(app.recordings[0].settings.videoBitsPerSecond >= 60_000_000);
  assert.ok(app.recordings[0].settings.videoBitsPerSecond <= 80_000_000);
  assert.equal(app.captureCalls[0].video.width.ideal, 7680);
  assert.equal(app.captureCalls[0].audio, false);
  assert.equal(app.context.recStream.track.contentHint, 'detail');
  assert.equal(app.element('recWorkspace').classList.contains('show'), false);
  assert.equal(app.element('recHud').classList.contains('show'), true);
  // Only the stop limit is pending: there is no pre-recording countdown.
  assert.deepEqual([...app.timers.values()].filter(t => !t.interval).map(t => t.due), [180000]);
});

test('selection flow previews the chosen window, then one recording click starts capture', async () => {
  const app = makeEnvironment();
  app.element('recStartBtn').click(); await settle();
  assert.equal(app.context.recPhase, 'select');
  assert.equal(app.captureCalls[0].video.displaySurface, 'window');
  assert.equal(app.recordings.length, 0);
  assert.equal(app.element('recWorkspace').classList.contains('show'), true);
  assert.equal(app.element('recOverlay').classList.contains('live'), true);
  app.element('recActStart').click();
  assert.equal(app.context.recPhase, 'recording');
  assert.equal(app.recordings.length, 1);
});

test('capture requests cannot overlap, including programmatic repeated clicks', async () => {
  const pending = deferred(), app = makeEnvironment({ capture: () => pending.promise });
  const first = app.context.recCapture(false);
  await app.context.recCapture(true);
  app.element('recStartBtn').click();
  assert.equal(app.captureCalls.length, 1);
  assert.equal(app.context.recPhase, 'capture');
  pending.resolve(app.makeStream()); await first;
  assert.equal(app.context.recPhase, 'select');
});

test('cancelling a pending permission request stops its late stream', async () => {
  const pending = deferred(), app = makeEnvironment({ capture: () => pending.promise });
  const capture = app.context.recCapture(false);
  app.context.recCancel();
  const late = app.makeStream(); pending.resolve(late); await capture;
  assert.equal(late.track.stopCount, 1);
  assert.equal(app.context.recStream, null);
  assert.equal(app.context.recPhase, 'idle');
  assert.equal(app.element('recFullBtn').disabled, false);
});

test('old permission results cannot replace a newer capture session', async () => {
  const pending = deferred(), app = makeEnvironment({ capture: () => pending.promise });
  const previous = app.context.recCapture(false); app.context.recCancel();
  const current = app.makeStream('window', 1280, 720);
  app.setCapture(async () => current); await app.context.recCapture(false);
  const late = app.makeStream(); pending.resolve(late); await previous;
  assert.equal(app.context.recStream, current);
  assert.equal(current.track.stopCount, 0);
  assert.equal(late.track.stopCount, 1);
});

test('permission cancellation returns to a usable idle state without a second prompt', async () => {
  const app = makeEnvironment({ capture: async () => { const error = new Error('cancelled'); error.name = 'NotAllowedError'; throw error; } });
  await app.context.recCapture(false);
  assert.equal(app.captureCalls.length, 1);
  assert.equal(app.context.recPhase, 'idle');
  assert.equal(app.element('recStartBtn').disabled, false);
  assert.match(app.element('recStatus').textContent, /已取消共享/);
  app.setCapture(async () => app.makeStream()); await app.context.recCapture(false);
  assert.equal(app.context.recPhase, 'select');
});

test('contain mapping accounts for page position and horizontal letterboxing', () => {
  const app = makeEnvironment(), video = app.element('recSource');
  video.videoWidth = 1920; video.videoHeight = 1080;
  const r = app.context.recDisplayRect();
  assert.equal(r.x, 0); assert.equal(r.y, 75); assert.equal(r.w, 800); assert.equal(r.h, 450);
  assert.deepEqual(plain(app.context.recPoint({ clientX: 500, clientY: 500 }, r)), { x: 960, y: 540 });
  assert.deepEqual(plain(app.context.recPoint({ clientX: -1000, clientY: 5000 }, r)), { x: 0, y: 1080 });
});

test('contain mapping also handles portrait source and vertical letterboxing', () => {
  const app = makeEnvironment(), video = app.element('recSource');
  video.videoWidth = 600; video.videoHeight = 1200;
  const r = app.context.recDisplayRect();
  assert.equal(r.x, 250); assert.equal(r.y, 0); assert.equal(r.w, 300); assert.equal(r.h, 600);
  assert.deepEqual(plain(app.context.recPoint({ clientX: 500, clientY: 500 }, r)), { x: 300, y: 600 });
});

test('drawing in black bars is ignored; reverse dragging selects source pixels', async () => {
  const app = makeEnvironment(); await app.context.recCapture(false);
  const overlay = app.element('recOverlay'), previous = plain(app.context.recRegion);
  overlay.fire('pointerdown', { ...app.point(0, 0), clientY: overlay.box.top + 10 });
  assert.equal(app.context.recDrag, null); assert.deepEqual(plain(app.context.recRegion), previous);
  overlay.fire('pointerdown', app.point(900, 700));
  overlay.fire('pointermove', app.point(300, 200)); overlay.fire('pointerup', app.point(300, 200));
  assert.deepEqual(plain(app.context.recRegion), { sx: 300, sy: 200, sw: 600, sh: 500 });
  assert.equal(overlay.capturedPointer, 7);
  assert.equal(app.context.recDrag, null);
});

test('moving a selection outside the preview clamps it while preserving size', async () => {
  const app = makeEnvironment(); await app.context.recCapture(false);
  app.context.recRegion = { sx: 300, sy: 200, sw: 600, sh: 500 };
  app.element('recOverlay').fire('pointerdown', app.point(400, 300, { target: app.element('recSel') }));
  app.element('recOverlay').fire('pointermove', app.point(3000, -500));
  assert.deepEqual(plain(app.context.recRegion), { sx: 1320, sy: 0, sw: 600, sh: 500 });
  app.element('recOverlay').fire('lostpointercapture');
  assert.equal(app.context.recDrag, null);
});

test('all eight resize handles adjust the expected edges and stay in bounds', async t => {
  const expected = {
    nw: { sx: 250, sy: 150, sw: 550, sh: 450 }, n: { sx: 200, sy: 150, sw: 600, sh: 450 },
    ne: { sx: 200, sy: 150, sw: 650, sh: 450 }, e: { sx: 200, sy: 100, sw: 650, sh: 500 },
    se: { sx: 200, sy: 100, sw: 650, sh: 550 }, s: { sx: 200, sy: 100, sw: 600, sh: 550 },
    sw: { sx: 250, sy: 100, sw: 550, sh: 550 }, w: { sx: 250, sy: 100, sw: 550, sh: 500 }
  };
  for (const handle of Object.keys(expected)) await t.test(handle, async () => {
    const app = makeEnvironment(); await app.context.recCapture(false);
    app.context.recRegion = { sx: 200, sy: 100, sw: 600, sh: 500 };
    const target = { dataset: { handle }, closest: () => app.element('recSel') };
    app.element('recOverlay').fire('pointerdown', app.point(500, 400, { target }));
    app.element('recOverlay').fire('pointermove', app.point(550, 450));
    assert.deepEqual(plain(app.context.recRegion), expected[handle]);
    app.element('recOverlay').fire('pointercancel'); assert.equal(app.context.recDrag, null);
  });
});

test('resize cannot invert a selection or shrink it below two source pixels', async () => {
  const app = makeEnvironment(); await app.context.recCapture(false);
  app.context.recRegion = { sx: 200, sy: 100, sw: 600, sh: 500 };
  const target = { dataset: { handle: 'nw' }, closest: () => app.element('recSel') };
  app.element('recOverlay').fire('pointerdown', app.point(200, 100, { target }));
  app.element('recOverlay').fire('pointermove', app.point(1900, 1000));
  assert.deepEqual(plain(app.context.recRegion), { sx: 798, sy: 598, sw: 2, sh: 2 });
});

test('width and height inputs enforce source bounds and reject invalid values', async () => {
  const app = makeEnvironment(); await app.context.recCapture(false);
  app.context.recRegion = { sx: 1000, sy: 500, sw: 200, sh: 100 };
  const width = app.element('recRegionWidth'), height = app.element('recRegionHeight');
  width.value = '9999'; width.fire('change');
  height.value = '9999'; height.fire('change');
  assert.deepEqual(plain(app.context.recRegion), { sx: 0, sy: 0, sw: 1920, sh: 1080 });
  width.value = '-1'; width.fire('change'); height.value = ''; height.fire('change');
  assert.equal(app.context.recRegion.sw, 1920); assert.equal(app.context.recRegion.sh, 1080);
  assert.equal(Number(width.value), 1920); assert.equal(Number(height.value), 1080);
});

test('source resize clamps region and preview resize preserves source coordinates', async () => {
  const app = makeEnvironment(); await app.context.recCapture(false);
  app.context.recRegion = { sx: 1000, sy: 500, sw: 800, sh: 500 };
  app.element('recOverlay').box = { left: 50, top: 30, width: 600, height: 300 };
  app.context.recRenderSelection();
  assert.deepEqual(plain(app.context.recRegion), { sx: 1000, sy: 500, sw: 800, sh: 500 });
  app.element('recSource').videoWidth = 1280; app.element('recSource').videoHeight = 720;
  app.element('recSource').fire('resize');
  assert.deepEqual(plain(app.context.recRegion), { sx: 480, sy: 220, sw: 800, sh: 500 });
});

test('monitor snapshot refresh only happens after leaving and does not take focus', async () => {
  const app = makeEnvironment({ surface: 'monitor' }); await app.context.recCapture(false);
  assert.equal(app.context.recAwaitScene, true);
  assert.equal(app.element('recOverlay').classList.contains('live'), false);
  const before = app.draws.length;
  app.browser.fire('blur'); await app.advance(1300);
  assert.equal(app.draws.length, before, 'focused page must not photograph itself');
  app.setFocused(false); app.browser.fire('blur'); await app.advance(1300);
  assert.equal(app.draws.length, before + 1);
  assert.equal(app.context.recAwaitScene, false);
  app.setFocused(true); app.document.fire('visibilitychange'); await app.advance(2000);
  assert.equal(app.draws.length, before + 1, 'returning must retain the target snapshot');
});

test('normal stop saves final media chunk, cleans capture and allows another recording', async () => {
  const app = makeEnvironment(); await app.context.recCapture(true);
  const stream = app.context.recStream; await app.advance(1250);
  app.element('recHudStop').click(); await settle();
  assert.equal(app.context.recPhase, 'idle'); assert.equal(app.context.recRunning, false);
  assert.equal(app.context.recMeasuredDur, 1.25); assert.ok(app.context.encodedBlob.size > 0);
  assert.equal(stream.track.stopCount, 1); assert.equal(app.timers.size, 0);
  assert.equal(app.element('recHud').classList.contains('show'), false);
  assert.equal(app.element('recResult').style.display, 'block');
  assert.equal(app.element('recFullBtn').disabled, false);
  await app.context.recCapture(true); assert.equal(app.recordings.length, 2);
});

for (const event of ['source-ended', 'recorder-stop', 'recorder-error', 'fatal-error-final-data']) {
  test(`${event} finalizes the recording once and returns to idle`, async () => {
    const app = makeEnvironment(); await app.context.recCapture(true);
    const stream = app.context.recStream, recorder = app.recordings[0]; await app.advance(500);
    if (event === 'source-ended') stream.track.end();
    else if (event === 'recorder-stop') recorder.stopSpontaneously();
    else if (event === 'recorder-error') recorder.fail();
    else recorder.failAfterInactivation();
    await settle();
    assert.equal(app.context.recPhase, 'idle'); assert.equal(app.context.recRunning, false);
    assert.equal(app.context.recMeasuredDur, .5); assert.equal(app.context.recStopHandled, true);
    assert.ok(app.context.encodedBlob?.size > 0, 'The final dataavailable chunk must be included before encoding');
    assert.equal(app.timers.size, 0); assert.equal(app.context.recStream, null);
    assert.ok(recorder.stopCount <= 1);
  });
}

test('ending sharing during selection cancels without recording', async () => {
  const app = makeEnvironment(); await app.context.recCapture(false);
  app.context.recStream.track.end();
  assert.equal(app.context.recPhase, 'idle'); assert.equal(app.recordings.length, 0);
  assert.equal(app.element('recWorkspace').classList.contains('show'), false);
});

test('frame delays preserve cumulative duration at 30fps instead of speeding up playback', () => {
  const app = makeEnvironment();
  for (const count of [30, 300, 1800]) {
    const delays = Array.from({ length: count }, (_, i) => app.context.recFrameDelay(i, 1 / 30));
    assert.equal(delays.reduce((sum, delay) => sum + delay, 0), Math.round(count / 30 * 1000));
    assert.deepEqual([...new Set(delays)].sort(), [30, 40]);
  }
  assert.equal(app.context.recFrameDelay(0, 1 / 20), 50);
});

test('real GIF encoding crops native pixels and produces parseable frames and correct timing', async () => {
  const app = makeEnvironment({ realEncode: true, decodeWidth: 8, decodeHeight: 6 });
  app.context.recOpts = { fps: 30, width: 0, colors: 256, sourceWidth: 8, sourceHeight: 6 };
  app.context.recRegion = { sx: 2, sy: 1, sw: 4, sh: 4 }; app.context.recMeasuredDur = 1;
  const blob = await app.context.recEncode(new Blob(['mock-video']));
  assert.equal(blob.type, 'image/gif');
  const bytes = await blob.arrayBuffer();
  assert.equal(Buffer.from(bytes).subarray(0, 6).toString(), 'GIF89a');
  const parsed = app.context.parseGIF(bytes), frames = app.context.decompressFrames(parsed, true);
  assert.equal(parsed.lsd.width, 4); assert.equal(parsed.lsd.height, 4);
  assert.equal(frames.length, 30); assert.equal(frames.reduce((sum, frame) => sum + frame.delay, 0), 1000);
  assert.equal(frames[0].patch.length, 4 * 4 * 4);
  assert.deepEqual([...frames[0].patch.slice(0, 8)], [240, 32, 96, 255, 255, 255, 255, 255]);
  assert.deepEqual(app.draws[0].slice(1), [2, 1, 4, 4, 0, 0, 4, 4]);
  assert.deepEqual(plain(app.context.recOutSize), { w: 4, h: 4 });
  assert.deepEqual(app.revoked, ['blob:test-1']); assert.equal(app.timers.size, 0);
});

test('encoding scales the selected region with actual decoded source dimensions', async () => {
  const app = makeEnvironment({ realEncode: true, decodeWidth: 16, decodeHeight: 12 });
  app.context.recOpts = { fps: 20, width: 4, colors: 256, sourceWidth: 8, sourceHeight: 6 };
  app.context.recRegion = { sx: 2, sy: 1, sw: 4, sh: 4 }; app.context.recMeasuredDur = .1;
  await app.context.recEncode(new Blob(['mock-video']));
  assert.deepEqual(app.draws[0].slice(1), [4, 2, 8, 8, 0, 0, 4, 4]);
  assert.deepEqual(plain(app.context.recOutSize), { w: 4, h: 4 });
});

test('a decode failure releases its temporary URL and reports the failure', async () => {
  const app = makeEnvironment({ realEncode: true, decodeError: true });
  await assert.rejects(app.context.recEncode(new Blob(['bad-video'])), /无法解析录制视频/);
  assert.deepEqual(app.revoked, ['blob:test-1']); assert.equal(app.timers.size, 0);
});

test('replacing a GIF result releases the previous preview URL', () => {
  const app = makeEnvironment(); app.context.recOutSize = { w: 640, h: 480 };
  app.context.recShowResult(new Blob(['first'])); app.context.recShowResult(new Blob(['second']));
  assert.deepEqual(app.revoked, ['blob:test-1']);
  assert.equal(app.element('recDownload').href, 'blob:test-2');
});
