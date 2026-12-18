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
  } else if (m.event === "preview") {
    if (preview) preview.message(m.msg);
  } else if (m.event === "camerasChanged") {
    if (location.hash === "#cameras" && !camDirty) loadCams(selected && selected.id);
  } else if (m.event === "previewFailed") {
    if (preview) previewFailed(m.why);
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
  if (view !== "cameras") stopPreview();
  if (view === "cameras") loadCams(selected && selected.id);
  if (view === "popups") loadPopups();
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
  if (slot.tagName === "IMG") { if (url) slot.src = url; return; }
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

// ---------- Cameras ----------
let cams = [], selected = null, doors = null, camDirty = false, preview = null;
const SIZE_LABEL = v => v < 22 ? "Small" : v < 34 ? "Medium" : v < 46 ? "Large" : "Very large";

const DETECT_WORD = { people: "People", vehicles: "Vehicles", peopleOrVehicles: "People or vehicles" };

function camSubtitle(c) {
  const parts = [], what = DETECT_WORD[c.detect] || "Motion";
  if (c.showWhen === "doorbell") parts.push("Doorbell only");
  else if (c.showWhen === "motion") parts.push(DETECT_WORD[c.detect] ? what + " only" : "Motion only");
  else parts.push(c.doorbell.length ? what + " or doorbell" : what);
  if (c.button && c.button.enabled && c.button.confirmed) parts.push("button");
  return parts.join(", ");
}

async function loadCams(keepId) {
  const r = await ask("cameras");
  cams = r.cameras;
  if (!cams.some(c => c.id === keepId)) keepId = cams.length ? cams[0].id : null;
  drawCamList(keepId);
  selectCam(keepId, true);
}

function drawCamList(activeId) {
  $("cameraList").replaceChildren(...cams.map(c => {
    const img = el("img", { class: "thumb", alt: "", "data-picture": c.picture || false });
    if (c.picture && pictures.has(c.picture)) img.src = pictures.get(c.picture);
    return el("li", {}, el("button", { type: "button", "aria-current": c.id === activeId ? "true" : "false", onclick: () => selectCam(c.id) },
      img, el("span", { class: "t" }, el("span", { class: "n" }, c.name), el("span", { class: "s" }, camSubtitle(c)))));
  }));
}


async function selectCam(id, force) {
  if (!force && selected && id === selected.id) return;
  if (!force && camDirty && !confirm("You have changes that aren't saved. Leave them?")) return;
  stopPreview();
  selected = cams.find(c => c.id === id) || null;
  camDirty = false;
  $("camSaved").textContent = "";
  for (const [i, b] of [...document.querySelectorAll("#cameraList button")].entries()) b.setAttribute("aria-current", cams[i] && cams[i].id === id ? "true" : "false");
  $("camEmpty").hidden = !!selected;
  $("camForm").hidden = !selected;
  $("camBar").hidden = !selected;
  if (!selected) return;
  const c = selected;
  $("camName").textContent = c.name;
  $("camRoute").textContent = "Automatic video uses " + c.route + ".";
  const hasBell = c.doorbell.length > 0, hasMotion = c.motion.length > 0;
  // a choice only for cameras with both: a camera without a doorbell never mentions one
  $("showWhenField").hidden = !(hasBell && hasMotion);
  $("showWhen").value = hasBell === hasMotion ? c.showWhen : hasBell ? "doorbell" : "motion";
  const hasPeople = c.people.length > 0, hasCars = c.vehicles.length > 0;
  $("detectField").hidden = !(hasPeople || hasCars);
  $("detect").options[1].disabled = !hasPeople;
  $("detect").options[2].disabled = !hasCars;
  $("detect").options[3].disabled = !(hasPeople && hasCars);
  $("detect").value = c.detect || "anyMotion";
  updateDetect();
  $("size").value = Math.round(c.height * 100);
  $("lens").value = Math.round(-c.lensK1 / 0.06);
  $("videoFrom").value = c.video;
  $("videoFrom").options[1].disabled = !c.haEntity;
  $("directUrl").value = c.directUrl || "";
  $("keepOpen").value = c.hold === "untilMotionStops" ? "motion" : c.holdSeconds >= 60 ? "s60" : "s30";
  $("keepOpen").options[1].disabled = !c.motionCanEnd;
  if (!c.motionCanEnd && $("keepOpen").value === "motion") $("keepOpen").value = "s30";
  $("sensorNote").textContent = sensorLine(c);
  $("camError").hidden = true;
  updateDirect();
  await drawButton();
  startPreview();
  drawTalk();
}

const talkHelp = "Click Talk on the video to speak through the camera, and click again to stop. Your microphone is used only while the button is yellow.";

// The Talk switch can be turned on only when Home Assistant offers two-way audio for this camera
async function drawTalk() {
  const c = selected;
  $("talkOn").checked = !!c.talk;
  $("talkOn").disabled = true;
  $("talkNote").textContent = c.haEntity ? "Checking whether Home Assistant can talk through this camera…" : "Talking needs a camera linked in Home Assistant.";
  if (!c.haEntity) return;
  let supported = false;
  try { supported = (await ask("talkSupport", { entity: c.haEntity })).supported; } catch (err) { }
  if (selected !== c) return;
  $("talkOn").disabled = !supported && !c.talk;
  $("talkNote").textContent = supported ? talkHelp + talkRouteNote()
    : "Home Assistant doesn't offer talking for this camera yet. For a Ring doorbell, turn on Two-way audio in Home Assistant under Settings, System, Labs, then open this camera again.";
}

function talkRouteNote() {
  const v = $("videoFrom").value;
  return v === "direct" || (v === "automatic" && selected.route.startsWith("UniFi")) ? " Talk appears only when the video comes through Home Assistant." : "";
}

function sensorLine(c) {
  const n = c.motion.length + c.doorbell.length;
  if (!n) return "No motion sensor or doorbell is linked, so this camera only pops up from Test pop-up.";
  let s = "Pops up from " + plural(n, "sensor", "sensors") + " on this camera in Home Assistant.";
  if (!c.motionCanEnd && c.motion.length) s += " Its motion sensor doesn't report when motion stops, so it stays open for a set time.";
  return s;
}

function updateDirect() {
  const v = $("videoFrom").value;
  $("directField").hidden = !(v === "direct" && !(selected && selected.unifiAddressKnown && !$("directUrl").value));
}

async function drawButton() {
  const c = selected, b = c.button;
  const on = !!(b && b.enabled && b.confirmed);
  $("btnOn").checked = on;
  if (doors === null) {
    try { doors = await ask("doors"); } catch (err) { doors = []; }
  }
  const sel = $("btnDevice");
  const opts = [el("option", { value: "" }, doors.length ? "Choose a lock or garage door" : "No locks or garage doors found")];
  for (const d of doors) opts.push(el("option", { value: d.entity }, d.name));
  if (b && b.entity && !doors.some(d => d.entity === b.entity)) opts.push(el("option", { value: b.entity }, b.entity));
  sel.replaceChildren(...opts);
  sel.value = b && b.entity ? b.entity : "";
  fillAction();
  // a suggestion found by name: shown, never switched on until the user does it
  const suggest = b && b.entity && !b.confirmed;
  $("btnSuggest").hidden = !suggest;
  if (suggest) $("btnSuggest").textContent = "Suggested: " + (sel.options[sel.selectedIndex] || {}).textContent + ". Check it's the right door, then switch the button on.";
  btnFieldsState();
  drawPreviewDoor();
}

function fillAction() {
  const e = $("btnDevice").value;
  const opts = !e ? [el("option", { value: "" }, "Choose a device first")]
    : e.startsWith("lock.") ? [el("option", { value: "lock.unlock" }, "Unlock")]
    : [el("option", { value: "cover.open_cover" }, "Open")];
  $("btnAction").replaceChildren(...opts);
}

function btnFieldsState() {
  const on = $("btnOn").checked;
  $("btnDevice").disabled = !on && !$("btnDevice").value;
  $("btnAction").disabled = !$("btnDevice").value;
}

function buttonLabel() {
  const e = $("btnDevice").value;
  if (!e) return "";
  const b = selected.button;
  if (b && b.entity === e && b.label) return b.label;
  const name = ($("btnDevice").options[$("btnDevice").selectedIndex] || {}).textContent || "";
  return e.startsWith("lock.") ? "Unlock Door" : "Open " + (/gate/i.test(name) ? "Gate" : "Garage");
}

function drawPreviewDoor() {
  const show = $("btnOn").checked && $("btnDevice").value;
  $("previewDoor").hidden = !show;
  $("previewDoor").textContent = buttonLabel();
}

function formCamera() {
  const keep = $("keepOpen").value, entity = $("btnDevice").value;
  const name = ($("btnDevice").options[$("btnDevice").selectedIndex] || {}).textContent || "";
  return {
    id: selected.id,
    showWhen: $("showWhen").value,
    detect: $("detect").value,
    height: Number($("size").value) / 100,
    lensK1: -0.06 * Number($("lens").value),
    lensK2: -0.005 * Number($("lens").value),
    video: $("videoFrom").value,
    directUrl: $("directUrl").value.trim() || null,
    hold: keep === "motion" ? "untilMotionStops" : "seconds",
    holdSeconds: keep === "s60" ? 60 : 30,
    button: { enabled: $("btnOn").checked && !!entity, entity: entity, name: name },
    talk: $("talkOn").checked,
  };
}

function changed() { camDirty = true; $("camSaved").textContent = ""; }
for (const id of ["showWhen", "detect", "size", "videoFrom", "keepOpen", "directUrl", "talkOn"]) $(id).addEventListener("input", changed);
$("showWhen").addEventListener("input", updateDetect);

// "Pop up for" means nothing when only the doorbell makes it pop up
function updateDetect() {
  $("detect").disabled = $("showWhen").value === "doorbell";
}
$("videoFrom").addEventListener("input", updateDirect);
$("lens").addEventListener("input", () => { changed(); if (preview) preview.lens(-0.06 * $("lens").value, -0.005 * $("lens").value); });
$("btnOn").addEventListener("input", () => {
  changed();
  if ($("btnOn").checked && !$("btnDevice").value) $("btnDevice").focus();
  $("btnSuggest").hidden = true;
  btnFieldsState(); drawPreviewDoor();
});
$("btnDevice").addEventListener("input", () => { changed(); fillAction(); btnFieldsState(); drawPreviewDoor(); $("btnSuggest").hidden = true; });

async function saveCam() {
  $("camError").hidden = true;
  if ($("btnOn").checked && !$("btnDevice").value) { showCamError("Choose which lock or garage door the button works."); return false; }
  try {
    const r = await ask("saveCamera", { camera: formCamera() });
    cams = r.cameras;
    camDirty = false;
    const id = selected.id;
    drawCamList(id);
    selected = cams.find(c => c.id === id);
    await drawButton();
    $("camSaved").textContent = "Saved";
    return true;
  } catch (err) { showCamError(err.message); return false; }
}
function showCamError(t) { $("camError").hidden = false; $("camError").textContent = t; }
$("camSave").addEventListener("click", saveCam);
$("camTest").addEventListener("click", async () => {
  $("camError").hidden = true;
  try { await ask("testCamera", { camera: formCamera() }); $("camSaved").textContent = "Opening a test pop-up..."; }
  catch (err) { showCamError(err.message); }
});
$("camRemove").addEventListener("click", async () => {
  if (!confirm("Remove " + selected.name + "? It stops popping up. You can add it again from Add cameras.")) return;
  stopPreview();
  const r = await ask("removeCamera", { id: selected.id });
  camDirty = false;
  state.cameras = r.cameras;
  cams = r.cameras;
  loadCams(null);
});
$("openChoose").addEventListener("click", () => { location.hash = "choose"; });

// --- live preview: Home Assistant WebRTC. A camera whose live view wakes it (a Ring doorbell) waits for a click. ---
function startPreview() {
  const c = selected;
  $("previewPic").removeAttribute("src");
  $("previewPic").setAttribute("data-picture", c.picture || "");
  if (c.picture && pictures.has(c.picture)) $("previewPic").src = pictures.get(c.picture);
  $("previewLive").hidden = true;
  $("previewVideo").hidden = true;
  const canLive = !!c.haEntity && state.haStatus !== "refused";
  const autoLive = canLive && c.picture === c.haEntity;
  $("previewWatch").hidden = !canLive || autoLive;
  $("previewWatch").textContent = "Watch live";
  $("previewNote").textContent = !c.haEntity
    ? (state.haStatus === "connected" || state.haStatus === "unknown"
      ? "Not linked to a camera in Home Assistant yet, so there's no preview. Click Add cameras, then Save, to link it. Test pop-up works either way."
      : "Preview needs a connection to Home Assistant. Test pop-up works either way.")
    : c.picture ? "" : "Click Watch live to see this camera.";
  $("previewNote").hidden = !$("previewNote").textContent;
  if (autoLive) watchLive();
}

async function watchLive() {
  stopPreview();
  const c = selected;
  $("previewWatch").hidden = true;
  $("previewNote").hidden = false;
  $("previewNote").textContent = $("previewPic").src ? "" : "Connecting...";
  const v = $("previewVideo"), canvas = $("previewCanvas");
  v.hidden = false;
  preview = CameraVideo.create(v, canvas, m => {
    if (m.frame) { $("previewLive").hidden = false; $("previewNote").hidden = true; $("previewPic").removeAttribute("src"); }
    else if (m.error || m.state === "failed") previewFailed(m.error || "the connection failed");
    else if (!m.state) ask("preview", { msg: m }).catch(() => { });
  });
  preview.lens(-0.06 * $("lens").value, -0.005 * $("lens").value);
  preview.entity = c.haEntity;
  try { await ask("previewStart", { entity: c.haEntity }); }
  catch (err) { previewFailed(err.message); }
}

function previewFailed(why) {
  stopPreview();
  $("previewNote").hidden = false;
  $("previewNote").textContent = "Live preview didn't start (" + why + ").";
  $("previewWatch").hidden = !(selected && selected.haEntity);
  $("previewWatch").textContent = "Try again";
}

function stopPreview() {
  if (!preview) return;
  preview.stop();
  preview = null;
  $("previewLive").hidden = true;
  $("previewVideo").hidden = true;
  ask("previewStop").catch(() => { });
}
$("previewWatch").addEventListener("click", watchLive);

// ---------- Pop-ups ----------
const SPOT_NAMES = { "-1": "Top", "0": "Middle", "1": "Bottom" }, SIDE_NAMES = { "-1": "left", "0": "", "1": "right" };
function spotName(side, end) {
  if (side === 0 && end === 0) return "Centre";
  if (side === 0) return SPOT_NAMES[end] + " centre";
  if (end === 0) return "Middle " + SIDE_NAMES[side];
  return SPOT_NAMES[end] + " " + SIDE_NAMES[side];
}
function drawPopups(p) {
  const spots = [];
  for (const end of [-1, 0, 1]) for (const side of [-1, 0, 1]) {
    const on = p.side === side && p.end === end;
    spots.push(el("button", { type: "button", "aria-label": spotName(side, end), "aria-pressed": on ? "true" : "false",
      onclick: async () => drawPopups(await ask("setPopups", { side, end })) }));
  }
  $("spots").replaceChildren(...spots);
  $("spotName").textContent = spotName(p.side, p.end) + (p.custom ? " (where you dragged it)" : "");
  $("monitor").replaceChildren(...p.monitors.map(m => el("option", { value: m.id }, m.label)));
  $("monitor").value = p.monitor;
  $("monitor").disabled = p.monitors.length < 2;
  $("startup").checked = p.startup;
  $("startup").disabled = !p.canStartup;
  $("startupNote").textContent = p.canStartup ? "Opens quietly by the clock when you sign in." : "Not available in this test copy.";
  $("paused").checked = p.paused;
  $("updates").checked = p.updates;
}
async function loadPopups() { drawPopups(await ask("popups")); }
$("monitor").addEventListener("input", async () => drawPopups(await ask("setPopups", { monitor: $("monitor").value })));
for (const k of ["startup", "paused", "updates"]) $(k).addEventListener("input", async () => drawPopups(await ask("setPopups", { [k]: $(k).checked })));
$("resetSizes").addEventListener("click", async () => { await ask("setPopups", { resetSizes: true }); $("resetSizes").textContent = "Sizes reset"; });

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
