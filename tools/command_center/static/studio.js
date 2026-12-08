// Obsidian-dark Review Studio for SimsOnline Command Center.
// Strict DOM & CSP safety: safe h()/svg() builders + textContent only (zero raw HTML injection, zero inline style mutation, zero external origins).
"use strict";

const SVG_NS = "http://www.w3.org/2000/svg";
const UNSAFE_SCHEME_RE = /^\s*(?:javascript|data|vbscript|file|blob):/i;
const ALLOWED_SCHEME_RE = /^(?:https?:|mailto:)/i;
const NULL_SCORE_RE = /\s*\(\s*(?:None|null|undefined)\s*(?:->|\u2192)\s*(?:None|null|undefined)(?:\/100)?\s*\)/gi;

function isSafeHref(rawHref) {
  const s = String(rawHref || "").trim();
  if (!s || /[\u0000-\u001F]/.test(s) || UNSAFE_SCHEME_RE.test(s)) return false;
  if (/^[a-zA-Z][a-zA-Z0-9+.-]*:/.test(s)) return ALLOWED_SCHEME_RE.test(s);
  return true;
}

function cleanSummary(rawSummary) {
  return String(rawSummary || "").replace(NULL_SCORE_RE, "").trim();
}

const TAGS = [
  { id: "love", name: "Love / Keep", key: "1" },
  { id: "change", name: "Change / Dislike", key: "2" },
  { id: "final", name: "Use in Final", key: "3" },
  { id: "note", name: "Note / Question", key: "4" },
];

const SHORT_STUDY_TITLES = {
  "ab-sim247-readme": "README Contributors",
  "ab-sim247-wiki": "Wiki Community",
  "ab-obsidian-storefront": "Obsidian Hosting",
  "ab-sim247-funding": "Funding & Sponsors",
  "ab-sample-copy-slop": "Copy & Slop",
};

const SCORER_SHORT = {
  jordan_voice: "Voice",
  public_mirror_safety: "Mirror",
  docs_integrity: "Docs",
  ea_and_brand_policy: "EA/Brand",
  copy_ergonomics: "Ergonomics",
  triage_delta: "Triage",
};

const STUDY_QUICK_OPTIONS = {
  "ab-sim247-readme": [
    { id: "layoutDensity", name: "Contributors density", values: [{ id: "compact", name: "Compact badges" }, { id: "table", name: "Role table" }, { id: "hybrid", name: "Hybrid + Discord" }] },
  ],
  "ab-sim247-wiki": [
    { id: "wikiPattern", name: "MkDocs component", values: [{ id: "cards", name: "3-Card Grid" }, { id: "admonition", name: "Info Admonition" }, { id: "two-col", name: "Two-Column Footer" }] },
  ],
  "ab-obsidian-storefront": [
    { id: "calloutTone", name: "Storefront prominence", values: [{ id: "subtle-1liner", name: "Subtle 1-liner" }, { id: "hosting-card", name: "No-BS Hosting Card" }, { id: "stewardship", name: "Engineering Callout" }] },
  ],
  "ab-sim247-funding": [
    { id: "sponsorTargets", name: "FUNDING.yml targets", values: [{ id: "personal", name: "@Jordanmuss99" }, { id: "org", name: "ObsidianNetwork" }, { id: "both-kofi", name: "Both + Ko-fi" }] },
  ],
  "ab-sample-copy-slop": [
    { id: "humanTexture", name: "Human Texture", values: [{ id: "subtle", name: "Subtle (Discord)" }, { id: "off", name: "Locked Off (PR/Docs)" }] },
  ],
};

const clamp = (v, lo = 0, hi = 100) => Math.min(hi, Math.max(lo, v));
const round2 = (v) => Math.round(v * 100) / 100;
const $ = (sel, root = document) => root.querySelector(sel);
const $$ = (sel, root = document) => Array.from(root.querySelectorAll(sel));

function h(tag, attrs = null, ...kids) {
  const node = document.createElement(tag);
  if (attrs) {
    for (const [k, v] of Object.entries(attrs)) {
      if (v === false || v === null || v === undefined) continue;
      if (k === "class") node.className = String(v);
      else if (k === "text") node.textContent = String(v);
      else if (k === "value") node.value = String(v);
      else if (k === "hidden") node.hidden = Boolean(v);
      else if (k === "disabled") node.disabled = Boolean(v);
      else if (k === "selected") node.selected = Boolean(v);
      else if (k.startsWith("on") && typeof v === "function") node.addEventListener(k.slice(2).toLowerCase(), v);
      else node.setAttribute(k, v === true ? "" : String(v));
    }
  }
  for (const kid of kids.flat(Infinity)) {
    if (kid === null || kid === undefined || kid === false) continue;
    node.append(kid.nodeType ? kid : document.createTextNode(String(kid)));
  }
  return node;
}

function svg(tag, attrs = null, ...kids) {
  const node = document.createElementNS(SVG_NS, tag);
  if (attrs) {
    for (const [k, v] of Object.entries(attrs)) {
      if (v === false || v === null || v === undefined) continue;
      if (k.startsWith("on") && typeof v === "function") node.addEventListener(k.slice(2).toLowerCase(), v);
      else node.setAttribute(k, String(v));
    }
  }
  for (const kid of kids.flat(Infinity)) {
    if (kid === null || kid === undefined || kid === false) continue;
    node.append(kid.nodeType ? kid : document.createTextNode(String(kid)));
  }
  return node;
}

function icon(name) {
  return svg("svg", { class: "i", "aria-hidden": "true" }, svg("use", { href: `#i-${name}` }));
}

async function studioRequest(url, options = null) {
  const init = options || { method: "GET", credentials: "same-origin", headers: { Accept: "application/json" } };
  const res = await fetch(url, init);
  let data = null;
  try {
    data = await res.json();
  } catch (_err) {
    data = null;
  }
  if (!res.ok) {
    const detail = (data && (data.detail || data.error)) || `HTTP ${res.status}`;
    throw new Error(detail);
  }
  return data;
}

const apiGet = (url) => studioRequest(url);
const apiPost = (url, body) =>
  studioRequest(url, {
    method: "POST",
    credentials: "same-origin",
    headers: { "Content-Type": "application/json", Accept: "application/json" },
    body: JSON.stringify(body),
  });

/* ------------------------------------------------------------------ */
/* State                                                              */
/* ------------------------------------------------------------------ */
function emptyFeedback(studyId = "") {
  return {
    study_id: studyId,
    updated_at: null,
    decision: "",
    page_pick: "",
    page_note: "",
    sections: {},
    section_notes: {},
    options: {},
    annotations: [],
    notes: "",
  };
}

const ui = {
  studies: [],
  studyCache: {},
  feedbackByStudy: {},
  studyId: "",
  mode: "annotate",      // annotate | wipe | live
  visibleTracks: null,   // array of variant IDs
  syncScroll: true,
  zoom: "fit",           // fit | 100
  tag: "love",           // love | change | final | note
  wipeL: "",
  wipeR: "",
  wipePos: 50,
  liveView: "visual",    // visual | raw | diff
  liveWidth: "full",     // full | compact
  drawerOpen: true,
  dtab: "annotations",   // annotations | mix
  scope: "study",        // study | all
  tagFilter: "all",
  maskOverride: null,    // null = server blind_active, true = force blind, false = revealed
  activeAnnId: null,
};

let saveTimer = null;
let toastTimer = null;
let resetArmedTimer = null;
let stageResizeObserver = null;

function activeStudy() {
  return ui.studyCache[ui.studyId] || null;
}

function activeFb() {
  if (!ui.studyId) return emptyFeedback("");
  if (!ui.feedbackByStudy[ui.studyId]) ui.feedbackByStudy[ui.studyId] = emptyFeedback(ui.studyId);
  return ui.feedbackByStudy[ui.studyId];
}

function normalizeFeedback(studyId, raw) {
  const base = emptyFeedback(studyId);
  if (!raw || typeof raw !== "object") return base;
  base.updated_at = raw.updated_at || raw.decided_at || null;
  base.decision = typeof raw.decision === "string" ? raw.decision : "";
  base.page_pick = typeof raw.page_pick === "string" ? raw.page_pick : "";
  base.page_note = typeof raw.page_note === "string" ? raw.page_note : "";
  base.notes = typeof raw.notes === "string" ? raw.notes : "";
  if (raw.sections && typeof raw.sections === "object") {
    for (const [k, v] of Object.entries(raw.sections)) {
      if (v && typeof v === "object") {
        if (v.pick) base.sections[k] = String(v.pick);
        if (v.note) base.section_notes[k] = String(v.note);
      } else if (v) {
        base.sections[k] = String(v);
      }
    }
  }
  if (raw.section_notes && typeof raw.section_notes === "object") {
    for (const [k, v] of Object.entries(raw.section_notes)) {
      if (v) base.section_notes[k] = String(v);
    }
  }
  if (raw.options && typeof raw.options === "object") {
    for (const [k, v] of Object.entries(raw.options)) {
      if (v) base.options[k] = String(v);
    }
  }
  if (Array.isArray(raw.annotations)) {
    base.annotations = raw.annotations.map((a, idx) => ({
      id: String(a.id || `ann-${idx + 1}`),
      n: Number(a.n || idx + 1),
      study_id: studyId,
      track: String(a.track || a.variant_id || "v1"),
      tag: TAGS.some((t) => t.id === (a.tag || a.severity)) ? String(a.tag || a.severity) : "note",
      kind: a.kind === "pin" ? "pin" : "box",
      x: Number(a.x || 0),
      y: Number(a.y || 0),
      w: Number(a.w || 6),
      h: Number(a.h || 6),
      comment: String(a.comment || ""),
    }));
  }
  return base;
}

function isBlindActive(study) {
  if (!study) return true;
  if (ui.maskOverride === true) return true;
  if (ui.maskOverride === false) return false;
  return Boolean(study.blind_active);
}

function variantTracks(study) {
  if (!study || !Array.isArray(study.variants)) return [];
  const blind = isBlindActive(study);
  return study.variants.map((v, idx) => {
    const slot = v.slot_label || `Variant ${String.fromCharCode(65 + idx)}`;
    const full = blind ? slot : (v.display_label || slot);
    return {
      id: v.id || `v${idx + 1}`,
      idx,
      slot,
      name: full,
      shortName: slot,
      themeClass: `track-${Math.min(4, idx)}`,
      variant: v,
    };
  });
}

function ensureTrackSelection(study) {
  const tracks = variantTracks(study);
  if (!tracks.length) return;
  const ids = tracks.map((t) => t.id);
  if (!Array.isArray(ui.visibleTracks) || !ui.visibleTracks.some((id) => ids.includes(id))) {
    ui.visibleTracks = ids.slice();
  } else {
    ui.visibleTracks = ui.visibleTracks.filter((id) => ids.includes(id));
  }
  if (!ids.includes(ui.wipeL)) ui.wipeL = ids[0];
  if (!ids.includes(ui.wipeR)) ui.wipeR = ids[Math.min(1, ids.length - 1)];
}

/* ------------------------------------------------------------------ */
/* URL Hash Routing                                                   */
/* ------------------------------------------------------------------ */
function parseHash() {
  const raw = window.location.hash.replace(/^#/, "").trim();
  if (!raw) return {};
  if (raw.includes("=")) {
    const params = new URLSearchParams(raw);
    return {
      session: (params.get("session") || params.get("study") || "").trim(),
      mode: (params.get("mode") || "").trim(),
    };
  }
  return { session: raw, mode: "" };
}

function syncHash() {
  if (!ui.studyId) return;
  const params = new URLSearchParams();
  params.set("session", ui.studyId);
  if (ui.mode !== "annotate") params.set("mode", ui.mode);
  const next = `#${params.toString()}`;
  if (window.location.hash !== next) {
    history.replaceState(null, "", next);
  }
  const backLink = $("#back-cc");
  if (backLink) backLink.setAttribute("href", `/#tab=ab&session=${encodeURIComponent(ui.studyId)}`);
}

/* ------------------------------------------------------------------ */
/* Toast, Clipboard & Auto-Save                                       */
/* ------------------------------------------------------------------ */
function toast(msg) {
  const elToast = $("#toast");
  if (!elToast) return;
  elToast.textContent = msg;
  elToast.classList.add("show");
  clearTimeout(toastTimer);
  toastTimer = setTimeout(() => elToast.classList.remove("show"), 3400);
}

async function copyText(text) {
  try {
    await navigator.clipboard.writeText(text);
    return true;
  } catch (_err) {
    const ta = h("textarea", { class: "sr-only", readonly: true, value: text });
    document.body.append(ta);
    ta.select();
    let ok = false;
    try {
      ok = document.execCommand("copy");
    } catch (_e) {
      ok = false;
    }
    ta.remove();
    return ok;
  }
}

function setSaveStatus(kind, text) {
  const elStatus = $("#save-status");
  if (!elStatus) return;
  elStatus.className = kind ? `save-status ${kind}` : "save-status";
  elStatus.textContent = text;
}

function scheduleSave() {
  if (!ui.studyId) return;
  setSaveStatus("saving", "Saving...");
  clearTimeout(saveTimer);
  saveTimer = setTimeout(() => {
    saveNow().catch(() => {});
  }, 650);
}

async function saveNow() {
  clearTimeout(saveTimer);
  if (!ui.studyId) return null;
  const fb = activeFb();
  try {
    const res = await apiPost("/api/ab/feedback", {
      action: "autosave",
      study_id: ui.studyId,
      page_pick: fb.page_pick,
      page_note: fb.page_note,
      sections: fb.sections,
      section_notes: fb.section_notes,
      options: fb.options,
      annotations: fb.annotations,
      notes: fb.notes,
      reviewer: "human",
    });
    if (res && res.feedback) {
      ui.feedbackByStudy[ui.studyId] = normalizeFeedback(ui.studyId, res.feedback);
    }
    if (res && res.study) {
      ui.studyCache[ui.studyId] = res.study;
    }
    const stamp = (res && res.updated_at) || new Date().toISOString();
    setSaveStatus(
      "saved",
      `Saved ${new Date(stamp).toLocaleTimeString("en-AU", { hour: "numeric", minute: "2-digit" })}`
    );
    return res;
  } catch (err) {
    setSaveStatus("error", `Save error: ${err.message}`);
    throw err;
  }
}

async function finalizeDecision(explicitDecision = "") {
  const study = activeStudy();
  if (!study) return;
  clearTimeout(saveTimer);
  const fb = activeFb();
  const tracks = variantTracks(study);
  let decision = explicitDecision || fb.decision;
  if (!decision && fb.page_pick) {
    const pickedTrack = tracks.find((t) => t.id === fb.page_pick);
    if (pickedTrack) {
      const letter = String.fromCharCode(97 + pickedTrack.idx);
      decision = pickedTrack.idx < 4 ? `prefer_${letter}` : `pick:${pickedTrack.id}`;
    }
  }
  if (!decision) {
    decision = Object.keys(fb.sections).length ? "merge_best" : "prefer_a";
  }
  setSaveStatus("saving", "Finalizing decision...");
  try {
    const res = await apiPost("/api/ab/feedback", {
      action: "decide",
      study_id: study.study_id,
      decision,
      page_pick: fb.page_pick,
      page_note: fb.page_note,
      sections: fb.sections,
      section_notes: fb.section_notes,
      options: fb.options,
      annotations: fb.annotations,
      notes: fb.notes,
      reviewer: "human",
    });
    ui.maskOverride = false;
    if (res.study) ui.studyCache[study.study_id] = res.study;
    if (res.feedback) ui.feedbackByStudy[study.study_id] = normalizeFeedback(study.study_id, res.feedback);
    const row = ui.studies.find((s) => s.study_id === study.study_id);
    if (row) {
      row.status = "decided";
      row.decision = decision;
      row.blind_active = false;
    }
    setSaveStatus("saved", `Finalized: ${decision}`);
    if (res.summary_markdown) await copyText(res.summary_markdown);
    renderAll();
    toast(`Finalized ${decision} (provenance revealed & summary copied).`);
  } catch (err) {
    setSaveStatus("error", `Finalize failed: ${err.message}`);
    toast(`Finalize failed: ${err.message}`);
  }
}

/* ------------------------------------------------------------------ */
/* Safe Inline & Markdown Parsers (zero raw HTML injection)           */
/* ------------------------------------------------------------------ */
function extractHtmlAttr(attrs, name) {
  const re = new RegExp(`\\b${name}\\s*=\\s*(?:"([^"]*)"|'([^']*)'|([^\\s>]+))`, "i");
  const m = re.exec(String(attrs || ""));
  return m ? (m[1] ?? m[2] ?? m[3] ?? "").trim() : "";
}

function safeDecode(text) {
  try {
    return decodeURIComponent(text);
  } catch (_err) {
    return text;
  }
}

function buildShieldMeta(altRaw, srcRaw, hrefRaw) {
  const alt = String(altRaw || "").trim();
  const src = String(srcRaw || "").trim();
  const srcLow = src.toLowerCase();
  const altLow = alt.toLowerCase();
  const href = isSafeHref(hrefRaw) ? String(hrefRaw || "").trim() : "";

  const isDiscord = altLow.includes("discord") || srcLow.includes("discord");
  const isContrib = altLow.includes("contributor") || srcLow.includes("contributors");
  let left = "";
  let right = "";

  const shieldBadgeMatch = /shields\.io\/badge\/([^?#]+)/i.exec(src);
  const ghContribMatch = /shields\.io\/github\/contributors\/([^/?#]+\/[^/?#.]+)/i.exec(src);
  if (shieldBadgeMatch) {
    const seg = safeDecode(shieldBadgeMatch[1]).replace(/\.svg$/i, "");
    const tokens = seg.split("-");
    if (tokens.length >= 3) {
      left = tokens[0].replace(/_/g, " ").trim();
      right = tokens.slice(1, -1).join("-").replace(/_/g, " ").trim();
    } else if (tokens.length === 2) {
      left = tokens[0].replace(/_/g, " ").trim();
      right = tokens[1].replace(/_/g, " ").trim();
    }
  } else if (ghContribMatch) {
    left = "contributors";
    right = ghContribMatch[1];
  }

  if (!left || !right) {
    const parts = alt.includes(":") ? alt.split(":", 2) : null;
    left = parts ? parts[0].trim() : (isDiscord ? "discord" : (isContrib ? "contributors" : "badge"));
    right = parts ? parts[1].trim() : (isDiscord ? "join server" : (isContrib ? "ObsidianNetwork" : (alt || "link")));
  }

  const tone = isDiscord ? "is-discord" : (isContrib ? "is-sky" : "");
  return { left, right, tone, href };
}

function renderShieldNode(s) {
  const badgeNode = h(
    "span",
    { class: `gh-shield ${s.tone || ""}`.trim() },
    h("span", { class: "gh-shield-l", text: s.left }),
    h("span", { class: "gh-shield-r", text: s.right })
  );
  if (s.href && isSafeHref(s.href)) {
    return h("a", { class: "gh-shield-link", href: s.href, target: "_blank", rel: "noopener noreferrer" }, badgeNode);
  }
  return badgeNode;
}

function parseShieldLine(line) {
  const cleaned = String(line || "").replace(/<\/?(?:p|div|span|br)\b[^>]*>/gi, " ").trim();
  if (!cleaned) return [];
  const shields = [];
  const combinedRe =
    /\[!\[([^\]]*)\]\(([^)]+)\)\]\(([^)]+)\)|!\[([^\]]*)\]\(([^)]+)\)|<a\b([^>]*)>\s*<img\b([^>]*)\/?>\s*<\/a>|<img\b([^>]*)\/?>/gi;
  const stripped = cleaned.replace(combinedRe, (_full, mAlt1, mSrc1, mHref1, mAlt2, mSrc2, aAttrs, aImgAttrs, bareImgAttrs) => {
    if (mSrc1) {
      shields.push(buildShieldMeta(mAlt1, mSrc1, mHref1));
    } else if (mSrc2) {
      shields.push(buildShieldMeta(mAlt2, mSrc2, ""));
    } else if (aImgAttrs !== undefined) {
      shields.push(
        buildShieldMeta(
          extractHtmlAttr(aImgAttrs, "alt") || extractHtmlAttr(aImgAttrs, "title"),
          extractHtmlAttr(aImgAttrs, "src"),
          extractHtmlAttr(aAttrs, "href")
        )
      );
    } else if (bareImgAttrs !== undefined) {
      shields.push(
        buildShieldMeta(
          extractHtmlAttr(bareImgAttrs, "alt") || extractHtmlAttr(bareImgAttrs, "title"),
          extractHtmlAttr(bareImgAttrs, "src"),
          ""
        )
      );
    }
    return " ";
  });
  // Only treat as a dedicated shield bar when no non-badge prose remains on the line
  if (stripped.replace(/[\s·|,-]+/g, "").length > 0) return [];
  return shields;
}

function stripHtmlTagsPlain(fragment) {
  return String(fragment || "").replace(/<\/?[a-zA-Z0-9]+\b[^>]*>/g, "");
}

function renderInlineNodes(text) {
  const src = String(text || "").replace(/<\/?(?:p|div|span)\b[^>]*>/gi, "");
  const out = [];
  const tokenRe =
    /(`[^`]+`|\*\*[^*]+\*\*|\[!\[[^\]]*\]\([^)]+\)\]\([^)]+\)|!\[[^\]]*\]\([^)]+\)|\[[^\]]+\]\([^)]+\)|<a\b[^>]*>[\s\S]*?<\/a>|<img\b[^>]*\/?>|<br\s*\/?>|<(?:code|strong|b|em|i)\b[^>]*>[\s\S]*?<\/(?:code|strong|b|em|i)>)/gi;
  let last = 0;
  let m;
  while ((m = tokenRe.exec(src)) !== null) {
    if (m.index > last) out.push(stripHtmlTagsPlain(src.slice(last, m.index)));
    const tok = m[0];
    const low = tok.toLowerCase();
    if (tok.startsWith("`")) {
      out.push(h("code", { class: "gh-code-inline", text: tok.slice(1, -1) }));
    } else if (tok.startsWith("**")) {
      out.push(h("strong", { text: tok.slice(2, -2) }));
    } else if (tok.startsWith("[![")) {
      const bm = /^\[!\[([^\]]*)\]\(([^)]+)\)\]\(([^)]+)\)$/.exec(tok);
      if (bm) out.push(renderShieldNode(buildShieldMeta(bm[1], bm[2], bm[3])));
    } else if (tok.startsWith("![")) {
      const im = /^!\[([^\]]*)\]\(([^)]+)\)$/.exec(tok);
      if (im) out.push(renderShieldNode(buildShieldMeta(im[1], im[2], "")));
    } else if (tok.startsWith("[")) {
      const lm = /^\[([^\]]+)\]\(([^)]+)\)$/.exec(tok);
      const href = lm ? lm[2].trim() : "";
      if (lm && isSafeHref(href)) {
        out.push(h("a", { class: "gh-link", href, target: "_blank", rel: "noopener noreferrer", text: lm[1] }));
      } else {
        out.push(lm ? lm[1] : tok);
      }
    } else if (low.startsWith("<br")) {
      out.push(h("br"));
    } else if (low.startsWith("<img")) {
      const attrs = tok.replace(/^<img\b/i, "").replace(/\/?>$/, "");
      out.push(renderShieldNode(buildShieldMeta(extractHtmlAttr(attrs, "alt"), extractHtmlAttr(attrs, "src"), "")));
    } else if (low.startsWith("<a")) {
      const am = /^<a\b([^>]*)>([\s\S]*?)<\/a>$/i.exec(tok);
      const href = am ? extractHtmlAttr(am[1], "href") : "";
      const inner = am ? am[2].trim() : "";
      const innerImg = /^<img\b([^>]*)\/?>$/i.exec(inner);
      if (innerImg) {
        out.push(
          renderShieldNode(
            buildShieldMeta(
              extractHtmlAttr(innerImg[1], "alt") || extractHtmlAttr(innerImg[1], "title"),
              extractHtmlAttr(innerImg[1], "src"),
              href
            )
          )
        );
      } else {
        const cleanText = stripHtmlTagsPlain(inner) || href;
        if (isSafeHref(href)) {
          out.push(h("a", { class: "gh-link", href, target: "_blank", rel: "noopener noreferrer", text: cleanText }));
        } else {
          out.push(cleanText);
        }
      }
    } else if (low.startsWith("<code")) {
      out.push(h("code", { class: "gh-code-inline", text: stripHtmlTagsPlain(tok) }));
    } else if (low.startsWith("<strong") || low.startsWith("<b")) {
      out.push(h("strong", { text: stripHtmlTagsPlain(tok) }));
    } else if (low.startsWith("<em") || low.startsWith("<i")) {
      out.push(h("em", { text: stripHtmlTagsPlain(tok) }));
    }
    last = m.index + tok.length;
  }
  if (last < src.length) out.push(stripHtmlTagsPlain(src.slice(last)));
  return out;
}

function parseMarkdownBlocks(content) {
  const lines = String(content || "")
    .replace(/<\/?(?:div|p)\b[^>]*>/gi, "\n")
    .split(/\r?\n/);
  const blocks = [];
  let i = 0;
  while (i < lines.length) {
    const raw = lines[i];
    const trimmed = raw.trim();
    if (!trimmed) {
      i += 1;
      continue;
    }
    if (trimmed.startsWith("```")) {
      const lang = trimmed.slice(3).trim();
      const buf = [];
      i += 1;
      while (i < lines.length && !lines[i].trim().startsWith("```")) {
        buf.push(lines[i]);
        i += 1;
      }
      i += 1;
      blocks.push({ type: "code", lang, text: buf.join("\n") });
      continue;
    }
    const adm = /^!!!\s+(\w+)(?:\s+"([^"]+)")?/.exec(trimmed);
    if (adm) {
      const kind = adm[1];
      const title = adm[2] || kind.toUpperCase();
      const body = [];
      i += 1;
      while (i < lines.length && (lines[i].startsWith("    ") || lines[i].startsWith("\t") || !lines[i].trim())) {
        if (lines[i].trim()) body.push(lines[i].trim());
        i += 1;
      }
      blocks.push({ type: "admonition", kind, title, lines: body });
      continue;
    }
    if (trimmed.includes("![") || /<img\b/i.test(trimmed)) {
      const shields = parseShieldLine(trimmed);
      if (shields.length) {
        const prev = blocks[blocks.length - 1];
        if (prev && prev.type === "shields") {
          prev.shields.push(...shields);
        } else {
          blocks.push({ type: "shields", shields: [...shields] });
        }
        i += 1;
        continue;
      }
    }
    const hm = /^(#{1,4})\s+(.+)$/.exec(trimmed);
    if (hm) {
      blocks.push({ type: "heading", level: hm[1].length, text: hm[2].trim() });
      i += 1;
      continue;
    }
    if (trimmed.startsWith("|") && i + 1 < lines.length && /^\|\s*[-:]+/.test(lines[i + 1].trim())) {
      const parseRow = (r) => r.trim().replace(/^\|/, "").replace(/\|$/, "").split("|").map((c) => c.trim());
      const headers = parseRow(trimmed);
      const rows = [];
      i += 2;
      while (i < lines.length && lines[i].trim().startsWith("|")) {
        rows.push(parseRow(lines[i]));
        i += 1;
      }
      blocks.push({ type: "table", headers, rows });
      continue;
    }
    if (trimmed.startsWith(">")) {
      const q = [];
      while (i < lines.length && lines[i].trim().startsWith(">")) {
        q.push(lines[i].trim().replace(/^>\s?/, ""));
        i += 1;
      }
      blocks.push({ type: "quote", text: q.join(" ") });
      continue;
    }
    if (/^[-*]\s+/.test(trimmed)) {
      const items = [];
      while (i < lines.length && /^[-*]\s+/.test(lines[i].trim())) {
        items.push(lines[i].trim().replace(/^[-*]\s+/, ""));
        i += 1;
      }
      blocks.push({ type: "list", items });
      continue;
    }
    const para = [trimmed];
    i += 1;
    while (
      i < lines.length &&
      lines[i].trim() &&
      !parseShieldLine(lines[i].trim()).length &&
      !/^(?:#{1,4}\s|[-*]\s|>\s?|```|\||!!!\s)/.test(lines[i].trim())
    ) {
      para.push(lines[i].trim());
      i += 1;
    }
    blocks.push({ type: "para", text: para.join(" ") });
  }
  return blocks;
}

function renderBlocksInto(container, blocks) {
  for (const b of blocks) {
    if (b.type === "heading") {
      const tag = b.level === 1 ? "h2" : (b.level === 2 ? "h3" : "h4");
      const cls = b.level === 1 ? "gh-h1" : (b.level === 2 ? "gh-h2" : "gh-h3");
      container.append(h(tag, { class: cls }, ...renderInlineNodes(b.text)));
    } else if (b.type === "shields") {
      container.append(h("div", { class: "gh-shields" }, b.shields.map(renderShieldNode)));
    } else if (b.type === "table") {
      container.append(
        h(
          "div",
          { class: "gh-table-wrap" },
          h(
            "table",
            { class: "gh-table" },
            h("thead", null, h("tr", null, b.headers.map((th) => h("th", null, ...renderInlineNodes(th))))),
            h("tbody", null, b.rows.map((row) => h("tr", null, row.map((td) => h("td", null, ...renderInlineNodes(td))))))
          )
        )
      );
    } else if (b.type === "list") {
      container.append(h("ul", { class: "gh-list" }, b.items.map((it) => h("li", null, ...renderInlineNodes(it)))));
    } else if (b.type === "quote") {
      container.append(h("blockquote", { class: "gh-quote" }, ...renderInlineNodes(b.text)));
    } else if (b.type === "admonition") {
      container.append(
        h(
          "div",
          { class: "mk-admonition" },
          h("div", { class: "mk-adm-title" }, icon("info"), b.title),
          h("div", { class: "mk-adm-body" }, b.lines.map((ln) => h("p", null, ...renderInlineNodes(ln))))
        )
      );
    } else if (b.type === "code") {
      container.append(h("pre", { class: "gh-pre", text: b.text }));
    } else if (b.type === "para") {
      container.append(h("p", { class: "gh-p" }, ...renderInlineNodes(b.text)));
    }
  }
}

/* ------------------------------------------------------------------ */
/* 5 Tailored Real Visual Preview Surface Renderers                   */
/* ------------------------------------------------------------------ */
function detectSurfaceKind(study, variant) {
  if (variant && variant.asset_url) return "visual_asset";
  if (!study) return "github_readme";
  if (study.kind === "copy") return "copy_slop";
  if (study.kind === "diff") return "code_diff";
  if (study.kind === "run_compare") return "run_compare";
  const sid = String(study.study_id || "").toLowerCase();
  const txt = String((variant && variant.content) || "").toLowerCase();
  if (sid.includes("wiki") || txt.includes("!!! info") || txt.includes("docs-paths") || txt.includes("docs-reference")) {
    return "mkdocs_wiki";
  }
  if (sid.includes("obsidian") || sid.includes("storefront") || txt.includes("obsidiannetwork.au")) {
    if (sid.includes("funding") || txt.includes("github:") || txt.includes("ko_fi")) return "funding_sponsors";
    return "obsidian_storefront";
  }
  if (sid.includes("funding") || txt.includes("funding.yml") || txt.includes("ko_fi") || txt.includes("sponsors")) {
    return "funding_sponsors";
  }
  return "github_readme";
}

function renderGithubReadmeSurface(variant) {
  const content = String(variant.content || "");
  const blocks = parseMarkdownBlocks(content);
  const body = h("div", { class: "gh-body" });
  renderBlocksInto(body, blocks);
  if (content.toLowerCase().includes("discord.gg/")) {
    body.append(
      h(
        "div",
        { class: "gh-discord-callout" },
        h("div", null, h("strong", { text: "Sims3Online Community Discord" }), h("div", { class: "where", text: "Playtests, bug reports, and clean-room contributor coordination" })),
        h("span", { class: "gh-discord-cta", text: "Join Discord" })
      )
    );
  }
  return h(
    "div",
    { class: "gh-readme surface-body" },
    h("div", { class: "gh-file-bar" }, h("span", { text: "README.md" }), h("span", { class: "gh-file-pill", text: "GitHub Markdown Preview" })),
    body
  );
}

function renderMkDocsWikiSurface(variant) {
  const content = String(variant.content || "");
  const blocks = parseMarkdownBlocks(content);
  const body = h("div", { class: "mk-body" });

  // Group card-like bullet items or h3 sub-sections into a Material grid when applicable
  const listBlocks = blocks.filter((b) => b.type === "list");
  const h3Indices = blocks.map((b, idx) => (b.type === "heading" && b.level >= 3 ? idx : -1)).filter((i) => i >= 0);

  if (h3Indices.length >= 2) {
    const pre = blocks.slice(0, h3Indices[0]);
    renderBlocksInto(body, pre);
    const cards = [];
    for (let k = 0; k < h3Indices.length; k += 1) {
      const start = h3Indices[k];
      const end = k + 1 < h3Indices.length ? h3Indices[k + 1] : blocks.length;
      const cardBody = h("div", { class: "mk-card" }, h("div", { class: "mk-card-title" }, ...renderInlineNodes(blocks[start].text)));
      renderBlocksInto(cardBody, blocks.slice(start + 1, end));
      cards.push(cardBody);
    }
    body.append(h("div", { class: "mk-grid" }, cards));
  } else if (listBlocks.length === 1 && listBlocks[0].items.length >= 2 && content.includes("**")) {
    for (const b of blocks) {
      if (b === listBlocks[0]) {
        body.append(
          h(
            "div",
            { class: "mk-grid" },
            b.items.map((it) => {
              const boldMatch = /^\*\*([^*]+)\*\*\s*[—:-]?\s*(.*)$/.exec(it);
              if (boldMatch) {
                return h(
                  "div",
                  { class: "mk-card" },
                  h("div", { class: "mk-card-title", text: boldMatch[1] }),
                  h("div", null, ...renderInlineNodes(boldMatch[2]))
                );
              }
              return h("div", { class: "mk-card" }, ...renderInlineNodes(it));
            })
          )
        );
      } else {
        renderBlocksInto(body, [b]);
      }
    }
  } else {
    renderBlocksInto(body, blocks);
  }

  return h(
    "div",
    { class: "mk-wiki surface-body" },
    h("div", { class: "mk-topbar" }, h("span", { text: "Sims3Online Wiki · MkDocs Material" }), h("span", { class: "mk-crumb", text: "docs/index.md" })),
    body
  );
}

function renderObsidianStorefrontSurface(variant) {
  const content = String(variant.content || "");
  const blocks = parseMarkdownBlocks(content);
  const body = h("div", { class: "obs-body" });
  renderBlocksInto(body, blocks);
  body.append(
    h(
      "div",
      { class: "obs-cta-row" },
      h("span", { class: "obs-mit-tag", text: "Sims3Online stays 100% self-hosted MIT free software" }),
      h("span", { class: "obs-cta-pill", text: "obsidiannetwork.au →" })
    )
  );
  return h(
    "div",
    { class: "obs-shell surface-body" },
    h(
      "div",
      { class: "obs-topbar" },
      h("span", { text: "OBSIDIAN NETWORK · STOREFRONT CALLOUT" }),
      h(
        "div",
        { class: "obs-trust-row" },
        h("span", { class: "obs-trust-pill", text: "AU English" }),
        h("span", { class: "obs-trust-pill", text: "AUD Pricing" }),
        h("span", { class: "obs-trust-pill", text: "Zero Hyperbole" })
      )
    ),
    body
  );
}

function parseFundingTargets(content) {
  const targets = [];
  const ghArray = /github:\s*\[([^\]]+)\]/.exec(content);
  const ghSingle = /github:\s*([A-Za-z0-9_-]+)/.exec(content);
  if (ghArray) {
    for (const part of ghArray[1].split(",")) {
      const clean = part.replace(/['"\s]/g, "");
      if (clean) targets.push({ handle: `@${clean}`, platform: "GitHub Sponsors" });
    }
  } else if (ghSingle) {
    targets.push({ handle: `@${ghSingle[1]}`, platform: "GitHub Sponsors" });
  }
  const kofi = /ko_fi:\s*([A-Za-z0-9_-]+)/.exec(content);
  if (kofi) targets.push({ handle: `ko-fi.com/${kofi[1]}`, platform: "Ko-fi" });
  const custom = /custom:\s*\[?([^\n\]]+)\]?/.exec(content);
  if (custom) {
    const clean = custom[1].replace(/['"\s]/g, "");
    if (clean) targets.push({ handle: clean.replace(/^[a-z]+:\/\//i, ""), platform: "Custom" });
  }
  return targets;
}

function renderFundingSponsorsSurface(variant) {
  const content = String(variant.content || "");
  const targets = parseFundingTargets(content);
  const blocks = parseMarkdownBlocks(content);
  const body = h("div", { class: "gh-body" });
  renderBlocksInto(body, blocks);
  const hasEa = /electronic arts|\bea\b/i.test(content) && /not affiliated|independent|unaffiliated/i.test(content);
  const hasMit = /\bmit\b|free|open[- ]source/i.test(content);

  return h(
    "div",
    { class: "sp-shell surface-body" },
    h("div", { class: "gh-file-bar" }, h("span", { text: ".github/FUNDING.yml + Support Copy" }), h("span", { class: "gh-file-pill", text: "Sponsors Preview" })),
    h(
      "div",
      { class: "sp-sidebar-card" },
      h("div", { class: "sp-head" }, icon("heart"), "Sponsor this project"),
      h(
        "div",
        { class: "sp-targets" },
        targets.length
          ? targets.map((t) => h("span", { class: "sp-target" }, t.handle, h("small", { text: t.platform })))
          : h("span", { class: "where", text: " Voluntary support options parsed from variant" })
      )
    ),
    body,
    h(
      "div",
      { class: "sp-ea-box" },
      hasEa && hasMit
        ? "✓ Verified MIT free-software framing & Electronic Arts non-affiliation notice present (zero paywall / zero trademark claim)."
        : "Check variant copy for explicit MIT free-software & Electronic Arts non-affiliation wording."
    )
  );
}

function buildInlineSpanBody(text, findings) {
  const src = String(text || "");
  const list = Array.isArray(findings) ? findings.slice().sort((a, b) => (a.start || 0) - (b.start || 0)) : [];
  if (!list.length) return [src];
  const nodes = [];
  let cursor = 0;
  for (const f of list) {
    const start = Number(f.start || 0);
    const end = Math.min(src.length, Math.max(Number(f.end || 0), start + 1));
    if (start < cursor || start >= src.length) continue;
    if (start > cursor) nodes.push(src.slice(cursor, start));
    const tip = `[${f.detector || "slop"}:${f.rule || "flag"}] ${f.suggestion || f.message || "Rewrite directly"}`;
    nodes.push(
      h("span", {
        class: f.severity === "high" ? "slop-high" : "slop-warn",
        title: tip,
        text: src.slice(start, end),
      })
    );
    cursor = end;
  }
  if (cursor < src.length) nodes.push(src.slice(cursor));
  return nodes;
}

function renderGaugeBar(label, value, limit, ok) {
  const pct = clamp(Math.round((Number(value || 0) / Math.max(1, limit)) * 100), 0, 100);
  return h(
    "div",
    { class: "cp-gauge" },
    h(
      "div",
      { class: "cp-gauge-top" },
      h("span", { text: label }),
      h("span", { text: `${value} / ${limit}` })
    ),
    svg(
      "svg",
      { class: "cp-gauge-svg", viewBox: "0 0 100 7", preserveAspectRatio: "none", "aria-hidden": "true" },
      svg("rect", { x: "0", y: "0", width: String(pct), height: "7", rx: "3.5", class: ok ? "cp-bar-ok" : "cp-bar-warn" })
    )
  );
}

function renderCopySlopSurface(variant) {
  const content = String(variant.content || "");
  const lines = content.split(/\r?\n/);
  const lead = (lines.find((ln) => ln.trim()) || "(empty)").replace(/^#+\s*/, "").trim();
  const g = variant.gauges || {
    chars: content.length,
    discord_limit: 2000,
    discord_ok: content.length <= 2000,
    lead_chars: lead.length,
    pr_title_limit: 72,
    pr_title_ok: lead.length <= 72,
  };
  const findings = Array.isArray(variant.span_findings) ? variant.span_findings : [];
  const boundaryMatch = /Boundary:\s*([^\n]+)/i.exec(content);
  const rulesSeen = Array.from(new Set(findings.map((f) => `${f.detector || "voice"}:${f.rule || "flag"}`)));

  return h(
    "div",
    { class: "cp-shell surface-body" },
    h(
      "div",
      { class: "cp-gauges" },
      renderGaugeBar("Discord Length", g.chars, g.discord_limit || 2000, g.discord_ok !== false),
      renderGaugeBar("PR Lead Subject", g.lead_chars, g.pr_title_limit || 72, g.pr_title_ok !== false)
    ),
    h(
      "div",
      { class: "pr-card" },
      h(
        "div",
        { class: "pr-top" },
        h("span", { class: "pr-open-pill", text: "Pull Request Lead" }),
        boundaryMatch
          ? h("span", { class: "pr-boundary-pill", text: `Boundary: ${boundaryMatch[1].trim()}` })
          : h("span", { class: "where", text: "Discord / Copy Track" })
      ),
      h("div", { class: "pr-lead", text: lead })
    ),
    h(
      "div",
      { class: "dc-card" },
      h(
        "div",
        { class: "dc-head" },
        h("div", { class: "dc-avatar", text: "JM" }),
        h("span", { class: "dc-author", text: "Jordan" }),
        h("span", { class: "dc-tag", text: "ANNOUNCEMENT" }),
        h("span", { class: "dc-time", text: `${findings.length} inline flag(s)` })
      ),
      h("div", { class: "dc-body" }, ...buildInlineSpanBody(content, findings))
    ),
    h(
      "div",
      { class: "slop-chips" },
      rulesSeen.length
        ? rulesSeen.map((r) => h("span", { class: "slop-chip", text: `⚑ ${r}` }))
        : h("span", { class: "slop-chip is-clean", text: "✓ 0 AI-slop / jargon flags — clean Jordan cadence" })
    )
  );
}

function renderDiffSurface(content) {
  const lines = String(content || "").split(/\r?\n/);
  return h(
    "div",
    { class: "gh-readme surface-body" },
    h("div", { class: "gh-file-bar" }, h("span", { text: "Unified Diff" })),
    h(
      "div",
      { class: "gh-body" },
      lines.map((ln) => {
        const cls = ln.startsWith("+") ? "diff-line diff-add" : (ln.startsWith("-") ? "diff-line diff-del" : (ln.startsWith("@@") ? "diff-line diff-hunk" : "diff-line"));
        return h("div", { class: cls, text: ln || " " });
      })
    )
  );
}

function renderVisualSurface(study, variant) {
  const surfaceKind = detectSurfaceKind(study, variant);
  if (surfaceKind === "visual_asset") {
    return h("img", { class: "visual-asset surface-body", src: variant.asset_url, alt: variant.display_label || "Variant preview", draggable: "false" });
  }
  if (surfaceKind === "mkdocs_wiki") return renderMkDocsWikiSurface(variant);
  if (surfaceKind === "obsidian_storefront") return renderObsidianStorefrontSurface(variant);
  if (surfaceKind === "funding_sponsors") return renderFundingSponsorsSurface(variant);
  if (surfaceKind === "copy_slop") return renderCopySlopSurface(variant);
  if (surfaceKind === "code_diff") return renderDiffSurface(variant.content || "");
  return renderGithubReadmeSurface(variant);
}

/* ------------------------------------------------------------------ */
/* Preflight Scorer Pills                                             */
/* ------------------------------------------------------------------ */
function buildPreflightPills(study, variantId) {
  const allBadges = ((study && study.preflight) || {}).badges || [];
  const mine = allBadges.filter((b) => b.variant_id === variantId);
  if (!mine.length) return null;
  return h(
    "div",
    { class: "pf-pills" },
    mine.map((b) => {
      const short = SCORER_SHORT[b.scorer] || b.scorer;
      const lvl = b.level === "fail" ? "is-fail" : (b.level === "warn" ? "is-warn" : (b.level === "ok" ? "is-ok" : "is-info"));
      const sym = b.level === "ok" ? "✓" : (b.level === "fail" ? "✕" : "!");
      return h("span", {
        class: `pf-pill ${lvl}`,
        title: `${b.label || short}: ${b.message || b.level}`,
        text: `${sym} ${short}`,
      });
    })
  );
}

/* ------------------------------------------------------------------ */
/* Top Bar & Context Bar                                              */
/* ------------------------------------------------------------------ */
function renderTop() {
  const study = activeStudy();
  const tabsNav = $("#study-tabs");
  tabsNav.replaceChildren(
    ...ui.studies.map((s) => {
      const selected = s.study_id === ui.studyId;
      const shortTitle = SHORT_STUDY_TITLES[s.study_id] || s.title || s.study_id;
      return h(
        "button",
        {
          type: "button",
          role: "tab",
          "data-study": s.study_id,
          "aria-selected": String(selected),
          tabindex: selected ? "0" : "-1",
          title: `${s.title} (${s.study_id})`,
          onClick: () => selectStudy(s.study_id),
        },
        h("span", { class: `study-dot ${s.status === "decided" ? "is-decided" : ""}` }),
        shortTitle
      );
    })
  );

  $("#study-count-pill").textContent = `${ui.studies.length} studies`;
  $$("#mode-switch [data-mode]").forEach((btn) => {
    btn.setAttribute("aria-checked", String(btn.dataset.mode === ui.mode));
  });

  const blind = isBlindActive(study);
  const blindBtn = $("#blind-toggle");
  blindBtn.className = blind ? "blind-btn is-blind" : "blind-btn is-revealed";
  $("#blind-label").textContent = blind ? "BLIND MODE" : "REVEALED";
  const useNode = $("#blind-icon use");
  if (useNode) useNode.setAttribute("href", blind ? "#i-lock" : "#i-eye");

  const drawerBtn = $("#drawer-toggle");
  drawerBtn.setAttribute("aria-expanded", String(ui.drawerOpen));
  $("#app-shell").classList.toggle("drawer-closed", !ui.drawerOpen);

  const totalAnns = ui.scope === "all"
    ? Object.values(ui.feedbackByStudy).reduce((acc, f) => acc + ((f && f.annotations) || []).length, 0)
    : activeFb().annotations.length;
  $("#ann-count").textContent = String(totalAnns);
}

function segGroup(label, items, current, onPick) {
  return h(
    "div",
    { class: "ctl" },
    h("span", { class: "ctl-label", text: label }),
    h(
      "div",
      { class: "seg seg-sm", role: "radiogroup", "aria-label": label },
      items.map((it) =>
        h(
          "button",
          {
            type: "button",
            role: "radio",
            "aria-checked": String(it.id === current),
            "data-value": it.id,
            onClick: () => onPick(it.id),
          },
          it.name
        )
      )
    )
  );
}

function buildTrackToggles(tracks) {
  return h(
    "div",
    { class: "ctl", role: "group", "aria-label": "Tracks" },
    h("span", { class: "ctl-label", text: "Tracks" }),
    tracks.map((t) =>
      h(
        "button",
        {
          type: "button",
          class: `track-toggle ${t.themeClass}`,
          "data-track-toggle": t.id,
          "aria-pressed": String(ui.visibleTracks.includes(t.id)),
          onClick: () => {
            const on = ui.visibleTracks.includes(t.id);
            if (on && ui.visibleTracks.length === 1) {
              toast("Keep at least one track visible.");
              return;
            }
            ui.visibleTracks = on
              ? ui.visibleTracks.filter((x) => x !== t.id)
              : tracks.map((x) => x.id).filter((id) => id === t.id || ui.visibleTracks.includes(id));
            renderCtx();
            renderStage();
          },
        },
        h("span", { class: "sw" }),
        t.shortName
      )
    )
  );
}

function renderCtx() {
  const ctx = $("#ctx");
  ctx.replaceChildren();
  const study = activeStudy();
  const tracks = variantTracks(study);
  if (!tracks.length) return;

  const zoomCtl = segGroup(
    "Zoom",
    [
      { id: "fit", name: "Fit" },
      { id: "100", name: "100%" },
    ],
    ui.zoom,
    (v) => {
      ui.zoom = v;
      renderCtx();
      renderStage();
    }
  );

  if (ui.mode === "annotate") {
    ctx.append(
      buildTrackToggles(tracks),
      h(
        "button",
        {
          type: "button",
          class: "toggle",
          "aria-pressed": String(ui.syncScroll),
          onClick: () => {
            ui.syncScroll = !ui.syncScroll;
            renderCtx();
          },
        },
        icon("sync"),
        "Sync Scroll"
      ),
      zoomCtl,
      h(
        "div",
        { class: "ctl", role: "radiogroup", "aria-label": "Highlight tag" },
        h("span", { class: "ctl-label", text: "Highlight" }),
        TAGS.map((t) =>
          h(
            "button",
            {
              type: "button",
              role: "radio",
              class: `tag-btn tag-${t.id}`,
              "data-tag": t.id,
              "aria-checked": String(ui.tag === t.id),
              title: `${t.name} (key ${t.key})`,
              onClick: () => setTag(t.id),
            },
            h("span", { class: "sw" }),
            t.name,
            h("kbd", { text: t.key })
          )
        )
      ),
      h("span", { class: "hint" }, icon("info"), "Drag to highlight, click to pin.")
    );
  } else if (ui.mode === "wipe") {
    const trackOpts = tracks.map((t) => ({ id: t.id, name: t.shortName }));
    ctx.append(
      segGroup("Left", trackOpts, ui.wipeL, (v) => {
        ui.wipeL = v;
        renderCtx();
        renderStage();
      }),
      segGroup("Right", trackOpts, ui.wipeR, (v) => {
        ui.wipeR = v;
        renderCtx();
        renderStage();
      }),
      zoomCtl,
      h("span", { class: "hint" }, icon("info"), "Drag across the preview, or focus the handle and use arrow keys.")
    );
  } else {
    ctx.append(
      segGroup(
        "View",
        [
          { id: "visual", name: "Visual Surface" },
          { id: "raw", name: "Raw Source" },
          { id: "diff", name: "Unified Diff" },
        ],
        ui.liveView,
        (v) => {
          ui.liveView = v;
          renderCtx();
          renderStage();
        }
      ),
      segGroup(
        "Width",
        [
          { id: "full", name: "Full Width" },
          { id: "compact", name: "Compact 420px" },
        ],
        ui.liveWidth,
        (v) => {
          ui.liveWidth = v;
          renderCtx();
          renderStage();
        }
      ),
      buildTrackToggles(tracks),
      h("span", { class: "hint" }, icon("info"), "Live Interactive: select text, inspect links, tables, and slop spans.")
    );
  }
}

function setTag(tagId) {
  ui.tag = tagId;
  $$("#ctx [data-tag]").forEach((b) => b.setAttribute("aria-checked", String(b.dataset.tag === tagId)));
}

/* ------------------------------------------------------------------ */
/* Stage Rendering: Annotate, Wipe, Live Interactive                  */
/* ------------------------------------------------------------------ */
function disconnectStageObservers() {
  if (stageResizeObserver) {
    stageResizeObserver.disconnect();
    stageResizeObserver = null;
  }
}

function renderStage() {
  disconnectStageObservers();
  const stage = $("#stage");
  stage.replaceChildren();
  stage.classList.toggle("zoom-100", ui.zoom === "100");
  stage.classList.toggle("live-compact", ui.mode === "live" && ui.liveWidth === "compact");

  const study = activeStudy();
  if (!study) {
    stage.append(h("div", { class: "wipe-area" }, h("div", { class: "empty", text: "Loading A/B studies from Command Center..." })));
    return;
  }
  ensureTrackSelection(study);
  if (ui.mode === "annotate") renderAnnotateStage(stage, study);
  else if (ui.mode === "wipe") renderWipeStage(stage, study);
  else renderLiveStage(stage, study);
}

function buildColumnHeader(study, t) {
  const fb = activeFb();
  const picked = fb.page_pick === t.id;
  const subText = cleanSummary(t.variant.summary);
  return h(
    "div",
    { class: "col-head" },
    h(
      "div",
      { class: "col-head-main" },
      h("div", { class: "name", text: t.name }),
      subText ? h("div", { class: "meta", text: subText }) : null,
      buildPreflightPills(study, t.id)
    ),
    h(
      "div",
      { class: "actions" },
      h(
        "button",
        {
          type: "button",
          class: "pick-btn",
          "data-pick-track": t.id,
          "aria-pressed": String(picked),
          title: picked ? "Picked as whole-page favourite" : "Pick this whole page",
          onClick: () => {
            fb.page_pick = fb.page_pick === t.id ? "" : t.id;
            scheduleSave();
            renderStage();
            renderDrawer();
          },
        },
        icon("star"),
        picked ? "Picked" : "Pick whole page"
      )
    )
  );
}

function drawSvgAnnotationNode(a, W, H, extraClass = "") {
  const bx = round2((a.x / 100) * W);
  const by = round2((a.y / 100) * H);
  const bw = Math.max(14, round2((a.w / 100) * W));
  const bh = Math.max(14, round2((a.h / 100) * H));
  const label = `#${a.n}`;
  const pillW = Math.max(26, label.length * 8 + 12);
  const pillY = by >= 22 ? by - 21 : by + 2;
  const isActive = a.id === ui.activeAnnId;
  const g = svg(
    "g",
    {
      class: `ann-g tag-${a.tag}${isActive ? " active" : ""}${extraClass ? ` ${extraClass}` : ""}`,
      "data-id": a.id || "",
      role: extraClass === "drawing" ? null : "button",
      tabindex: extraClass === "drawing" ? null : "0",
      "aria-label": extraClass === "drawing" ? null : `Annotation ${a.n}: ${a.comment || a.tag}`,
      onClick: extraClass === "drawing" ? null : (e) => {
        e.stopPropagation();
        selectAnnotation(a.id, true);
      },
      onKeydown: extraClass === "drawing" ? null : (e) => {
        if (e.key === "Enter" || e.key === " ") {
          e.preventDefault();
          selectAnnotation(a.id, true);
        }
      },
      onPointerdown: extraClass === "drawing" ? null : (e) => e.stopPropagation(),
    },
    svg("rect", { class: "ann-ring", x: bx, y: by, width: bw, height: bh, rx: "5" }),
    svg("rect", { class: "ann-rect", x: bx, y: by, width: bw, height: bh, rx: "5" }),
    extraClass === "drawing"
      ? null
      : svg("rect", { class: "ann-pill", x: bx, y: pillY, width: pillW, height: "20", rx: "5" }),
    extraClass === "drawing"
      ? null
      : svg("text", { class: "ann-num", x: round2(bx + pillW / 2), y: round2(pillY + 10), "text-anchor": "middle" }, label)
  );
  if (a.comment) g.append(svg("title", null, a.comment));
  return g;
}

function renderBoxesForWrap(wrap) {
  const overlay = $(".ann-svg", wrap);
  if (!overlay) return;
  const W = Math.max(100, wrap.clientWidth || 360);
  const H = Math.max(100, wrap.clientHeight || 280);
  overlay.setAttribute("viewBox", `0 0 ${W} ${H}`);
  $$(".ann-g:not(.drawing)", overlay).forEach((n) => n.remove());
  const trackId = wrap.dataset.track;
  const list = activeFb().annotations.filter((a) => a.track === trackId);
  for (const a of list) {
    overlay.append(drawSvgAnnotationNode(a, W, H));
  }
}

function renderAllBoxes() {
  $$("#stage .shot-wrap").forEach((wrap) => renderBoxesForWrap(wrap));
}

function bindPointerAnnotate(wrap) {
  wrap.addEventListener("pointerdown", (e) => {
    if (e.button !== 0 || e.target.closest(".ann-g")) return;
    const overlay = $(".ann-svg", wrap);
    const rect = wrap.getBoundingClientRect();
    if (!overlay || !rect.width || !rect.height) return;
    e.preventDefault();
    wrap.setPointerCapture(e.pointerId);

    const sx = e.clientX;
    const sy = e.clientY;
    let cur = { x: sx, y: sy };
    let moved = false;
    let draftNode = null;

    const calcPct = () => {
      const x1 = clamp(((Math.min(sx, cur.x) - rect.left) / rect.width) * 100);
      const y1 = clamp(((Math.min(sy, cur.y) - rect.top) / rect.height) * 100);
      const x2 = clamp(((Math.max(sx, cur.x) - rect.left) / rect.width) * 100);
      const y2 = clamp(((Math.max(sy, cur.y) - rect.top) / rect.height) * 100);
      return { x: x1, y: y1, w: x2 - x1, h: y2 - y1 };
    };

    const onMove = (ev) => {
      cur = { x: ev.clientX, y: ev.clientY };
      if (!moved && Math.hypot(cur.x - sx, cur.y - sy) > 5) moved = true;
      if (moved) {
        if (draftNode) draftNode.remove();
        const q = calcPct();
        draftNode = drawSvgAnnotationNode({ id: "draft", n: "", tag: ui.tag, ...q }, rect.width, rect.height, "drawing");
        overlay.append(draftNode);
      }
    };

    const finish = (ev, cancelled) => {
      wrap.removeEventListener("pointermove", onMove);
      wrap.removeEventListener("pointerup", onUp);
      wrap.removeEventListener("pointercancel", onCancel);
      try {
        wrap.releasePointerCapture(ev.pointerId);
      } catch (_err) {
        // already released
      }
      if (draftNode) draftNode.remove();
      if (cancelled) return;
      const box = calcPct();
      let finalRect;
      let kind = "box";
      if (moved && (box.w * rect.width) / 100 > 6 && (box.h * rect.height) / 100 > 6) {
        finalRect = box;
      } else {
        kind = "pin";
        const pw = Math.min(40, (72 / rect.width) * 100);
        const ph = Math.min(40, (52 / rect.height) * 100);
        const px = ((sx - rect.left) / rect.width) * 100;
        const py = ((sy - rect.top) / rect.height) * 100;
        finalRect = {
          x: clamp(px - pw / 2, 0, 100 - pw),
          y: clamp(py - ph / 2, 0, 100 - ph),
          w: pw,
          h: ph,
        };
      }
      createAnnotation(wrap.dataset.track, finalRect, kind);
    };

    const onUp = (ev) => {
      cur = { x: ev.clientX, y: ev.clientY };
      finish(ev, false);
    };
    const onCancel = (ev) => finish(ev, true);

    wrap.addEventListener("pointermove", onMove);
    wrap.addEventListener("pointerup", onUp);
    wrap.addEventListener("pointercancel", onCancel);
  });
}

function bindSyncScroll(stage) {
  const scrollers = $$(".shot-scroll", stage);
  scrollers.forEach((sc) => {
    sc.addEventListener(
      "scroll",
      () => {
        if (!ui.syncScroll || sc._syncMute) return;
        const ry = sc.scrollTop / Math.max(1, sc.scrollHeight - sc.clientHeight);
        const rx = sc.scrollLeft / Math.max(1, sc.scrollWidth - sc.clientWidth);
        for (const peer of scrollers) {
          if (peer === sc) continue;
          const ty = ry * (peer.scrollHeight - peer.clientHeight);
          const tx = rx * (peer.scrollWidth - peer.clientWidth);
          if (Math.abs(peer.scrollTop - ty) > 1 || Math.abs(peer.scrollLeft - tx) > 1) {
            peer._syncMute = true;
            peer.scrollTop = ty;
            peer.scrollLeft = tx;
            requestAnimationFrame(() => {
              peer._syncMute = false;
            });
          }
        }
      },
      { passive: true }
    );
  });
}

function renderAnnotateStage(stage, study) {
  const tracks = variantTracks(study).filter((t) => ui.visibleTracks.includes(t.id));
  const cols = h("div", { class: "cols" });
  stageResizeObserver = new ResizeObserver(() => renderAllBoxes());

  for (const t of tracks) {
    const overlay = svg("svg", { class: "ann-svg", viewBox: "0 0 400 300", preserveAspectRatio: "xMinYMin meet" });
    const wrap = h("div", { class: "shot-wrap", "data-track": t.id }, renderVisualSurface(study, t.variant), overlay);
    bindPointerAnnotate(wrap);
    stageResizeObserver.observe(wrap);

    cols.append(
      h(
        "section",
        { class: `col ${t.themeClass}`, "data-col": t.id, "aria-label": `${t.name} track` },
        buildColumnHeader(study, t),
        h("div", { class: "shot-scroll" }, h("div", { class: "shot-inner" }, wrap))
      )
    );
  }
  stage.append(cols);
  requestAnimationFrame(() => renderAllBoxes());
  bindSyncScroll(stage);
}

function renderWipeStage(stage, study) {
  const tracks = variantTracks(study);
  const L = tracks.find((t) => t.id === ui.wipeL) || tracks[0];
  const R = tracks.find((t) => t.id === ui.wipeR) || tracks[Math.min(1, tracks.length - 1)];
  if (!L || !R) return;

  const clipRect = $("#wipe-clip-rect");
  const overlay = svg("svg", { class: "wipe-svg", viewBox: "0 0 800 500", preserveAspectRatio: "xMinYMin meet" });
  const glowLine = svg("line", { class: "wipe-line-glow", x1: "400", y1: "0", x2: "400", y2: "500" });
  const crispLine = svg("line", { class: "wipe-line", x1: "400", y1: "0", x2: "400", y2: "500" });
  const knobG = svg(
    "g",
    {
      class: "wipe-knob-g",
      role: "slider",
      tabindex: "0",
      "aria-label": `Wipe divider between ${L.shortName} and ${R.shortName}`,
      "aria-valuemin": "0",
      "aria-valuemax": "100",
      "aria-valuenow": String(Math.round(ui.wipePos)),
    },
    svg("circle", { class: "wipe-knob-circle", cx: "0", cy: "0", r: "21" }),
    svg("line", { class: "wipe-knob-grip", x1: "-4", y1: "-7", x2: "-4", y2: "7" }),
    svg("line", { class: "wipe-knob-grip", x1: "4", y1: "-7", x2: "4", y2: "7" })
  );
  overlay.append(glowLine, crispLine, knobG);

  const wipeBox = h(
    "div",
    { class: "wipe", id: "wipe-box" },
    h("div", { class: "wipe-pane left" }, renderVisualSurface(study, L.variant)),
    h("div", { class: "wipe-pane top" }, renderVisualSurface(study, R.variant)),
    overlay,
    h("span", { class: `wipe-label l ${L.themeClass}`, text: L.name }),
    h("span", { class: `wipe-label r ${R.themeClass}`, text: R.name })
  );

  const syncWipeGeometry = () => {
    const frac = clamp(ui.wipePos, 0, 100) / 100;
    if (clipRect) {
      clipRect.setAttribute("x", frac.toFixed(4));
      clipRect.setAttribute("width", (1 - frac).toFixed(4));
    }
    const W = Math.max(200, wipeBox.clientWidth || 800);
    const H = Math.max(180, wipeBox.clientHeight || 500);
    const px = round2(frac * W);
    const ky = round2(Math.min(Math.max(90, H * 0.42), H - 40));
    overlay.setAttribute("viewBox", `0 0 ${W} ${H}`);
    for (const ln of [glowLine, crispLine]) {
      ln.setAttribute("x1", String(px));
      ln.setAttribute("x2", String(px));
      ln.setAttribute("y2", String(H));
    }
    knobG.setAttribute("transform", `translate(${px} ${ky})`);
    knobG.setAttribute("aria-valuenow", String(Math.round(ui.wipePos)));
  };

  const setFromClientX = (clientX) => {
    const r = wipeBox.getBoundingClientRect();
    if (!r.width) return;
    ui.wipePos = clamp(((clientX - r.left) / r.width) * 100, 0, 100);
    syncWipeGeometry();
  };

  wipeBox.addEventListener("pointerdown", (e) => {
    if (e.button !== 0) return;
    e.preventDefault();
    wipeBox.setPointerCapture(e.pointerId);
    setFromClientX(e.clientX);
    const onMove = (ev) => setFromClientX(ev.clientX);
    const onUp = () => {
      wipeBox.removeEventListener("pointermove", onMove);
      wipeBox.removeEventListener("pointerup", onUp);
      wipeBox.removeEventListener("pointercancel", onUp);
    };
    wipeBox.addEventListener("pointermove", onMove);
    wipeBox.addEventListener("pointerup", onUp);
    wipeBox.addEventListener("pointercancel", onUp);
    knobG.focus({ preventScroll: true });
  });

  knobG.addEventListener("keydown", (e) => {
    const step = e.shiftKey ? 10 : 2;
    const deltas = { ArrowLeft: -step, ArrowDown: -step, ArrowRight: step, ArrowUp: step };
    if (e.key in deltas) {
      e.preventDefault();
      ui.wipePos = clamp(ui.wipePos + deltas[e.key], 0, 100);
      syncWipeGeometry();
    } else if (e.key === "Home") {
      e.preventDefault();
      ui.wipePos = 0;
      syncWipeGeometry();
    } else if (e.key === "End") {
      e.preventDefault();
      ui.wipePos = 100;
      syncWipeGeometry();
    }
  });

  stageResizeObserver = new ResizeObserver(() => syncWipeGeometry());
  stageResizeObserver.observe(wipeBox);
  stage.append(h("div", { class: "wipe-area" }, h("div", { class: "wipe-inner" }, wipeBox)));
  requestAnimationFrame(syncWipeGeometry);
}

function renderLiveStage(stage, study) {
  if (ui.liveView === "diff") {
    const diffText = (study.line_diff || []).join("\n") || "No line differences between Variant A and Variant B.";
    stage.append(h("div", { class: "wipe-area" }, h("div", { class: "wipe-inner" }, renderDiffSurface(diffText))));
    return;
  }
  const tracks = variantTracks(study).filter((t) => ui.visibleTracks.includes(t.id));
  const cols = h("div", { class: "cols" });
  for (const t of tracks) {
    const body = ui.liveView === "raw"
      ? h("pre", { class: "gh-pre surface-body", text: t.variant.content || "" })
      : renderVisualSurface(study, t.variant);
    cols.append(
      h(
        "section",
        { class: `col ${t.themeClass}`, "data-col": t.id, "aria-label": `${t.name} interactive` },
        buildColumnHeader(study, t),
        h("div", { class: "shot-scroll" }, h("div", { class: "shot-inner" }, h("div", { class: "shot-wrap is-live" }, body)))
      )
    );
  }
  stage.append(cols);
  bindSyncScroll(stage);
}

/* ------------------------------------------------------------------ */
/* Annotations Lifecycle                                              */
/* ------------------------------------------------------------------ */
function createAnnotation(trackId, rectPct, kind) {
  const fb = activeFb();
  const nextN = fb.annotations.reduce((m, a) => Math.max(m, a.n || 0), 0) + 1;
  const ann = {
    id: `a${Date.now().toString(36)}${Math.random().toString(36).slice(2, 6)}`,
    n: nextN,
    study_id: ui.studyId,
    track: trackId,
    tag: ui.tag,
    kind,
    x: round2(rectPct.x),
    y: round2(rectPct.y),
    w: round2(rectPct.w),
    h: round2(rectPct.h),
    comment: "",
  };
  fb.annotations.push(ann);
  ui.activeAnnId = ann.id;
  if (ui.tagFilter !== "all" && ui.tagFilter !== ann.tag) ui.tagFilter = "all";
  ui.drawerOpen = true;
  ui.dtab = "annotations";
  renderTop();
  renderAllBoxes();
  renderDrawer();
  scheduleSave();

  const card = $(`.card[data-id="${ann.id}"]`);
  if (card) {
    card.scrollIntoView({ block: "nearest" });
    const ta = $("textarea", card);
    if (ta) ta.focus({ preventScroll: true });
  }
}

function markActiveHighlight() {
  $$("#stage .ann-g[data-id]").forEach((g) => g.classList.toggle("active", g.getAttribute("data-id") === ui.activeAnnId));
  $$("#cards .card[data-id]").forEach((c) => c.classList.toggle("active", c.dataset.id === ui.activeAnnId));
}

function selectAnnotation(id, fromStage) {
  ui.activeAnnId = id;
  if (fromStage) {
    ui.drawerOpen = true;
    ui.dtab = "annotations";
    const found = activeFb().annotations.find((a) => a.id === id);
    if (found && ui.tagFilter !== "all" && ui.tagFilter !== found.tag) ui.tagFilter = "all";
    renderTop();
    renderDrawer();
  }
  markActiveHighlight();
  const card = $(`.card[data-id="${id}"]`);
  if (card) card.scrollIntoView({ block: "nearest", behavior: "smooth" });
}

async function jumpToAnnotation(ann) {
  if (!ann) return;
  const targetStudyId = ann.study_id || ui.studyId;
  if (targetStudyId !== ui.studyId) {
    await selectStudy(targetStudyId);
  }
  ui.activeAnnId = ann.id;
  const study = activeStudy();
  const tracks = variantTracks(study);
  let rerender = false;
  if (ui.mode !== "annotate") {
    ui.mode = "annotate";
    rerender = true;
  }
  if (!ui.visibleTracks.includes(ann.track)) {
    ui.visibleTracks = tracks.map((t) => t.id).filter((id) => id === ann.track || ui.visibleTracks.includes(id));
    rerender = true;
  }
  if (rerender) {
    renderTop();
    renderCtx();
    renderStage();
    renderDrawer();
  } else {
    markActiveHighlight();
  }
  requestAnimationFrame(() => {
    const node = $(`#stage .ann-g[data-id="${ann.id}"]`);
    if (!node) return;
    node.scrollIntoView({ block: "center", inline: "center", behavior: "smooth" });
    node.classList.remove("pulse");
    void node.getBoundingClientRect();
    node.classList.add("pulse");
    setTimeout(() => node.classList.remove("pulse"), 2600);
  });
}

/* ------------------------------------------------------------------ */
/* Right Feedback Drawer                                              */
/* ------------------------------------------------------------------ */
function buildMinimapThumb(ann) {
  const bx = clamp(ann.x, 0, 94);
  const by = clamp(ann.y, 0, 92);
  const bw = clamp(ann.w, 6, 100 - bx);
  const bh = clamp(ann.h, 8, 100 - by);
  return h(
    "button",
    {
      type: "button",
      class: `thumb tag-${ann.tag}`,
      "aria-label": `Jump to annotation ${ann.n}`,
      title: `Area [${ann.x}%, ${ann.y}%, ${ann.w}%, ${ann.h}%] — click to locate`,
      onClick: () => jumpToAnnotation(ann),
    },
    svg(
      "svg",
      { class: "thumb-svg", viewBox: "0 0 100 100", preserveAspectRatio: "none", "aria-hidden": "true" },
      svg("rect", { class: "thumb-bg", x: "0", y: "0", width: "100", height: "100" }),
      svg("line", { class: "thumb-grid", x1: "0", y1: "33", x2: "100", y2: "33" }),
      svg("line", { class: "thumb-grid", x1: "0", y1: "66", x2: "100", y2: "66" }),
      svg("rect", { class: "thumb-box", x: String(bx), y: String(by), width: String(bw), height: String(bh), rx: "3" })
    )
  );
}

function buildAnnotationCard(ann) {
  const studyId = ann.study_id || ui.studyId;
  const studyObj = ui.studyCache[studyId];
  const tracks = variantTracks(studyObj);
  const trackName = (tracks.find((t) => t.id === ann.track) || {}).shortName || ann.track;
  const studyShort = SHORT_STUDY_TITLES[studyId] || studyId;
  const fb = ui.feedbackByStudy[studyId] || activeFb();

  const ta = h("textarea", {
    rows: "2",
    "aria-label": `Comment for annotation ${ann.n}`,
    placeholder: "What works here, or what should change? Enter to save.",
    value: ann.comment,
  });
  ta.addEventListener("input", () => {
    ann.comment = ta.value;
    if (studyId === ui.studyId) scheduleSave();
  });
  ta.addEventListener("focus", () => {
    ui.activeAnnId = ann.id;
    markActiveHighlight();
  });
  ta.addEventListener("keydown", (e) => {
    if (e.key === "Enter" && !e.shiftKey) {
      e.preventDefault();
      ann.comment = ta.value;
      ta.blur();
      if (studyId === ui.studyId) {
        saveNow().then(() => toast(`Saved highlight #${ann.n}.`)).catch(() => {});
      }
    }
  });

  const sel = h(
    "select",
    { class: "tag-select", "aria-label": `Tag for annotation ${ann.n}` },
    TAGS.map((t) => h("option", { value: t.id, selected: t.id === ann.tag, text: t.name }))
  );
  sel.addEventListener("change", () => {
    ann.tag = sel.value;
    if (studyId === ui.studyId) scheduleSave();
    renderAllBoxes();
    renderDrawer();
  });

  const card = h(
    "article",
    { class: `card tag-${ann.tag}${ann.id === ui.activeAnnId ? " active" : ""}`, "data-id": ann.id },
    h(
      "div",
      { class: "card-top" },
      buildMinimapThumb(ann),
      h(
        "div",
        { class: "card-meta" },
        h("div", { class: "row" }, h("span", { class: "num", text: `#${ann.n}` }), sel),
        h("div", { class: "where" }, h("b", { text: trackName }), ` · ${studyShort}`),
        h("button", { type: "button", class: "go-link", onClick: () => jumpToAnnotation(ann) }, "Show on preview")
      ),
      h(
        "button",
        {
          type: "button",
          class: "del",
          "aria-label": `Delete annotation ${ann.n}`,
          title: "Delete highlight",
          onClick: () => {
            fb.annotations = fb.annotations.filter((x) => x.id !== ann.id);
            if (ui.activeAnnId === ann.id) ui.activeAnnId = null;
            if (studyId === ui.studyId) scheduleSave();
            renderTop();
            renderAllBoxes();
            renderDrawer();
            toast(`Deleted #${ann.n}.`);
          },
        },
        icon("trash")
      )
    ),
    ta
  );
  card.addEventListener("click", (e) => {
    if (e.target.closest("textarea,select,button")) return;
    jumpToAnnotation(ann);
  });
  return card;
}

function collectSections(study) {
  if (!study || !Array.isArray(study.variants)) return [];
  const seen = new Map();
  for (const v of study.variants) {
    for (const sec of v.sections || []) {
      if (sec.id && !seen.has(sec.id)) {
        seen.set(sec.id, sec.title || sec.id);
      }
    }
  }
  return Array.from(seen.entries()).map(([id, name]) => ({ id, name }));
}

function renderDrawer() {
  $$(".drawer-tabs [data-dtab]").forEach((b) => {
    const active = b.dataset.dtab === ui.dtab;
    b.setAttribute("aria-selected", String(active));
    b.tabIndex = active ? 0 : -1;
  });
  $("#dp-ann").hidden = ui.dtab !== "annotations";
  $("#dp-mix").hidden = ui.dtab !== "mix";

  $$("#f-scope [data-scope]").forEach((b) => {
    b.setAttribute("aria-checked", String(b.dataset.scope === ui.scope));
  });

  const tf = $("#f-tag");
  tf.replaceChildren(
    h(
      "button",
      {
        type: "button",
        role: "radio",
        class: "chip",
        "aria-checked": String(ui.tagFilter === "all"),
        onClick: () => {
          ui.tagFilter = "all";
          renderDrawer();
        },
      },
      "All tags"
    ),
    ...TAGS.map((t) =>
      h(
        "button",
        {
          type: "button",
          role: "radio",
          class: `chip tag-${t.id}`,
          "aria-checked": String(ui.tagFilter === t.id),
          onClick: () => {
            ui.tagFilter = t.id;
            renderDrawer();
          },
        },
        h("span", { class: "sw" }),
        t.name
      )
    )
  );

  const study = activeStudy();
  const fb = activeFb();
  const shortTitle = SHORT_STUDY_TITLES[ui.studyId] || (study && study.title) || ui.studyId || "study";
  $("#page-note-summary").textContent = `Add general comment for ${shortTitle}`;
  const pnInput = $("#page-note-input");
  if (document.activeElement !== pnInput) pnInput.value = fb.page_note || "";
  $("#page-note").classList.toggle("has-note", Boolean((fb.page_note || "").trim()));

  // Gather annotations across active study or all loaded studies
  const pool = ui.scope === "all"
    ? Object.entries(ui.feedbackByStudy).flatMap(([sid, f]) => ((f && f.annotations) || []).map((a) => ({ ...a, study_id: sid })))
    : fb.annotations.map((a) => ({ ...a, study_id: ui.studyId }));
  const filtered = pool
    .filter((a) => ui.tagFilter === "all" || a.tag === ui.tagFilter)
    .sort((a, b) => (b.n || 0) - (a.n || 0));

  const cardsEl = $("#cards");
  if (!filtered.length) {
    cardsEl.replaceChildren(
      h(
        "div",
        { class: "empty" },
        pool.length
          ? "No highlights match this tag filter."
          : [
              h("b", { text: "No highlights yet." }),
              h("br"),
              "In Annotate mode, choose a tag (1–4), then drag over any card area or click once to drop a pin.",
            ]
      )
    );
  } else {
    cardsEl.replaceChildren(...filtered.map(buildAnnotationCard));
  }

  // Pick & Mix pane
  const tracks = variantTracks(study);
  const sections = collectSections(study);
  const pickValues = [
    ...tracks.map((t) => ({ id: t.id, name: t.shortName, cls: t.themeClass })),
    { id: "drop", name: "Drop", cls: "track-drop" },
    { id: "custom", name: "Custom", cls: "track-custom" },
  ];

  const mixEl = $("#mix");
  mixEl.replaceChildren(
    h(
      "div",
      { class: "mix-row" },
      h("div", { class: "t" }, h("span", { text: "Whole-page favourite" }), h("span", { class: "k", text: "Synced with ★ header" })),
      h(
        "div",
        { class: "pills", role: "radiogroup", "aria-label": "Whole-page favourite" },
        tracks.map((t) =>
          h(
            "button",
            {
              type: "button",
              role: "radio",
              class: `pick-chip ${t.themeClass}`,
              "aria-checked": String(fb.page_pick === t.id),
              onClick: () => {
                fb.page_pick = fb.page_pick === t.id ? "" : t.id;
                scheduleSave();
                renderDrawer();
                renderStage();
              },
            },
            t.shortName
          )
        )
      )
    ),
    ...sections.map((sec, idx) => {
      const curPick = fb.sections[sec.id] || "";
      const curNote = fb.section_notes[sec.id] || "";
      const noteInput = h("input", {
        class: "input",
        type: "text",
        "aria-label": `Mix note for ${sec.name}`,
        placeholder: "Describe custom mix (e.g. Variant A badges + Variant C Discord callout)...",
        value: curNote,
        hidden: curPick !== "custom" && !curNote,
      });
      noteInput.addEventListener("input", () => {
        if (noteInput.value.trim()) fb.section_notes[sec.id] = noteInput.value;
        else delete fb.section_notes[sec.id];
        scheduleSave();
      });

      return h(
        "div",
        { class: "mix-row", "data-section-row": sec.id },
        h("div", { class: "t" }, h("span", { text: `${idx + 1}. ${sec.name}` }), h("span", { class: "k", text: sec.id })),
        h(
          "div",
          { class: "pills", role: "radiogroup", "aria-label": sec.name },
          pickValues.map((pv) =>
            h(
              "button",
              {
                type: "button",
                role: "radio",
                class: `pick-chip ${pv.cls}`,
                "aria-checked": String(curPick === pv.id),
                onClick: () => {
                  if (fb.sections[sec.id] === pv.id) delete fb.sections[sec.id];
                  else fb.sections[sec.id] = pv.id;
                  scheduleSave();
                  renderDrawer();
                  if (pv.id === "custom" && fb.sections[sec.id] === "custom") {
                    const inp = $(`[data-section-row="${sec.id}"] .input`);
                    if (inp) inp.focus();
                  }
                },
              },
              pv.name
            )
          )
        ),
        noteInput
      );
    })
  );

  // Quick decisions: overall verdict + study-specific quick option pills
  const verdictChoices = [
    ...tracks.map((t) => {
      const letter = String.fromCharCode(97 + t.idx);
      const id = t.idx < 4 ? `prefer_${letter}` : `pick:${t.id}`;
      return { id, name: `Prefer ${String.fromCharCode(65 + t.idx)}`, cls: t.themeClass };
    }),
    { id: "merge_best", name: "Merge Best (Pick & Mix)", cls: "track-2" },
    { id: "needs_revision", name: "Needs Revision", cls: "track-custom" },
    { id: "reject_all", name: "Reject All", cls: "track-drop" },
  ];

  const studyExtraOpts = STUDY_QUICK_OPTIONS[ui.studyId] || [];
  $("#decisions").replaceChildren(
    h(
      "div",
      { class: "mix-row" },
      h("div", { class: "t" }, h("span", { text: "Overall study verdict" }), fb.decision ? h("span", { class: "k", text: fb.decision }) : null),
      h(
        "div",
        { class: "pills", role: "radiogroup", "aria-label": "Overall study verdict" },
        verdictChoices.map((vc) =>
          h(
            "button",
            {
              type: "button",
              role: "radio",
              class: `pick-chip ${vc.cls}`,
              "aria-checked": String(fb.decision === vc.id),
              onClick: () => {
                fb.decision = fb.decision === vc.id ? "" : vc.id;
                scheduleSave();
                renderDrawer();
              },
            },
            vc.name
          )
        )
      )
    ),
    ...studyExtraOpts.map((opt) =>
      h(
        "div",
        { class: "mix-row" },
        h("div", { class: "t", text: opt.name }),
        h(
          "div",
          { class: "pills", role: "radiogroup", "aria-label": opt.name },
          opt.values.map((val) =>
            h(
              "button",
              {
                type: "button",
                role: "radio",
                class: "pick-chip track-2",
                "aria-checked": String(fb.options[opt.id] === val.id),
                onClick: () => {
                  if (fb.options[opt.id] === val.id) delete fb.options[opt.id];
                  else fb.options[opt.id] = val.id;
                  scheduleSave();
                  renderDrawer();
                },
              },
              val.name
            )
          )
        )
      )
    )
  );

  const gn = $("#general-notes");
  if (document.activeElement !== gn) gn.value = fb.notes || "";
}

/* ------------------------------------------------------------------ */
/* Loading & Navigation                                               */
/* ------------------------------------------------------------------ */
async function fetchStudyIntoCache(studyId, blindOverride = null) {
  const qs = new URLSearchParams({ action: "get", study_id: studyId });
  if (blindOverride === false) qs.set("blind", "false");
  const data = await apiGet(`/api/sims/ab?${qs.toString()}`);
  if (data && data.study) {
    ui.studyCache[studyId] = data.study;
    if (!ui.feedbackByStudy[studyId] || data.study.feedback) {
      ui.feedbackByStudy[studyId] = normalizeFeedback(studyId, data.study.feedback);
    }
  }
  return data ? data.study : null;
}

async function selectStudy(studyId) {
  if (!studyId) return;
  if (saveTimer && ui.studyId && ui.studyId !== studyId) {
    try {
      await saveNow();
    } catch (_err) {
      // continue switching
    }
  }
  ui.studyId = studyId;
  ui.activeAnnId = null;
  ui.maskOverride = null;
  ui.visibleTracks = null;
  syncHash();

  if (!ui.studyCache[studyId]) {
    try {
      await fetchStudyIntoCache(studyId);
    } catch (err) {
      toast(`Failed to load ${studyId}: ${err.message}`);
    }
  }
  const fb = activeFb();
  if (fb.updated_at) {
    setSaveStatus(
      "saved",
      `Loaded ${new Date(fb.updated_at).toLocaleTimeString("en-AU", { hour: "numeric", minute: "2-digit" })}`
    );
  } else {
    setSaveStatus("", "Not saved yet");
  }
  ensureTrackSelection(activeStudy());
  renderAll();
}

function renderAll() {
  renderTop();
  renderCtx();
  renderStage();
  renderDrawer();
}

/* ------------------------------------------------------------------ */
/* Static Event Bindings                                              */
/* ------------------------------------------------------------------ */
function bindShellEvents() {
  $("#study-tabs").addEventListener("keydown", (e) => {
    if (!ui.studies.length) return;
    const delta = e.key === "ArrowRight" ? 1 : (e.key === "ArrowLeft" ? -1 : 0);
    if (!delta) return;
    e.preventDefault();
    const idx = Math.max(0, ui.studies.findIndex((s) => s.study_id === ui.studyId));
    const next = ui.studies[(idx + delta + ui.studies.length) % ui.studies.length];
    selectStudy(next.study_id).then(() => {
      const btn = $(`#study-tabs [data-study="${next.study_id}"]`);
      if (btn) btn.focus();
    });
  });

  $("#mode-switch").addEventListener("click", (e) => {
    const btn = e.target.closest("[data-mode]");
    if (!btn) return;
    ui.mode = btn.dataset.mode;
    syncHash();
    renderAll();
  });

  $("#blind-toggle").addEventListener("click", async () => {
    const study = activeStudy();
    if (!study) return;
    const currentlyBlind = isBlindActive(study);
    if (currentlyBlind) {
      try {
        const res = await apiPost("/api/ab/feedback", { action: "reveal", study_id: study.study_id });
        if (res && res.study) ui.studyCache[study.study_id] = res.study;
        ui.maskOverride = false;
        renderAll();
        toast("Provenance labels revealed.");
      } catch (err) {
        toast(`Reveal failed: ${err.message}`);
      }
    } else {
      ui.maskOverride = true;
      renderAll();
      toast("Blind Mode re-masked for unbiased review.");
    }
  });

  $("#drawer-toggle").addEventListener("click", () => {
    ui.drawerOpen = !ui.drawerOpen;
    renderTop();
  });

  $(".drawer-tabs").addEventListener("click", (e) => {
    const btn = e.target.closest("[data-dtab]");
    if (!btn) return;
    ui.dtab = btn.dataset.dtab;
    renderDrawer();
  });

  $("#f-scope").addEventListener("click", (e) => {
    const btn = e.target.closest("[data-scope]");
    if (!btn) return;
    ui.scope = btn.dataset.scope;
    renderTop();
    renderDrawer();
  });

  $("#page-note-input").addEventListener("input", (e) => {
    activeFb().page_note = e.target.value;
    $("#page-note").classList.toggle("has-note", Boolean(e.target.value.trim()));
    scheduleSave();
  });

  $("#general-notes").addEventListener("input", (e) => {
    activeFb().notes = e.target.value;
    scheduleSave();
  });

  $("#save-copy").addEventListener("click", async () => {
    const btn = $("#save-copy");
    btn.disabled = true;
    try {
      const res = await saveNow();
      const md = (res && res.summary_markdown) || "";
      const copied = md ? await copyText(md) : false;
      toast(
        copied
          ? "Saved to feedback.md and copied Markdown summary to clipboard."
          : "Saved to feedback.md in .omo/run/ab_studio/."
      );
    } catch (_err) {
      toast("Could not save summary to Command Center.");
    } finally {
      btn.disabled = false;
    }
  });

  $("#finalize-btn").addEventListener("click", async () => {
    const btn = $("#finalize-btn");
    btn.disabled = true;
    try {
      await finalizeDecision();
    } finally {
      btn.disabled = false;
    }
  });

  $("#reset-btn").addEventListener("click", async () => {
    const btn = $("#reset-btn");
    const label = $("span", btn);
    if (!resetArmedTimer) {
      btn.classList.add("confirm");
      label.textContent = "Click again to clear";
      resetArmedTimer = setTimeout(() => {
        btn.classList.remove("confirm");
        label.textContent = "Reset";
        resetArmedTimer = null;
      }, 3800);
      return;
    }
    clearTimeout(resetArmedTimer);
    resetArmedTimer = null;
    btn.classList.remove("confirm");
    label.textContent = "Reset";
    clearTimeout(saveTimer);
    if (!ui.studyId) return;
    try {
      const res = await apiPost("/api/ab/feedback", { action: "reset", study_id: ui.studyId });
      if (res && res.study) ui.studyCache[ui.studyId] = res.study;
      ui.feedbackByStudy[ui.studyId] = emptyFeedback(ui.studyId);
      ui.activeAnnId = null;
      const row = ui.studies.find((s) => s.study_id === ui.studyId);
      if (row) {
        row.status = "open";
        row.decision = null;
      }
      setSaveStatus("", "Not saved yet");
      renderAll();
      toast("Cleared feedback for this study.");
    } catch (err) {
      toast(`Reset failed: ${err.message}`);
    }
  });

  document.addEventListener("keydown", (e) => {
    if (e.target.closest("input,textarea,select,[contenteditable]") || e.ctrlKey || e.metaKey || e.altKey) return;
    const tagObj = TAGS.find((t) => t.key === e.key);
    if (tagObj && ui.mode === "annotate") {
      setTag(tagObj.id);
      toast(`Highlight tag: ${tagObj.name}`);
      return;
    }
    if (e.key === "Escape" && ui.activeAnnId) {
      ui.activeAnnId = null;
      markActiveHighlight();
    }
  });

  window.addEventListener("hashchange", () => {
    const parsed = parseHash();
    if (parsed.mode && ["annotate", "wipe", "live"].includes(parsed.mode)) ui.mode = parsed.mode;
    if (parsed.session && parsed.session !== ui.studyId) {
      selectStudy(parsed.session);
    } else {
      renderAll();
    }
  });
}

async function boot() {
  bindShellEvents();
  const route = parseHash();
  if (route.mode && ["annotate", "wipe", "live"].includes(route.mode)) ui.mode = route.mode;
  try {
    const listData = await apiGet("/api/sims/ab?action=list&limit=40");
    const preferredOrder = [
      "ab-sim247-readme",
      "ab-sim247-wiki",
      "ab-obsidian-storefront",
      "ab-sim247-funding",
      "ab-sample-copy-slop",
    ];
    const rows = (listData && listData.studies) || [];
    rows.sort((a, b) => {
      const ia = preferredOrder.indexOf(a.study_id);
      const ib = preferredOrder.indexOf(b.study_id);
      if (ia !== -1 && ib !== -1) return ia - ib;
      if (ia !== -1) return -1;
      if (ib !== -1) return 1;
      return String(a.study_id).localeCompare(String(b.study_id));
    });
    ui.studies = rows;

    const initial = (route.session && rows.some((s) => s.study_id === route.session))
      ? route.session
      : (rows[0] ? rows[0].study_id : "");

    if (initial) {
      await selectStudy(initial);
      // Warm remaining studies in background so All-studies annotations & tabs switch instantaneously
      for (const s of rows) {
        if (s.study_id !== initial) {
          fetchStudyIntoCache(s.study_id).then(() => {
            if (ui.scope === "all") {
              renderTop();
              renderDrawer();
            }
          }).catch(() => {});
        }
      }
    } else {
      renderAll();
    }
  } catch (err) {
    setSaveStatus("error", `Load failed: ${err.message}`);
    toast(`Could not load A/B studies: ${err.message}`);
  }
}

if (typeof window !== "undefined" && typeof document !== "undefined") {
  boot();
} else if (typeof module !== "undefined" && module.exports) {
  module.exports = {
    buildShieldMeta,
    cleanSummary,
    extractHtmlAttr,
    isSafeHref,
    parseMarkdownBlocks,
    parseShieldLine,
    stripHtmlTagsPlain,
  };
}
