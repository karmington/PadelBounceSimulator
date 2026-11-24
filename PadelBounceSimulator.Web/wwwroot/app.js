// Browser front end for the padel bounce simulator: a canvas port of the desktop app's
// SimulatorForm. Physics runs in C# (BallSimulation + Box2D.NET) compiled to WebAssembly;
// see SimulationExports.cs for the functions called here.
import { dotnet } from './_framework/dotnet.js';

let Sim;
try {
  const { getAssemblyExports, getConfig } = await dotnet.create();
  Sim = (await getAssemblyExports(getConfig().mainAssemblyName)).PadelBounceSimulator.SimulationExports;
} catch (err) {
  document.getElementById('loading').textContent =
    `The physics engine couldn't start in this browser (${err?.message ?? err}). Try a current Chrome, Edge, Firefox or Safari.`;
  throw err;
}
const [COURT_LENGTH, NET_X, NET_HEIGHT, GLASS_HEIGHT, BALL_RADIUS] = Sim.GetCourt();

// ---- Constants (same values as SimulatorForm) ----

// Layout (CSS pixels). The whole court is scaled to fit the window; see updateLayout.
const HUD_HEIGHT = 125;
const GROUND_RULER_HEIGHT = 34;
const SIDE_MARGIN = 50;
const VIEW_HEIGHT_METERS = 4;
const CORNER_INSET_METERS = 1;
const INSET_MARGIN = 8;

const HUD_FONT = '13px Consolas, "Courier New", monospace';
const HUD_FONT_HEIGHT = 15;
const HUD_LINE = HUD_FONT_HEIGHT + 2;
const SMALL_FONT = '10px Consolas, "Courier New", monospace';
const SMALL_FONT_HEIGHT = 10;

const TIME_SCALES = [1, 0.5, 0.25, 0.1];
const MAX_TRAIL = 8000;
const PATH_DOT_SPACING = 0.1;
const PATH_DOT_RADIUS = 1.6;

const GROUND_COLOR = [0, 128, 0];      // Green
const GLASS_COLOR = [30, 144, 255];    // DodgerBlue
const NET_COLOR = [211, 211, 211];     // LightGray
const ORANGE = 'rgb(255,165,0)';
const CYAN = 'rgb(0,255,255)';
const GRAY = 'rgb(128,128,128)';

const ARROW_SECONDS = 0.1; // 1 m of launch arrow = 10 m/s
const GRAB_RADIUS = 15, TOUCH_GRAB_RADIUS = 28;
const MIN_BALL_DRAW_RADIUS = 3;
const MAX_SPIN_RPM = 3000;
const SPIN_STEP_RPM = 250;
const MAX_SPIN_ARC_DEGREES = 300;
const MIN_BOUNCE_SPEED_FOR_MARKER = 0.5;
const CONTACT_ARROW_RADIUS = 24;
const KEY_MOVE_STEP = 0.1;
const MIN_LAUNCH_SPEED = 1, MAX_LAUNCH_SPEED = 40;
const REST_SPEED = 0.05;
const REST_TIME_BEFORE_RESET = 1;
const MAX_BOUNCES = 4;
const SURFACE_NAMES = ['ground', 'glass', 'net'];
const LAST_PRESET_KEY = 'padelBounceSimulator.lastLaunch';

const DEG = Math.PI / 180;

// ---- State ----

const canvas = document.getElementById('court');
const ctx = canvas.getContext('2d');
const presetBar = document.getElementById('presetBar');
const presetBox = document.getElementById('presetBox');
const copyButton = document.getElementById('copyPreset');
const setButton = document.getElementById('setPreset');

let viewW = 0, viewH = 0;
let pixelsPerMeter = 1, originX = 0, groundY = 0, insetSize = 0;

let flying = false;
let paused = false;
let airEffects = true;
let timeScaleIndex = 0;
let dragTarget = 'none';       // 'none' | 'ball' | 'arrow'
let hoverAimButton = 'none';   // 'none' | 'launch' | 'ccw' | 'cw'
let restTimer = 0;
let showFinalBall = false;
let wheelAccumulator = 0;

let launchX = 2, launchY = 1, launchSpeed = 22, launchAngle = 4, launchSpinRpm = -1500;

let ball = { x: 0, y: 0, vx: 0, vy: 0, angle: 0, omega: 0 };
let bounces = [];
const trail = [];
const pathDots = [];
let lastPathPoint = { x: 0, y: 0 };
let distanceSinceDot = 0;

// ---- Helpers ----

const clamp = (v, lo, hi) => Math.min(Math.max(v, lo), hi);
const rgb = (c, a = 1) => `rgba(${c[0]},${c[1]},${c[2]},${a})`;
const fmt0 = v => { const s = Math.round(v).toString(); return s === '-0' ? '0' : s; };
const fmt1 = v => { const s = (Math.round(v * 10) / 10).toString(); return s === '-0' ? '0' : s; };

function toScreen(x, y) { return { x: originX + x * pixelsPerMeter, y: groundY - y * pixelsPerMeter }; }
function toWorld(px, py) { return { x: (px - originX) / pixelsPerMeter, y: (groundY - py) / pixelsPerMeter }; }
function ballDrawRadius() { return Math.max(BALL_RADIUS * pixelsPerMeter, MIN_BALL_DRAW_RADIUS); }
function arrowPixelsPerMps() { return ARROW_SECONDS * pixelsPerMeter; }
function surfaceColor(s) { return s === 0 ? GROUND_COLOR : s === 1 ? GLASS_COLOR : NET_COLOR; }
function spinColor(rpm) { return rpm > 0.5 ? ORANGE : rpm < -0.5 ? CYAN : GRAY; }

function normalizeAngle(d) {
  d %= 360;
  if (d > 180) d -= 360;
  if (d <= -180) d += 360;
  return d;
}

/** Converts angular velocity to rpm where positive means topspin relative to the travel direction. */
function omegaToRpm(omega, vx) {
  const rpm = omega * 60 / (2 * Math.PI);
  return vx >= 0 ? -rpm : rpm;
}

function spinLabel(rpm) {
  return rpm > 0.5 ? `${fmt0(rpm)} rpm topspin` : rpm < -0.5 ? `${fmt0(-rpm)} rpm backspin` : 'none';
}

/** Same hue at full brightness with a little white mixed in, e.g. green (0,128,0) -> (51,255,51). */
function brighten(c) {
  const scale = 255 / Math.max(1, ...c);
  return c.map(v => Math.min(255, Math.floor(v * scale * 0.8 + 255 * 0.2)));
}

// ---- Simulation glue ----

function refreshBall() {
  const s = Sim.GetState();
  ball = { x: s[0], y: s[1], vx: s[2], vy: s[3], angle: s[4], omega: s[5] };
}

function refreshBounces() {
  const b = Sim.GetBounces();
  bounces = [];
  for (let i = 0; i < b.length; i += 9) {
    bounces.push({
      surface: b[i], cx: b[i + 1], cy: b[i + 2],
      vinX: b[i + 3], vinY: b[i + 4], spinIn: b[i + 5],
      voutX: b[i + 6], voutY: b[i + 7], spinOut: b[i + 8],
    });
  }
}

/**
 * Sign of the launch angular velocity (counter-clockwise positive). Topspin means the top of the
 * ball moves forward: clockwise when travelling right, counter-clockwise when travelling left.
 */
function launchAngularVelocitySign() {
  const travellingRight = Math.cos(launchAngle * DEG) >= 0;
  const topspin = launchSpinRpm > 0;
  return travellingRight === topspin ? -1 : 1;
}

function launch() {
  const omega = launchAngularVelocitySign() * Math.abs(launchSpinRpm) * 2 * Math.PI / 60;
  Sim.Launch(launchX, launchY, launchSpeed, launchAngle, omega);
  refreshBall();
  bounces = [];
  trail.length = 0;
  pathDots.length = 0;
  pathDots.push({ x: launchX, y: launchY });
  lastPathPoint = { x: launchX, y: launchY };
  distanceSinceDot = 0;
  showFinalBall = false;
  restTimer = 0;
  dragTarget = 'none';
  hoverAimButton = 'none';
  flying = true;
}

/** Back to aiming. The previous trail stays visible for comparison until the next launch. */
function resetToLaunchPosition() { flying = false; }

function addTrailPoint(x, y) {
  addPathDots(x, y);
  if (trail.length > 0) {
    const l = trail[trail.length - 1];
    const dx = x - l.x, dy = y - l.y;
    if (dx * dx + dy * dy < 0.002 * 0.002) return; // ball hasn't moved a visible amount
  }
  trail.push({ x, y });
}

/** Walks the path segment to (x, y), dropping a dot every PATH_DOT_SPACING of travel. */
function addPathDots(x, y) {
  const px = lastPathPoint.x, py = lastPathPoint.y;
  const dx = x - px, dy = y - py;
  const segment = Math.sqrt(dx * dx + dy * dy);
  let travelled = 0;
  while (distanceSinceDot + (segment - travelled) >= PATH_DOT_SPACING) {
    travelled += PATH_DOT_SPACING - distanceSinceDot;
    const t = travelled / segment;
    pathDots.push({ x: px + dx * t, y: py + dy * t });
    distanceSinceDot = 0;
  }
  distanceSinceDot += segment - travelled;
  lastPathPoint = { x, y };
}

function isOffscreen() {
  const p = toScreen(ball.x, ball.y);
  const r = ballDrawRadius();
  // Above the top is not offscreen: gravity brings the ball back.
  return p.x < -r || p.x > viewW + r || p.y > viewH + r;
}

function hasComeToRest(simDt) {
  restTimer = ball.vx * ball.vx + ball.vy * ball.vy < REST_SPEED * REST_SPEED ? restTimer + simDt : 0;
  return restTimer > REST_TIME_BEFORE_RESET;
}

let lastFrameTime = performance.now();

function frame(now) {
  const dt = Math.min((now - lastFrameTime) / 1000, 0.25);
  lastFrameTime = now;

  if (flying && !paused) {
    const simDt = dt * TIME_SCALES[timeScaleIndex];
    const result = Sim.Advance(simDt, MAX_BOUNCES); // [running, x0, y0, x1, y1, ...]
    for (let i = 1; i < result.length; i += 2) addTrailPoint(result[i], result[i + 1]);
    if (trail.length > MAX_TRAIL) trail.splice(0, trail.length - MAX_TRAIL);
    refreshBall();
    refreshBounces();

    if (result[0] === 0) {
      resetToLaunchPosition();
      showFinalBall = true; // leave the ball visible where it stopped
    } else if (isOffscreen() || hasComeToRest(simDt)) {
      resetToLaunchPosition();
    }
  }
  draw();
  requestAnimationFrame(frame);
}

// ---- Layout ----

function updateLayout() {
  const dpr = window.devicePixelRatio || 1;
  viewW = Math.max(window.innerWidth, 1);
  viewH = Math.max(window.innerHeight, 1);
  canvas.width = Math.round(viewW * dpr);
  canvas.height = Math.round(viewH * dpr);
  canvas.style.width = `${viewW}px`;
  canvas.style.height = `${viewH}px`;
  ctx.setTransform(dpr, 0, 0, dpr, 0, 0);

  insetSize = Math.floor(viewH / 3);
  const topReserved = Math.max(HUD_HEIGHT, insetSize + 2 * INSET_MARGIN);
  const fitWidth = (viewW - 2 * SIDE_MARGIN) / COURT_LENGTH;
  const fitHeight = (viewH - topReserved - GROUND_RULER_HEIGHT) / VIEW_HEIGHT_METERS;
  pixelsPerMeter = Math.max(Math.min(fitWidth, fitHeight), 1);
  originX = (viewW - COURT_LENGTH * pixelsPerMeter) / 2;
  groundY = viewH - GROUND_RULER_HEIGHT;

  // Preset controls sit under the HUD text, between the corner insets.
  const x = INSET_MARGIN + insetSize + 12;
  presetBar.style.left = `${x}px`;
  presetBar.style.top = `${8 + 4 * HUD_LINE + 4}px`;
  const room = viewW - 2 * x - 2 * (80 + 8);
  presetBox.style.width = `${clamp(room, 140, 420)}px`;
}

// ---- Launch presets (JSON) ----

/** Moves the launch point, keeping the ball on the court, above the ground and on screen. */
function setLaunchPosition(x, y) {
  const r = BALL_RADIUS;
  const top = groundY / pixelsPerMeter - r;
  launchX = clamp(x, r, COURT_LENGTH - r);
  launchY = clamp(y, r, Math.max(top, r));
}

function currentPresetJson() {
  return JSON.stringify({
    x: Math.round(launchX * 1000) / 1000,
    y: Math.round(launchY * 1000) / 1000,
    speed: launchSpeed, angle: launchAngle, spinRpm: launchSpinRpm,
  });
}

/** Parses JSON like {"x":2,"y":1,"speed":22,"angle":4,"spinRpm":-1500}; fields are optional, names case-insensitive. */
function parsePreset(text) {
  let obj;
  try { obj = JSON.parse(text); } catch { return null; }
  if (obj === null || typeof obj !== 'object' || Array.isArray(obj)) return null;
  const preset = {};
  for (const [key, value] of Object.entries(obj)) {
    const k = key.toLowerCase();
    if (!['x', 'y', 'speed', 'angle', 'spinrpm'].includes(k) || value === null) continue;
    if (typeof value !== 'number' || !isFinite(value)) return null;
    preset[k] = value;
  }
  return Object.keys(preset).length > 0 ? preset : null;
}

/** Tints the box green (valid) or red (invalid) and returns the preset if valid. */
function updatePresetBoxValidity() {
  const text = presetBox.value.trim();
  presetBox.classList.remove('valid', 'invalid');
  if (text.length === 0) return null;
  const preset = parsePreset(text);
  presetBox.classList.add(preset ? 'valid' : 'invalid');
  return preset;
}

function applyPreset(p) {
  setLaunchPosition(p.x ?? launchX, p.y ?? launchY);
  if (p.speed !== undefined) launchSpeed = clamp(p.speed, MIN_LAUNCH_SPEED, MAX_LAUNCH_SPEED);
  if (p.angle !== undefined) launchAngle = normalizeAngle(p.angle);
  if (p.spinrpm !== undefined) launchSpinRpm = clamp(p.spinrpm, -MAX_SPIN_RPM, MAX_SPIN_RPM);
  resetToLaunchPosition();
}

function saveLastPreset() {
  try { localStorage.setItem(LAST_PRESET_KEY, presetBox.value.trim()); } catch { /* storage unavailable */ }
}

/** On startup, applies the last Set or pasted preset (if any) and shows it in the box. */
function loadLastPreset() {
  let json = null;
  try { json = localStorage.getItem(LAST_PRESET_KEY); } catch { /* storage unavailable */ }
  if (!json) return;
  presetBox.value = json;
  const preset = updatePresetBoxValidity();
  if (preset) applyPreset(preset);
}

let copyResetTimer = 0;
copyButton.addEventListener('click', async () => {
  const json = currentPresetJson();
  presetBox.value = json; // it's the current launch already, so don't re-apply it
  updatePresetBoxValidity();
  copyButton.blur();
  try {
    await navigator.clipboard.writeText(json);
    copyButton.textContent = 'Copied!';
  } catch {
    // Clipboard blocked: select the JSON in the box so it can be copied by hand.
    presetBox.focus();
    presetBox.select();
    copyButton.textContent = 'Selected';
  }
  clearTimeout(copyResetTimer);
  copyResetTimer = setTimeout(() => { copyButton.textContent = 'Copy'; }, 1500);
});

function setFromBox() {
  const preset = updatePresetBoxValidity();
  if (preset) {
    applyPreset(preset);
    saveLastPreset();
  }
  presetBox.blur();
}

setButton.addEventListener('click', () => { setFromBox(); setButton.blur(); });
presetBox.addEventListener('input', updatePresetBoxValidity); // typing only tints; Set or Enter applies
presetBox.addEventListener('keydown', e => {
  if (e.key === 'Enter') { e.preventDefault(); setFromBox(); }
  e.stopPropagation(); // keys typed in the box are not simulator shortcuts
});
// A paste is applied straight away if valid, then the box is left as if Enter was pressed.
presetBox.addEventListener('paste', () => setTimeout(() => {
  const preset = updatePresetBoxValidity();
  if (preset) {
    applyPreset(preset);
    saveLastPreset();
    presetBox.blur();
  }
}, 0));

// ---- Keyboard ----

window.addEventListener('keydown', e => {
  if (e.ctrlKey || e.altKey || e.metaKey || e.shiftKey || document.activeElement === presetBox) return;
  switch (e.code) {
    case 'Space': launch(); break;
    case 'KeyR': resetToLaunchPosition(); break;
    case 'KeyW': setLaunchPosition(launchX, launchY + KEY_MOVE_STEP); break;
    case 'KeyS': setLaunchPosition(launchX, launchY - KEY_MOVE_STEP); break;
    case 'KeyA': setLaunchPosition(launchX - KEY_MOVE_STEP, launchY); break;
    case 'KeyD': setLaunchPosition(launchX + KEY_MOVE_STEP, launchY); break;
    case 'ArrowUp': launchSpeed = Math.min(launchSpeed + 1, MAX_LAUNCH_SPEED); break;
    case 'ArrowDown': launchSpeed = Math.max(launchSpeed - 1, MIN_LAUNCH_SPEED); break;
    // Left turns the arrow counter-clockwise (aims higher), Right clockwise (aims lower).
    case 'ArrowLeft': launchAngle = normalizeAngle(launchAngle + 1); break;
    case 'ArrowRight': launchAngle = normalizeAngle(launchAngle - 1); break;
    case 'KeyE': launchSpinRpm = Math.min(launchSpinRpm + SPIN_STEP_RPM, MAX_SPIN_RPM); break;
    case 'KeyQ': launchSpinRpm = Math.max(launchSpinRpm - SPIN_STEP_RPM, -MAX_SPIN_RPM); break;
    case 'KeyM': airEffects = !airEffects; Sim.SetAirEffects(airEffects); break;
    case 'KeyT': timeScaleIndex = (timeScaleIndex + 1) % TIME_SCALES.length; break;
    case 'KeyP': paused = !paused; break;
    default: return;
  }
  e.preventDefault(); // no page scrolling from Space and the arrow keys
});

// ---- Pointer: drag the ball to move the launch position, or the arrowhead to set speed and angle ----

function launchArrowTip() {
  const c = toScreen(launchX, launchY);
  const a = launchAngle * DEG;
  const len = launchSpeed * arrowPixelsPerMps();
  return { x: c.x + len * Math.cos(a), y: c.y - len * Math.sin(a) };
}

function distanceSquared(a, b) { const dx = a.x - b.x, dy = a.y - b.y; return dx * dx + dy * dy; }

function hitTest(p, grabRadius) {
  if (flying) return 'none';
  const grab = grabRadius * grabRadius;
  const toBall = distanceSquared(p, toScreen(launchX, launchY));
  const toTip = distanceSquared(p, launchArrowTip());
  if (toTip <= grab && toTip <= toBall) return 'arrow'; // at low speeds the two overlap; pick the closer
  return toBall <= grab ? 'ball' : 'none';
}

/** Small play button above the launch ball's rpm label; clicking it launches (same as Space). */
function launchButtonRect() {
  const width = 26, height = 18, gap = 4, labelClearance = 18;
  const c = toScreen(launchX, launchY);
  const bottom = c.y - labelClearance - HUD_FONT_HEIGHT - gap;
  return { x: c.x - width / 2, y: bottom - height, w: width, h: height };
}

/** The play button with a spin button either side: counter-clockwise on the left, clockwise on the right. */
function aimButtonRect(button) {
  const r = launchButtonRect();
  const gap = 4;
  if (button === 'ccw') r.x -= r.w + gap;
  if (button === 'cw') r.x += r.w + gap;
  return r;
}

function hitAimButton(p) {
  if (flying) return 'none';
  for (const b of ['launch', 'ccw', 'cw']) {
    const r = aimButtonRect(b);
    if (p.x >= r.x && p.x < r.x + r.w && p.y >= r.y && p.y < r.y + r.h) return b;
  }
  return 'none';
}

/** rpm change (topspin positive) for a spin button: clockwise is topspin for a ball travelling right. */
function spinStepRpmFor(button) {
  const travellingRight = Math.cos(launchAngle * DEG) >= 0;
  return (button === 'cw') === travellingRight ? SPIN_STEP_RPM : -SPIN_STEP_RPM;
}

function pressAimButton(button) {
  if (button === 'launch') launch();
  else launchSpinRpm = clamp(launchSpinRpm + spinStepRpmFor(button), -MAX_SPIN_RPM, MAX_SPIN_RPM);
}

const pointerPos = e => ({ x: e.offsetX, y: e.offsetY });
const grabRadiusFor = e => (e.pointerType === 'touch' ? TOUCH_GRAB_RADIUS : GRAB_RADIUS);

canvas.addEventListener('pointerdown', e => {
  presetBox.blur(); // clicking the court gives the keyboard back to the simulator
  if (e.button !== 0) return;
  const p = pointerPos(e);
  const aim = hitAimButton(p);
  if (aim !== 'none') {
    pressAimButton(aim);
    return;
  }
  dragTarget = hitTest(p, grabRadiusFor(e));
  if (dragTarget !== 'none') canvas.setPointerCapture(e.pointerId);
});

canvas.addEventListener('pointermove', e => {
  const p = pointerPos(e);
  if (dragTarget === 'ball') {
    const w = toWorld(p.x, p.y);
    setLaunchPosition(w.x, w.y);
  } else if (dragTarget === 'arrow') {
    const c = toScreen(launchX, launchY);
    const dx = p.x - c.x, dy = c.y - p.y; // screen y is down, world y is up
    const speed = Math.sqrt(dx * dx + dy * dy) / arrowPixelsPerMps();
    // Snap to 0.5 m/s and 1 degree so values are easy to repeat.
    launchSpeed = clamp(Math.round(speed * 2) / 2, MIN_LAUNCH_SPEED, MAX_LAUNCH_SPEED);
    launchAngle = normalizeAngle(Math.round(Math.atan2(dy, dx) / DEG));
  }

  hoverAimButton = dragTarget === 'none' ? hitAimButton(p) : 'none';
  const hover = dragTarget !== 'none' ? dragTarget : hitTest(p, grabRadiusFor(e));
  canvas.style.cursor = hoverAimButton !== 'none' ? 'pointer'
    : hover === 'ball' ? 'move' : hover === 'arrow' ? 'crosshair' : 'default';
});

const endDrag = () => { dragTarget = 'none'; };
canvas.addEventListener('pointerup', endDrag);
canvas.addEventListener('pointercancel', endDrag);

/** Wheel up = toward topspin, wheel down = toward backspin, one SPIN_STEP_RPM per notch. */
canvas.addEventListener('wheel', e => {
  e.preventDefault();
  let delta = -e.deltaY;
  if (e.deltaMode === 1) delta *= 40;       // lines
  else if (e.deltaMode === 2) delta *= 800; // pages
  let steps;
  if (Math.abs(delta) >= 50) {
    steps = Math.sign(delta); // a mouse wheel notch
    wheelAccumulator = 0;
  } else {
    wheelAccumulator += delta; // touchpads send small deltas; accumulate to a whole step
    steps = Math.trunc(wheelAccumulator / 100);
    wheelAccumulator -= steps * 100;
  }
  if (steps !== 0) launchSpinRpm = clamp(launchSpinRpm + steps * SPIN_STEP_RPM, -MAX_SPIN_RPM, MAX_SPIN_RPM);
}, { passive: false });

// ---- Drawing primitives ----

function line(x1, y1, x2, y2, color, width) {
  ctx.strokeStyle = color;
  ctx.lineWidth = width;
  ctx.beginPath();
  ctx.moveTo(x1, y1);
  ctx.lineTo(x2, y2);
  ctx.stroke();
}

function fillCircle(x, y, r, color) {
  ctx.fillStyle = color;
  ctx.beginPath();
  ctx.arc(x, y, r, 0, 2 * Math.PI);
  ctx.fill();
}

/** Filled arrowhead with its tip at (x, y), pointing along the unit vector (dx, dy). */
function arrowHead(x, y, dx, dy, width, length, color) {
  const bx = x - dx * length, by = y - dy * length;
  const px = -dy * width / 2, py = dx * width / 2;
  ctx.fillStyle = color;
  ctx.beginPath();
  ctx.moveTo(x, y);
  ctx.lineTo(bx + px, by + py);
  ctx.lineTo(bx - px, by - py);
  ctx.closePath();
  ctx.fill();
}

/**
 * Arc with an arrowhead at its end. Angles in degrees, clockwise from +x on screen (270 = up);
 * a positive sweep runs clockwise.
 */
function arcArrow(cx, cy, r, startDeg, sweepDeg, color, width, capW, capH) {
  const a0 = startDeg * DEG, a1 = (startDeg + sweepDeg) * DEG;
  ctx.strokeStyle = color;
  ctx.lineWidth = width;
  ctx.beginPath();
  ctx.arc(cx, cy, r, a0, a1, sweepDeg < 0);
  ctx.stroke();
  const s = sweepDeg > 0 ? 1 : -1;
  arrowHead(cx + r * Math.cos(a1), cy + r * Math.sin(a1), -Math.sin(a1) * s, Math.cos(a1) * s,
    capW * width, capH * width, color);
}

function text(str, x, y, font, color) {
  ctx.font = font;
  ctx.fillStyle = color;
  ctx.textBaseline = 'top';
  ctx.fillText(str, x, y);
}

function textWidth(str, font) {
  ctx.font = font;
  return ctx.measureText(str).width;
}

// ---- Rendering ----

function draw() {
  ctx.clearRect(0, 0, viewW, viewH);
  ctx.fillStyle = '#000';
  ctx.fillRect(0, 0, viewW, viewH);
  ctx.lineCap = 'butt';

  drawCourt();
  drawRulers();
  drawTrail();
  drawContacts();
  drawBalls(true);

  drawCornerInset(INSET_MARGIN, 0, 'Left corner');
  drawCornerInset(viewW - INSET_MARGIN - insetSize, COURT_LENGTH - CORNER_INSET_METERS, 'Right corner');

  drawHud();
}

function drawCourt() {
  line(0, groundY, viewW, groundY, rgb(GROUND_COLOR), 3);
  for (const x of [0, COURT_LENGTH]) {
    const top = toScreen(x, GLASS_HEIGHT);
    line(top.x, groundY, top.x, top.y, rgb(GLASS_COLOR), 3);
  }
  const netTop = toScreen(NET_X, NET_HEIGHT);
  line(netTop.x, groundY, netTop.x, netTop.y, rgb(NET_COLOR), 2);
}

/** Ruler tick style for the 10 cm / 50 cm / 1 m marks. */
function rulerTick(color, tenths) {
  return tenths % 10 === 0 ? { color: rgb(color), width: 2.5, len: 12 }
    : tenths % 5 === 0 ? { color: rgb(color), width: 1.5, len: 8 }
      : { color: rgb(color, 160 / 255), width: 1, len: 4 };
}

/**
 * Ticks every 10 cm (when there's room), longer at 50 cm, longest with a label at each metre.
 * Ground ruler: each half measured from its own glass. Glass rulers: height above the ground.
 */
function drawRulers() {
  const lineOffset = 2;
  const showSmallTicks = 0.1 * pixelsPerMeter >= 3;

  const halfTicks = Math.round(NET_X * 10);
  const top = groundY + lineOffset;
  for (let i = 0; i <= halfTicks; i++) {
    if (i % 5 !== 0 && !showSmallTicks) continue;
    const t = rulerTick(GROUND_COLOR, i);
    const d = i * 0.1;
    for (const xWorld of [d, COURT_LENGTH - d]) {
      if (i === halfTicks && xWorld !== d) continue; // the net tick is shared by both halves
      const x = toScreen(xWorld, 0).x;
      line(x, top, x, top + t.len, t.color, t.width);
      if (i % 10 === 0 && i > 0) {
        const label = `${i / 10} m`;
        text(label, x - textWidth(label, HUD_FONT) / 2, top + t.len + 1, HUD_FONT, rgb(GROUND_COLOR));
      }
    }
  }

  const glassTicks = Math.round(GLASS_HEIGHT * 10);
  for (const side of [-1, 1]) { // -1 = left glass (ruler extends left), +1 = right glass
    const glassX = toScreen(side < 0 ? 0 : COURT_LENGTH, 0).x;
    for (let i = 0; i <= glassTicks; i++) {
      if (i % 5 !== 0 && !showSmallTicks) continue;
      const y = groundY - i * 0.1 * pixelsPerMeter;
      const t = rulerTick(GLASS_COLOR, i);
      const start = glassX + side * lineOffset;
      const end = start + side * t.len;
      line(start, y, end, y, t.color, t.width);
      if (i % 10 === 0 && i > 0) {
        const label = `${i / 10} m`;
        const w = textWidth(label, HUD_FONT);
        const lx = side > 0 ? end + 2 : end - 2 - w;
        text(label, lx, y - HUD_FONT_HEIGHT / 2, HUD_FONT, rgb(GLASS_COLOR));
      }
    }
  }
}

function drawTrail() {
  if (trail.length < 2) return;
  ctx.strokeStyle = 'rgba(255,255,0,0.35)';
  ctx.lineWidth = 1;
  ctx.beginPath();
  trail.forEach((pt, i) => {
    const p = toScreen(pt.x, pt.y);
    if (i === 0) ctx.moveTo(p.x, p.y); else ctx.lineTo(p.x, p.y);
  });
  ctx.stroke();

  ctx.fillStyle = 'rgb(255,255,140)';
  ctx.beginPath();
  for (const d of pathDots) {
    const p = toScreen(d.x, d.y);
    ctx.moveTo(p.x + PATH_DOT_RADIUS, p.y);
    ctx.arc(p.x, p.y, PATH_DOT_RADIUS, 0, 2 * Math.PI);
  }
  ctx.fill();
}

function drawCross(p, color) {
  const s = 9;
  const c = rgb(brighten(color));
  line(p.x - s, p.y - s, p.x + s, p.y + s, c, 3);
  line(p.x - s, p.y + s, p.x + s, p.y - s, c, 3);
}

function drawContacts() {
  // First contact marker, in the colour of the surface that was hit.
  if (bounces.length > 0) {
    const first = bounces[0];
    drawCross(toScreen(first.cx, first.cy), surfaceColor(first.surface));
  }

  // Spin after each collision, drawn at its contact point on the side the ball came from.
  for (const b of bounces) {
    const normalSpeedIn = b.surface === 0 ? -b.vinY : Math.abs(b.vinX);
    if (normalSpeedIn < MIN_BOUNCE_SPEED_FOR_MARKER) continue; // tiny bounces at the end of a roll
    const p = toScreen(b.cx, b.cy);
    const centreAngle = b.surface === 0 ? 270 : b.vinX > 0 ? 180 : 0;
    const rpmOut = omegaToRpm(b.spinOut, b.voutX);
    drawSpinArrow(p, b.spinOut, rpmOut, centreAngle, CONTACT_ARROW_RADIUS, 2, 60);
    drawContactSpinNumber(p, rpmOut, centreAngle);
  }
}

/** The flying ball, or while aiming the launch ball (plus the stopped ball, if any). */
function drawBalls(includeAimUi) {
  if (!flying) {
    if (showFinalBall) drawBall(toScreen(ball.x, ball.y), ball.angle);
    const c = toScreen(launchX, launchY);
    if (includeAimUi) {
      drawLaunchVector(c);
      drawSpinArrow(c, launchAngularVelocitySign(), launchSpinRpm, 270);
    }
    drawBall(c, 0);
    if (includeAimUi) {
      drawSpinLabel(c, launchSpinRpm);
      drawAimButtons();
    }
  } else {
    drawBall(toScreen(ball.x, ball.y), ball.angle);
  }
}

/** Padel ball (at least MIN_BALL_DRAW_RADIUS so it stays visible), with a marker line to show rotation. */
function drawBall(c, angle) {
  const r = ballDrawRadius();
  fillCircle(c.x, c.y, r, 'rgb(255,255,0)');
  line(c.x, c.y, c.x + r * Math.cos(angle), c.y - r * Math.sin(angle), '#000', 1.5);
}

/** Arrow in the launch direction, length proportional to launch speed. */
function drawLaunchVector(c) {
  const tip = launchArrowTip();
  const color = dragTarget === 'arrow' ? ORANGE : '#fff';
  const dx = tip.x - c.x, dy = tip.y - c.y;
  const len = Math.hypot(dx, dy) || 1;
  const ux = dx / len, uy = dy / len;
  const head = 10;
  line(c.x, c.y, tip.x - ux * head * 0.5, tip.y - uy * head * 0.5, color, 2);
  arrowHead(tip.x, tip.y, ux, uy, 8, head, color);
  text(`${fmt1(launchSpeed)} m/s, ${fmt0(launchAngle)}°`, tip.x + 6, tip.y - 8, HUD_FONT, '#fff');
}

/**
 * Curved arrow around c showing a spin. Rotation sense follows angularVelocity (counter-clockwise
 * positive), arc length is proportional to |topspinRpm|, colour is orange for topspin and cyan for
 * backspin. centreAngle is where the arc is centred (screen degrees, 270 = up).
 */
function drawSpinArrow(c, angularVelocity, topspinRpm, centreAngle, r = 14, width = 1.5, minLength = 20) {
  if (Math.abs(topspinRpm) < 0.5) return;
  const length = clamp(MAX_SPIN_ARC_DEGREES * Math.abs(topspinRpm) / MAX_SPIN_RPM, minLength, 340);
  const sweep = angularVelocity > 0 ? -length : length; // counter-clockwise spin sweeps negative on screen
  arcArrow(c.x, c.y, r, centreAngle - sweep / 2, sweep, topspinRpm > 0 ? ORANGE : CYAN, width, 3, 4);
}

/** Spin in rpm inside a contact's spin arrow, offset towards centreAngle so it clears the surface line. */
function drawContactSpinNumber(p, rpm, centreAngle) {
  const str = fmt0(Math.abs(rpm));
  const w = textWidth(str, SMALL_FONT), h = SMALL_FONT_HEIGHT;
  const a = centreAngle * DEG;
  const gap = 3;
  const cx = p.x + Math.cos(a) * (w / 2 + gap);
  const cy = p.y + Math.sin(a) * (h / 2 + gap);
  text(str, cx - w / 2, cy - h / 2, SMALL_FONT, spinColor(rpm));
}

/** Spin in rpm centred above the ball, clear of the spin arrow, coloured like it. */
function drawSpinLabel(c, rpm) {
  const str = `${fmt0(Math.abs(rpm))} rpm`;
  const clearance = 18;
  text(str, c.x - textWidth(str, HUD_FONT) / 2, c.y - clearance - HUD_FONT_HEIGHT, HUD_FONT, spinColor(rpm));
}

function drawAimButtonFrame(r, hover) {
  ctx.fillStyle = hover ? 'rgb(70,110,70)' : 'rgb(45,45,45)';
  ctx.fillRect(r.x, r.y, r.w, r.h);
  ctx.strokeStyle = hover ? 'rgb(144,238,144)' : 'rgb(140,140,140)';
  ctx.lineWidth = 1;
  ctx.strokeRect(r.x + 0.5, r.y + 0.5, r.w, r.h);
}

function drawAimButtons() {
  // Play button: right-facing triangle.
  const r = launchButtonRect();
  drawAimButtonFrame(r, hoverAimButton === 'launch');
  const cx = r.x + r.w / 2, cy = r.y + r.h / 2, h = 5;
  ctx.fillStyle = '#fff';
  ctx.beginPath();
  ctx.moveTo(cx - h * 0.8, cy - h);
  ctx.lineTo(cx - h * 0.8, cy + h);
  ctx.lineTo(cx + h, cy);
  ctx.closePath();
  ctx.fill();

  // Spin buttons: a curved arrow in the button's rotation direction, coloured by the spin it adds.
  for (const b of ['ccw', 'cw']) {
    const br = aimButtonRect(b);
    drawAimButtonFrame(br, hoverAimButton === b);
    const sweep = b === 'cw' ? 260 : -260;
    arcArrow(br.x + br.w / 2, br.y + br.h / 2, 5, 270 - sweep / 2, sweep,
      spinStepRpmFor(b) > 0 ? ORANGE : CYAN, 1.5, 3, 3);
  }
}

// ---- Corner insets: a 1 m x 1 m zoom of each ground/glass corner ----

/**
 * Draws the court region [worldLeft, worldLeft + 1 m] x [0, 1 m] into the square at (left, INSET_MARGIN)
 * by temporarily switching the view transform, so the normal drawing code renders it zoomed.
 */
function drawCornerInset(left, worldLeft, title) {
  const size = insetSize, top = INSET_MARGIN;
  if (size < 40) return;

  ctx.fillStyle = 'rgb(18,18,18)';
  ctx.fillRect(left, top, size, size);

  const pad = 6;
  const insetPpm = (size - 2 * pad) / CORNER_INSET_METERS;
  const saved = [pixelsPerMeter, originX, groundY];
  ctx.save();
  ctx.beginPath();
  ctx.rect(left, top, size, size);
  ctx.clip();
  pixelsPerMeter = insetPpm;
  originX = left + pad - worldLeft * insetPpm;
  groundY = top + size - pad;
  try {
    drawInsetGrid(worldLeft);
    drawCourt();
    drawTrail();
    drawContacts();
    drawBalls(false);
  } finally {
    [pixelsPerMeter, originX, groundY] = saved;
    ctx.restore();
  }

  ctx.strokeStyle = 'rgb(90,90,90)';
  ctx.lineWidth = 1;
  ctx.strokeRect(left + 0.5, top + 0.5, size, size);
  // Title at the top on the glass side: the 45 degree line ends in the opposite top corner.
  const label = `${title}, 1 m`;
  const lx = worldLeft < NET_X ? left + 10 : left + size - textWidth(label, SMALL_FONT) - 10;
  text(label, lx, top + 5, SMALL_FONT, GRAY);
}

/** 10 cm grid over the inset region, brighter every 50 cm, plus a 45 degree line from the corner. */
function drawInsetGrid(worldLeft) {
  const lines = Math.round(CORNER_INSET_METERS * 10);
  const bottomLeft = toScreen(worldLeft, 0);
  const topRight = toScreen(worldLeft + CORNER_INSET_METERS, CORNER_INSET_METERS);
  for (let i = 0; i <= lines; i++) {
    const color = i % 5 === 0 ? 'rgb(70,70,70)' : 'rgb(38,38,38)';
    const x = toScreen(worldLeft + i * 0.1, 0).x;
    const y = toScreen(0, i * 0.1).y;
    line(x, bottomLeft.y, x, topRight.y, color, 1);
    line(bottomLeft.x, y, topRight.x, y, color, 1);
  }

  const leftCorner = worldLeft < NET_X;
  const cornerX = leftCorner ? worldLeft : worldLeft + CORNER_INSET_METERS;
  const farX = leftCorner ? cornerX + CORNER_INSET_METERS : cornerX - CORNER_INSET_METERS;
  const a = toScreen(cornerX, 0), b = toScreen(farX, CORNER_INSET_METERS);
  ctx.setLineDash([3, 1]);
  line(a.x, a.y, b.x, b.y, 'rgb(150,150,150)', 1);
  ctx.setLineDash([]);
}

function drawHud() {
  const lines = [
    `Launch  speed ${fmt1(launchSpeed).padStart(4)} m/s [Up/Down]   angle ${fmt0(launchAngle).padStart(4)} deg [Left/Right]   spin ${spinLabel(launchSpinRpm)} [Q/E, wheel]`,
  ];
  if (!flying) {
    const stopped = showFinalBall ? `Stopped after ${MAX_BOUNCES} bounces.   ` : '';
    lines.push(`${stopped}Move ball [WASD or drag]   set vector [arrows or drag arrowhead]   launch [Space]`);
  } else {
    const speed = Math.hypot(ball.vx, ball.vy);
    lines.push(`Ball    speed ${speed.toFixed(1).padStart(5)} m/s   spin ${spinLabel(omegaToRpm(ball.omega, ball.vx))}   reset [R]`);
  }
  lines.push(`Air drag + Magnus: ${airEffects ? 'on' : 'off'} [M]   time x${TIME_SCALES[timeScaleIndex]} [T]   ${paused ? 'PAUSED ' : ''}[P]`);

  if (bounces.length > 0) {
    const b = bounces[bounces.length - 1];
    const inSpeed = Math.hypot(b.vinX, b.vinY), outSpeed = Math.hypot(b.voutX, b.voutY);
    lines.push(`Last bounce (${SURFACE_NAMES[b.surface]}):  in ${inSpeed.toFixed(1)} m/s, ${spinLabel(omegaToRpm(b.spinIn, b.vinX))}`
      + `  ->  out ${outSpeed.toFixed(1)} m/s, ${spinLabel(omegaToRpm(b.spinOut, b.voutX))}`);
  }

  // Text sits between the two corner insets.
  const x = INSET_MARGIN + insetSize + 12;
  let y = 8;
  for (const l of lines) {
    text(l, x, y, HUD_FONT, '#fff');
    y += HUD_LINE;
  }
}

// ---- Start ----

window.addEventListener('resize', updateLayout);
updateLayout();
loadLastPreset();
document.getElementById('loading').remove();
presetBar.style.display = 'flex';
requestAnimationFrame(t => { lastFrameTime = t; frame(t); });
