// SimsOnline Command Center Mission Control UI.
// Read-only telemetry dashboard: strictly GET requests + SSE, DOM textContent only.
"use strict";

const TABS = ["overview", "stack", "scenarios", "mod", "tools", "repo", "tracker", "agent", "ab"];
const REFRESH_MS = 15000;

const state = {
  activeTab: "overview",
  snapshot: null,
  stack: null,
  bridge: null,
  scenarios: null,
  scenarioFilter: { status: "", name: "" },
  runs: null,
  selectedRunId: null,
  runDetail: null,
  headless: null,
  mod: null,
  modSafetyResult: null,
  modLoading: false,
  repo: null,
  sessions: null,
  includeStaleSessions: false,
  tools: null,
  toolsFilter: { query: "", category: "" },
  docs: null,
  github: null,
  githubLoading: false,
  diagnostics: null,
  diagChecks: new Set(["mono_safety", "docs_check", "doc_gaps"]),
  diagLoading: false,
  manifest: null,
  extraTabData: {},
  inspectorView: "manifest",
  sseStatus: "connecting",
  sseLastAt: null,
  paletteOpen: false,
  paletteIdx: 0,
};

let eventSource = null;
let busy = false;

// ---------------------------------------------------------------------------
// Safe DOM & Formatting Helpers
// ---------------------------------------------------------------------------

function show(val) {
  if (val === null || val === undefined || val === "") return "--";
  if (val === true) return "yes";
  if (val === false) return "no";
  if (typeof val === "object") return JSON.stringify(val);
  return String(val);
}

function el(tag, attrs = null, children = null) {
  const node = document.createElement(tag);
  if (attrs) {
    for (const [key, val] of Object.entries(attrs)) {
      if (val === null || val === undefined || val === false) continue;
      if (key === "className") {
        node.className = String(val);
      } else if (key === "textContent") {
        node.textContent = show(val);
      } else if (key === "dataset" && typeof val === "object") {
        for (const [dk, dv] of Object.entries(val)) {
          if (dv !== undefined && dv !== null) node.dataset[dk] = String(dv);
        }
      } else if (key.startsWith("on") && typeof val === "function") {
        node.addEventListener(key.slice(2).toLowerCase(), val);
      } else if (val === true) {
        node.setAttribute(key, "");
      } else {
        node.setAttribute(key, String(val));
      }
    }
  }
  appendChildren(node, children);
  return node;
}

function appendChildren(parent, children) {
  if (children === null || children === undefined || children === false) return;
  if (Array.isArray(children)) {
    for (const child of children) appendChildren(parent, child);
  } else if (children instanceof Node) {
    parent.appendChild(children);
  } else {
    parent.appendChild(document.createTextNode(show(children)));
  }
}

function badge(text, kind = "plain") {
  const cls = kind === "plain" ? "badge" : `badge badge-${kind}`;
  return el("span", { className: cls, textContent: text });
}

function statusKind(raw) {
  const s = String(raw || "").toLowerCase();
  if (/fail|error|bad|high|broken|missing|down|refused|blocked|expired/.test(s)) return "bad";
  if (/warn|stale|pending|degraded|behind|dirty|hold|wait|known-failing/.test(s)) return "warn";
  if (/ok|pass|clean|live|ready|up|active|open|listening|synced|healthy|configured/.test(s)) return "ok";
  if (/info|running|sync/.test(s)) return "sky";
  return "plain";
}

function facts(pairs) {
  const dl = el("dl", { className: "facts" });
  for (const [label, val] of pairs) {
    dl.appendChild(el("dt", { textContent: label }));
    const dd = el("dd");
    if (val instanceof Node) dd.appendChild(val);
    else dd.textContent = show(val);
    dl.appendChild(dd);
  }
  return dl;
}

function dataTable(headers, rows, options = {}) {
  if (!rows || !rows.length) {
    return el("div", { className: "empty-state", textContent: options.emptyText || "No items." });
  }
  const wrap = el("div", { className: "table-wrap" });
  const tbl = el("table");
  const thead = el("thead");
  const htr = el("tr");
  for (const h of headers) htr.appendChild(el("th", { textContent: h }));
  thead.appendChild(htr);
  tbl.appendChild(thead);

  const tbody = el("tbody");
  for (const row of rows) {
    const isMeta = row && !Array.isArray(row) && Array.isArray(row.cells);
    const cells = isMeta ? row.cells : row;
    const trAttrs = isMeta ? row.attrs : null;
    const tr = el("tr", trAttrs);
    for (const cell of cells) {
      const td = el("td");
      if (cell instanceof Node) td.appendChild(cell);
      else td.textContent = show(cell);
      tr.appendChild(td);
    }
    tbody.appendChild(tr);
  }
  tbl.appendChild(tbody);
  wrap.appendChild(tbl);
  return wrap;
}

function drilldown(summaryText, children, openByDefault = false) {
  const details = el("details", { className: "drilldown", open: openByDefault });
  details.appendChild(el("summary", { textContent: summaryText }));
  appendChildren(details, children);
  return details;
}

function fmtWhen(iso) {
  if (!iso) return "--";
  const d = new Date(iso);
  return Number.isNaN(d.getTime()) ? String(iso) : d.toLocaleString();
}

function fmtShortTime(dateObj) {
  return dateObj.toLocaleTimeString([], { hour12: false, hour: "2-digit", minute: "2-digit", second: "2-digit" });
}

function toast(message, kind = "ok") {
  const root = document.getElementById("toast-root");
  if (!root) return;
  const item = el("div", { className: `toast is-${kind}`, textContent: message });
  root.appendChild(item);
  setTimeout(() => item.remove(), 4000);
}

function safeLink(url, label, className = "mono") {
  if (typeof url === "string" && url.trim()) {
    try {
      const parsed = new URL(url);
      if (parsed.protocol === "https:") {
        return el("a", {
          href: parsed.href,
          target: "_blank",
          rel: "noopener noreferrer",
          className,
          textContent: label,
        });
      }
    } catch (_err) {
      // Fall back to plain text node when URL cannot be parsed safely.
    }
  }
  return el("span", { className, textContent: label });
}

async function copyText(text, label = "Copied to clipboard") {
  const value = String(text ?? "");
  try {
    if (navigator.clipboard && window.isSecureContext) {
      await navigator.clipboard.writeText(value);
    } else {
      const ta = el("textarea", {
        className: "clipboard-scratch",
        textContent: value,
      });
      document.body.appendChild(ta);
      ta.select();
      document.execCommand("copy");
      ta.remove();
    }
    toast(label, "ok");
  } catch (_err) {
    toast("Clipboard copy blocked by browser", "err");
  }
}

async function apiGet(url) {
  const resp = await fetch(url, { method: "GET", cache: "no-store", credentials: "omit" });
  const data = await resp.json().catch(() => null);
  if (!resp.ok) {
    const msg = (data && (data.message || data.error)) || `${url} returned HTTP ${resp.status}`;
    throw new Error(msg);
  }
  return data;
}

// ---------------------------------------------------------------------------
// Top KPI Bar & Needs Attention Banner
// ---------------------------------------------------------------------------

function renderAttention(snapshot) {
  const list = document.getElementById("attention-list");
  const summary = document.getElementById("attention-summary");
  if (!list) return;

  const items = (snapshot && snapshot.needs_attention) || [];
  if (summary) {
    summary.textContent = items.length ? `${items.length} item(s) flagged` : "all clear";
  }

  if (!items.length) {
    list.replaceChildren(
      el("li", { className: "attention-item is-clear" }, [
        badge("clear", "ok"),
        el("span", { className: "attention-what", textContent: "Nothing needs attention" }),
      ])
    );
    return;
  }

  list.replaceChildren(
    ...items.map((item) => {
      const lvl = String(item.level || "info").toLowerCase();
      const cls = lvl === "high" ? "is-high" : lvl === "warn" ? "is-warn" : "is-info";
      const badgeKind = lvl === "high" ? "bad" : lvl === "warn" ? "warn" : "sky";
      return el("li", { className: `attention-item ${cls}` }, [
        badge(item.project || lvl, badgeKind),
        el("span", { className: "attention-what", textContent: item.what || "Attention item" }),
        item.detail ? el("span", { className: "attention-detail", textContent: item.detail }) : null,
      ]);
    })
  );
}

function setKpi(id, val, sub) {
  const valEl = document.getElementById(`kpi-${id}-val`);
  const subEl = document.getElementById(`kpi-${id}-sub`);
  if (valEl) valEl.textContent = show(val);
  if (subEl) subEl.textContent = show(sub);
}

function updateKpiBar() {
  const snap = state.snapshot || {};
  const stack = state.stack || snap.stack || {};
  const ports = stack.ports || [];
  const openPorts = stack.ports_open ?? ports.filter((p) => p.open || p.reachable).length;
  const totalPorts = ports.length;
  setKpi(
    "stack",
    totalPorts ? `${openPorts}/${totalPorts} ports` : "--",
    stack.probed === false ? "SIMCC_PROBE=off" : `${(stack.processes || []).length} proc · ${(stack.crashes || {}).count || 0} crash`
  );

  const repo = state.repo || snap.repo || {};
  const mirror = repo.mirror || {};
  setKpi(
    "repo",
    repo.head || "--",
    `mirror: ${show(mirror.head || (mirror.present ? "git?" : "absent"))} · ${show((repo.worktrees || {}).count)} wt`
  );

  const mod = state.mod || snap.mod || {};
  const refs = mod.refs_sims3 || {};
  setKpi(
    "mod",
    mod.present === false ? "missing" : `${show(mod.cs_files_total)} C#`,
    refs.present ? `refs/sims3: ${show(refs.dll_count)} DLL(s)` : "refs/sims3: absent"
  );

  const headless = state.headless || snap.headless || {};
  const crates = headless.crates || [];
  const totalCrates = headless.total_crates ?? crates.length;
  const hsServer = headless.headless_server || {};
  setKpi(
    "headless",
    `${totalCrates || 0} crates`,
    hsServer.present ? `simlink_headless_server (${(hsServer.docs || []).length} docs)` : "rust workspace"
  );

  const scenarios = state.scenarios || snap.scenarios || {};
  const runs = state.runs || snap.runs || {};
  const scenTotal = scenarios.total ?? 0;
  const runsTotal = runs.runs_total ?? (runs.runs || []).length;
  const latestRun = runs.latest || (runs.runs || [])[0];
  setKpi(
    "runs",
    `${scenTotal} scen · ${runsTotal || 0} runs`,
    latestRun ? `latest ${latestRun.run_id}: ${latestRun.passed}/${latestRun.total} pass` : "no runs recorded"
  );

  const tools = state.tools || snap.tools || {};
  const docsGaps = (state.docs || {}).gaps || {};
  const gapLine = docsGaps.available ? `gaps: ${show((docsGaps.undocumented || []).length)}` : "docs ok";
  setKpi(
    "docs",
    `${tools.total ?? 0} tools`,
    gapLine
  );
}

// ---------------------------------------------------------------------------
// Tab 1: Overview
// ---------------------------------------------------------------------------

function renderOverviewTab() {
  const root = document.getElementById("tab-overview");
  if (!root) return;
  const snap = state.snapshot || {};
  const stack = state.stack || snap.stack || {};
  const repo = state.repo || snap.repo || {};
  const mod = state.mod || snap.mod || {};
  const headless = state.headless || snap.headless || {};
  const sessions = state.sessions || snap.sessions || {};

  const portSummary = (stack.ports || [])
    .map((p) => `:${p.port} ${p.open ? "up" : (p.probed === false ? "off" : "down")}`)
    .join(" · ");

  const stackCard = el("div", { className: "card" }, [
    el("div", { className: "card-header" }, [
      el("h3", { className: "card-title", textContent: "Runtime Stack & Ports" }),
      badge(stack.probed === false ? "SIMCC_PROBE=off" : `${stack.ports_open ?? 0} open`, stack.probed === false ? "plain" : "ok"),
    ]),
    facts([
      ["Ports", portSummary || "--"],
      ["Active claim", stack.claim ? `${show(stack.claim.session)} (${show(stack.claim.purpose)})` : "free"],
      ["Roles tracked", Object.keys(stack.roles || {}).join(", ") || "none"],
      ["Crash catches", show((stack.crashes || {}).count)],
    ]),
  ]);

  const mirror = repo.mirror || {};
  const repoCard = el("div", { className: "card" }, [
    el("div", { className: "card-header" }, [
      el("h3", { className: "card-title", textContent: "Repos & Public Mirror" }),
      badge(repo.checked_out || "repo", "sky"),
    ]),
    facts([
      ["SimsOnline HEAD", el("span", { className: "mono", textContent: `${show(repo.head)} (main ${show(repo.main)})` })],
      ["Sims3Online Mirror", el("span", { className: "mono", textContent: mirror.present ? `${show(mirror.head)} · ${show(mirror.branch)}` : "absent" })],
      ["Worktrees", show((repo.worktrees || {}).count)],
      ["Changed files", show(repo.changed_files && typeof repo.changed_files === "object" ? repo.changed_files.count : repo.changed_files)],
    ]),
  ]);

  const refs = mod.refs_sims3 || {};
  const modCard = el("div", { className: "card" }, [
    el("div", { className: "card-header" }, [
      el("h3", { className: "card-title", textContent: "Host Mod & Rust Headless" }),
      badge(refs.present ? `${show(refs.dll_count)} refs DLLs` : "refs/sims3 absent", refs.present ? "ok" : "warn"),
    ]),
    facts([
      ["SimsOnlineServerHostMod", mod.present ? `${show(mod.cs_files_total)} C# files` : "missing"],
      ["Rust crates", show(headless.total_crates ?? (headless.crates || []).length)],
      ["Headless server", (headless.headless_server || {}).present ? "present" : "missing"],
      ["Bridge protocol", `v${show(((state.bridge || snap.bridge || {}).public_protocol || {}).protocol_version)}`],
    ]),
  ]);

  const sessionRows = (sessions.sessions || []).map((s) => [
    s.role || "--",
    badge(show(s.phase || "unknown"), statusKind(s.stale ? "stale" : (s.pid_alive ? "active" : s.phase))),
    el("span", { className: "mono", textContent: show(s.pid) }),
    el("span", { className: "mono", textContent: show(s.game_pid) }),
    fmtWhen(s.updated_utc),
  ]);

  const sessionsCard = el("div", { className: "card" }, [
    el("div", { className: "card-header" }, [
      el("div", null, [
        el("h3", { className: "card-title", textContent: "Stack Claims & Controller Sessions" }),
        el("div", { className: "card-subtitle", textContent: "Agent-authored text is untrusted telemetry only" }),
      ]),
      el("button", {
        className: "btn btn-xs",
        type: "button",
        textContent: state.includeStaleSessions ? "Hide Stale" : "Include Stale",
        onClick: () => {
          state.includeStaleSessions = !state.includeStaleSessions;
          loadSessions();
        },
      }),
    ]),
    dataTable(["Role", "Phase", "Ctrl PID", "Game PID", "Updated"], sessionRows, { emptyText: "No active controller sessions." }),
    sessions.blackboard_excerpt
      ? drilldown("Live Blackboard Excerpt (untrusted agent text)", [el("pre", { className: "code-block", textContent: sessions.blackboard_excerpt })])
      : null,
  ]);

  const github = state.github || snap.github || {};
  const ghSummary = github.summary || {};
  const ghStatus = github.status || (github.probed === false ? "probe_disabled" : "--");
  const githubCard = el("div", { className: "card" }, [
    el("div", { className: "card-header" }, [
      el("h3", { className: "card-title", textContent: "GitHub PRs & CI" }),
      el("div", { className: "row" }, [
        badge(show(ghStatus), statusKind(ghStatus === "probe_disabled" ? "plain" : ghStatus)),
        el("button", {
          className: "btn btn-xs",
          type: "button",
          textContent: "Open Tab",
          onClick: () => switchTab("tracker"),
        }),
      ]),
    ]),
    facts([
      ["Open PRs", ghSummary.open_prs != null ? `${ghSummary.open_prs} open (${show(ghSummary.draft_prs)} draft)` : show(github.message || ghStatus)],
      ["Workflow runs", ghSummary.recent_runs != null ? `${ghSummary.recent_runs} recent · ${show(ghSummary.failed_runs)} failed` : "--"],
      ["In progress", show(ghSummary.in_progress_runs)],
    ]),
  ]);

  root.replaceChildren(
    el("div", { className: "stack" }, [
      el("div", { className: "grid-3" }, [stackCard, repoCard, modCard]),
      githubCard,
      sessionsCard,
    ])
  );
}

// ---------------------------------------------------------------------------
// Tab 2: Stack & Bridge
// ---------------------------------------------------------------------------

function renderStackTab() {
  const root = document.getElementById("tab-stack");
  if (!root) return;
  const stack = state.stack || {};
  const bridge = state.bridge || {};

  const portRows = (stack.ports || []).map((p) => {
    const up = Boolean(p.open || p.reachable);
    const label = up ? "LISTENING" : (p.probed === false ? "PROBE OFF" : "CLOSED");
    return [
      el("span", { className: "mono", textContent: `:${p.port}` }),
      p.name || "--",
      badge(label, up ? "ok" : (p.probed === false ? "plain" : "warn")),
      p.latency_ms != null ? `${p.latency_ms} ms` : show(p.reason || p.error),
    ];
  });

  const procRows = (stack.processes || []).map((pr) => [
    el("span", { className: "mono", textContent: pr.pid }),
    pr.name || "--",
    pr.session || "--",
    pr.memory || "--",
  ]);

  const roleRows = Object.entries(stack.roles || {}).map(([role, r]) => [
    role,
    badge(show(r.phase), statusKind(r.phase)),
    r.mode || "--",
    el("span", { className: "mono", textContent: show(r.game_pid || r.pid_file) }),
    r.listen || r.bridgectl || "--",
  ]);

  const portsCard = el("div", { className: "card" }, [
    el("div", { className: "card-header" }, [
      el("h3", { className: "card-title", textContent: "Loopback Ports (:34019 / :34029 / :34030 / :34031)" }),
      badge(stack.probed === false ? "SIMCC_PROBE=off" : "live TCP probe", stack.probed === false ? "plain" : "sky"),
    ]),
    dataTable(["Port", "Endpoint", "State", "Latency / Reason"], portRows, { emptyText: "No loopback ports configured." }),
  ]);

  const procsCard = el("div", { className: "card" }, [
    el("div", { className: "card-header" }, [
      el("h3", { className: "card-title", textContent: "Live Processes, Roles & Stack Claim" }),
      badge(`${procRows.length} proc · ${roleRows.length} roles`, "plain"),
    ]),
    el("div", { className: "stack" }, [
      facts([
        ["Stack claim", stack.claim ? `${show(stack.claim.session)} · ${show(stack.claim.purpose)}` : "free"],
        ["Queued", (stack.queue || []).length],
      ]),
      dataTable(["PID", "Image", "Session", "Memory"], procRows, { emptyText: "No matching processes running." }),
      roleRows.length ? dataTable(["Role", "Phase", "Mode", "PID", "Endpoint"], roleRows) : null,
    ]),
  ]);

  const shm = bridge.shared_memory || {};
  const proto = bridge.public_protocol || {};
  const native = bridge.simlink_native || {};

  const bridgeCard = el("div", { className: "card" }, [
    el("div", { className: "card-header" }, [
      el("h3", { className: "card-title", textContent: "Shared-Memory Bridge & Wire Protocol" }),
      badge(proto.present ? `Wire v${show(proto.protocol_version)}` : "protocol", proto.present ? "ok" : "warn"),
    ]),
    facts([
      ["Shared memory layout", shm.present ? `Layout v${show(shm.layout_version)} · Proto v${show(shm.protocol_version)} · Hello v${show(shm.hello_wire_version)}` : "not found"],
      ["SHM slots", shm.present ? `${show(shm.control_slots)} control · ${show(shm.bulk_slots)} bulk (${show(shm.bulk_slot_size)} B)` : "--"],
      ["Public protocol", proto.present ? `${show(proto.command_types)} commands · ${show(proto.event_types)} events` : "not found"],
      ["SimLink native", `${show(native.cpp_src_files)} C++ source file(s) · rust simlink_bridge v${show(native.rust_bridge_version)}`],
    ]),
    (proto.files || []).length
      ? drilldown(`Protocol files (${proto.files.length})`, [
          el("div", { className: "muted mono", textContent: proto.files.join(", ") }),
        ])
      : null,
  ]);

  root.replaceChildren(
    el("div", { className: "stack" }, [
      el("div", { className: "grid-2" }, [portsCard, procsCard]),
      bridgeCard,
    ])
  );
}

// ---------------------------------------------------------------------------
// Tab 3: Scenarios & Runs
// ---------------------------------------------------------------------------

function renderScenariosTab() {
  const root = document.getElementById("tab-scenarios");
  if (!root) return;
  const scenariosData = state.scenarios || {};
  const runsData = state.runs || {};
  const scenarios = scenariosData.scenarios || [];
  const runs = runsData.runs || [];

  const filterBar = el("div", { className: "row mb-12" }, [
    el("div", { className: "flex-1-min-180" }, [
      el("input", {
        type: "text",
        placeholder: "Filter scenarios by name or summary…",
        value: state.scenarioFilter.name,
        onInput: (e) => {
          state.scenarioFilter.name = e.target.value;
          loadScenarios();
        },
      }),
    ]),
    el("div", { className: "w-170" }, [
      el("select", {
        onChange: (e) => {
          state.scenarioFilter.status = e.target.value;
          loadScenarios();
        },
      }, [
        el("option", { value: "", textContent: "All expectations", selected: state.scenarioFilter.status === "" }),
        el("option", { value: "pass", textContent: "pass", selected: state.scenarioFilter.status === "pass" }),
        el("option", { value: "known-failing", textContent: "known-failing", selected: state.scenarioFilter.status === "known-failing" }),
      ]),
    ]),
  ]);

  const scenRows = scenarios.map((sc) => [
    el("span", { className: "mono", textContent: sc.name }),
    badge(show(sc.status), statusKind(sc.status)),
    sc.last_verdict ? badge(sc.last_verdict, statusKind(sc.last_verdict)) : "--",
    `${show(sc.steps_count)}/${show(sc.after_count)}`,
    sc.summary || sc.file || "--",
  ]);

  const scenCard = el("div", { className: "card" }, [
    el("div", { className: "card-header" }, [
      el("h3", { className: "card-title", textContent: "Scenarios Catalog" }),
      badge(`${scenariosData.filtered ?? scenarios.length} of ${scenariosData.total ?? scenarios.length}`, "sky"),
    ]),
    filterBar,
    dataTable(["Name", "Expect", "Latest", "Steps/After", "Summary"], scenRows, { emptyText: "No scenarios match the filter." }),
  ]);

  const runRows = runs.map((r) => ({
    attrs: {
      className: `is-clickable ${state.selectedRunId === r.run_id ? "is-selected" : ""}`,
      onClick: () => selectRun(r.run_id),
    },
    cells: [
      el("span", { className: "mono", textContent: r.run_id }),
      badge(`${r.passed}/${r.total} pass`, r.failed ? "warn" : "ok"),
      String(r.failed ?? 0),
      `${show(r.total_duration_s)}s`,
    ],
  }));

  const selected = (state.runDetail && state.runDetail.selected) || null;
  const detailNode = selected
    ? el("div", { className: "stack" }, [
        facts([
          ["Selected Run", el("span", { className: "mono", textContent: selected.run_id })],
          ["Scenarios recorded", show(selected.scenarios_count)],
        ]),
        dataTable(
          ["Scenario", "Expect", "Result", "Duration"],
          (selected.scenarios || []).slice(0, 25).map((sr) => [
            el("span", { className: "mono", textContent: sr.name }),
            sr.expect,
            badge(sr.passed ? "pass" : "fail", sr.passed ? "ok" : "bad"),
            sr.duration_s != null ? `${sr.duration_s}s` : "--",
          ])
        ),
        selected.report_excerpt
          ? drilldown("Report Excerpt", [el("pre", { className: "code-block", textContent: selected.report_excerpt })])
          : null,
      ])
    : el("div", { className: "empty-state", textContent: "Click any run row to inspect detailed scenario triage." });

  const runsCard = el("div", { className: "card" }, [
    el("div", { className: "card-header" }, [
      el("h3", { className: "card-title", textContent: "Recent Runs & Triage Metrics" }),
      badge(`${runsData.runs_total ?? runs.length} run(s)`, "plain"),
    ]),
    el("div", { className: "stack" }, [
      dataTable(["Run ID", "Passed", "Failed", "Duration"], runRows, { emptyText: "No scenario run records found." }),
      detailNode,
    ]),
  ]);

  root.replaceChildren(el("div", { className: "grid-2" }, [scenCard, runsCard]));
}

// ---------------------------------------------------------------------------
// Tab 4: Mod & Rust Headless
// ---------------------------------------------------------------------------

function renderModTab() {
  const root = document.getElementById("tab-mod");
  if (!root) return;
  const mod = state.mod || {};
  const headless = state.headless || {};
  const refs = mod.refs_sims3 || {};
  const safetyRes = (state.modSafetyResult && state.modSafetyResult.mono_safety) || mod.mono_safety;

  const modCard = el("div", { className: "card" }, [
    el("div", { className: "card-header" }, [
      el("div", null, [
        el("h3", { className: "card-title", textContent: "SimsOnlineServerHostMod & refs/sims3" }),
        el("div", { className: "card-subtitle", textContent: ".NET 2.0 / Mono runtime safety & reference assemblies (metadata only)" }),
      ]),
      el("button", {
        className: "btn btn-sm btn-primary",
        type: "button",
        disabled: state.modLoading,
        textContent: state.modLoading ? "Checking…" : "Run Mono Safety Check",
        onClick: runModSafety,
      }),
    ]),
    facts([
      ["Mod directory", badge(mod.present ? "present" : "missing", mod.present ? "ok" : "bad")],
      ["C# files", `${show(mod.cs_files_total)} total (${show(mod.cs_top)} top · ${show(mod.cs_handlers)} handlers · ${show(mod.cs_presentation)} presentation)`],
      ["csproj / build script", `${show(mod.csproj_present)} / ${show(mod.build_script_present)}`],
      ["refs/sims3 DLLs", badge(refs.present ? `${show(refs.dll_count)} present` : "missing", refs.present ? "ok" : "warn")],
      ["Mono safety check", safetyRes ? badge(safetyRes.ok ? "PASS" : (safetyRes.error || "FAIL"), safetyRes.ok ? "ok" : "warn") : "not run"],
    ]),
    (refs.dlls || []).length
      ? drilldown(`refs/sims3 assemblies (${refs.dlls.length})`, [
          dataTable(["DLL", "Size (bytes)"], refs.dlls.map((d) => [el("span", { className: "mono", textContent: d.name }), show(d.size_bytes)])),
        ])
      : null,
    safetyRes && safetyRes.stdout
      ? drilldown("Mono safety output", [el("pre", { className: "code-block", textContent: safetyRes.stdout })], true)
      : null,
  ]);

  const crateRows = (headless.crates || []).map((c) => [
    el("span", { className: "mono", textContent: c.name }),
    c.version || "--",
    `${show(c.src_rs_files)} src · ${show(c.test_rs_files)} test`,
    (c.features || []).join(", ") || "--",
  ]);
  const hsServer = headless.headless_server || {};
  const docRows = (hsServer.docs || []).map((d) => [el("span", { className: "mono", textContent: d.file }), d.title]);

  const headlessCard = el("div", { className: "card" }, [
    el("div", { className: "card-header" }, [
      el("h3", { className: "card-title", textContent: "Rust Crates & Headless Server" }),
      badge(`${headless.total_crates ?? crateRows.length} crates`, "sky"),
    ]),
    facts([
      ["simlink_headless_server", badge(hsServer.present ? "present" : "missing", hsServer.present ? "ok" : "warn")],
      ["Live headless processes", (hsServer.live_processes || []).length],
      ["Card / Architecture docs", (hsServer.docs || []).length],
    ]),
    el("div", { className: "stack mt-12" }, [
      dataTable(["Crate", "Version", "Rust Files", "Features"], crateRows, { emptyText: "No rust/* crates found." }),
      docRows.length ? dataTable(["Headless Doc", "Title"], docRows) : null,
    ]),
  ]);

  root.replaceChildren(el("div", { className: "grid-2" }, [modCard, headlessCard]));
}

// ---------------------------------------------------------------------------
// Tab 5: Tools Catalog (334+ scripts)
// ---------------------------------------------------------------------------

function renderToolsTab() {
  const root = document.getElementById("tab-tools");
  if (!root) return;
  const toolsData = state.tools || {};
  const list = toolsData.tools || [];
  const categories = toolsData.categories || {};
  const catNames = Object.keys(categories).sort();

  const controls = el("div", { className: "row mb-12" }, [
    el("div", { className: "flex-1-min-220" }, [
      el("input", {
        type: "text",
        placeholder: "Search 334+ scripts & tools by name, path, or docstring…",
        value: state.toolsFilter.query,
        onInput: (e) => {
          state.toolsFilter.query = e.target.value;
          loadTools();
        },
      }),
    ]),
    el("div", { className: "w-220" }, [
      el("select", {
        onChange: (e) => {
          state.toolsFilter.category = e.target.value;
          loadTools();
        },
      }, [
        el("option", { value: "", textContent: "All categories", selected: state.toolsFilter.category === "" }),
        ...catNames.map((cat) =>
          el("option", {
            value: cat,
            textContent: `${cat} (${categories[cat]})`,
            selected: state.toolsFilter.category === cat,
          })
        ),
      ]),
    ]),
  ]);

  const rows = list.map((t) => [
    el("span", { className: "mono", textContent: t.path }),
    badge(t.category || "script", "sky"),
    t.kind || "--",
    t.description || "--",
  ]);

  root.replaceChildren(
    el("div", { className: "card" }, [
      el("div", { className: "card-header" }, [
        el("div", null, [
          el("h3", { className: "card-title", textContent: "Scripts & Tools Catalog" }),
          el("div", { className: "card-subtitle", textContent: "Read-only inventory across scripts/ and tools/" }),
        ]),
        badge(`showing ${list.length} of ${toolsData.total ?? list.length}`, "ok"),
      ]),
      controls,
      dataTable(["Path", "Category", "Kind", "Description"], rows, { emptyText: "No tools matched your filter." }),
    ])
  );
}

// ---------------------------------------------------------------------------
// Tab 6: Repo, Docs & Diagnostics
// ---------------------------------------------------------------------------

function docGapsLine(gaps) {
  if (!gaps || !gaps.available) return "not available";
  const t = gaps.totals || {};
  const added = (t.new_undocumented || 0) + (t.new_flags_undocumented || 0);
  return `${show(t.undocumented)} undocumented · ${show(t.stale)} stale pages · ${show(t.count_drift)} wrong counts` +
    (added ? ` · ${added} new on this branch` : "");
}

function renderRepoTab() {
  const root = document.getElementById("tab-repo");
  if (!root) return;
  const repo = state.repo || {};
  const docs = state.docs || {};
  const diag = state.diagnostics || {};

  const worktreeItems = ((repo.worktrees || {}).items) || [];
  const worktreeRows = worktreeItems.map((w) => [
    el("span", { className: "mono", textContent: w.path }),
    w.branch || "--",
    el("span", { className: "mono", textContent: show(w.head) }),
    badge(w.prunable ? "prunable" : "active", w.prunable ? "warn" : "ok"),
  ]);

  const drives = ((repo.disk || {}).drives) || [];
  const driveNodes = drives.map((d) =>
    el("div", { className: "disk-row" }, [
      el("span", { className: "mono", textContent: d.drive }),
      el("meter", { min: 0, max: 100, high: 90, value: typeof d.used_percent === "number" ? d.used_percent : 0 }),
      badge(`${d.free_gb.toFixed(1)} GB free`, statusKind(d.status)),
    ])
  );

  const mirror = repo.mirror || {};

  const repoCard = el("div", { className: "card" }, [
    el("div", { className: "card-header" }, [
      el("h3", { className: "card-title", textContent: "Git Worktrees, Mirror, Tags & Disk" }),
      badge(repo.checked_out || "repo", "sky"),
    ]),
    facts([
      ["SimsOnline HEAD", el("span", { className: "mono", textContent: `${show(repo.head)} · main ${show(repo.main)}` })],
      ["Sims3Online Mirror", mirror.present ? `${show(mirror.head)} · ${show(mirror.branch)} · ${show(mirror.dirty_files)} dirty` : "not found"],
      ["Recent v* tags", (repo.tags || []).join(", ") || "none"],
      ["Changed files", show((repo.changed_files || {}).count)],
    ]),
    el("div", { className: "stack mt-12" }, [
      ...driveNodes,
      dataTable(["Worktree", "Branch", "HEAD", "Status"], worktreeRows, { emptyText: "No worktrees reported." }),
    ]),
  ]);

  const repoDocs = docs.repo_docs || {};
  const mirrorDocs = docs.mirror_docs || {};
  const docsCard = el("div", { className: "card" }, [
    el("div", { className: "card-header" }, [
      el("h3", { className: "card-title", textContent: "Docs & Mirror Coverage Health" }),
      badge(docs.gaps && docs.gaps.available ? "checked" : "info", "sky"),
    ]),
    facts([
      ["Repo docs/*.md", `${show(repoDocs.markdown_files)} files (mkdocs: ${show(repoDocs.mkdocs_yml_present)})`],
      ["Mirror docs markdown", `${show(mirrorDocs.markdown_files)} files`],
      ["Doc gaps", docGapsLine(docs.gaps)],
    ]),
  ]);

  const availableChecks = diag.available_checks || ["mono_safety", "docs_check", "doc_gaps", "lint", "proprietary_guard"];
  const checkChips = el("div", { className: "chip-group" }, availableChecks.map((chk) =>
    el("button", {
      type: "button",
      className: `chip ${state.diagChecks.has(chk) ? "is-active" : ""}`,
      textContent: chk,
      onClick: () => {
        if (state.diagChecks.has(chk)) state.diagChecks.delete(chk);
        else state.diagChecks.add(chk);
        renderRepoTab();
      },
    })
  ));

  const diagRows = Object.entries(diag.results || {}).map(([name, res]) => [
    el("span", { className: "mono", textContent: name }),
    badge(res.ok ? "PASS" : (res.skipped ? "SKIPPED" : "FAIL"), res.ok ? "ok" : (res.skipped ? "warn" : "bad")),
    res.returncode != null ? String(res.returncode) : "--",
    res.duration_ms != null ? `${res.duration_ms} ms` : "--",
    res.stdout || res.stderr || res.error || "--",
  ]);

  const diagCard = el("div", { className: "card" }, [
    el("div", { className: "card-header" }, [
      el("div", null, [
        el("h3", { className: "card-title", textContent: "Read-Only Diagnostics Runner" }),
        el("div", { className: "card-subtitle", textContent: "Executes allowlisted checks via GET /api/sims/diagnostics" }),
      ]),
      el("button", {
        className: "btn btn-sm btn-primary",
        type: "button",
        disabled: state.diagLoading || !state.diagChecks.size,
        textContent: state.diagLoading ? "Running…" : "Run Selected Diagnostics",
        onClick: runDiagnostics,
      }),
    ]),
    el("div", { className: "stack" }, [
      checkChips,
      dataTable(["Check", "Result", "Exit", "Duration", "Output"], diagRows, { emptyText: "Select checks and click Run Selected Diagnostics." }),
    ]),
  ]);

  root.replaceChildren(el("div", { className: "stack" }, [el("div", { className: "grid-2" }, [repoCard, docsCard]), diagCard]));
}

// ---------------------------------------------------------------------------
// Tab 7: GitHub PRs/CI & Linear SIM Board
// ---------------------------------------------------------------------------

function renderTrackerTab() {
  const root = document.getElementById("tab-tracker");
  if (!root) return;
  const github = state.github || {};
  const ghSummary = github.summary || {};
  const prs = github.pull_requests || [];
  const runs = github.workflow_runs || [];
  const ghStatus = github.status || (github.probed === false ? "probe_disabled" : "--");

  const prRows = prs.map((pr) => [
    safeLink(pr.url, `#${show(pr.number)}`),
    pr.title || "--",
    el("span", { className: "mono", textContent: `${show(pr.head_branch)} -> ${show(pr.base_branch)}` }),
    badge(pr.is_draft ? "draft" : (pr.review_decision || pr.merge_state || pr.state || "open"), statusKind(pr.is_draft ? "pending" : (pr.review_decision || pr.state))),
    fmtWhen(pr.updated_at),
  ]);

  const runRows = runs.map((r) => [
    safeLink(r.url, r.workflow || "--"),
    r.title || "--",
    el("span", { className: "mono", textContent: r.branch || "--" }),
    badge(show(r.conclusion || r.status), statusKind(r.conclusion || r.status)),
    fmtWhen(r.updated_at || r.created_at),
  ]);

  const githubCard = el("div", { className: "card" }, [
    el("div", { className: "card-header" }, [
      el("div", null, [
        el("h3", { className: "card-title", textContent: "GitHub Pull Requests & CI" }),
        el("div", { className: "card-subtitle", textContent: "Read-only via allowlisted gh pr list & gh run list" }),
      ]),
      el("div", { className: "row" }, [
        badge(show(ghStatus), statusKind(ghStatus === "probe_disabled" ? "plain" : ghStatus)),
        el("button", {
          className: "btn btn-xs",
          type: "button",
          disabled: state.githubLoading,
          textContent: state.githubLoading ? "Refreshing…" : "Refresh",
          onClick: loadGithub,
        }),
      ]),
    ]),
    facts([
      ["Open PRs", ghSummary.open_prs != null ? `${ghSummary.open_prs} open (${show(ghSummary.draft_prs)} draft)` : "--"],
      ["Recent CI runs", ghSummary.recent_runs != null ? `${ghSummary.recent_runs} recent · ${show(ghSummary.failed_runs)} failed · ${show(ghSummary.in_progress_runs)} active` : "--"],
      ["Status note", github.message || "ok"],
    ]),
    el("div", { className: "stack mt-12" }, [
      dataTable(["PR", "Title", "Branches", "Review / State", "Updated"], prRows, { emptyText: github.probed === false ? "GitHub probing disabled (SIMCC_PROBE=off)." : "No open pull requests." }),
      dataTable(["Workflow", "Title", "Branch", "Outcome", "Updated"], runRows, { emptyText: github.probed === false ? "GitHub probing disabled (SIMCC_PROBE=off)." : "No recent workflow runs." }),
    ]),
  ]);

  root.replaceChildren(el("div", { className: "stack" }, [githubCard]));
}

// ---------------------------------------------------------------------------
// Tab 8: Agent Control Plane
// ---------------------------------------------------------------------------

function renderAgentTab() {
  const root = document.getElementById("tab-agent");
  if (!root) return;
  const manifest = state.manifest || {};
  const snap = state.snapshot || {};
  const origin = window.location.origin || "";
  const safetyRules = manifest.safety || [];
  const tools = manifest.tools || [];

  const snippets = [
    {
      title: "CLI (simscc.py)",
      code: [
        "python -I -X utf8 tools/command_center/simscc.py snapshot --json",
        "python -I -X utf8 tools/command_center/simscc.py github --json",
        "python -I -X utf8 tools/command_center/simscc.py triage --json",
        "python -I -X utf8 tools/command_center/simscc.py ab --action list --json",
        "python -I -X utf8 tools/command_center/simscc.py diagnostics --checks mono_safety docs_check --json",
      ].join("\n"),
    },
    {
      title: "REST / SSE (Read-Only GET)",
      code: [
        `curl -s "${origin}/api/agent/manifest"`,
        `curl -s "${origin}/api/agent/snapshot"`,
        `curl -s "${origin}/api/sims/github?limit=20"`,
        `curl -s "${origin}/api/sims/ab?action=list"`,
        `curl -s "${origin}/api/events?once=1"`,
      ].join("\n"),
    },
    {
      title: "MCP Config (stdio JSON-RPC)",
      code: JSON.stringify(
        {
          mcpServers: {
            "simsonline-command-center": {
              command: "python",
              args: ["-I", "-X", "utf8", "tools/command_center/simscc.py", "mcp"],
              cwd: "<SimsOnline-repo-root>",
            },
          },
        },
        null,
        2
      ),
    },
  ];

  const jsonObj = state.inspectorView === "manifest" ? manifest : snap;
  const jsonText = JSON.stringify(jsonObj, null, 2);

  root.replaceChildren(
    el("div", { className: "stack" }, [
      el("div", { className: "card" }, [
        el("div", { className: "card-header" }, [
          el("div", null, [
            el("h3", { className: "card-title", textContent: "Agent Control Plane & Safety Contract" }),
            el("div", { className: "card-subtitle", textContent: `${tools.length} registered read-only tools over CLI, REST/SSE, and MCP` }),
          ]),
          badge(manifest.read_only === true ? "read_only: true" : "contract", "ok"),
        ]),
        safetyRules.length
          ? el("ul", { className: "safety-list" }, safetyRules.map((r) => el("li", { textContent: r })))
          : el("div", { className: "muted", textContent: "Manifest loading…" }),
      ]),
      el("div", { className: "grid-3" }, snippets.map((s) =>
        el("div", { className: "card" }, [
          el("div", { className: "card-header" }, [
            el("strong", { textContent: s.title }),
            el("button", {
              className: "btn btn-xs",
              type: "button",
              textContent: "Copy",
              onClick: () => copyText(s.code, `Copied ${s.title}`),
            }),
          ]),
          el("pre", { className: "code-block", textContent: s.code }),
        ])
      )),
      el("div", { className: "card" }, [
        el("div", { className: "card-header" }, [
          el("div", { className: "chip-group" }, [
            el("button", {
              type: "button",
              className: `chip ${state.inspectorView === "manifest" ? "is-active" : ""}`,
              textContent: "GET /api/agent/manifest",
              onClick: () => {
                state.inspectorView = "manifest";
                renderAgentTab();
              },
            }),
            el("button", {
              type: "button",
              className: `chip ${state.inspectorView === "snapshot" ? "is-active" : ""}`,
              textContent: "GET /api/agent/snapshot",
              onClick: () => {
                state.inspectorView = "snapshot";
                renderAgentTab();
              },
            }),
          ]),
          el("button", {
            className: "btn btn-xs btn-primary",
            type: "button",
            textContent: "Copy JSON",
            onClick: () => copyText(jsonText, `Copied ${state.inspectorView}`),
          }),
        ]),
        el("pre", { className: "code-block", textContent: jsonText }),
      ]),
    ])
  );
}

// ---------------------------------------------------------------------------
// Ctrl+K Quick Filter / Command Palette
// ---------------------------------------------------------------------------

function buildPaletteItems(query) {
  const q = query.trim().toLowerCase();
  const items = [
    { kind: "Tab", title: "1 · Overview & Needs Attention", sub: "Stack, mirror, mod, headless, GitHub, sessions", run: () => switchTab("overview") },
    { kind: "Tab", title: "2 · Stack & Bridge", sub: "Loopback ports, live processes, claims, wire protocol", run: () => switchTab("stack") },
    { kind: "Tab", title: "3 · Scenarios & Runs", sub: "Filterable scenarios catalog and triage metrics", run: () => switchTab("scenarios") },
    { kind: "Tab", title: "4 · Mod & Rust Headless", sub: "SimsOnlineServerHostMod, refs/sims3, rust/* crates", run: () => switchTab("mod") },
    { kind: "Tab", title: "5 · Tools Catalog", sub: "Interactive search across scripts & tools", run: () => switchTab("tools") },
    { kind: "Tab", title: "6 · Repo, Docs & Diagnostics", sub: "Worktrees, mirror, tags, disk, read-only diagnostics", run: () => switchTab("repo") },
    { kind: "Tab", title: "7 · GitHub PRs & CI", sub: "Open pull requests and workflow runs", run: () => switchTab("tracker") },
    { kind: "Tab", title: "8 · Agent Control Plane", sub: "Manifest, CLI/REST/MCP snippets, JSON inspector", run: () => switchTab("agent") },
    { kind: "Tab", title: "9 · A/B Comparison Studio", sub: "Blind comparison, visual diff/annotate, Pick & Mix, triage delta", run: () => switchTab("ab") },
    { kind: "Action", title: "Refresh All Telemetry", sub: "Reload /api/agent/snapshot and active panels", run: () => refreshAll(true) },
    { kind: "Action", title: "Run Read-Only Diagnostics", sub: "GET /api/sims/diagnostics", run: () => { switchTab("repo"); return runDiagnostics(); } },
  ];

  for (const t of (state.tools && state.tools.tools) || []) {
    items.push({
      kind: "Tool",
      title: t.path || t.name,
      sub: `${t.category || "script"} · ${t.description || ""}`,
      run: () => {
        state.toolsFilter.query = t.name || t.path || "";
        switchTab("tools");
        return loadTools();
      },
    });
  }
  for (const s of (state.scenarios && state.scenarios.scenarios) || []) {
    items.push({
      kind: "Scenario",
      title: s.name,
      sub: `${s.status || "pass"} · ${s.summary || s.file || ""}`,
      run: () => {
        state.scenarioFilter.name = s.name || "";
        switchTab("scenarios");
        return loadScenarios();
      },
    });
  }

  if (!q) return items.slice(0, 14);
  return items.filter((it) => `${it.kind} ${it.title} ${it.sub}`.toLowerCase().includes(q)).slice(0, 20);
}

function renderPaletteResults() {
  const input = document.getElementById("palette-input");
  const list = document.getElementById("palette-results");
  if (!input || !list) return [];
  const items = buildPaletteItems(input.value);
  if (state.paletteIdx >= items.length) state.paletteIdx = Math.max(0, items.length - 1);
  if (!items.length) {
    list.replaceChildren(el("div", { className: "empty-state", textContent: "No matching tabs, tools, scenarios, or actions." }));
    return items;
  }
  list.replaceChildren(
    ...items.map((it, idx) =>
      el("button", {
        type: "button",
        className: `palette-item ${idx === state.paletteIdx ? "is-selected" : ""}`,
        onClick: () => {
          closePalette();
          Promise.resolve(it.run()).catch((err) => toast(err.message, "err"));
        },
      }, [
        el("div", null, [
          el("div", { className: "palette-item-title", textContent: it.title }),
          el("div", { className: "palette-item-sub", textContent: it.sub }),
        ]),
        badge(it.kind, "sky"),
      ])
    )
  );
  return items;
}

function openPalette() {
  state.paletteOpen = true;
  state.paletteIdx = 0;
  const modal = document.getElementById("cmd-palette");
  const input = document.getElementById("palette-input");
  if (!modal || !input) return;
  input.value = "";
  modal.classList.add("is-open");
  modal.setAttribute("aria-hidden", "false");
  renderPaletteResults();
  setTimeout(() => input.focus(), 10);
}

function closePalette() {
  state.paletteOpen = false;
  const modal = document.getElementById("cmd-palette");
  if (!modal) return;
  modal.classList.remove("is-open");
  modal.setAttribute("aria-hidden", "true");
}

// ---------------------------------------------------------------------------
// Data Loaders, Tabs, & SSE / Polling
// ---------------------------------------------------------------------------

async function loadScenarios() {
  const qs = new URLSearchParams({ limit: "80" });
  if (state.scenarioFilter.name.trim()) qs.set("name", state.scenarioFilter.name.trim());
  if (state.scenarioFilter.status) qs.set("status", state.scenarioFilter.status);
  state.scenarios = await apiGet(`/api/sims/scenarios?${qs}`);
  updateKpiBar();
  if (state.activeTab === "scenarios") renderScenariosTab();
}

async function selectRun(runId) {
  state.selectedRunId = runId;
  state.runDetail = await apiGet(`/api/sims/runs?run_id=${encodeURIComponent(runId)}`);
  if (state.activeTab === "scenarios") renderScenariosTab();
}

async function loadTools() {
  const qs = new URLSearchParams({ limit: "200" });
  if (state.toolsFilter.query.trim()) qs.set("query", state.toolsFilter.query.trim());
  if (state.toolsFilter.category) qs.set("category", state.toolsFilter.category);
  state.tools = await apiGet(`/api/sims/tools?${qs}`);
  updateKpiBar();
  if (state.activeTab === "tools") renderToolsTab();
}

async function loadSessions() {
  const qs = new URLSearchParams({ include_stale: state.includeStaleSessions ? "1" : "0" });
  state.sessions = await apiGet(`/api/sims/sessions?${qs}`);
  if (state.activeTab === "overview") renderOverviewTab();
}

async function loadGithub() {
  state.githubLoading = true;
  if (state.activeTab === "tracker") renderTrackerTab();
  try {
    state.github = await apiGet("/api/sims/github?limit=20");
  } catch (err) {
    toast(err.message, "err");
  } finally {
    state.githubLoading = false;
    if (state.activeTab === "overview") renderOverviewTab();
    if (state.activeTab === "tracker") renderTrackerTab();
  }
}

async function runModSafety() {
  state.modLoading = true;
  renderModTab();
  try {
    state.modSafetyResult = await apiGet("/api/sims/mod?run_safety=1");
    toast("Mono safety check completed", "ok");
  } catch (err) {
    toast(err.message, "err");
  } finally {
    state.modLoading = false;
    renderModTab();
  }
}

async function runDiagnostics() {
  const checks = Array.from(state.diagChecks).join(",");
  if (!checks) return;
  state.diagLoading = true;
  renderRepoTab();
  try {
    state.diagnostics = await apiGet(`/api/sims/diagnostics?checks=${encodeURIComponent(checks)}`);
    toast("Read-only diagnostics completed", "ok");
  } catch (err) {
    toast(err.message, "err");
  } finally {
    state.diagLoading = false;
    renderRepoTab();
  }
}

async function refreshAll(showToastOnErr = false) {
  if (busy) return;
  busy = true;
  try {
    const jobs = [
      ["snapshot", "/api/agent/snapshot"],
      ["manifest", "/api/agent/manifest"],
      ["stack", "/api/sims/stack"],
      ["bridge", "/api/sims/bridge"],
      ["runs", "/api/sims/runs?limit=30"],
      ["headless", "/api/sims/headless"],
      ["mod", "/api/sims/mod"],
      ["repo", "/api/sims/repo"],
      ["docs", "/api/sims/docs"],
      ["github", "/api/sims/github?limit=20"],
    ];
    const settled = await Promise.allSettled(jobs.map(([, url]) => apiGet(url)));
    settled.forEach((res, idx) => {
      const key = jobs[idx][0];
      if (res.status === "fulfilled") state[key] = res.value;
      else if (showToastOnErr) toast(`${key}: ${res.reason.message}`, "err");
    });
    syncExtraPluginTabs();
    await Promise.allSettled([loadScenarios(), loadTools(), loadSessions()]);
    if (state.snapshot) renderAttention(state.snapshot);
    updateKpiBar();
    renderActiveTab();
  } finally {
    busy = false;
  }
}

function syncExtraPluginTabs() {
  const nav = document.querySelector(".tab-nav");
  const container = document.getElementById("plugin-tab-panels");
  if (!nav || !container || !state.manifest) return;
  const extras = Array.isArray(state.manifest.extra_tabs) ? state.manifest.extra_tabs : [];
  for (const tab of extras) {
    if (!tab || !tab.id || TABS.includes(tab.id)) continue;
    TABS.push(tab.id);
    const btn = el("button", {
      className: "tab-btn",
      type: "button",
      role: "tab",
      "aria-selected": "false",
      dataset: { tab: tab.id },
      onClick: () => switchTab(tab.id),
    }, [
      el("span", { className: "tab-num", textContent: String(TABS.length) }),
      ` ${tab.title || tab.id}`,
    ]);
    nav.appendChild(btn);
    container.appendChild(el("section", {
      id: `tab-${tab.id}`,
      className: "tab-panel is-hidden",
      role: "tabpanel",
      "aria-hidden": "true",
    }));
  }
}

const _loadedPluginAssets = new Set();

function _loadPluginAsset(kind, path) {
  if (typeof path !== "string" || !path.startsWith("/static/") || _loadedPluginAssets.has(path)) {
    return Promise.resolve();
  }
  _loadedPluginAssets.add(path);
  return new Promise((resolve, reject) => {
    if (kind === "style") {
      const link = document.createElement("link");
      link.rel = "stylesheet";
      link.href = path;
      link.onload = () => resolve();
      link.onerror = () => reject(new Error(`Failed to load ${path}`));
      document.head.appendChild(link);
    } else {
      const script = document.createElement("script");
      script.src = path;
      script.onload = () => resolve();
      script.onerror = () => reject(new Error(`Failed to load ${path}`));
      document.body.appendChild(script);
    }
  });
}

function _resolvePluginMount(name) {
  if (typeof name !== "string" || !/^[A-Za-z0-9_.]+$/.test(name)) return null;
  let cur = window;
  for (const part of name.split(".")) {
    if (!cur || typeof cur !== "object") return null;
    cur = cur[part];
  }
  return typeof cur === "function" ? cur : null;
}

function renderPluginExtraTab(tabId) {
  const root = document.getElementById(`tab-${tabId}`);
  const tab = ((state.manifest && state.manifest.extra_tabs) || []).find((t) => t.id === tabId);
  if (!root || !tab) return;
  if (tab.script && tab.mount) {
    const mountFn = _resolvePluginMount(tab.mount);
    if (mountFn) {
      mountFn(root, state.extraTabData[tabId], tab);
      return;
    }
    Promise.all([
      tab.style ? _loadPluginAsset("style", tab.style) : Promise.resolve(),
      _loadPluginAsset("script", tab.script),
    ]).then(() => {
      const loadedFn = _resolvePluginMount(tab.mount);
      if (loadedFn && state.activeTab === tabId) loadedFn(root, state.extraTabData[tabId], tab);
    }).catch((err) => toast(err.message, "err"));
  }
  const payload = state.extraTabData[tabId];
  root.replaceChildren(el("div", { className: "card" }, [
    el("div", { className: "card-header" }, [
      el("div", null, [
        el("h3", { className: "card-title", textContent: tab.title || tab.id }),
        el("div", { className: "card-subtitle", textContent: tab.description || tab.endpoint }),
      ]),
      el("button", {
        type: "button",
        className: "btn btn-xs btn-primary",
        textContent: "Reload",
        onClick: async () => {
          state.extraTabData[tabId] = await apiGet(tab.endpoint);
          renderPluginExtraTab(tabId);
        },
      }),
    ]),
    el("pre", { className: "code-block", textContent: payload ? JSON.stringify(payload, null, 2) : "Click Reload to load extension panel data." }),
  ]));
}

function renderActiveTab() {
  if (state.activeTab === "overview") renderOverviewTab();
  else if (state.activeTab === "stack") renderStackTab();
  else if (state.activeTab === "scenarios") renderScenariosTab();
  else if (state.activeTab === "mod") renderModTab();
  else if (state.activeTab === "tools") renderToolsTab();
  else if (state.activeTab === "repo") renderRepoTab();
  else if (state.activeTab === "tracker") renderTrackerTab();
  else if (state.activeTab === "agent") renderAgentTab();
  else if (state.activeTab === "ab" && typeof renderAbTab === "function") renderAbTab();
  else renderPluginExtraTab(state.activeTab);
}

function switchTab(tabId, updateHash = true) {
  if (!TABS.includes(tabId)) return;
  state.activeTab = tabId;
  document.querySelectorAll(".tab-btn").forEach((btn) => {
    const active = btn.dataset.tab === tabId;
    btn.classList.toggle("is-active", active);
    btn.setAttribute("aria-selected", active ? "true" : "false");
  });
  TABS.forEach((id) => {
    const panel = document.getElementById(`tab-${id}`);
    if (!panel) return;
    const active = id === tabId;
    panel.classList.toggle("is-active", active);
    panel.classList.toggle("is-hidden", !active);
    panel.setAttribute("aria-hidden", active ? "false" : "true");
  });
  if (updateHash && window.location.hash !== `#${tabId}`) {
    history.pushState(null, "", `#${tabId}`);
  }
  if (tabId === "ab" && typeof loadAbList === "function") {
    loadAbList();
  }
  const extraTab = ((state.manifest && state.manifest.extra_tabs) || []).find((t) => t.id === tabId);
  if (extraTab && !state.extraTabData[tabId]) {
    apiGet(extraTab.endpoint).then((res) => {
      state.extraTabData[tabId] = res;
      if (state.activeTab === tabId) renderPluginExtraTab(tabId);
    }).catch((err) => toast(err.message, "err"));
  }
  renderActiveTab();
}

function setSseState(status, label) {
  state.sseStatus = status;
  const badgeEl = document.getElementById("sse-badge");
  const labelEl = document.getElementById("sse-label");
  const timeEl = document.getElementById("sse-time");
  if (badgeEl) {
    badgeEl.className = `sse-badge ${status === "live" ? "is-live" : status === "error" ? "is-error" : "is-connecting"}`;
  }
  if (labelEl) labelEl.textContent = label;
  if (timeEl && state.sseLastAt) timeEl.textContent = fmtShortTime(state.sseLastAt);
}

function connectEvents() {
  if (typeof EventSource !== "function") {
    setSseState("error", "POLLING");
    return;
  }
  if (eventSource) eventSource.close();
  eventSource = new EventSource("/api/events");
  eventSource.addEventListener("open", () => {
    state.sseLastAt = new Date();
    setSseState("live", "SSE LIVE");
  });
  eventSource.addEventListener("snapshot", (event) => {
    state.sseLastAt = new Date();
    setSseState("live", "SSE LIVE");
    try {
      const payload = JSON.parse(event.data);
      state.snapshot = payload;
      renderAttention(payload);
      updateKpiBar();
    } catch (_err) {
      // Ignore malformed SSE event payload; periodic refresh recovers.
    }
    if (!document.hidden) refreshAll(false);
  });
  eventSource.addEventListener("heartbeat", () => {
    state.sseLastAt = new Date();
    setSseState("live", "SSE LIVE");
  });
  eventSource.addEventListener("ab_created", () => {
    state.sseLastAt = new Date();
    if (typeof loadAbList === "function") loadAbList();
  });
  eventSource.addEventListener("ab_decision", () => {
    state.sseLastAt = new Date();
    if (typeof loadAbList === "function") loadAbList();
  });
  eventSource.addEventListener("error", () => {
    setSseState("error", "POLL FALLBACK");
  });
}

function init() {
  document.querySelectorAll(".tab-btn").forEach((btn) => {
    btn.addEventListener("click", () => switchTab(btn.dataset.tab));
  });
  document.getElementById("cmd-palette-trigger").addEventListener("click", openPalette);
  document.getElementById("refresh-all-btn").addEventListener("click", () => refreshAll(true));
  document.querySelectorAll("[data-close-palette]").forEach((n) => n.addEventListener("click", closePalette));

  const paletteInput = document.getElementById("palette-input");
  paletteInput.addEventListener("input", () => {
    state.paletteIdx = 0;
    renderPaletteResults();
  });
  paletteInput.addEventListener("keydown", (e) => {
    const items = buildPaletteItems(paletteInput.value);
    if (e.key === "ArrowDown") {
      e.preventDefault();
      state.paletteIdx = Math.min(items.length - 1, state.paletteIdx + 1);
      renderPaletteResults();
    } else if (e.key === "ArrowUp") {
      e.preventDefault();
      state.paletteIdx = Math.max(0, state.paletteIdx - 1);
      renderPaletteResults();
    } else if (e.key === "Enter" && items[state.paletteIdx]) {
      e.preventDefault();
      const chosen = items[state.paletteIdx];
      closePalette();
      Promise.resolve(chosen.run()).catch((err) => toast(err.message, "err"));
    }
  });

  window.addEventListener("keydown", (e) => {
    if ((e.ctrlKey || e.metaKey) && e.key.toLowerCase() === "k") {
      e.preventDefault();
      if (state.paletteOpen) closePalette();
      else openPalette();
      return;
    }
    if (e.key === "Escape") {
      closePalette();
      return;
    }
    const tag = (document.activeElement && document.activeElement.tagName) || "";
    if (!e.ctrlKey && !e.metaKey && !e.altKey && !["INPUT", "TEXTAREA", "SELECT"].includes(tag)) {
      const idx = Number(e.key) - 1;
      if (idx >= 0 && idx < TABS.length) switchTab(TABS[idx]);
    }
  });

function applyHashRoute() {
  const raw = window.location.hash.slice(1);
  if (!raw) return false;
  if (TABS.includes(raw)) {
    switchTab(raw, false);
    return true;
  }
  if (raw.includes("=")) {
    const params = new URLSearchParams(raw);
    const tab = params.get("tab") || "";
    const session = params.get("session") || params.get("study") || "";
    if (session && typeof abState === "object" && abState) {
      abState.activeStudyId = session;
    }
    if (TABS.includes(tab)) {
      switchTab(tab, false);
      if (tab === "ab" && session && typeof loadAbStudy === "function") {
        loadAbStudy(session);
      }
      return true;
    }
  }
  return false;
}

  window.addEventListener("hashchange", () => {
    applyHashRoute();
  });

  if (!applyHashRoute()) {
    renderActiveTab();
  }

  connectEvents();
  refreshAll(false);
  setInterval(() => {
    if (!document.hidden && state.sseStatus !== "live") refreshAll(false);
  }, REFRESH_MS);
}

init();
