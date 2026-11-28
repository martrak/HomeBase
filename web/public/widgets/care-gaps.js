// Homebase · Childcare gaps: a home-screen widget for Scriptable (https://scriptable.app).
//
// Shows the open childcare and ride gaps for the next few weeks, or "All covered" when there are none.
// Setup: Homebase → Settings → Account → Phone calendar & widget → make a link → "Copy widget script", then in
// Scriptable tap +, paste, and name it "Care gaps". Add a Scriptable widget to the Home Screen (or Lock Screen),
// long-press it → Edit Widget → Script: Care gaps. Tapping the widget opens Homebase on the assistant.
//
// Widget Parameter (optional): how many days ahead to show, e.g. 14. Default 21.

const GAPS_URL = "__GAPS_URL__";
const KEY = "homebase.gapsUrl";
const DEFAULT_DAYS = 21;
const SOON_DAYS = 3;

const RED = new Color("#E03131");
const AMBER = new Color("#F08C00");
const GREEN = new Color("#2F9E44");
const TEXT = Color.dynamic(new Color("#1A1B1E"), new Color("#F1F3F5"));
const MUTED = Color.dynamic(new Color("#6B7280"), new Color("#9CA3AF"));
const BG = Color.dynamic(new Color("#FFFFFF"), new Color("#1C1C1E"));

const DAYS = ["Sun", "Mon", "Tue", "Wed", "Thu", "Fri", "Sat"];
const MONTHS = ["Jan", "Feb", "Mar", "Apr", "May", "Jun", "Jul", "Aug", "Sep", "Oct", "Nov", "Dec"];

// "2026-11-21T19:00:00" is household local time: read it as such, whatever the phone's zone.
function parse(s) {
  const [d, t = "00:00:00"] = s.split("T");
  const [y, mo, da] = d.split("-").map(Number);
  const [h, mi] = t.split(":").map(Number);
  return new Date(y, mo - 1, da, h, mi);
}
const day = (d) => `${DAYS[d.getDay()]} ${d.getDate()} ${MONTHS[d.getMonth()]}`;
function time(d) {
  const h = d.getHours() % 12 || 12, m = d.getMinutes();
  return `${h}${m ? ":" + String(m).padStart(2, "0") : ""}${d.getHours() < 12 ? "am" : "pm"}`;
}
const span = (g) => g.kind === "care_gap" ? `${time(g.start)}–${time(g.end)}` : time(g.start);
const startOfDay = (d) => new Date(d.getFullYear(), d.getMonth(), d.getDate());

function gapsUrl() {
  if (!GAPS_URL.startsWith("__")) { Keychain.set(KEY, GAPS_URL); return GAPS_URL; }
  return Keychain.contains(KEY) ? Keychain.get(KEY) : null;
}

// The last good answer, so the widget still shows something offline.
const fm = FileManager.local();
const cachePath = fm.joinPath(fm.cacheDirectory(), "homebase-gaps.json");
async function load(url) {
  try {
    const req = new Request(url);
    req.timeoutInterval = 15;
    const json = await req.loadJSON();
    if (req.response.statusCode !== 200) throw new Error(req.response.statusCode === 404 ? "Link no longer works" : `Error ${req.response.statusCode}`);
    fm.writeString(cachePath, JSON.stringify(json));
    return { json, stale: false };
  } catch (e) {
    if (fm.fileExists(cachePath)) return { json: JSON.parse(fm.readString(cachePath)), stale: true, error: String(e.message || e) };
    throw e;
  }
}

function message(w, title, body, color) {
  const t = w.addText(title); t.font = Font.boldSystemFont(14); t.textColor = color;
  w.addSpacer(4);
  const b = w.addText(body); b.font = Font.systemFont(12); b.textColor = MUTED;
  return w;
}

async function build() {
  const family = config.widgetFamily || "medium";
  const w = new ListWidget();
  w.backgroundColor = BG;
  w.refreshAfterDate = new Date(Date.now() + 60 * 60 * 1000);

  const url = gapsUrl();
  if (!url) return message(w, "Homebase", "Paste the widget script from Settings → Account to connect.", MUTED);
  w.url = url.split("/api/feed/")[0] + "/#assistant";

  let res;
  try { res = await load(url); } catch (e) { return message(w, "Homebase", `Couldn't load gaps: ${e.message || e}`, RED); }

  const days = Number(args.widgetParameter) > 0 ? Number(args.widgetParameter) : DEFAULT_DAYS;
  const now = new Date();
  const until = new Date(startOfDay(now).getTime() + days * 86400000);
  const through = new Date(Math.min(parse(res.json.through).getTime(), until.getTime()) - 1);
  const gaps = res.json.gaps
    .map((g) => ({ ...g, start: parse(g.start), end: parse(g.end) }))
    .filter((g) => g.end > now && g.start < until);
  const soon = gaps.some((g) => g.start < new Date(startOfDay(now).getTime() + SOON_DAYS * 86400000));
  const accent = gaps.length === 0 ? GREEN : soon ? RED : AMBER;

  // Lock Screen
  if (family === "accessoryInline") {
    w.addText(gaps.length ? `⚠ ${gaps.length} gap${gaps.length > 1 ? "s" : ""} · ${DAYS[gaps[0].start.getDay()]}` : "✓ Childcare covered");
    return w;
  }
  if (family === "accessoryRectangular" || family === "accessoryCircular") {
    const h = w.addText(gaps.length ? `⚠ ${gaps.length} gap${gaps.length > 1 ? "s" : ""}` : "✓ Covered");
    h.font = Font.boldSystemFont(14);
    if (family === "accessoryRectangular") {
      const b = w.addText(gaps.length ? `${day(gaps[0].start)} ${time(gaps[0].start)}\n${gaps[0].title}` : `through ${day(through)}`);
      b.font = Font.systemFont(11); b.lineLimit = 2;
    }
    return w;
  }

  // Home Screen
  const small = family === "small";
  const rows = small ? 2 : family === "large" || family === "extraLarge" ? 8 : 3;
  const head = w.addStack();
  head.centerAlignContent();
  const title = head.addText(gaps.length ? (small ? "⚠ Gaps" : `⚠ Childcare gaps · ${days} days`) : "✓ All covered");
  title.font = Font.boldSystemFont(small ? 13 : 14); title.textColor = accent; title.lineLimit = 1;
  head.addSpacer();
  if (gaps.length) { const n = head.addText(String(gaps.length)); n.font = Font.heavySystemFont(small ? 18 : 20); n.textColor = accent; }
  w.addSpacer(small ? 6 : 8);

  if (!gaps.length) {
    const t = w.addText(`Nothing needs cover through ${day(through)}.`);
    t.font = Font.systemFont(12); t.textColor = MUTED;
  }
  for (const g of gaps.slice(0, rows)) {
    const when = w.addText(small ? `${DAYS[g.start.getDay()]} ${g.start.getDate()} · ${time(g.start)}` : `${day(g.start)}  ${span(g)}`);
    when.font = Font.semiboldSystemFont(small ? 11 : 12); when.textColor = TEXT; when.lineLimit = 1;
    const what = w.addText(g.title);
    what.font = Font.systemFont(small ? 11 : 12); what.textColor = MUTED; what.lineLimit = 1;
    w.addSpacer(small ? 3 : 4);
  }
  w.addSpacer();
  const foot = w.addStack();
  if (gaps.length > rows) { const m = foot.addText(`+${gaps.length - rows} more`); m.font = Font.systemFont(10); m.textColor = accent; }
  foot.addSpacer();
  const upd = new Date(res.json.generated ? parse(res.json.generated) : now);
  const u = foot.addText(res.stale ? `offline · ${time(upd)}` : `updated ${time(upd)}`);
  u.font = Font.systemFont(10); u.textColor = MUTED;
  return w;
}

const widget = await build();
if (config.runsInWidget) Script.setWidget(widget);
else await widget.presentMedium();
Script.complete();
