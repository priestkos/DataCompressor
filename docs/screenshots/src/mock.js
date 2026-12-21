// DataCompressor mock-up: sample data run through JS copies of the plugin's own rules, and builders for the windows
// the plugin draws (Windows/MainWindow.cs, Windows/SettingsWindow.cs), its notifications and its chat line
// (DataCompressorPlugin.cs). Shared by every still and by docs/videos/src/walkthrough.html.
(function () {
  const esc = (s) => String(s).replace(/&/g, "&amp;").replace(/</g, "&lt;").replace(/>/g, "&gt;");

  // ---------------------------------------------------------------- logic copies
  // Units.Bytes (Logic/BackupStore.cs).
  const bytes = (b) => {
    const a = Math.abs(b), s = b < 0 ? "-" : "";
    return a >= 1073741824 ? s + (a / 1073741824).toFixed(2) + " GB" : a >= 1048576 ? s + (a / 1048576).toFixed(1) + " MB"
      : a >= 1024 ? s + (a / 1024).toFixed(0) + " KB" : s + a + " B";
  };
  // .tex size = TexFile.HeaderSize (80) + TexFile.ChainBytes over the full chain (FullChainLevels: down to 1x1, max 13).
  // BGRA8 4 bytes a pixel; BC5/BC7 16 bytes a 4x4 block, each side rounded up to whole blocks.
  const levels = (side) => Math.min(13, 1 + Math.floor(Math.log2(side)));
  const chain = (fmt, side) => {
    let n = 80;
    for (let i = 0; i < levels(side); i++) {
      const w = Math.max(1, side >> i);
      n += fmt === "BGRA8" ? 4 * w * w : 16 * Math.max(1, Math.ceil(w / 4)) ** 2;
    }
    return n;
  };
  const isBlock = (fmt) => /^BC/.test(fmt);

  // Configuration defaults: Diffuse BC7 / any size, Normal Keep / any size, Mask always Keep; ProtectBody on.
  const RULES = { diffuse: { format: "Bc7", maxSide: 0 }, normal: { format: "Keep", maxSide: 0 } };

  // Planner.Plan for the cases the samples reach (no size limit, regular headers, equipment paths).
  function plan(t) {
    const size = chain(t.fmt, t.side);
    const keep = (why) => ({ ...t, size, change: false, why });
    if (t.role === "mask") return keep("mask: always kept uncompressed");
    const policy = RULES[t.role];
    const convert = policy.format === "Bc7" && t.fmt === "BGRA8";
    if (!convert) return keep(isBlock(t.fmt) ? "already compressed" : policy.format === "Keep" ? "within your rule (format kept)" : `${t.fmt} is not converted`);
    const newSize = chain("BC7", t.side);
    return { ...t, size, change: true, newFmt: "BC7", newSize, saving: size - newSize, why: `${t.fmt} to BC7` };
  }

  // Sample mods (folder name = mod name). After a run a converted texture reads back as BC7.
  const MODS = [
    { dir: "Lace Evening Coat", textures: [
      { rel: "coat/coat_d.tex", role: "diffuse", fmt: "BGRA8", side: 2048 },
      { rel: "coat/coat_m.tex", role: "mask", fmt: "BGRA8", side: 1024 },
      { rel: "coat/coat_n.tex", role: "normal", fmt: "BGRA8", side: 2048 },
    ] },
    { dir: "Silver Hoop Earrings", textures: [{ rel: "earrings/hoop_d.tex", role: "diffuse", fmt: "BGRA8", side: 1024 }] },
    { dir: "Plain Leather Boots", textures: [
      { rel: "boots/boots_d.tex", role: "diffuse", fmt: "BC7", side: 2048 },
      { rel: "boots/boots_n.tex", role: "normal", fmt: "BC5", side: 2048 },
    ] },
  ];
  const NEW_MODS = ["Velvet Ribbon Gloves", "Starlit Hair Ribbon"]; // Penumbra ModAdded while Ask is on
  const ALL_MOD_COUNT = MODS.length + NEW_MODS.length;

  // Planner.PlanMod; `done` lists mods already compressed (their converted textures are BC7 now).
  function plans(done = []) {
    const list = MODS.map((m) => {
      const tex = m.textures.map((t) => plan(done.includes(m.dir) && t.change !== false && t.role === "diffuse" && t.fmt === "BGRA8" ? { ...t, fmt: "BC7" } : t));
      const changes = tex.filter((t) => t.change);
      return { name: m.dir, textures: tex, count: changes.length, saving: changes.reduce((n, t) => n + t.saving, 0),
        originals: changes.reduce((n, t) => n + t.size, 0) };
    });
    // Replan: OrderByDescending(Saving).ThenBy(ModName)
    return list.sort((a, b) => b.saving - a.saving || a.name.localeCompare(b.name));
  }
  const planOf = (name, done) => plans(done).find((p) => p.name === name);

  const FOLDER = "D:\\Mod backups";                       // Configuration.BackupFolder (the user's choice)
  const STORE = FOLDER + "\\DataCompressor backups";     // BackupStore.ForChosenFolder: SubFolderName
  const CAP = 25;                                          // Configuration.BackupCapGb default
  const MOD_FOLDER = "C:\\XIVMods";                        // Penumbra's mod directory (sample)
  // BackupSummary rows for mods compressed in this sample; BackupStore.List orders by UpdatedUtc.
  const backupRow = (name, when) => { const p = planOf(name, []); return { name, files: p.count, bytes: p.originals, when }; };

  // ---------------------------------------------------------------- widgets
  // ImGui.SmallButton (still used for the per-row buttons): Button colour and FrameRounding under the theme.
  const btn = (label, cls = "", id = "") => `<span class="btn${cls ? " " + cls : ""}"${id ? ` id="${id}"` : ""}>${esc(label)}</span>`;
  // MaterialKos.Button(label, kind, FontAwesomeIcon) from kos.js; cls "off" = ImRaii.Disabled, "hot" = hovered.
  const mb = (label, kind, icon, cls = "", id = "") => window.KOS.btn(label, kind, icon, { id: id || undefined, off: /\boff\b/.test(cls), state: /\bhot\b/.test(cls) ? "hover" : undefined });
  // MaterialKos.Switch(label, ref on)
  const check = (on, label, id = "") => window.KOS.sw(label, on, { id: id || undefined });
  const combo = (label, style = "flex:1") => `<span class="combo" style="${style}"><span>${esc(label)}</span><span class="arr">&#x25BC;</span></span>`;
  // Ui.ComboWidth: the widest option + 2 x FramePadding.X + the arrow button (frame height); measured in the mock's font.
  const measure = (() => { const c = document.createElement("canvas").getContext("2d"); c.font = '13.5px "Segoe UI", "Noto Sans", system-ui, sans-serif'; return (t) => c.measureText(t).width; })();
  const comboW = (options) => Math.ceil(Math.max(...options.map(measure)) + 2 * 7 + 23);
  const FORMAT_NAMES = ["Keep as it is", "BC7 (plain BGRA only)"];          // SettingsWindow.FormatNames
  const SIDE_NAMES = ["Any size", "4096", "2048", "1024", "512"];             // SettingsWindow.SideNames
  const INSTALL_NAMES = ["Do nothing", "Ask (notify, preview on request)", "Automatic (backs up, then compresses)"];
  const REDRAW_NAMES = ["Nobody", "Me", "Everyone"];
  const section = (title) => `<div class="section"><span class="dia"></span><span>${esc(title.toUpperCase())}</span><span class="rule"></span></div>`; // Kos.Section, no flair
  const kv = (k, v) => `<div class="kv"><span class="dis">${esc(k)}</span><span>${esc(v)}</span></div>`;             // Kos.KeyValue
  const callout = (text, colour) => `<div class="callout" style="color:${colour}">${esc(text)}</div>`;                // Kos.Callout
  const empty = (text) => `<div class="empty">${esc(text)}</div>`;                                                    // Kos.EmptyState
  const pbar = (frac, text, style = "") => `<div class="pbar" style="${style}"><div class="fill" style="width:${(frac * 100).toFixed(3)}%"></div>` +
    (text ? `<span class="txt" style="left:calc(${(frac * 100).toFixed(3)}% + 8px)">${esc(text)}</span>` : "") + `</div>`;

  function win(o) {
    return `<div class="win${o.inactive ? " inactive" : ""}${o.cls ? " " + o.cls : ""}" id="${o.id || ""}" style="left:${o.x}px;top:${o.y}px;width:${o.w}px;${o.h ? `height:${o.h}px;` : ""}${o.style || ""}">` +
      `<div class="title">${o.modal ? "" : `<span class="coll">&#x25BC;</span>`}<span class="ttl">${esc(o.title)}</span>` +
      (o.titleButtons || []).map((b) => `<span class="tb"${b.id ? ` id="${b.id}"` : ""}>${window.KOS.ICON[b.icon]}</span>`).join("") + `<span class="x">&#x2715;</span></div>` +
      `<div class="body">${o.body}</div>${o.modal ? "" : `<div class="grip"></div>`}</div>`;
  }

  // ---------------------------------------------------------------- MainWindow
  // DrawStatus: (no AetherPress, Penumbra OK, a folder chosen) then the job's progress bar + Cancel, or LastResult.
  function status(st) {
    // DrawSettingsButton: always there, right-aligned on the first row (Tonal, Cog)
    let h = `<div class="row" style="justify-content:flex-end">${mb("Settings", "tonal", "Cog", st.hot === "settings" ? "hot" : "", "b-settings")}</div>`;
    if (!st.folder) h += `<div class="row">${callout("Choose a backup folder in Settings first. Nothing is compressed until one is chosen; scanning and previews still work.", "var(--orange)").replace('class="callout"', 'class="callout" style="flex:1;margin:0"')}${btn("Settings", "small")}</div>`;
    if (st.busy) h += `<div class="row">${pbar(st.busy.frac, st.busy.text, "flex:1")}${mb("Cancel", "tonal", "Stop")}</div>`;
    else if (st.lastResult) h += `<div class="wrap">${esc(st.lastResult)}</div>`;
    return h;
  }

  function preview(st) {
    const list = st.plans;
    let h = section("Scan") +
      `<div class="wrap">Scanning only reads. Each mod is compressed on its own, only after you confirm it, and every file replaced is backed up first.</div>` +
      `<div class="row">${mb("Scan what I'm wearing", "filled", "Tshirt", st.busy ? "off" : "", "b-worn")}${mb("Scan all mods", "tonal", "Search", (st.busy ? "off" : "") + (st.hot === "b-all" ? " hot" : ""), "b-all")}${mb("Clear list", "text", "Eraser", st.busy ? "off" : "")}</div>` +
      // PickWidth: the widest mod name (or "Choose one mod"), a fixed width, so it never stretches across the row
      `<div class="row"><span class="field hint" style="width:200px">Find a mod</span>${combo("Choose one mod", `width:${comboW(MODS.map((m) => m.dir).concat(NEW_MODS, ["Choose one mod"]))}px`)}${mb("Scan this mod", "tonal", "Search", "off")}${mb("Refresh list", "text", "Sync")}</div>` +
      section("Preview");
    if (!list.length) return h + empty("Scan something to see what can shrink.");
    const n = list.reduce((a, p) => a + p.count, 0), m = list.filter((p) => p.count > 0).length, sv = list.reduce((a, p) => a + p.saving, 0);
    h += kv("Can shrink", `${n} texture(s) in ${m} of ${list.length} mod(s)`) +
      kv("Disk saving", `${bytes(sv)} (video memory about ${bytes(sv)})`) + // VramSaving = pixel data change = file change here
      `<div class="dis" style="line-height:var(--line);margin-bottom:4px">Mod by mod: use the Compress button on a mod's row.</div>` +
      `<div class="row">${check(false, "Show mods with nothing to do")}</div>` +
      `<div class="row"><span class="field hint" style="flex:1">Filter mods</span></div>`;
    for (const p of list) {
      if (p.count === 0) continue; // Show mods with nothing to do is off
      const open = st.open && st.open.includes(p.name);
      const key = p.name.replace(/\W+/g, "-").toLowerCase();
      const label = `${p.name}  -  ${bytes(p.saving)} from ${p.count} texture(s)`;
      h += `<div class="row tight" style="gap:4px">${btn("Compress...", "small" + (st.folder && !st.busy ? "" : " off") + (st.hot === "c-" + key ? " hot" : ""), "c-" + key)}` +
        `<span class="node${st.hot === "n-" + key ? " hot" : ""}" id="n-${key}"><span class="tree">${open ? "&#x25BC;" : "&#x25B6;"}</span><span class="pre">${esc(label)}</span></span></div>`;
      if (!open) continue;
      const tex = [...p.textures].sort((a, b) => (b.saving || 0) - (a.saving || 0) || a.rel.localeCompare(b.rel));
      h += `<div class="indent"><div class="row">${check(false, "Never compress this mod")}</div>` +
        `<table class="itable" id="t-${key}"><colgroup><col style="width:48px"><col style="width:27.27%"><col style="width:9.09%"><col style="width:18.18%"><col style="width:18.18%"><col></colgroup>` +
        `<tr><th>Skip</th><th>Texture</th><th>Role</th><th>Now</th><th>After</th><th>Why</th></tr>` +
        tex.map((t) => `<tr id="r-${t.rel.replace(/\W+/g, "-")}"><td>${check(false, "")}</td><td>${esc(t.rel)}</td><td>${esc(t.role)}</td><td>${esc(`${t.fmt} ${t.side}x${t.side}, ${bytes(t.size)}`)}</td>` +
          (t.change ? `<td class="green">${esc(`${t.newFmt} ${t.side}x${t.side}, ${bytes(t.newSize)}`)}</td><td>${esc(`-${bytes(t.saving)}: ${t.why}`)}</td>`
            : `<td class="dis">unchanged</td><td class="dis">${esc(t.why)}</td>`) + `</tr>`).join("") +
        `</table></div>`;
    }
    return h;
  }

  function backups(st) {
    const rows = st.backups;
    const total = rows.reduce((n, b) => n + b.bytes, 0);
    const frac = Math.min(1, total / (CAP * 1073741824));
    return `<div class="dis" style="line-height:var(--line);margin-bottom:4px">Folder: ${esc(STORE)}</div>` +
      kv("Backups", `${bytes(total)} of ${CAP} GB in ${rows.length} mod(s)`) +
      `<div style="margin-bottom:4px">${pbar(frac, "")}</div>` +
      `<div class="wrap">Restore puts the original files back. Forget deletes a backup: the compressed files become the only copy.</div>` +
      `<div class="row">${mb("Refresh", "text", "Sync")}${mb("Open backup folder", "tonal", "FolderOpen")}${mb("Restore all...", "tonal", "Undo", rows.length ? "" : "off")}${mb("Forget oldest to fit the cap...", "text", "TrashAlt", rows.length ? "" : "off")}</div>` +
      (rows.length === 0 ? empty("No backups. Every compressed mod gets one here.") :
        `<table class="itable"><colgroup><col style="width:30%"><col style="width:10%"><col style="width:10%"><col style="width:20%"><col></colgroup>` +
        `<tr><th>Mod</th><th>Files</th><th>Originals</th><th>Last change</th><th></th></tr>` +
        rows.map((b, i) => `<tr><td>${esc(b.name)}</td><td>${b.files}</td><td>${bytes(b.bytes)}</td><td>${esc(b.when)}</td>` +
          `<td><span class="row tight" style="margin:0;gap:8px">${btn("Restore", "small" + (st.hot === "restore-" + i ? " hot" : ""), "restore-" + i)}${btn("Restore anyway", "small")}${btn("Forget...", "small")}</span></td></tr>`).join("") + `</table>`);
  }

  function newInstalls(st) {
    if (!st.newInstalls.length) return empty("No new mods since the game started.");
    return st.newInstalls.map((d) => `<div class="row tight"><span>${esc(d)}</span>${btn("Preview", "small")}${btn("Dismiss", "small")}</div>`).join("");
  }

  function mainBody(st) {
    const tabs = ["Preview", `Backups (${st.backups.length})`];
    if (st.onInstall === "Ask" || st.newInstalls.length) tabs.push(`New installs (${st.newInstalls.length})`);
    const sel = { preview: 0, backups: 1, newinstalls: 2 }[st.tab];
    const tabbar = `<div class="tabbar">${tabs.map((t, i) => `<span class="tab${i === sel ? " sel" : ""}" id="tab-${i}">${esc(t)}</span>`).join("")}</div>`;
    const body = st.tab === "preview" ? preview(st) : st.tab === "backups" ? backups(st) : newInstalls(st);
    return status(st) + tabbar + body;
  }

  // The MainWindow Size is 820x600 (FirstUseEver); scenes that show the texture table use a wider window, as resized.
  const mainWindow = (st, pos) => win({ id: "main", title: "DataCompressor", ...pos, body: mainBody(st), inactive: pos.inactive, titleButtons: [{ icon: "Cog", id: "tb-settings" }] });

  // DrawApplyDialog, numbers frozen when it opens (BeginApply): NewBackupBytes = the planned originals not backed up yet.
  function applyDialog(name, opts = {}) {
    const p = planOf(name, []);
    const body = `<div class="wrap" style="margin-bottom:2px">${esc(`${p.name}: ${p.count} texture(s); disk saving ${bytes(p.saving)}.`)}</div>` +
      `<div class="wrap" style="margin-bottom:2px">${esc(`First, ${bytes(p.originals)} of originals are copied to ${STORE} (cap ${CAP} GB).`)}</div>` +
      `<div class="wrap">Each file is replaced in one step only after its backup is checked. Penumbra then reloads the mod.</div>` +
      `<div class="row" style="margin:6px 0 0">${mb("Back up and compress", "filled", "Compress", opts.hot ? "hot" : "", "b-apply")}${mb("Cancel", "text")}</div>`;
    return `<div class="dim" style="opacity:${opts.alpha ?? 1}"></div>` +
      win({ id: "apply", title: "Compress this mod?", modal: true, cls: "modal", x: opts.x ?? 365, y: opts.y ?? 300, w: 590, body, style: `opacity:${opts.alpha ?? 1}` });
  }

  // ---------------------------------------------------------------- SettingsWindow
  function settingsBody(st) {
    const folderSet = !!st.folder;
    const blocked = st.backupCount > 0 ? `Restore or forget the ${st.backupCount} ${st.backupCount === 1 ? "backup" : "backups"} first. Backups are never moved; they stay in the folder they were made in.` : null;
    // ##rules: SizingFixedFit, fixed columns; each combo exactly Ui.ComboWidth of its own options (no creeping)
    const fw = comboW(FORMAT_NAMES), sw = comboW(SIDE_NAMES);
    const rule = (label, fmt, side) => `<tr><td>${esc(label)}</td><td>${combo(fmt, `width:${fw}px`)}</td><td>${combo(side, `width:${sw}px`)}</td></tr>`;
    return section("Backup folder") +
      `<div class="wrap">Every original is copied before its mod is changed, into a "DataCompressor backups" folder inside the folder you choose (one sub-folder per mod); nothing else in your folder is touched. It must be outside the Penumbra mod folder, the game folder and the plugin's config folder.</div>` +
      `<div class="row"><span class="field" style="flex:1">${esc(st.folder || "(none chosen)")}</span></div>` +
      (folderSet ? "" : callout("No backup folder: nothing can be compressed until you choose one. Scanning and previews still work.", "var(--orange)")) +
      `<div class="row">${mb(folderSet ? "Change folder..." : "Choose folder...", "tonal", "FolderOpen", blocked ? "off" : "")}${folderSet ? mb("Clear", "text", null, blocked ? "off" : "") : ""}</div>` +
      (blocked && folderSet ? `<div class="wrap dis">${esc(blocked)}</div>` : "") +
      section("Rules") +
      `<div class="wrap">Plain BGRA can become BC7 (a quarter of the size). Textures that are already compressed are never re-encoded. A size limit drops the largest stored mip levels, so the smaller copies the author shipped are kept byte for byte.</div>` +
      `<table class="itable plain" style="margin-bottom:4px;width:auto;table-layout:auto"><tr><th>Texture</th><th>Format</th><th>Largest side</th></tr>` +
      rule("Diffuse (_d, _base)", "BC7 (plain BGRA only)", "Any size") + rule("Normal (_n, _norm)", "Keep as it is", "Any size") + `</table>` +
      `<div class="wrap">Masks (_m, _mask, legacy _s) are always kept uncompressed.</div>` +
      `<div class="wrap dis">ID maps (_id), UI, VFX and world textures are never touched.</div>` +
      `<div class="row">${check(true, "Protect body, skin, face and hair")}</div>` +
      section("New installs") +
      `<div class="row">${combo(st.installLabel || "Do nothing", `width:${comboW(INSTALL_NAMES)}px`)}</div>` +
      section("After a change") +
      `<div class="row"><span>Redraw</span>${combo("Me", `width:${comboW(REDRAW_NAMES)}px`)}</div>` +
      `<div class="wrap dis">Penumbra always reloads each changed mod; the redraw shows the new textures at once.</div>` +
      section("Backups") +
      `<div class="row"><span>Cap (GB)</span><span class="input"><span class="val" style="width:${140 - 2 * 23 - 8}px">${CAP}</span><span class="pm">-</span><span class="pm">+</span></span></div>` +
      `<div class="wrap dis">A run that would take the backups in your folder past the cap is refused.</div>` +
      section("Window") +
      `<div class="row">${check(!!st.frosted, "Frosted window")}<span class="dis">(?)</span></div>` +
      section("About") +
      `<div class="wrap dis">Conversion is done by Penumbra; nothing is bundled.</div>`;
  }
  const settingsWindow = (st, pos) => win({ id: "settings", title: "DataCompressor Settings", ...pos, body: settingsBody(st) });

  // ---------------------------------------------------------------- notifications and chat
  const TOAST = { Success: ["var(--green)", "&#x2713;"], Info: ["#4296fa", "i"], Warning: ["var(--orange)", "!"] };
  const toast = (title, content, type, pos, life = 0.85) =>
    `<div class="toast" style="${pos}"><div class="head"><span class="ti" style="background:${TOAST[type][0]}">${TOAST[type][1]}</span><span class="tt">${esc(title)}</span><span class="ago">just now</span></div>` +
    `<div class="tc">${esc(content)}</div><div class="life" style="width:${life * 100}%;background:${TOAST[type][0]}"></div></div>`;

  // Probe(): one Print, "[DataCompressor] " + the report.
  const probeLine = (st) => `[DataCompressor] Penumbra: OK (API 5.19); mod folder: ${MOD_FOLDER}; ${ALL_MOD_COUNT} mods; AetherPress loaded: no; ` +
    `backup folder: ${st.folder || "none chosen (compressing is off)"}; backups: ${st.backups.length} mods, ${bytes(st.backups.reduce((n, b) => n + b.bytes, 0))} of ${CAP} GB; ` +
    `old location: 0 mods; settings imported: no.`;

  // LastResult strings (DataCompressorPlugin.StartScan / ApplyPlanAsync).
  const scanResult = (done = []) => { const ps = plans(done); return `Scanned ${ps.length} mod(s): ${ps.reduce((n, p) => n + p.count, 0)} texture(s) can shrink, saving ${bytes(ps.reduce((n, p) => n + p.saving, 0))}.`; };
  const applyResult = (name) => { const p = planOf(name, []); return `${name}: compressed ${p.count} texture(s), saved ${bytes(p.saving)}.`; };

  // ImGui gives a window whose content is taller than it a vertical scrollbar (thumb = client^2 / content).
  function fitScroll(scrollTop = 0) {
    for (const b of document.querySelectorAll(".win .body")) {
      if (b.scrollHeight <= b.clientHeight + 1) continue;
      b.classList.add("scrolled");
      b.scrollTop = scrollTop;
      const h = (b.clientHeight * b.clientHeight) / b.scrollHeight, top = (b.scrollTop / b.scrollHeight) * b.clientHeight;
      const win = b.parentElement;
      win.insertAdjacentHTML("beforeend", `<div class="track" style="top:${b.offsetTop}px"><div class="scrollbar" style="top:${top + 1}px;height:${h - 2}px"></div></div>`);
    }
  }

  window.DC = { fitScroll, esc, bytes, plans, planOf, MODS, NEW_MODS, FOLDER, STORE, CAP, backupRow, win, mainWindow, mainBody, applyDialog,
    settingsWindow, toast, probeLine, scanResult, applyResult, btn, mb };
})();
