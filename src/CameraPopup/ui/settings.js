"use strict";
// Talks to SettingsWindow.cs. Nothing here is sent anywhere else.
const host = window.chrome && window.chrome.webview;
let nextId = 1;
const waiting = new Map();
const pictures = new Map();   // camera entity -> data URL
let state = null;

function ask(cmd, args) {
  return new Promise((resolve, reject) => {
    const id = nextId++;
    waiting.set(id, { resolve, reject });
    host.postMessage(Object.assign({ cmd, id }, args || {}));
  });
}

if (host) host.addEventListener("message", e => {
  const m = e.data;
  if (m.reply) {
    const w = waiting.get(m.reply);
    waiting.delete(m.reply);
    if (!w) return;
    if (m.ok) w.resolve(m.data); else { const err = new Error(m.error); err.kind = m.kind; w.reject(err); }
  } else if (m.event === "picture") {
    if (m.url) pictures.set(m.entity, m.url);
    document.querySelectorAll('[data-picture="' + CSS.escape(m.entity) + '"]').forEach(slot => fillPicture(slot, m.url));
  }
});

const $ = id => document.getElementById(id);
function el(tag, props, ...kids) {
  const e = document.createElement(tag);
  for (const [k, v] of Object.entries(props || {})) {
    if (k === "class") e.className = v;
    else if (k.startsWith("on")) e.addEventListener(k.slice(2), v);
    else if (v !== false && v != null) e.setAttribute(k, v === true ? "" : v);
  }
  for (const k of kids.flat()) if (k != null) e.append(k.nodeType ? k : document.createTextNode(k));
  return e;
}
const svgNS = "http://www.w3.org/2000/svg";
function icon(kind) {
  const s = document.createElementNS(svgNS, "svg");
  s.setAttribute("width", "20"); s.setAttribute("height", "20"); s.setAttribute("viewBox", "0 0 20 20");
  s.setAttribute("fill", "none"); s.setAttribute("stroke-width", "2.2"); s.setAttribute("stroke-linecap", "round");
  s.setAttribute("stroke-linejoin", "round"); s.setAttribute("aria-hidden", "true");
  const p = document.createElementNS(svgNS, "path");
  if (kind === "ok") { s.setAttribute("stroke", "#34c759"); p.setAttribute("d", "M4 10.5l4 4 8-9"); }
  else if (kind === "warn") { s.setAttribute("stroke", "#ffd60a"); p.setAttribute("d", "M10 4v7M10 15.5v.5"); }
  else { s.setAttribute("stroke", "#ff6961"); p.setAttribute("d", "M5 5l10 10M15 5L5 15"); }
  s.append(p);
  return s;
}
function checks(box, items) {
  box.replaceChildren(...items.map(([kind, text]) => el("div", { class: "check" }, icon(kind), el("span", {}, text))));
}
function plural(n, one, many) { return n + " " + (n === 1 ? one : many); }

// ---------- navigation ----------
function show(view) {
  for (const v of document.querySelectorAll(".view")) v.hidden = v.id !== "view-" + view;
  const navView = view === "choose" ? "cameras" : view;
  for (const a of document.querySelectorAll(".side a")) {
    if (a.dataset.view === navView) a.setAttribute("aria-current", "page"); else a.removeAttribute("aria-current");
  }
  if (view === "choose") loadCameras();
  if (view === "cameras") drawCameraList();
}
window.addEventListener("hashchange", () => show(location.hash.slice(1) || "cameras"));

function setStatus(s) {
  const dot = $("status").querySelector(".dot");
  dot.className = "dot" + (s === "connected" ? " ok" : s === "refused" || s === "unreachable" ? " bad" : "");
  $("statusText").textContent = { connected: "Connected", refused: "Token refused", unreachable: "Not connected", unknown: state && state.hasToken ? "Not checked yet" : "Not set up" }[s] || "Not set up";
}

// ---------- Connections ----------
function tokenPlaceholders() {
  $("haToken").placeholder = state.hasToken ? "Saved and encrypted. Paste a new one to replace it." : "Paste your token here";
  $("uKey").placeholder = state.hasUniFiKey ? "Saved and encrypted. Paste a new one to replace it." : "Paste your key here";
  $("uRemove").hidden = !state.unifi && !state.hasUniFiKey;
}

let refused = false;
$("haToken").addEventListener("input", () => { if (refused) { refused = false; $("haTest").disabled = false; } });

$("haTest").addEventListener("click", async () => {
  const box = $("haResult");
  $("haTest").disabled = true;
  checks(box, [["warn", "Connecting..."]]);
  try {
    const r = await ask("testHa", { address: $("haAddress").value, token: $("haToken").value });
    $("haToken").value = "";
    $("haAddress").value = r.address;
    state = await ask("state");
    tokenPlaceholders();
    setStatus("connected");
    checks(box, [
      ["ok", "Connected to Home Assistant " + r.version],
      [r.cameras ? "ok" : "warn", r.cameras ? plural(r.cameras, "camera", "cameras") + " found" : "No cameras with live video found"],
      [r.sensors ? "ok" : "warn", r.sensors ? (r.doorbells ? "Motion and doorbell found" : "Motion sensors found") : "No motion sensors found"],
      [r.doors ? "ok" : "warn", r.doors ? (r.doors === 1 ? "A door to suggest for a button" : "Doors to suggest for buttons") : "No lock or garage door to suggest"],
    ]);
    if (state.firstRun) { $("connFooter").hidden = false; $("connFooterText").textContent = "Connected. Next, choose which cameras pop up."; }
    $("haTest").disabled = false;
  } catch (e) {
    checks(box, [["bad", e.message]]);
    if (e.kind === "refused") { refused = true; setStatus("refused"); }   // stays off until the token is changed
    else { $("haTest").disabled = false; if (e.kind !== "input") setStatus("unreachable"); }
  }
});
$("haOpen").addEventListener("click", () => ask("openHa").catch(() => {}));

$("uTest").addEventListener("click", async () => {
  const box = $("uResult");
  $("uTest").disabled = true;
  checks(box, [["warn", "Connecting..."]]);
  try {
    const r = await ask("testUniFi", { address: $("uAddress").value, key: $("uKey").value });
    $("uKey").value = "";
    state = await ask("state");
    tokenPlaceholders();
    const items = [["ok", "Connected to UniFi Protect " + r.version], ["ok", plural(r.cameras, "camera", "cameras") + " found"]];
    if (r.matched >= 0) items.push([r.matched ? "ok" : "warn", r.matched ? plural(r.matched, "camera", "cameras") + " will use direct video" : "None matched a camera in Home Assistant"]);
    if (r.withoutVideo.length) items.push(["warn", "No video address yet: " + r.withoutVideo.join(", ") + ". Turn on RTSP for it in UniFi Protect."]);
    checks(box, items);
  } catch (e) {
    checks(box, [["bad", e.message]]);
  }
  $("uTest").disabled = false;
});
$("uRemove").addEventListener("click", async () => {
  await ask("removeUniFi");
  $("uAddress").value = ""; $("uKey").value = "";
  state = await ask("state");
  tokenPlaceholders();
  checks($("uResult"), [["ok", "UniFi removed. Video comes through Home Assistant."]]);
});
$("toChoose").addEventListener("click", () => { location.hash = "choose"; });

// ---------- Choose cameras ----------
let found = [];
const chosen = new Set(), same = [], notSame = [], mergedAway = new Set();

function fillPicture(slot, url) {
  if (url) slot.replaceWith(el("img", { class: "pic", src: url, alt: "" }));
  else { slot.textContent = "No picture right now"; slot.removeAttribute("data-picture"); }
}

async function loadCameras() {
  $("chooseLoading").hidden = false;
  $("chooseError").hidden = true;
  $("cards").replaceChildren();
  try {
    const r = await ask("discover");
    found = r.cameras;
    chosen.clear(); mergedAway.clear(); same.length = 0; notSame.length = 0;
    for (const c of found) if (c.chosen) chosen.add(c.key);
    $("chooseLoading").hidden = true;
    drawCards();
    $("manualList").replaceChildren(...(r.manual.length ? [el("p", { class: "muted" }, "Added by address: " + r.manual.map(m => m.name).join(", "))] : []));
    setStatus("connected");
  } catch (e) {
    $("chooseLoading").hidden = true;
    $("chooseError").hidden = false;
    $("chooseError").textContent = e.message;
    if (e.kind === "refused") setStatus("refused");
  }
}

function sensorsText(c) {
  if (c.motion && c.doorbell) return "Motion and doorbell";
  if (c.doorbell) return "Doorbell";
  if (c.motion) return "Motion";
  return "No motion sensor found";
}

function drawCards() {
  const cards = found.filter(c => !mergedAway.has(c.key)).map(c => {
    const box = el("input", { type: "checkbox", id: "c-" + c.key, "aria-label": "Pop up " + c.name });
    box.checked = chosen.has(c.key);
    const lines = ["From " + c.source, sensorsText(c) + (c.namesake ? " (from a device with the same name)" : "")];
    lines.push(c.button ? "Button: " + c.button : c.suggestion ? "Pair with: " + c.suggestion + "? (you confirm it next)" : "No button");
    lines.push(c.video === "unifi" ? "Fast direct video from UniFi" : c.unifiNoStream ? "UniFi has no video address for it yet" : "Video through Home Assistant");
    const pic = c.picture && pictures.has(c.picture) ? el("img", { class: "pic", src: pictures.get(c.picture), alt: "" })
      : el("div", { class: "nopic", "data-picture": c.picture || false }, c.picture ? "Loading picture..." : "No picture right now");
    const card = el("label", { class: "card" + (box.checked ? " on" : ""), for: box.id },
      pic,
      el("span", { class: "body" },
        el("span", { class: "text" }, el("span", { class: "name" }, c.name), el("span", { class: "lines" }, ...lines.flatMap((l, i) => i ? [el("br"), l] : [l]))),
        box));
    if (c.maybeSameAs && !mergedAway.has(c.maybeSameAs)) {
      const other = found.find(x => x.key === c.maybeSameAs);
      const q = el("div", { class: "ask", onclick: e => e.preventDefault() },
        el("span", {}, "Is this the same camera as " + other.name + "? They come from different parts of Home Assistant."),
        el("span", { class: "buttons" },
          el("button", { class: "secondary small", type: "button", onclick: () => { same.push([other.key, c.key]); mergedAway.add(c.key); chosen.delete(c.key); drawCards(); } }, "Same camera"),
          el("button", { class: "secondary small", type: "button", onclick: () => { notSame.push([other.key, c.key]); c.maybeSameAs = null; drawCards(); } }, "Different cameras")));
      card.append(q);
    }
    box.addEventListener("change", () => {
      if (box.checked) chosen.add(c.key); else chosen.delete(c.key);
      card.classList.toggle("on", box.checked);
      count();
    });
    return card;
  });
  $("cards").replaceChildren(...cards);
  if (!cards.length) $("cards").append(el("p", { class: "muted" }, "No cameras with live video were found in Home Assistant."));
  for (const slot of document.querySelectorAll("[data-picture]")) if (pictures.has(slot.dataset.picture)) fillPicture(slot, pictures.get(slot.dataset.picture));
  count();
}

function count() {
  const shown = found.filter(c => !mergedAway.has(c.key));
  const n = shown.filter(c => chosen.has(c.key)).length;
  const hasExisting = found.some(c => c.existing);
  $("chosenCount").textContent = n + " of " + shown.length + " chosen";
  $("saveChoice").textContent = hasExisting ? "Save" : n === 1 ? "Add 1 camera" : "Add " + n + " cameras";
  $("saveChoice").disabled = !hasExisting && n === 0;
}

$("saveChoice").addEventListener("click", async () => {
  $("saveChoice").disabled = true;
  try {
    state = await ask("choose", { keys: [...chosen], same, notSame });
    $("connFooter").hidden = true;
    location.hash = "cameras";
  } catch (e) {
    $("chooseError").hidden = false;
    $("chooseError").textContent = e.message;
    $("saveChoice").disabled = false;
  }
});

$("showAdd").addEventListener("click", () => { $("addForm").hidden = false; $("showAdd").hidden = true; $("addName").focus(); });
$("cancelAdd").addEventListener("click", () => { $("addForm").hidden = true; $("showAdd").hidden = false; $("addError").hidden = true; });
$("addForm").addEventListener("submit", async e => {
  e.preventDefault();
  try {
    state = await ask("addByAddress", { name: $("addName").value, url: $("addUrl").value });
    $("addName").value = ""; $("addUrl").value = "";
    $("addForm").hidden = true; $("showAdd").hidden = false; $("addError").hidden = true;
    const manual = state.cameras.filter(c => !c.haEntity).map(c => c.name);
    $("manualList").replaceChildren(el("p", { class: "muted" }, "Added by address: " + manual.join(", ")));
  } catch (err) {
    $("addError").hidden = false;
    $("addError").textContent = err.message;
  }
});

// ---------- Cameras (list only for now) ----------
function drawCameraList() {
  if (!state) return;
  $("camerasEmpty").hidden = state.cameras.length > 0;
  $("cameraList").replaceChildren(...state.cameras.map(c =>
    el("li", {}, el("span", {}, c.name), el("span", { class: "muted" }, c.haEntity ? "From Home Assistant" : "Added by address"))));
  $("openChoose").textContent = state.cameras.length ? "Choose cameras again" : "Choose cameras";
}
$("openChoose").addEventListener("click", () => { location.hash = "choose"; });

// ---------- start ----------
(async () => {
  if (!host) { document.body.textContent = "This page runs inside Camera Popup."; return; }
  state = await ask("state");
  $("haAddress").value = state.homeAssistant || "";
  $("uAddress").value = state.unifi || "";
  tokenPlaceholders();
  setStatus(state.haStatus);
  $("welcome").hidden = !state.firstRun;
  show(location.hash.slice(1) || "cameras");
})();
