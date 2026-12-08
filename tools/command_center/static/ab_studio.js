// A/B Comparison Studio UI for SimsOnline Command Center.
// Strict DOM safety: uses el()/textContent + SVG viewBox/clipPath only (zero raw HTML injection, zero inline style mutation).
"use strict";

const abState = {
  studies: [],
  activeStudyId: null,
  study: null,
  loading: false,
  saving: false,
  markdownRaw: false,
  visualMode: "side",      // side | wipe | iframe
  visualViewport: "1440",  // 1440 | 390
  wipePos: 50,
  annTool: "box",          // box | pin
  annSeverity: "note",     // note | blocker | polish | win
  annotations: [],
  sections: {},
  decisionNotes: "",
  lastExport: null,
  compareRunA: "",
  compareRunB: "",
  compareScenario: "",
  newOpen: false,
  newKind: "markdown",
  newTitle: "",
  newPrompt: "",
  newA: "",
  newB: "",
};

async function abPost(url, body) {
  const res = await fetch(url, {
    method: "POST",
    credentials: "same-origin",
    headers: { "Content-Type": "application/json" },
    body: JSON.stringify(body),
  });
  let data = null;
  try {
    data = await res.json();
  } catch (_err) {
    data = null;
  }
  if (!res.ok) {
    const detail = (data && (data.detail || data.error)) || `HTTP ${res.status}`;
    throw new Error(`${url}: ${detail}`);
  }
  return data;
}

async function loadAbList() {
  abState.loading = true;
  try {
    const data = await apiGet("/api/sims/ab?action=list&limit=40");
    abState.studies = data.studies || [];
    if (abState.activeStudyId && (!abState.study || abState.study.study_id !== abState.activeStudyId)) {
      await loadAbStudy(abState.activeStudyId);
    } else if (!abState.activeStudyId && abState.studies.length) {
      await loadAbStudy(abState.studies[0].study_id);
    }
  } catch (err) {
    toast(err.message, "err");
  } finally {
    abState.loading = false;
    if (state.activeTab === "ab") renderAbTab();
  }
}

async function loadAbStudy(studyId, blindOverride = null) {
  if (!studyId) return;
  abState.activeStudyId = studyId;
  if (typeof state === "object" && state.activeTab === "ab") {
    const targetHash = `#tab=ab&session=${encodeURIComponent(studyId)}`;
    if (window.location.hash !== targetHash) {
      history.replaceState(null, "", targetHash);
    }
  }
  abState.loading = true;
  try {
    const qs = new URLSearchParams({ action: "get", study_id: studyId });
    if (blindOverride === false) qs.set("blind", "false");
    else if (blindOverride === true) qs.set("blind", "true");
    const data = await apiGet(`/api/sims/ab?${qs}`);
    abState.study = data.study || null;
    const fb = (abState.study && abState.study.feedback) || {};
    abState.annotations = Array.isArray(fb.annotations) ? fb.annotations.slice() : [];
    abState.sections = fb.sections && typeof fb.sections === "object" ? { ...fb.sections } : {};
    abState.decisionNotes = fb.notes || "";
  } catch (err) {
    toast(err.message, "err");
  } finally {
    abState.loading = false;
    if (state.activeTab === "ab") renderAbTab();
  }
}

async function submitAbDecision(decision) {
  if (!abState.study) return;
  abState.saving = true;
  renderAbTab();
  try {
    const res = await abPost("/api/ab/feedback", {
      action: "decide",
      study_id: abState.study.study_id,
      decision,
      notes: abState.decisionNotes,
      sections: abState.sections,
      annotations: abState.annotations,
      reviewer: "human",
    });
    abState.study = res.study || abState.study;
    toast(`Saved decision: ${decision}`, "ok");
    await loadAbList();
  } catch (err) {
    toast(err.message, "err");
  } finally {
    abState.saving = false;
    renderAbTab();
  }
}

async function revealActiveAbStudy() {
  if (!abState.study) return;
  try {
    const res = await abPost("/api/ab/feedback", {
      action: "reveal",
      study_id: abState.study.study_id,
    });
    abState.study = res.study || abState.study;
    toast("Provenance labels revealed", "ok");
    renderAbTab();
  } catch (err) {
    toast(err.message, "err");
  }
}

async function createCustomAbStudy() {
  try {
    const res = await abPost("/api/ab/feedback", {
      action: "create",
      kind: abState.newKind,
      title: abState.newTitle || "A/B Comparison",
      prompt: abState.newPrompt,
      variant_a: abState.newA,
      variant_b: abState.newB,
    });
    abState.newOpen = false;
    abState.study = res.study || null;
    abState.activeStudyId = abState.study ? abState.study.study_id : null;
    toast("Created A/B study (Blind Mode active)", "ok");
    await loadAbList();
  } catch (err) {
    toast(err.message, "err");
  }
}

async function createRunCompareAbStudy() {
  try {
    const res = await abPost("/api/ab/feedback", {
      action: "compare_runs",
      run_a: abState.compareRunA.trim() || undefined,
      run_b: abState.compareRunB.trim() || undefined,
      scenario: abState.compareScenario.trim() || undefined,
    });
    abState.study = res.study || null;
    abState.activeStudyId = abState.study ? abState.study.study_id : null;
    toast("Created run comparison study", "ok");
    await loadAbList();
  } catch (err) {
    toast(err.message, "err");
  }
}

async function exportActiveAb(format) {
  if (!abState.study) return;
  const action = format === "html" ? "export_html" : "export_artifact";
  try {
    const res = await abPost("/api/ab/feedback", { action, study_id: abState.study.study_id });
    abState.lastExport = res;
    toast(`Exported ${format.toUpperCase()} artifact`, "ok");
    renderAbTab();
  } catch (err) {
    toast(err.message, "err");
  }
}

function renderSafeMarkdown(text) {
  const container = el("div", { className: "ab-md-body" });
  const normalized = String(text || "")
    .replace(/<\/?(?:p|div)\b[^>]*>/gi, "\n")
    .replace(/<a\b[^>]*>\s*<img\b[^>]*alt=["']([^"']+)["'][^>]*\/?>\s*<\/a>/gi, "[$1]")
    .replace(/<img\b[^>]*alt=["']([^"']+)["'][^>]*\/?>/gi, "[$1]")
    .replace(/<a\b[^>]*>([\s\S]*?)<\/a>/gi, "$1")
    .replace(/<br\s*\/?>/gi, "\n");
  const lines = normalized.split(/\r?\n/);
  let inCode = false;
  let codeLines = [];
  let listItems = [];

  const flushList = () => {
    if (!listItems.length) return;
    container.appendChild(
      el("ul", { className: "ab-md-list" }, listItems.map((it) => el("li", { textContent: it })))
    );
    listItems = [];
  };

  for (const line of lines) {
    if (line.trim().startsWith("```")) {
      flushList();
      if (inCode) {
        container.appendChild(el("pre", { className: "code-block", textContent: codeLines.join("\n") }));
        codeLines = [];
        inCode = false;
      } else {
        inCode = true;
      }
      continue;
    }
    if (inCode) {
      codeLines.push(line);
      continue;
    }
    const hm = /^(#{1,4})\s+(.+)$/.exec(line);
    if (hm) {
      flushList();
      const lvl = Math.min(4, hm[1].length);
      container.appendChild(el(`h${lvl}`, { className: "ab-md-heading", textContent: hm[2] }));
      continue;
    }
    const lm = /^[-*]\s+(.+)$/.exec(line.trim());
    if (lm) {
      listItems.push(lm[1]);
      continue;
    }
    flushList();
    if (line.trim()) {
      container.appendChild(el("p", { className: "ab-md-p", textContent: line }));
    }
  }
  flushList();
  if (inCode && codeLines.length) {
    container.appendChild(el("pre", { className: "code-block", textContent: codeLines.join("\n") }));
  }
  return container;
}

function svgEl(tag, attrs = null, children = null) {
  const node = document.createElementNS("http://www.w3.org/2000/svg", tag);
  if (attrs) {
    for (const [k, v] of Object.entries(attrs)) {
      if (v !== null && v !== undefined) node.setAttribute(k, String(v));
    }
  }
  if (children) {
    for (const child of Array.isArray(children) ? children : [children]) {
      if (child) node.appendChild(child);
    }
  }
  return node;
}

function buildVisualPane(variant, study, allPanes) {
  const wrap = el("div", { className: "ab-visual-pane" });
  const stage = el("div", { className: "ab-visual-stage" });

  const mediaUrl = variant.asset_url || "";
  if (mediaUrl) {
    stage.appendChild(el("img", { className: "ab-visual-img", src: mediaUrl, alt: variant.display_label }));
  } else {
    stage.appendChild(renderSafeMarkdown(variant.content || "(no asset attached)"));
  }

  const overlay = svgEl("svg", {
    class: "ab-ann-overlay",
    viewBox: "0 0 100 100",
    preserveAspectRatio: "none",
  });

  const drawOverlay = () => {
    while (overlay.firstChild) overlay.removeChild(overlay.firstChild);
    for (const ann of abState.annotations.filter((a) => a.variant_id === variant.id)) {
      if (ann.kind === "pin") {
        overlay.appendChild(
          svgEl("circle", {
            cx: ann.x.toFixed(1),
            cy: ann.y.toFixed(1),
            r: "2.2",
            class: `ab-svg-pin is-${ann.severity || "note"}`,
          })
        );
      } else {
        overlay.appendChild(
          svgEl("rect", {
            x: ann.x.toFixed(1),
            y: ann.y.toFixed(1),
            width: Math.max(1.5, ann.w).toFixed(1),
            height: Math.max(1.5, ann.h).toFixed(1),
            class: `ab-svg-box is-${ann.severity || "note"}`,
          })
        );
      }
    }
  };
  drawOverlay();

  let dragStart = null;
  const pctPoint = (evt) => {
    const rect = overlay.getBoundingClientRect();
    const x = Math.max(0, Math.min(100, ((evt.clientX - rect.left) / Math.max(1, rect.width)) * 100));
    const y = Math.max(0, Math.min(100, ((evt.clientY - rect.top) / Math.max(1, rect.height)) * 100));
    return { x, y };
  };

  overlay.addEventListener("pointerdown", (evt) => {
    dragStart = pctPoint(evt);
    overlay.setPointerCapture(evt.pointerId);
  });
  overlay.addEventListener("pointerup", (evt) => {
    if (!dragStart) return;
    const end = pctPoint(evt);
    const dx = Math.abs(end.x - dragStart.x);
    const dy = Math.abs(end.y - dragStart.y);
    const isPin = abState.annTool === "pin" || (dx < 2 && dy < 2);
    const comment = window.prompt("Annotation note:", "") || "";
    const rec = isPin
      ? {
          id: `ann-${abState.annotations.length + 1}`,
          variant_id: variant.id,
          kind: "pin",
          x: Number(end.x.toFixed(1)),
          y: Number(end.y.toFixed(1)),
          w: 8,
          h: 8,
          severity: abState.annSeverity,
          comment: comment || "Pinned point",
        }
      : {
          id: `ann-${abState.annotations.length + 1}`,
          variant_id: variant.id,
          kind: "box",
          x: Number(Math.min(dragStart.x, end.x).toFixed(1)),
          y: Number(Math.min(dragStart.y, end.y).toFixed(1)),
          w: Number(Math.max(2, dx).toFixed(1)),
          h: Number(Math.max(2, dy).toFixed(1)),
          severity: abState.annSeverity,
          comment: comment || "Highlighted region",
        };
    dragStart = null;
    abState.annotations.push(rec);
    renderAbTab();
  });

  stage.appendChild(overlay);
  wrap.appendChild(stage);

  // Proportional sync scrolling across visual panes
  allPanes.push(wrap);
  wrap.addEventListener("scroll", () => {
    const maxY = Math.max(1, wrap.scrollHeight - wrap.clientHeight);
    const ratio = wrap.scrollTop / maxY;
    for (const peer of allPanes) {
      if (peer === wrap) continue;
      const peerMax = Math.max(1, peer.scrollHeight - peer.clientHeight);
      peer.scrollTop = ratio * peerMax;
    }
  });
  return wrap;
}

function buildVisualCompareView(study) {
  const variants = study.variants || [];
  const toolbar = el("div", { className: "row-between mb-8" }, [
    el("div", { className: "chip-group" }, [
      el("button", {
        type: "button",
        className: `chip ${abState.visualMode === "side" ? "is-active" : ""}`,
        textContent: "Annotate Side-by-Side",
        onClick: () => { abState.visualMode = "side"; renderAbTab(); },
      }),
      el("button", {
        type: "button",
        className: `chip ${abState.visualMode === "wipe" ? "is-active" : ""}`,
        textContent: "Wipe Compare",
        onClick: () => { abState.visualMode = "wipe"; renderAbTab(); },
      }),
      el("button", {
        type: "button",
        className: `chip ${abState.visualMode === "iframe" ? "is-active" : ""}`,
        textContent: "Sandboxed HTML",
        onClick: () => { abState.visualMode = "iframe"; renderAbTab(); },
      }),
    ]),
    el("div", { className: "chip-group" }, [
      el("button", {
        type: "button",
        className: `chip ${abState.annTool === "box" ? "is-active" : ""}`,
        textContent: "Box",
        onClick: () => { abState.annTool = "box"; renderAbTab(); },
      }),
      el("button", {
        type: "button",
        className: `chip ${abState.annTool === "pin" ? "is-active" : ""}`,
        textContent: "Pin",
        onClick: () => { abState.annTool = "pin"; renderAbTab(); },
      }),
      ...["note", "blocker", "polish", "win"].map((sev, idx) =>
        el("button", {
          type: "button",
          className: `chip ${abState.annSeverity === sev ? "is-active" : ""}`,
          textContent: `${idx + 1}:${sev}`,
          onClick: () => { abState.annSeverity = sev; renderAbTab(); },
        })
      ),
    ]),
  ]);

  if (abState.visualMode === "wipe" && variants.length >= 2 && variants[0].asset_url && variants[1].asset_url) {
    const clipRect = svgEl("rect", { x: "0", y: "0", width: abState.wipePos, height: "100" });
    const divider = svgEl("line", { x1: abState.wipePos, y1: "0", x2: abState.wipePos, y2: "100", class: "ab-wipe-line" });
    const wipeSvg = svgEl("svg", { viewBox: "0 0 100 100", preserveAspectRatio: "none", class: "ab-wipe-svg" }, [
      svgEl("defs", null, [svgEl("clipPath", { id: "ab-wipe-clip" }, clipRect)]),
      svgEl("image", { href: variants[0].asset_url, x: "0", y: "0", width: "100", height: "100" }),
      svgEl("image", { href: variants[1].asset_url, x: "0", y: "0", width: "100", height: "100", "clip-path": "url(#ab-wipe-clip)" }),
      divider,
    ]);
    const slider = el("input", {
      type: "range",
      min: "0",
      max: "100",
      value: String(abState.wipePos),
      onInput: (e) => {
        abState.wipePos = Number(e.target.value);
        clipRect.setAttribute("width", String(abState.wipePos));
        divider.setAttribute("x1", String(abState.wipePos));
        divider.setAttribute("x2", String(abState.wipePos));
      },
    });
    return el("div", { className: "stack" }, [toolbar, wipeSvg, slider]);
  }

  if (abState.visualMode === "iframe") {
    const vpToggle = el("div", { className: "chip-group mb-8" }, [
      el("button", {
        type: "button",
        className: `chip ${abState.visualViewport === "1440" ? "is-active" : ""}`,
        textContent: "1440px Desktop",
        onClick: () => { abState.visualViewport = "1440"; renderAbTab(); },
      }),
      el("button", {
        type: "button",
        className: `chip ${abState.visualViewport === "390" ? "is-active" : ""}`,
        textContent: "390px Mobile",
        onClick: () => { abState.visualViewport = "390"; renderAbTab(); },
      }),
    ]);
    const frames = el(
      "div",
      { className: `grid-2 ab-vp-${abState.visualViewport}` },
      variants.map((v) =>
        el("div", { className: "card" }, [
          el("div", { className: "card-header" }, [el("h4", { className: "card-title", textContent: v.display_label })]),
          v.html
            ? el("iframe", {
                className: `ab-sandbox-frame is-${abState.visualViewport}`,
                sandbox: "allow-scripts",
                srcdoc: v.html,
                title: v.display_label,
              })
            : el("div", { className: "empty-state", textContent: "No inline HTML provided for this variant." }),
        ])
      )
    );
    return el("div", { className: "stack" }, [toolbar, vpToggle, frames]);
  }

  const allPanes = [];
  const panes = el(
    "div",
    { className: "grid-2" },
    variants.map((v) =>
      el("div", { className: "card" }, [
        el("div", { className: "card-header" }, [
          el("h4", { className: "card-title", textContent: v.display_label }),
          badge(`${abState.annotations.filter((a) => a.variant_id === v.id).length} annotations`, "sky"),
        ]),
        buildVisualPane(v, study, allPanes),
      ])
    )
  );

  // Annotation list with SVG viewBox crop thumbnails
  const annRows = abState.annotations.map((ann, idx) => {
    const vObj = variants.find((v) => v.id === ann.variant_id) || {};
    const thumb = vObj.asset_url
      ? svgEl("svg", {
          viewBox: `${Math.max(0, ann.x)} ${Math.max(0, ann.y)} ${Math.max(8, ann.w)} ${Math.max(8, ann.h)}`,
          class: "ab-crop-thumb",
        }, svgEl("image", { href: vObj.asset_url, x: "0", y: "0", width: "100", height: "100" }))
      : badge(`${ann.x}%, ${ann.y}%`, "plain");
    return [
      thumb,
      ann.variant_id,
      badge(ann.severity || "note", ann.severity === "blocker" ? "bad" : (ann.severity === "win" ? "ok" : "sky")),
      `${ann.x}%, ${ann.y}% (${ann.w}%x${ann.h}%)`,
      ann.comment || "--",
      el("button", {
        type: "button",
        className: "btn btn-xs btn-ghost",
        textContent: "Delete",
        onClick: () => {
          abState.annotations.splice(idx, 1);
          renderAbTab();
        },
      }),
    ];
  });

  return el("div", { className: "stack" }, [
    toolbar,
    panes,
    annRows.length
      ? dataTable(["Crop", "Variant", "Tag", "Percent Box", "Comment", ""], annRows)
      : el("div", { className: "muted", textContent: "Drag on a pane to create [x%, y%, w%, h%] boxes or click to pin. Hotkeys 1-4 switch severity." }),
  ]);
}

function renderSpanHighlights(text, findings) {
  const src = String(text || "");
  const list = Array.isArray(findings) ? findings.slice().sort((a, b) => (a.start || 0) - (b.start || 0)) : [];
  if (!list.length) return null;
  const nodes = [];
  let cursor = 0;
  for (const f of list) {
    const start = Number(f.start || 0);
    const end = Math.min(src.length, Math.max(Number(f.end || 0), start + 1));
    if (start < cursor || start >= src.length) continue;
    if (start > cursor) nodes.push(src.slice(cursor, start));
    nodes.push(
      el("span", {
        className: f.severity === "high" ? "ab-span-high" : "ab-span-warn",
        title: `[${f.detector || "check"}:${f.rule || "rule"}] ${f.suggestion || f.message || ""}`,
        textContent: src.slice(start, end),
      })
    );
    cursor = end;
  }
  if (cursor < src.length) nodes.push(src.slice(cursor));
  return el("div", { className: "ab-span-preview" }, nodes);
}

function buildCopyView(study) {
  const variants = study.variants || [];
  const cards = el(
    "div",
    { className: "grid-2" },
    variants.map((v) => {
      const g = v.gauges || {};
      const spanBox = renderSpanHighlights(v.content || "", v.span_findings);
      return el("div", { className: "card" }, [
        el("div", { className: "card-header" }, [
          el("h4", { className: "card-title", textContent: v.display_label }),
          el("div", { className: "row" }, [
            badge(`Discord ${show(g.chars)}/${show(g.discord_limit || 2000)}`, g.discord_ok === false ? "warn" : "ok"),
            badge(`Lead ${show(g.lead_chars)}/${show(g.pr_title_limit || 72)}`, g.pr_title_ok === false ? "warn" : "ok"),
            Array.isArray(v.span_findings) && v.span_findings.length
              ? badge(`${v.span_findings.length} span flag(s)`, "warn")
              : null,
            el("button", {
              type: "button",
              className: "btn btn-xs",
              textContent: "Copy",
              onClick: async () => {
                try {
                  await navigator.clipboard.writeText(v.content || "");
                  toast("Copied variant text", "ok");
                } catch (_err) {
                  toast("Clipboard unavailable", "err");
                }
              },
            }),
          ]),
        ]),
        spanBox,
        el("pre", { className: "code-block", textContent: v.content || "" }),
      ]);
    })
  );

  const wordDiffNodes = (study.word_diff || []).map((tok) =>
    el("span", {
      className: tok.op === "ins" ? "ab-word-ins" : (tok.op === "del" ? "ab-word-del" : "ab-word-eq"),
      textContent: tok.text,
    })
  );

  return el("div", { className: "stack" }, [
    cards,
    el("div", { className: "card" }, [
      el("div", { className: "card-header" }, [el("h4", { className: "card-title", textContent: "Word-Level Diff (A -> B)" })]),
      el("div", { className: "ab-word-diff" }, wordDiffNodes.length ? wordDiffNodes : [el("span", { className: "muted", textContent: "Identical text." })]),
    ]),
  ]);
}

function buildRunCompareView(study) {
  const cmp = study.run_comparison || {};
  const stalls = cmp.frame_stalls || {};
  const hits = cmp.total_cluster_hits || {};
  const deltas = (cmp.cluster_deltas || []).map((d) => [
    el("span", { className: "mono", textContent: d.key }),
    String(d.baseline),
    String(d.candidate),
    badge(d.delta > 0 ? `+${d.delta}` : String(d.delta), d.direction === "improved" ? "ok" : (d.direction === "regressed" ? "bad" : "plain")),
    badge(d.direction, statusKind(d.direction === "improved" ? "ok" : (d.direction === "regressed" ? "fail" : "info"))),
  ]);

  return el("div", { className: "stack" }, [
    el("div", { className: "card" }, [
      el("div", { className: "card-header" }, [
        el("h4", { className: "card-title", textContent: `Triage Delta (${show(cmp.run_a)} -> ${show(cmp.run_b)})` }),
        badge(show(cmp.verdict), cmp.verdict === "improved" ? "ok" : (cmp.verdict === "regressed" ? "bad" : "warn")),
      ]),
      facts([
        ["Cluster hits", `${show(hits.a)} -> ${show(hits.b)} (delta ${show(hits.delta)})`],
        ["Frame stalls", `${show(stalls.count_a)} -> ${show(stalls.count_b)} (max ${show(stalls.max_ms_delta)} ms)`],
        ["Newly fixed", (cmp.fixed_scenarios || []).join(", ") || "none"],
        ["Newly failing", (cmp.newly_failing || []).join(", ") || "none"],
      ]),
      dataTable(["Cluster", "Baseline", "Candidate", "Delta", "Direction"], deltas, { emptyText: "No event clusters differed." }),
    ]),
  ]);
}

function buildSectionMatrix(study) {
  const variants = study.variants || [];
  if (!variants.length) return null;
  const mapById = new Map();
  for (const v of variants) {
    for (const sec of v.sections || []) {
      if (!mapById.has(sec.id)) mapById.set(sec.id, sec.title || sec.id);
    }
  }
  const rows = [];
  for (const [secId, secTitle] of mapById.entries()) {
    const selected = abState.sections[secId] || "";
    rows.push([
      el("span", { className: "mono", textContent: secId }),
      secTitle,
      el("div", { className: "chip-group" }, [
        ...variants.map((v) =>
          el("button", {
            type: "button",
            className: `chip ${selected === v.id ? "is-active" : ""}`,
            textContent: v.slot_label,
            onClick: () => {
              abState.sections[secId] = v.id;
              renderAbTab();
            },
          })
        ),
        el("button", {
          type: "button",
          className: `chip ${selected === "drop" ? "is-active" : ""}`,
          textContent: "Drop",
          onClick: () => {
            abState.sections[secId] = "drop";
            renderAbTab();
          },
        }),
      ]),
    ]);
  }
  if (!rows.length) return null;
  return el("div", { className: "card" }, [
    el("div", { className: "card-header" }, [el("h4", { className: "card-title", textContent: "Pick & Mix Section Matrix" })]),
    dataTable(["Section", "Heading / Hunk", "Keep Variant"], rows),
  ]);
}

function renderAbTab() {
  const root = document.getElementById("tab-ab");
  if (!root) return;

  const studyRows = (abState.studies || []).map((s) =>
    el("button", {
      type: "button",
      className: `run-item ${abState.activeStudyId === s.study_id ? "is-selected" : ""}`,
      onClick: () => loadAbStudy(s.study_id),
    }, [
      el("div", { className: "row-between" }, [
        el("span", { className: "mono", textContent: s.study_id }),
        badge(s.kind, "sky"),
      ]),
      el("div", { className: "row-between mt-4" }, [
        el("span", { className: "muted", textContent: s.title }),
        badge(s.status === "decided" ? (s.decision || "decided") : "blind-open", s.status === "decided" ? "ok" : "warn"),
      ]),
    ])
  );

  const sidebar = el("div", { className: "card" }, [
    el("div", { className: "card-header" }, [
      el("h3", { className: "card-title", textContent: "A/B Studies" }),
      el("div", { className: "row" }, [
        el("button", {
          type: "button",
          className: "btn btn-xs btn-primary",
          textContent: abState.newOpen ? "Close" : "+ New",
          onClick: () => { abState.newOpen = !abState.newOpen; renderAbTab(); },
        }),
        el("button", {
          type: "button",
          className: "btn btn-xs",
          textContent: "Reload",
          onClick: () => loadAbList(),
        }),
      ]),
    ]),
    el("div", { className: "stack mb-12" }, [
      el("a", {
        className: "btn btn-sm btn-primary",
        href: abState.activeStudyId ? `/studio/#session=${encodeURIComponent(abState.activeStudyId)}` : "/studio/",
        textContent: "Open Full-Screen Review Studio (/studio/)",
      }),
      el("div", { className: "muted", textContent: "Quick Compare Two Scenario Runs (sim_triage):" }),
      el("input", {
        type: "text",
        placeholder: "Run A (older baseline ID, optional)",
        value: abState.compareRunA,
        onInput: (e) => { abState.compareRunA = e.target.value; },
      }),
      el("input", {
        type: "text",
        placeholder: "Run B (candidate ID, optional)",
        value: abState.compareRunB,
        onInput: (e) => { abState.compareRunB = e.target.value; },
      }),
      el("button", {
        type: "button",
        className: "btn btn-sm",
        textContent: "Compare Latest Runs",
        onClick: () => createRunCompareAbStudy(),
      }),
    ]),
    el("div", { className: "run-list" }, studyRows.length ? studyRows : [el("div", { className: "empty-state", textContent: "No studies yet. Click + New or Compare Latest Runs." })]),
  ]);

  const newForm = abState.newOpen
    ? el("div", { className: "card mb-12" }, [
        el("div", { className: "card-header" }, [el("h3", { className: "card-title", textContent: "Create A/B Study (Blind Mode ON)" })]),
        el("div", { className: "stack" }, [
          el("div", { className: "row" }, [
            el("select", {
              onChange: (e) => { abState.newKind = e.target.value; },
            }, ["markdown", "copy", "diff", "visual", "run_compare"].map((k) =>
              el("option", { value: k, textContent: k, selected: abState.newKind === k })
            )),
            el("input", {
              type: "text",
              placeholder: "Study title",
              value: abState.newTitle,
              onInput: (e) => { abState.newTitle = e.target.value; },
            }),
          ]),
          el("input", {
            type: "text",
            placeholder: "Prompt / context goal",
            value: abState.newPrompt,
            onInput: (e) => { abState.newPrompt = e.target.value; },
          }),
          el("div", { className: "grid-2" }, [
            el("textarea", {
              className: "ab-textarea",
              placeholder: "Variant A content...",
              value: abState.newA,
              onInput: (e) => { abState.newA = e.target.value; },
            }),
            el("textarea", {
              className: "ab-textarea",
              placeholder: "Variant B content...",
              value: abState.newB,
              onInput: (e) => { abState.newB = e.target.value; },
            }),
          ]),
          el("button", {
            type: "button",
            className: "btn btn-primary btn-sm",
            textContent: "Create Study",
            onClick: () => createCustomAbStudy(),
          }),
        ]),
      ])
    : null;

  let detail = el("div", { className: "card empty-state", textContent: "Select or create a study to compare variants." });
  const study = abState.study;
  if (study) {
    const preflight = study.preflight || {};
    const badges = (preflight.badges || []).map((b) =>
      badge(`${b.variant_id}: ${b.label}`, b.level === "fail" ? "bad" : (b.level === "warn" ? "warn" : (b.level === "ok" ? "ok" : "sky")))
    );

    let modalityBody = null;
    if (study.kind === "visual") {
      modalityBody = buildVisualCompareView(study);
    } else if (study.kind === "copy") {
      modalityBody = buildCopyView(study);
    } else if (study.kind === "run_compare") {
      modalityBody = buildRunCompareView(study);
    } else {
      const variants = study.variants || [];
      modalityBody = el("div", { className: "stack" }, [
        study.kind === "markdown"
          ? el("div", { className: "row" }, [
              el("button", {
                type: "button",
                className: `chip ${!abState.markdownRaw ? "is-active" : ""}`,
                textContent: "Rendered Markdown",
                onClick: () => { abState.markdownRaw = false; renderAbTab(); },
              }),
              el("button", {
                type: "button",
                className: `chip ${abState.markdownRaw ? "is-active" : ""}`,
                textContent: "Raw Source",
                onClick: () => { abState.markdownRaw = true; renderAbTab(); },
              }),
            ])
          : null,
        el(
          "div",
          { className: "grid-2" },
          variants.map((v) =>
            el("div", { className: "card" }, [
              el("div", { className: "card-header" }, [el("h4", { className: "card-title", textContent: v.display_label })]),
              study.kind === "markdown" && !abState.markdownRaw
                ? renderSafeMarkdown(v.content || "")
                : el("pre", { className: "code-block", textContent: v.content || "" }),
            ])
          )
        ),
        el("div", { className: "card" }, [
          el("div", { className: "card-header" }, [el("h4", { className: "card-title", textContent: "Unified Line Diff" })]),
          el("pre", { className: "code-block", textContent: (study.line_diff || []).join("\n") || "(no diff lines)" }),
        ]),
      ]);
    }

    const decisionBar = el("div", { className: "card" }, [
      el("div", { className: "card-header" }, [
        el("h4", { className: "card-title", textContent: "Quick Decisions & Atomic Feedback" }),
        el("div", { className: "row" }, [
          el("button", {
            type: "button",
            className: "btn btn-xs",
            textContent: "Export HTML",
            onClick: () => exportActiveAb("html"),
          }),
          el("button", {
            type: "button",
            className: "btn btn-xs",
            textContent: "Export Markdown",
            onClick: () => exportActiveAb("artifact"),
          }),
        ]),
      ]),
      el("div", { className: "stack" }, [
        el("textarea", {
          className: "ab-textarea",
          placeholder: "Decision rationale / revision notes...",
          value: abState.decisionNotes,
          onInput: (e) => { abState.decisionNotes = e.target.value; },
        }),
        el("div", { className: "row" }, [
          ...(study.variants || []).map((v, idx) => {
            const letter = String.fromCharCode(65 + idx);
            const dec = idx < 4 ? `prefer_${letter.toLowerCase()}` : `pick:${v.id}`;
            return [dec, `Prefer ${letter}`, "btn-primary"];
          }),
          ["merge_best", "Merge Best (Pick & Mix)", ""],
          ["needs_revision", "Needs Revision", ""],
          ["reject_all", "Reject All", ""],
        ].map(([dec, lbl, cls]) =>
          el("button", {
            type: "button",
            className: `btn btn-sm ${cls}`,
            disabled: abState.saving,
            textContent: lbl,
            onClick: () => submitAbDecision(dec),
          })
        )),
        abState.lastExport && abState.lastExport.study_id === study.study_id
          ? el("div", {
              className: "mono muted",
              textContent: `Saved: ${abState.lastExport.html_path || abState.lastExport.artifact_path || "exported"}`,
            })
          : null,
      ]),
    ]);

    detail = el("div", { className: "stack" }, [
      el("div", { className: "card" }, [
        el("div", { className: "card-header" }, [
          el("div", null, [
            el("h3", { className: "card-title", textContent: study.title }),
            el("div", { className: "card-subtitle", textContent: study.prompt || study.study_id }),
          ]),
          el("div", { className: "row" }, [
            el("a", {
              className: "btn btn-xs btn-primary",
              href: `/studio/#session=${encodeURIComponent(study.study_id)}`,
              textContent: "Open Full-Screen Review Studio (/studio/)",
            }),
            badge(study.kind, "sky"),
            badge(study.blind_active ? "BLIND MODE" : "REVEALED", study.blind_active ? "warn" : "ok"),
            study.blind_active
              ? el("button", {
                  type: "button",
                  className: "btn btn-xs",
                  textContent: "Reveal Provenance",
                  onClick: () => revealActiveAbStudy(),
                })
              : null,
          ]),
        ]),
        el("div", { className: "row" }, badges.length ? badges : [badge("No preflight badges", "plain")]),
      ]),
      modalityBody,
      buildSectionMatrix(study),
      decisionBar,
    ]);
  }

  root.replaceChildren(
    el("div", { className: "stack" }, [
      newForm,
      el("div", { className: "grid-sidebar" }, [sidebar, detail]),
    ])
  );
}

window.addEventListener("keydown", (e) => {
  if (state.activeTab !== "ab") return;
  const tag = (document.activeElement && document.activeElement.tagName) || "";
  if (["INPUT", "TEXTAREA", "SELECT"].includes(tag) || e.ctrlKey || e.metaKey || e.altKey) return;
  const map = { "1": "note", "2": "blocker", "3": "polish", "4": "win" };
  if (map[e.key]) {
    abState.annSeverity = map[e.key];
    toast(`Annotation severity: ${abState.annSeverity}`, "ok");
    renderAbTab();
  }
});
