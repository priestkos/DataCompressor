// The family look's widgets for the mock-ups (kos.css): MaterialKos buttons and switches, frames, Kos.Section,
// Kos.Callout, Kos.EmptyState and the KosMos window chrome. Shared by every scene and the walkthrough.
(() => {
  const esc = (s) => String(s).replace(/&/g, "&amp;").replace(/</g, "&lt;").replace(/>/g, "&gt;");
  // Stand-ins for the FontAwesomeIcon glyphs the plugin draws through Dalamud's icon font.
  const ICON = {
    Times: "\u2715", Check: "\u2713", Cog: "\u2699", UserCheck: "\u263A", UserTimes: "\u263B", FolderOpen: "\u{1F4C2}\uFE0E",
    Search: "\u2315", Sync: "\u21BB", Eraser: "\u232B", Stop: "\u25A0", Compress: "\u21F2", Undo: "\u21B6", TrashAlt: "\u2716",
    Trash: "\u2716", Tshirt: "\u{1F455}\uFE0E", PaperPlane: "\u27A4", FastForward: "\u23E9", Forward: "\u25B6", Play: "\u25B6",
    Crosshairs: "\u2316", StepForward: "\u23ED", QuoteRight: "\u201D", Plus: "+", Copy: "\u2398", Save: "\u{1F4BE}\uFE0E", Clone: "\u2750", ExternalLinkAlt: "\u2197",
    FileImport: "\u21A7", FileExport: "\u21A5", Eye: "\u25C9", Star: "\u2605", Redo: "\u21B7", Bold: "B", Quote: "\u201C",
    Pen: "\u270E", Times2: "\u00D7", Bookmark: "\u{1F516}\uFE0E", History: "\u21BA", Map: "\u{1F5FA}\uFE0E", Clipboard: "\u{1F4CB}\uFE0E",
  };
  const attrs = (o = {}) => (o.id ? ` id="${o.id}"` : "") + (o.style ? ` style="${o.style}"` : "");
  // MaterialKos.Button(label, kind, icon); o.state = "hover" | "active", o.off = disabled
  const btn = (label, kind = "filled", icon, o = {}) =>
    `<span class="mb ${kind}${o.off ? " disabled" : ""}${o.state ? " " + o.state : ""}"${attrs(o)}>` +
    (icon ? `<span class="ic">${ICON[icon] ?? icon}</span>` : "") + `${esc(String(label).split("##")[0])}</span>`;
  // MaterialKos.Switch(label, ref on): the track carries the "box" class so cursor paths can aim at it
  const sw = (label, on, o = {}) =>
    `<span class="sw ${on ? "on" : "off"}${o.off ? " disabled" : ""}"${attrs(o)}><span class="track box"><span class="thumb"></span></span>` +
    (label ? `<span>${esc(String(label).split("##")[0])}</span>` : "") + `</span>`;
  const combo = (value, w, o = {}) => `<span class="fr combo"${attrs({ ...o, style: `width:${w}px;${o.style || ""}` })}>${esc(value)}</span>`;
  const input = (value, w, hint, o = {}) =>
    `<span class="fr${value ? "" : " hint"}${o.ro ? " ro" : ""}"${attrs({ ...o, style: `width:${w}px;${o.style || ""}` })}>${esc(value || hint || "")}</span>`;
  const inputInt = (v, w, o = {}) =>
    `<span class="ii"${attrs(o)}><span class="fr" style="width:${w - 52}px">${esc(v)}</span><span class="s${o.minus ? " active" : ""}">-</span><span class="s${o.plus ? " active" : ""}"${o.plusId ? ` id="${o.plusId}"` : ""}>+</span></span>`;
  const row = (...xs) => `<div class="mk-row">${xs.join("")}</div>`;
  const t = (s, cls, o = {}) => `<div class="mk-t${cls ? " " + cls : ""}"${attrs(o)}>${esc(s)}</div>`;
  const help = `<span class="help">(?)</span>`;
  const section = (title, o = {}) => `<div class="sec"${attrs(o)}><span class="dia"></span><span class="title">${esc(String(title).toUpperCase())}</span><span class="rule"></span></div>`;
  const callout = (s, color = "#ffff66", o = {}) => `<div class="kcallout" style="border-color:${color};color:${color};${o.style || ""}"${o.id ? ` id="${o.id}"` : ""}>${esc(s)}</div>`;
  const empty = (s) => `<div class="empty">${esc(s)}</div>`;
  const kv = (k, v, c) => `<div class="kv"><span class="k">${esc(k)}</span><span class="v"${c ? ` style="color:${c}"` : ""}>${esc(v)}</span></div>`;
  const sep = `<div class="mk-sep"></div>`;
  const tabs = (names, on) => `<div class="mk-tabs">${names.map((x) => `<span class="mk-tab${x === on ? " on" : ""}">${esc(x)}</span>`).join("")}</div>`;
  // The window: KosMos title bar (collapse arrow, title, optional title-bar buttons, close), the body
  const win = (title, body, p = {}) =>
    `<div class="mk-window"${p.id ? ` id="${p.id}"` : ""} style="left:${p.left}px;top:${p.top}px;width:${p.width}px;${p.height ? `height:${p.height}px;` : ""}">` +
    `<div class="mk-title"><span class="tri">\u25bc</span><span>${esc(title)}</span>` +
    (p.titleButtons || []).map((b, i) => `<span class="tb${i === 0 ? " first" : ""}"${b.id ? ` id="${b.id}"` : ""} style="${i === 0 ? "margin-left:auto" : ""}">${ICON[b.icon] ?? b.icon}</span>`).join("") +
    `<span class="x"${(p.titleButtons || []).length ? ' style="margin-left:10px"' : ""}>\u2715</span></div>` +
    `<div class="mk-body"${p.bodyStyle ? ` style="${p.bodyStyle}"` : ""}>${body}</div></div>`;
  window.KOS = { esc, ICON, btn, sw, combo, input, inputInt, row, t, help, section, callout, empty, kv, sep, tabs, win };
})();
