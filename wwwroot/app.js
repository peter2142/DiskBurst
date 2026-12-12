"use strict";

// ---------------------------------------------------------------- config / state
const DEPTH = 6;            // rings shown around the focus disc
const ANIM_MS = 480;
const TAU = Math.PI * 2;

const $ = (id) => document.getElementById(id);
const canvas = $("chart"), ctx = canvas.getContext("2d");
const tooltip = $("tooltip");

let scanInfo = null;        // { root, path }
let status = null;          // last /api/status
let data = null;            // last /api/tree response
let arcs = [];              // layout of data.tree
let focusArc = null;
let hover = null;           // hovered arc
let listHot = null;         // arc highlighted from the side list
let anim = null;            // { from, to, start, resolve }
let view = identity();      // current transform for drawing
let busy = false;           // navigation in flight
let mouse = null;

function identity() { return { t0: 0, t1: TAU, off: 0 }; }

// ---------------------------------------------------------------- formatting
function fmtBytes(n) {
  if (n < 1024) return `${n} B`;
  const u = ["KB", "MB", "GB", "TB", "PB"];
  let i = -1;
  do { n /= 1024; i++; } while (n >= 1024 && i < u.length - 1);
  return `${n >= 100 ? n.toFixed(0) : n >= 10 ? n.toFixed(1) : n.toFixed(2)} ${u[i]}`;
}
const fmtInt = (n) => Math.round(n).toLocaleString("en-US");
const pct = (a, b) => (b > 0 ? (100 * a / b) : 0);
const fmtPct = (p) => (p >= 10 ? p.toFixed(0) : p >= 1 ? p.toFixed(1) : p.toFixed(2)) + "%";
const esc = (s) => String(s).replace(/[&<>"]/g, (c) => ({ "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;" }[c]));

// ---------------------------------------------------------------- api
// The server only answers API calls that carry the per-run token it put in this window's URL.
const TOKEN = (() => {
  const t = new URLSearchParams(location.search).get("t");
  if (t) { sessionStorage.setItem("diskburstToken", t); history.replaceState(null, "", "/"); }
  return t || sessionStorage.getItem("diskburstToken") || "";
})();

async function api(url, opts = {}) {
  const r = await fetch(url, { ...opts, headers: { ...(opts.headers || {}), "X-DiskBurst-Token": TOKEN } });
  if (r.status === 403) throw new Error("This page has no access token. Close it and start DiskBurst again.");
  if (!r.ok) throw new Error((await r.json().catch(() => null))?.error || r.statusText);
  return r.json();
}

// ---------------------------------------------------------------- start screen
async function showStart() {
  $("start").classList.remove("hidden");
  $("view").classList.add("hidden");
  $("crumbs").innerHTML = "";
  renderFastMode();
  const drives = await api("/api/drives");
  $("drives").innerHTML = drives.map((d) => {
    const used = d.total - d.free;
    return `<div class="drive" data-path="${esc(d.name)}">
      <span class="name">${esc(d.name.replace(/\\$/, ""))}</span><span class="label">${esc(d.label || d.type)}</span>
      <div class="bar"><div style="width:${pct(used, d.total).toFixed(1)}%"></div></div>
      <div class="nums">${fmtBytes(used)} used of ${fmtBytes(d.total)} · ${fmtBytes(d.free)} free</div>
    </div>`;
  }).join("");
  for (const el of document.querySelectorAll(".drive")) el.onclick = () => startScan(el.dataset.path);
}

async function renderFastMode() {
  const el = $("fastMode");
  const info = await api("/api/info").catch(() => null);
  if (!info) return;
  el.classList.remove("hidden");
  if (info.admin) {
    el.innerHTML = `<span class="on"><span class="dot"></span>Fast mode on: whole NTFS drives are read straight from the MFT</span>`;
  } else {
    el.innerHTML = `<span><span class="dot"></span>Fast mode off: needs administrator rights to read the MFT directly</span>
      <button class="ghost small" id="elevateBtn">Restart as administrator</button>`;
    $("elevateBtn").onclick = async () => {
      try {
        await api("/api/elevate", { method: "POST" });
        el.innerHTML = `<span>Restarting elevated. A new window will open, you can close this one.</span>`;
      } catch (err) { alert(err.message); }
    };
  }
}

$("pathForm").onsubmit = (e) => {
  e.preventDefault();
  const p = $("pathInput").value.trim();
  if (p) startScan(p);
};
$("newScan").onclick = () => { api("/api/cancel", { method: "POST" }); showStart(); };
$("cancelBtn").onclick = () => api("/api/cancel", { method: "POST" });

async function startScan(path) {
  try {
    scanInfo = await api(`/api/scan?path=${encodeURIComponent(path)}`, { method: "POST" });
  } catch (err) {
    alert(err.message);
    return;
  }
  $("start").classList.add("hidden");
  $("view").classList.remove("hidden");
  resize();
  data = null; arcs = []; hover = null;
  await load(scanInfo.root);
  pollStatus();
}

// ---------------------------------------------------------------- status polling
let pollTimer = null, lastTreePoll = 0;
async function pollStatus() {
  clearTimeout(pollTimer);
  try {
    status = await api("/api/status");
    renderStatus();
    if (status.running && !anim && !busy && performance.now() - lastTreePoll > 700) {
      lastTreePoll = performance.now();
      await load(data?.tree.id ?? scanInfo.root, { keepView: true });
    } else if (!status.running && data?.running) {
      await load(data.tree.id, { keepView: true }); // final refresh
    }
  } catch { /* server gone */ }
  pollTimer = setTimeout(pollStatus, status?.running ? 250 : 1500);
}

function renderStatus() {
  const s = status;
  if (!s?.active) return;
  const secs = s.elapsedMs / 1000;
  const rate = secs > 0 ? (s.files + s.dirs) / secs : 0;
  const isDrive = /^[A-Za-z]:\\?$/.test(s.path);
  const used = s.driveTotal - s.driveFree;
  let txt;
  if (s.running && s.phase) {
    txt = `${s.phase} of ${s.path} — ${fmtPct(100 * Math.max(0, s.progress))} · ${secs.toFixed(1)} s`;
  } else {
    txt = `${s.running ? "Scanning" : "Scanned"} ${s.path} — ${fmtInt(s.files)} files · ${fmtInt(s.dirs)} folders · ` +
      `${fmtBytes(s.bytes)} · ${secs.toFixed(1)} s · ${fmtInt(rate)} items/s`;
  }
  if (s.errors) txt += ` · ${fmtInt(s.errors)} unreadable`;
  if (s.note) txt += ` · ${s.note}`;
  $("statusText").innerHTML = `<span class="badge">${s.method === "mft" ? "MFT" : "walk"}</span>` + esc(txt);
  $("cancelBtn").classList.toggle("hidden", !s.running);
  const p = !s.running ? 100 : s.phase ? 100 * Math.max(0, s.progress) : isDrive && used > 0 ? Math.min(99, pct(s.bytes, used)) : 50;
  $("progressBar").style.width = p + "%";
  $("progressBar").style.opacity = s.running ? 1 : 0.35;
}

// ---------------------------------------------------------------- data + layout
async function fetchTree(id) {
  return api(`/api/tree?id=${id}&depth=${DEPTH}`);
}

function layout(tree) {
  const out = [];
  (function walk(node, a0, a1, depth, parent) {
    const arc = { node, a0, a1, depth, parent, id: node.id };
    out.push(arc);
    if (depth >= DEPTH || !node.children) return;
    const total = Math.max(node.size, node.children.reduce((s, c) => s + c.size, 0)) || 1;
    let a = a0;
    for (const c of node.children) {
      const b = a + (a1 - a0) * c.size / total;
      walk(c, a, b, depth + 1, arc);
      a = b;
    }
  })(tree, 0, TAU, 0, null);
  for (const arc of out) arc.color = colorFor(arc);
  return out;
}

function colorFor(arc) {
  const n = arc.node;
  if (arc.depth === 0) return "#2a2f3d";
  if (n.other) return `hsl(225, 8%, ${30 + arc.depth * 2}%)`;
  // Hue follows the angle (neighbours look related), saturation fades and lightness rises with depth.
  const hue = ((arc.a0 + arc.a1) / 2 / TAU) * 360;
  const d = arc.depth - 1;
  if (n.file) return `hsl(${hue}, ${38 - d * 3}%, ${66 + d * 2}%)`;
  if (n.pending) return `hsl(${hue}, 15%, 28%)`;
  return `hsl(${hue}, ${72 - d * 6}%, ${50 + d * 4}%)`;
}

function setData(d) {
  data = d;
  arcs = layout(d.tree);
  focusArc = arcs[0];
  renderCrumbs();
  renderSide();
  if (mouse) updateHover(mouse.x, mouse.y); else hover = null;
  draw();
}

/** Navigate to directory `id`, animating the zoom when the target (or the old focus) is visible. */
async function load(id, { keepView = false } = {}) {
  if (keepView) {
    const d = await fetchTree(id);
    if (!anim && !busy) setData(d);
    return;
  }
  if (busy) return;
  busy = true;
  hideTooltip();
  try {
    const oldFocusId = data?.tree.id;
    const target = arcs.find((a) => a.id === id && a.depth > 0);
    if (target) {
      // Zoom in: expand the clicked arc to fill the circle while the data loads.
      const [d] = await Promise.all([fetchTree(id), animate(identity(), { t0: target.a0, t1: target.a1, off: target.depth })]);
      view = identity();
      setData(d);
    } else {
      const d = await fetchTree(id);
      setData(d);
      const prev = arcs.find((a) => a.id === oldFocusId && a.depth > 0);
      if (prev) await animate({ t0: prev.a0, t1: prev.a1, off: prev.depth }, identity()); // zoom out
    }
  } finally {
    busy = false;
    view = identity();
    draw();
  }
}

function animate(from, to) {
  return new Promise((resolve) => {
    anim = { from, to, start: performance.now(), resolve };
    requestAnimationFrame(step);
  });
}
function step(now) {
  if (!anim) return;
  let t = Math.min(1, (now - anim.start) / ANIM_MS);
  const e = t < 0.5 ? 4 * t * t * t : 1 - Math.pow(-2 * t + 2, 3) / 2;
  const { from: f, to: g } = anim;
  view = { t0: f.t0 + (g.t0 - f.t0) * e, t1: f.t1 + (g.t1 - f.t1) * e, off: f.off + (g.off - f.off) * e };
  draw();
  if (t < 1) requestAnimationFrame(step);
  else { const r = anim.resolve; anim = null; r(); }
}

// ---------------------------------------------------------------- drawing
let W = 0, H = 0, DPR = 1, cx = 0, cy = 0, R = 0, ringW = 0;
function resize() {
  const r = canvas.getBoundingClientRect();
  DPR = window.devicePixelRatio || 1;
  W = r.width; H = r.height;
  canvas.width = Math.round(W * DPR); canvas.height = Math.round(H * DPR);
  cx = W / 2; cy = H / 2;
  R = Math.max(60, Math.min(W, H) / 2 - 18);
  ringW = R / (DEPTH + 1);
  draw();
}
window.addEventListener("resize", resize);

function isInPath(arc, hot) {
  // hot arc, its ancestors and its descendants stay bright
  for (let a = hot; a; a = a.parent) if (a === arc) return true;
  for (let a = arc; a; a = a.parent) if (a === hot) return true;
  return false;
}

function draw() {
  ctx.setTransform(DPR, 0, 0, DPR, 0, 0);
  ctx.clearRect(0, 0, W, H);
  if (!arcs.length) return;
  ctx.translate(cx, cy);
  const { t0, t1, off } = view;
  const k = TAU / (t1 - t0);
  const hot = anim ? null : (hover || listHot);
  ctx.lineWidth = 1;
  ctx.strokeStyle = "#12141a";

  const labels = [];
  for (const arc of arcs) {
    const ring = arc.depth - off;
    if (ring + 1 <= 0) continue;
    let a0 = (arc.a0 - t0) * k, a1 = (arc.a1 - t0) * k;
    if (a1 <= 0 || a0 >= TAU) continue;
    a0 = Math.max(0, a0); a1 = Math.min(TAU, a1);
    const r0 = Math.max(0, ring * ringW), r1 = (ring + 1) * ringW;
    if ((a1 - a0) * r1 < 0.6) continue; // sub-pixel
    ctx.globalAlpha = hot && !isInPath(arc, hot) ? 0.45 : 1;
    ctx.fillStyle = arc === hot ? lighten(arc.color) : arc.color;
    ctx.beginPath();
    if (r0 === 0 && a1 - a0 >= TAU - 1e-6) {
      ctx.arc(0, 0, r1, 0, TAU);
    } else {
      ctx.arc(0, 0, r1, a0 - Math.PI / 2, a1 - Math.PI / 2);
      ctx.arc(0, 0, r0, a1 - Math.PI / 2, a0 - Math.PI / 2, true);
      ctx.closePath();
    }
    ctx.fill();
    if (arc.depth > 0) ctx.stroke();
    if (!anim && arc.depth > 0 && (a1 - a0) * (r0 + r1) / 2 > 13) labels.push({ arc, a0, a1, r0, r1 });
  }
  ctx.globalAlpha = 1;

  // radial labels on arcs wide enough to hold a line of text
  ctx.font = "11px Segoe UI, system-ui, sans-serif";
  ctx.textBaseline = "middle";
  for (const { arc, a0, a1, r0, r1 } of labels) {
    const name = arc.node.name;
    const mid = (a0 + a1) / 2 - Math.PI / 2;
    const maxW = r1 - r0 - 8;
    const txt = ellipsize(name, maxW);
    if (!txt) continue;
    ctx.save();
    ctx.rotate(mid);
    const flip = Math.cos(mid) < 0;
    ctx.fillStyle = arc.node.file ? "rgba(20,22,30,.85)" : "rgba(255,255,255,.92)";
    if (flip) { ctx.rotate(Math.PI); ctx.textAlign = "right"; ctx.fillText(txt, -r0 - 4, 0); }
    else { ctx.textAlign = "left"; ctx.fillText(txt, r0 + 4, 0); }
    ctx.restore();
  }

  // centre text
  if (!anim && data) {
    const t = data.tree;
    ctx.textAlign = "center";
    ctx.fillStyle = "#e6e8ee";
    ctx.font = "600 13px Segoe UI, system-ui, sans-serif";
    ctx.fillText(ellipsize(t.name, ringW * 1.7), 0, -9);
    ctx.font = "300 15px Segoe UI, system-ui, sans-serif";
    ctx.fillText(fmtBytes(t.size), 0, 10);
    if (data.ancestors.length > 1) {
      ctx.font = "10px Segoe UI, system-ui, sans-serif";
      ctx.fillStyle = "#8b92a5";
      ctx.fillText("click to go up", 0, 28);
    }
  }
}

const ellipsisCache = new Map();
function ellipsize(s, maxW) {
  if (maxW < 18) return "";
  if (ctx.measureText(s).width <= maxW) return s;
  let lo = 0, hi = s.length;
  while (lo < hi) {
    const m = (lo + hi + 1) >> 1;
    if (ctx.measureText(s.slice(0, m) + "…").width <= maxW) lo = m; else hi = m - 1;
  }
  return lo < 2 ? "" : s.slice(0, lo) + "…";
}

function lighten(c) {
  const m = /hsl\(([\d.]+), ([\d.-]+)%, ([\d.]+)%\)/.exec(c);
  return m ? `hsl(${m[1]}, ${Math.min(100, +m[2] + 10)}%, ${Math.min(92, +m[3] + 12)}%)` : "#3a4154";
}

// ---------------------------------------------------------------- interaction
function arcAt(x, y) {
  const dx = x - cx, dy = y - cy;
  const r = Math.hypot(dx, dy);
  const ring = Math.floor(r / ringW);
  if (ring > DEPTH) return null;
  if (ring === 0) return arcs[0] || null;
  let ang = Math.atan2(dy, dx) + Math.PI / 2;
  if (ang < 0) ang += TAU;
  for (const a of arcs) if (a.depth === ring && ang >= a.a0 && ang < a.a1) return a;
  return null;
}

function pathOf(arc) {
  const parts = [];
  for (let a = arc; a && a.depth > 0; a = a.parent) parts.unshift(a.node.name);
  return parts;
}

function updateHover(x, y) {
  const a = anim || busy ? null : arcAt(x, y);
  if (a !== hover) { hover = a; draw(); highlightList(); }
  if (!a) return hideTooltip();
  canvas.style.cursor = a.depth === 0 ? (data.ancestors.length > 1 ? "zoom-out" : "default")
    : (!a.node.file && !a.node.other ? "zoom-in" : "default");
  const n = a.node, rootSize = data.tree.size;
  const rel = pathOf(a.parent);
  let html = rel.length ? `<div class="p">${esc(rel.join("\\"))}\\</div>` : "";
  html += `<div class="n">${esc(n.name)}${n.file || n.other || a.depth === 0 ? "" : "\\"}</div>`;
  html += `<div class="s">${fmtBytes(n.size)}${a.depth > 0 ? ` · ${fmtPct(pct(n.size, rootSize))} of ${esc(data.tree.name)}` : ""}</div>`;
  if (!n.file && !n.other) html += `<div class="s p">${fmtInt(n.files)} files · ${fmtInt(n.dirs)} folders${n.pending ? " · scanning…" : ""}</div>`;
  if (n.error) html += `<div class="s p">⚠ ${esc(n.error)}</div>`;
  tooltip.innerHTML = html;
  tooltip.classList.remove("hidden");
  const tw = tooltip.offsetWidth, th = tooltip.offsetHeight;
  tooltip.style.left = Math.min(x + 16, W - tw - 6) + "px";
  tooltip.style.top = Math.min(y + 16, H - th - 6) + "px";
}
function hideTooltip() { tooltip.classList.add("hidden"); canvas.style.cursor = "default"; }

canvas.addEventListener("mousemove", (e) => {
  const r = canvas.getBoundingClientRect();
  mouse = { x: e.clientX - r.left, y: e.clientY - r.top };
  updateHover(mouse.x, mouse.y);
});
canvas.addEventListener("mouseleave", () => { mouse = null; hover = null; hideTooltip(); draw(); highlightList(); });
canvas.addEventListener("click", (e) => {
  const r = canvas.getBoundingClientRect();
  const a = arcAt(e.clientX - r.left, e.clientY - r.top);
  if (!a) return;
  if (a.depth === 0) goUp();
  else if (!a.node.file && !a.node.other) load(a.id);
});
canvas.addEventListener("contextmenu", (e) => {
  const r = canvas.getBoundingClientRect();
  const a = arcAt(e.clientX - r.left, e.clientY - r.top);
  if (!a || a.node.other) return;
  e.preventDefault();
  reveal(a);
});
window.addEventListener("keydown", (e) => {
  if (e.target.tagName === "INPUT") return;
  if (e.key === "Backspace" || e.key === "Escape") goUp();
});
window.addEventListener("mouseup", (e) => { if (e.button === 3) goUp(); });

function goUp() {
  if (data && data.ancestors.length > 1) load(data.ancestors[data.ancestors.length - 2].id);
}

function reveal(arc) {
  const n = arc.node;
  const q = n.file ? `id=${arc.parent.id}&file=${encodeURIComponent(n.name)}` : `id=${n.id}`;
  api(`/api/reveal?${q}`, { method: "POST" });
}

// ---------------------------------------------------------------- breadcrumbs + side panel
function renderCrumbs() {
  const el = $("crumbs");
  el.innerHTML = data.ancestors.map((a, i) =>
    `${i ? '<span class="sep">›</span>' : ""}<a data-id="${a.id}" title="${esc(a.name)}">${esc(a.name.replace(/\\$/, "") || a.name)}</a>`
  ).join("");
  for (const a of el.querySelectorAll("a")) a.onclick = () => load(+a.dataset.id);
}

function renderSide() {
  const t = data.tree;
  const rootSize = status?.bytes || t.size;
  $("focusInfo").innerHTML = `
    <div class="title">${esc(data.path)}</div>
    <div class="big">${fmtBytes(t.size)}</div>
    <div class="sub">${fmtInt(t.files)} files · ${fmtInt(t.dirs)} folders${data.ancestors.length > 1 ? ` · ${fmtPct(pct(t.size, rootSize))} of scan` : ""}</div>
    <div class="actions">
      ${data.ancestors.length > 1 ? '<button class="ghost small" id="upBtn">↑ Up</button>' : ""}
      <button class="ghost small" id="revealFocus">Show in Explorer</button>
    </div>`;
  $("revealFocus").onclick = () => reveal(arcs[0]);
  if ($("upBtn")) $("upBtn").onclick = goUp;

  const kids = arcs.filter((a) => a.depth === 1);
  $("listCount").textContent = kids.length ? `${kids.length} items` : "";
  const list = $("list");
  list.innerHTML = kids.map((a, i) => {
    const n = a.node, leaf = n.file || n.other;
    return `<li data-i="${i}" class="${leaf ? "leaf" : ""}">
      <span class="fill" style="width:${pct(n.size, t.size).toFixed(2)}%;background:${a.color}"></span>
      <span class="sw" style="background:${a.color}"></span>
      <span class="nm" title="${esc(n.name)}">${n.file ? "" : n.other ? "" : "📁 "}${esc(n.name)}</span>
      <span class="sz">${fmtBytes(n.size)} · ${fmtPct(pct(n.size, t.size))}</span>
      ${n.other ? "" : '<button class="rv" title="Show in Explorer">↗</button>'}
    </li>`;
  }).join("");
  [...list.children].forEach((li, i) => {
    const a = kids[i];
    li.onmouseenter = () => { listHot = a; draw(); };
    li.onmouseleave = () => { listHot = null; draw(); };
    li.onclick = (e) => {
      if (e.target.classList.contains("rv")) { reveal(a); return; }
      if (!a.node.file && !a.node.other) { listHot = null; load(a.id); }
    };
  });
}

function highlightList() {
  let top = hover;
  while (top && top.depth > 1) top = top.parent;
  const kids = arcs.filter((a) => a.depth === 1);
  [...$("list").children].forEach((li, i) => li.classList.toggle("hot", kids[i] === top));
}

// ---------------------------------------------------------------- boot
(async function boot() {
  let s;
  try { s = await api("/api/status"); }
  catch (err) {
    $("start").innerHTML = `<h1>Can't connect</h1><p class="hint">${esc(err.message)}</p>`;
    return;
  }
  if (s.active) {
    // reconnect to an existing scan (e.g. page refresh)
    const t = await fetchTree(0);
    scanInfo = { root: t.tree.id, path: s.path };
    $("start").classList.add("hidden");
    $("view").classList.remove("hidden");
    resize();
    setData(t);
    pollStatus();
  } else {
    showStart();
  }
})();
