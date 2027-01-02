// ChipForge Web Player — Unified Song Selector (Built-in demos, Local folders, Opt-in HVSC Online).
// Strict XSS safety: every dynamic string is rendered via textContent/DOM APIs, never innerHTML.

const STORE_ENTRIES = "entries";
const STORE_META = "meta";
const STORE_HANDLES = "handles";
const STORE_LRU = "lru";
const STORE_PLAYLISTS = "playlists";
const HVSC_ONLINE_MD5_KEY = "__hvsc_online_md5__";
const HVSC_ONLINE_STIL_KEY = "__hvsc_online_stil__";
const META_HVSC_KEY = "hvsc_meta";
const META_STIL_KEY = "stil_meta";
const MAX_STIL_BYTES = 10 * 1024 * 1024;
const META_CLEANUP_KEY = "cleanup_old_lib_db";
const LEGACY_LIB_DB_NAME = "cf_library_db";
const HANDLE_KEY_LOCAL_DIR = "localDir";
const PLAYLIST_FAVORITES_ID = "favorites";
const LRU_MAX_ENTRIES = 64;
const LRU_MAX_BYTES = 2 * 1024 * 1024;
const MAX_PAGE_TRACKS = 250;
const SEARCH_HISTORY_KEY = "cf_library_search_history_v1";
const SEARCH_HISTORY_MAX_STORED = 30;
const SEARCH_HISTORY_TOP_SHOW = 6;
const DEFAULT_QUICK_SEARCHES = ["Hubbard", "Galway", "Tel", "Huelsbeck", "Daglish"];
const SONG_EXT_RE = /\.(sng|sid|psid|rsid)$/i;
const HVSC_EXT_RE = /\.(sid|psid|rsid)$/i;
const MULTI_SID_RE = /_([2-9]|1[0-5])SID\b/i;

function formatComposerName(raw) {
  if (!raw) return "";
  const cleaned = raw.replace(/_/g, " ").trim();
  if (raw.includes("_") && /^[A-Za-z0-9'\- ]+_[A-Za-z0-9'\- ]+$/.test(raw)) {
    const parts = raw.split("_");
    if (parts.length === 2 && parts[0] && parts[1]) {
      return `${parts[1]} ${parts[0]}`;
    }
  }
  return cleaned;
}

function formatDuration(sec) {
  if (!(sec > 0) || !Number.isFinite(sec)) return "";
  const s = Math.round(sec);
  const m = Math.floor(s / 60);
  const rem = s % 60;
  return `${m}:${String(rem).padStart(2, "0")}`;
}

function parseSonglengthTime(tok) {
  const m = /^(\d+):(\d{1,2})(?:\.(\d+))?(?:\([A-Za-z]+\))?$/.exec(tok);
  if (!m) return 0;
  const mins = Number(m[1]);
  const secs = Number(m[2]);
  const frac = m[3] ? Number(`0.${m[3]}`) : 0;
  return mins * 60 + secs + frac;
}

function normalizeRelPath(raw) {
  if (typeof raw !== "string") return "";
  let p = raw.replace(/\\/g, "/").trim().replace(/^\/+/, "");
  if (/^c64music\//i.test(p)) p = p.slice("c64music/".length);
  return p;
}

function deriveEntryMeta(relPath, source, md5 = "", durationsSec = null) {
  const normalized = normalizeRelPath(relPath);
  const segments = normalized.split("/").filter(Boolean);
  const fileName = segments.length ? segments[segments.length - 1] : normalized;
  const dotIdx = fileName.lastIndexOf(".");
  const ext = dotIdx >= 0 ? fileName.slice(dotIdx + 1).toLowerCase() : "";
  const stem = dotIdx >= 0 ? fileName.slice(0, dotIdx) : fileName;
  const displayName = stem.replace(/_/g, " ").trim() || fileName;
  const top = segments[0] ? segments[0].toUpperCase() : "";
  const category =
    top === "MUSICIANS" || top === "GAMES" || top === "DEMOS" ? top : "OTHER";

  let composer = "";
  if (category === "MUSICIANS" && segments.length >= 4) {
    composer = formatComposerName(segments[2]);
  } else if (segments.length >= 2) {
    composer = segments.slice(0, -1).join(" / ");
  }

  const dir = segments.length > 1 ? segments.slice(0, -1).join("/") : "";
  const isMultiSid = MULTI_SID_RE.test(stem);
  const totalSec = Array.isArray(durationsSec) && durationsSec.length ? durationsSec[0] || 0 : 0;
  const subtuneCount = Array.isArray(durationsSec) && durationsSec.length ? durationsSec.length : 0;
  const searchKey = `${normalized} ${composer} ${displayName}`.toLowerCase();

  return {
    id: `${source}:${normalized}`,
    source,
    relPath: normalized,
    dir,
    fileName,
    displayName,
    composer,
    category,
    ext,
    md5,
    totalSec,
    subtuneCount,
    durationsSec: Array.isArray(durationsSec) ? durationsSec : null,
    isMultiSid,
    isHvscCompatible:
      (category === "MUSICIANS" || category === "GAMES" || category === "DEMOS") &&
      HVSC_EXT_RE.test(fileName),
    searchKey
  };
}

/**
 * Fast line-by-line parser for HVSC Songlengths.md5.
 * Returns { entries, md5Map, hvscCount }.
 */
export function parseHvscCatalogFromMd5(text, source = "hvsc") {
  const entries = [];
  const md5Map = new Map();
  let pendingPath = "";
  const lines = String(text || "").split(/\r?\n/);

  for (let i = 0; i < lines.length; i++) {
    const line = lines[i].trim();
    if (!line || line.charCodeAt(0) === 91) continue; // skip empty and '[' headers
    if (line.charCodeAt(0) === 59) {
      // '; /MUSICIANS/H/Hubbard_Rob/Commando.sid'
      const candidate = line.slice(1).trim();
      const rel = normalizeRelPath(candidate);
      if (rel && HVSC_EXT_RE.test(rel)) {
        pendingPath = rel;
      }
      continue;
    }
    const eq = line.indexOf("=");
    if (eq !== 32) {
      pendingPath = "";
      continue;
    }
    const md5 = line.slice(0, 32).toLowerCase();
    if (!/^[0-9a-f]{32}$/.test(md5)) {
      pendingPath = "";
      continue;
    }
    const tokStr = line.slice(eq + 1).trim();
    const tokens = tokStr ? tokStr.split(/\s+/) : [];
    const durations = [];
    let hasPositive = false;
    for (let j = 0; j < tokens.length; j++) {
      const sec = parseSonglengthTime(tokens[j]);
      durations.push(sec);
      if (sec > 0) hasPositive = true;
    }
    if (hasPositive) {
      md5Map.set(md5, durations);
    }
    if (pendingPath) {
      entries.push(deriveEntryMeta(pendingPath, source, md5, durations));
      pendingPath = "";
    }
  }

  entries.sort((a, b) => (a.relPath < b.relPath ? -1 : a.relPath > b.relPath ? 1 : 0));
  return { entries, md5Map, hvscCount: entries.length };
}

/**
 * Parses HVSC STIL.txt (ISO-8859-1) into a Map<lowerRelPath, rawBlock>.
 * Individual blocks are only structured on demand when viewed.
 */
export function parseStilText(text) {
  const map = new Map();
  if (typeof text !== "string" || !text.length) return map;
  const lines = text.split(/\r?\n/);
  let curKey = "";
  let curLines = [];
  const flush = () => {
    if (curKey && curLines.length) {
      map.set(curKey, curLines.join("\n"));
    }
    curKey = "";
    curLines = [];
  };
  for (let i = 0; i < lines.length; i++) {
    const line = lines[i];
    if (!line.trim() || line.startsWith("#")) {
      flush();
      continue;
    }
    if (line.startsWith("/") && HVSC_EXT_RE.test(line.trim())) {
      flush();
      const norm = normalizeRelPath(line.trim());
      if (norm) curKey = norm.toLowerCase();
      continue;
    }
    if (curKey) {
      curLines.push(line);
    }
  }
  flush();
  return map;
}

/**
 * Structures a raw STIL entry block into subtune sections and labeled fields.
 */
export function formatStilEntry(rawBlock) {
  const sections = [];
  if (typeof rawBlock !== "string" || !rawBlock.trim()) return sections;
  let cur = { subtune: null, fields: [] };
  let curField = null;
  const flushSection = () => {
    if (cur.fields.length || cur.subtune !== null) {
      sections.push(cur);
    }
  };
  const lines = rawBlock.split(/\r?\n/);
  for (const line of lines) {
    const subMatch = /^\s*\(#(\d+)\)\s*$/.exec(line);
    if (subMatch) {
      flushSection();
      cur = { subtune: Number(subMatch[1]), fields: [] };
      curField = null;
      continue;
    }
    const fieldMatch = /^\s{0,4}([A-Z]+):\s?(.*)$/.exec(line);
    if (fieldMatch && /^(TITLE|NAME|ARTIST|AUTHOR|COMMENT)$/.test(fieldMatch[1])) {
      curField = { key: fieldMatch[1], value: fieldMatch[2].trimEnd() };
      cur.fields.push(curField);
      continue;
    }
    if (curField && line.trim()) {
      curField.value += `\n${line.trim()}`;
    } else if (line.trim()) {
      curField = { key: "COMMENT", value: line.trim() };
      cur.fields.push(curField);
    }
  }
  flushSection();
  return sections;
}

function idbGet(db, storeName, key) {
  if (!db) return Promise.resolve(undefined);
  return new Promise((resolve) => {
    try {
      const req = db.transaction(storeName, "readonly").objectStore(storeName).get(key);
      req.onsuccess = () => resolve(req.result);
      req.onerror = () => resolve(undefined);
    } catch {
      resolve(undefined);
    }
  });
}

function idbPut(db, storeName, key, value) {
  if (!db) return Promise.resolve(false);
  return new Promise((resolve) => {
    try {
      const tx = db.transaction(storeName, "readwrite");
      tx.objectStore(storeName).put(value, key);
      tx.oncomplete = () => resolve(true);
      tx.onerror = () => resolve(false);
      tx.onabort = () => resolve(false);
    } catch {
      resolve(false);
    }
  });
}

function idbDeleteMany(db, storeName, keys) {
  if (!db || !keys.length) return Promise.resolve(false);
  return new Promise((resolve) => {
    try {
      const tx = db.transaction(storeName, "readwrite");
      const store = tx.objectStore(storeName);
      for (const k of keys) store.delete(k);
      tx.oncomplete = () => resolve(true);
      tx.onerror = () => resolve(false);
      tx.onabort = () => resolve(false);
    } catch {
      resolve(false);
    }
  });
}

function idbGetAllEntries(db, storeName) {
  if (!db) return Promise.resolve([]);
  return new Promise((resolve) => {
    try {
      const out = [];
      const req = db.transaction(storeName, "readonly").objectStore(storeName).openCursor();
      req.onsuccess = () => {
        const cur = req.result;
        if (!cur) {
          resolve(out);
          return;
        }
        out.push([cur.key, cur.value]);
        cur.continue();
      };
      req.onerror = () => resolve([]);
    } catch {
      resolve([]);
    }
  });
}

function buildEl(tag, className, text) {
  const el = document.createElement(tag);
  if (className) el.className = className;
  if (text !== undefined && text !== null) el.textContent = String(text);
  return el;
}

function loadSearchHistory() {
  try {
    const raw = localStorage.getItem(SEARCH_HISTORY_KEY);
    if (!raw) return [];
    const parsed = JSON.parse(raw);
    if (!Array.isArray(parsed)) return [];
    return parsed.filter(
      (x) => x && typeof x.term === "string" && x.term.trim().length >= 2 && Number.isFinite(x.count)
    );
  } catch {
    return [];
  }
}

function saveSearchHistory(list) {
  try {
    localStorage.setItem(SEARCH_HISTORY_KEY, JSON.stringify(list));
  } catch { /* ignore quota or privacy-mode denial */ }
}

function buildSvgIcon(id) {
  const ns = "http://www.w3.org/2000/svg";
  const svg = document.createElementNS(ns, "svg");
  svg.setAttribute("class", "ico");
  svg.setAttribute("aria-hidden", "true");
  const use = document.createElementNS(ns, "use");
  use.setAttribute("href", `#${id}`);
  svg.appendChild(use);
  return svg;
}

export function createLibraryController(deps) {
  const {
    demos = [],
    getDb,
    getQueueEntries,
    maxMd5Bytes = 16 * 1024 * 1024,
    maxSongBytes = 2 * 1024 * 1024,
    fetchTimeoutMs = 15000,
    normalizeHvscPath,
    resolveHvscApi,
    readCachedHvscApiInfo,
    isAllowedHvscMirrorUrl,
    t = (_k, fb) => fb,
    readResponseWithLimit,
    onSonglengthsParsed,
    onHvscIndexCleared,
    onPlayEntry,
    onQueueEntry,
    onShareHvsc,
    onStatus,
    onError,
    trackOnce
  } = deps;

  const dom = {
    backdrop: document.getElementById("lib-backdrop"),
    drawer: document.getElementById("lib-drawer"),
    closeBtn: document.getElementById("lib-close"),
    tabs: Array.from(document.querySelectorAll(".lib-tab")),
    badgeBuiltin: document.getElementById("lib-badge-builtin"),
    badgeLocal: document.getElementById("lib-badge-local"),
    badgeHvsc: document.getElementById("lib-badge-hvsc"),
    badgePlaylists: document.getElementById("lib-badge-playlists"),
    plBar: document.getElementById("lib-pl-bar"),
    plName: document.getElementById("lib-pl-name"),
    btnPlPlay: document.getElementById("lib-btn-pl-play"),
    btnPlSaveQ: document.getElementById("lib-btn-pl-saveq"),
    btnPlNew: document.getElementById("lib-btn-pl-new"),
    btnPlRename: document.getElementById("lib-btn-pl-rename"),
    btnPlExport: document.getElementById("lib-btn-pl-export"),
    btnPlImport: document.getElementById("lib-btn-pl-import"),
    plImportInput: document.getElementById("lib-pl-import-input"),
    btnPlDelete: document.getElementById("lib-btn-pl-delete"),
    search: document.getElementById("lib-search"),
    searchClear: document.getElementById("lib-search-clear"),
    localBar: document.getElementById("lib-local-bar"),
    localName: document.getElementById("lib-local-name"),
    btnLocalPick: document.getElementById("lib-btn-local-pick"),
    btnLocalReconnect: document.getElementById("lib-btn-local-reconnect"),
    btnLocalDisconnect: document.getElementById("lib-btn-local-disconnect"),
    dirInput: document.getElementById("dir-file-input"),
    hvscBar: document.getElementById("lib-hvsc-bar"),
    hvscStatus: document.getElementById("lib-hvsc-status"),
    toolbar: document.getElementById("lib-toolbar"),
    multiFilter: document.getElementById("lib-filter-multi"),
    breadcrumbs: document.getElementById("lib-breadcrumbs"),
    btnHvscRefresh: document.getElementById("lib-btn-hvsc-refresh"),
    btnHvscClear: document.getElementById("lib-btn-hvsc-clear"),
    optin: document.getElementById("lib-optin"),
    optinBtn: document.getElementById("lib-btn-load-hvsc"),
    optinMeta: document.getElementById("lib-optin-meta"),
    body: document.getElementById("lib-body"),
    tree: document.getElementById("lib-tree"),
    listWrap: document.getElementById("lib-list-wrap"),
    listViewport: document.getElementById("lib-list-rows"),
    emptyMsg: document.getElementById("lib-empty-msg"),
    footStatus: document.getElementById("lib-foot-status"),
    disclaimerLink: document.getElementById("lib-disclaimer-link")
  };

  const mobileMq = window.matchMedia ? window.matchMedia("(max-width: 720px)") : null;
  const isMobileLayout = () => Boolean(mobileMq?.matches);

  const state = {
    db: null,
    open: false,
    activeTab: "builtin", // "builtin" | "local" | "hvsc" | "playlists"
    query: "",
    multiOnly: false,
    dirPrefix: "",
    busy: false,
    builtinEntries: demos.map((d) => ({
      id: `builtin:${d.id}`,
      source: "builtin",
      demoId: d.id,
      relPath: d.url,
      dir: "",
      fileName: d.name,
      displayName: d.name,
      composer: "ChipForge Studio",
      category: "OTHER",
      ext: "sng",
      md5: "",
      totalSec: 0,
      subtuneCount: 0,
      durationsSec: null,
      isMultiSid: /2-SID|3-SID/i.test(d.name),
      isHvscCompatible: false,
      searchKey: `${d.name} ${d.id} chipforge demo`.toLowerCase()
    })),
    // Local folder state
    localDirHandle: null,
    localDirName: "",
    localNeedsReconnect: false,
    localEntries: [],
    localFileMap: new Map(), // relPath -> File (webkitdirectory or scanned fallback)
    localFileMapLower: new Map(), // lower(relPath) -> { relPath, file }
    localRelPathLower: new Map(), // lower(relPath) -> relPath (for Songlengths fast-path)
    localFastPath: false,
    localMd5Map: null,
    localStilFile: null,
    localStilMap: null,
    // Online HVSC state
    hvscEntries: [],
    hvscMeta: null, // { fetchedAt, etag, lastModified, entryCount, source, version }
    onlineStilMap: null,
    onlineStilMeta: null,
    stilFetchInflight: null,
    hvscLatestVersion: 0,
    hvscUpdateChecked: false,
    // Playlists state
    playlists: [
      { id: PLAYLIST_FAVORITES_ID, name: "Favorites", isDefault: true, items: [], createdAt: 0, updatedAt: 0 }
    ],
    activePlaylistId: PLAYLIST_FAVORITES_ID,
    favIdSet: new Set(),
    // Filtered & paginated state
    filtered: [],
    displayRows: [],
    trackLimit: MAX_PAGE_TRACKS,
    searchHistory: loadSearchHistory(),
    searchTimer: 0,
    prevFocus: null
  };

  function hasLocalConnected() {
    return state.localEntries.length > 0 && !state.localNeedsReconnect;
  }

  function indexLocalRelPaths() {
    state.localRelPathLower.clear();
    for (let i = 0; i < state.localEntries.length; i++) {
      const rp = state.localEntries[i].relPath;
      state.localRelPathLower.set(rp.toLowerCase(), rp);
    }
  }

  function setBusy(isBusy, message = "") {
    state.busy = isBusy;
    if (dom.optinBtn) dom.optinBtn.disabled = isBusy;
    if (dom.btnLocalPick) dom.btnLocalPick.disabled = isBusy;
    if (dom.btnHvscRefresh) dom.btnHvscRefresh.disabled = isBusy;
    if (message && dom.footStatus) dom.footStatus.textContent = message;
  }

  function getActivePlaylist() {
    return (
      state.playlists.find((p) => p.id === state.activePlaylistId) ||
      state.playlists[0]
    );
  }

  function rebuildFavSet() {
    const fav = state.playlists.find((p) => p.id === PLAYLIST_FAVORITES_ID);
    state.favIdSet = new Set(fav ? fav.items.map((x) => x.id) : []);
  }

  function snapshotEntryForPlaylist(entry) {
    return {
      id: entry.id,
      source: entry.source,
      demoId: entry.demoId || null,
      relPath: entry.relPath,
      dir: entry.dir || "",
      fileName: entry.fileName || entry.displayName,
      displayName: entry.displayName,
      composer: entry.composer || "",
      category: entry.category || "OTHER",
      ext: entry.ext || "sid",
      md5: entry.md5 || "",
      totalSec: entry.totalSec || 0,
      subtuneCount: entry.subtuneCount || 0,
      durationsSec: Array.isArray(entry.durationsSec) ? entry.durationsSec : null,
      isMultiSid: Boolean(entry.isMultiSid),
      isHvscCompatible: Boolean(entry.isHvscCompatible),
      searchKey: entry.searchKey || `${entry.relPath} ${entry.composer} ${entry.displayName}`.toLowerCase()
    };
  }

  async function savePlaylistRecord(pl) {
    pl.updatedAt = Date.now();
    await idbPut(state.db, STORE_PLAYLISTS, pl.id, pl);
  }

  async function toggleFavorite(entry) {
    const fav = state.playlists.find((p) => p.id === PLAYLIST_FAVORITES_ID);
    if (!fav) return;
    const idx = fav.items.findIndex((x) => x.id === entry.id);
    if (idx >= 0) {
      fav.items.splice(idx, 1);
      onStatus?.("idle", t("libFavRemoved", "Removed “{0}” from Favorites", entry.displayName));
    } else {
      fav.items.push(snapshotEntryForPlaylist(entry));
      onStatus?.("ok", t("libFavAdded", "Added “{0}” to Favorites", entry.displayName));
      trackOnce?.("/player/event/favorite_added");
    }
    rebuildFavSet();
    await savePlaylistRecord(fav);
    updateBadges();
    if (state.activeTab === "playlists") {
      updateHeaderBars();
      applyFilters();
    } else {
      renderList();
    }
  }

  async function removeFromActivePlaylist(entryId) {
    const pl = getActivePlaylist();
    if (!pl) return;
    const idx = pl.items.findIndex((x) => x.id === entryId);
    if (idx < 0) return;
    pl.items.splice(idx, 1);
    if (pl.id === PLAYLIST_FAVORITES_ID) rebuildFavSet();
    await savePlaylistRecord(pl);
    updateBadges();
    updateHeaderBars();
    applyFilters();
  }

  async function createNewPlaylist() {
    const raw = window.prompt(t("libPromptNewPl", "New playlist name:"));
    const name = raw ? raw.trim() : "";
    if (!name) return;
    const id = `pl_${Date.now().toString(36)}_${Math.random().toString(36).slice(2, 6)}`;
    const now = Date.now();
    const pl = { id, name: name.slice(0, 64), isDefault: false, items: [], createdAt: now, updatedAt: now };
    state.playlists.push(pl);
    state.activePlaylistId = id;
    await savePlaylistRecord(pl);
    updateBadges();
    updateHeaderBars();
    applyFilters();
    onStatus?.("ok", t("libPlCreated", "Created playlist “{0}”", pl.name));
  }

  async function saveQueueAsPlaylist() {
    const queue = typeof getQueueEntries === "function" ? getQueueEntries() : [];
    if (!queue.length) return;
    const raw = window.prompt(t("libPromptSaveQ", "Save {0} queued track(s) as playlist:", queue.length));
    const name = raw ? raw.trim() : "";
    if (!name) return;
    const id = `pl_${Date.now().toString(36)}_${Math.random().toString(36).slice(2, 6)}`;
    const now = Date.now();
    const pl = {
      id,
      name: name.slice(0, 64),
      isDefault: false,
      items: queue.map((e) => snapshotEntryForPlaylist(e)),
      createdAt: now,
      updatedAt: now
    };
    state.playlists.push(pl);
    state.activePlaylistId = id;
    await savePlaylistRecord(pl);
    updateBadges();
    updateHeaderBars();
    applyFilters();
    onStatus?.("ok", t("libPlSaved", "Saved “{0}” ({1} tracks)", pl.name, pl.items.length));
  }

  async function renameActivePlaylist() {
    const pl = getActivePlaylist();
    if (!pl || pl.isDefault) return;
    const raw = window.prompt(t("libPromptRenamePl", "Rename playlist:"), pl.name);
    const name = raw ? raw.trim() : "";
    if (!name) return;
    pl.name = name.slice(0, 64);
    await savePlaylistRecord(pl);
    updateHeaderBars();
    applyFilters();
  }

  async function movePlaylistItem(entryId, delta) {
    const pl = getActivePlaylist();
    if (!pl || state.query.trim()) return;
    const idx = pl.items.findIndex((x) => x.id === entryId);
    const target = idx + delta;
    if (idx < 0 || target < 0 || target >= pl.items.length) return;
    const [moved] = pl.items.splice(idx, 1);
    pl.items.splice(target, 0, moved);
    await savePlaylistRecord(pl);
    updateHeaderBars();
    applyFilters();
  }

  function exportPlaylistsJson() {
    const payload = {
      format: "chipforge-playlists",
      version: 1,
      exportedAt: new Date().toISOString(),
      playlists: state.playlists.map((pl) => ({
        id: pl.id,
        name: pl.name,
        isDefault: Boolean(pl.isDefault),
        items: pl.items.map((it) => snapshotEntryForPlaylist(it))
      }))
    };
    const blob = new Blob([JSON.stringify(payload, null, 2)], { type: "application/json" });
    const url = URL.createObjectURL(blob);
    const a = document.createElement("a");
    a.href = url;
    a.download = "chipforge-playlists.json";
    document.body.appendChild(a);
    a.click();
    a.remove();
    setTimeout(() => URL.revokeObjectURL(url), 1000);
    onStatus?.("ok", t("libPlExported", "Exported {0} playlist(s)", state.playlists.length));
  }

  function sanitizeImportedItem(raw) {
    if (!raw || typeof raw !== "object") return null;
    const source = raw.source;
    if (source !== "builtin" && source !== "local" && source !== "hvsc") return null;
    let relPath = typeof raw.relPath === "string" ? raw.relPath.trim().slice(0, 512) : "";
    const displayName = typeof raw.displayName === "string" ? raw.displayName.trim().slice(0, 200) : "";
    if (!relPath || !displayName) return null;
    if (source === "hvsc" && typeof normalizeHvscPath === "function") {
      const norm = normalizeHvscPath(relPath);
      if (!norm) return null;
      relPath = norm.relPath;
    }
    const safeId = `${source}:${relPath}`;
    const durationsSec = Array.isArray(raw.durationsSec)
      ? raw.durationsSec.filter((x) => typeof x === "number" && Number.isFinite(x) && x >= 0).slice(0, 256)
      : null;
    return snapshotEntryForPlaylist({
      id: safeId,
      source,
      demoId: source === "builtin" && typeof raw.demoId === "string" ? raw.demoId.slice(0, 64) : null,
      relPath,
      dir: typeof raw.dir === "string" ? raw.dir.slice(0, 512) : "",
      fileName: typeof raw.fileName === "string" ? raw.fileName.slice(0, 256) : displayName,
      displayName,
      composer: typeof raw.composer === "string" ? raw.composer.slice(0, 128) : "",
      category: typeof raw.category === "string" ? raw.category.slice(0, 32) : "OTHER",
      ext: typeof raw.ext === "string" ? raw.ext.toLowerCase().slice(0, 8) : "sid",
      md5: typeof raw.md5 === "string" && /^[0-9a-f]{32}$/i.test(raw.md5) ? raw.md5.toLowerCase() : "",
      totalSec: typeof raw.totalSec === "number" && Number.isFinite(raw.totalSec) && raw.totalSec >= 0 ? raw.totalSec : 0,
      subtuneCount: typeof raw.subtuneCount === "number" && Number.isInteger(raw.subtuneCount) && raw.subtuneCount >= 0 ? raw.subtuneCount : 0,
      durationsSec,
      isMultiSid: Boolean(raw.isMultiSid),
      isHvscCompatible: Boolean(raw.isHvscCompatible)
    });
  }

  async function importPlaylistsJson(file) {
    if (!file) return;
    if (file.size > 2 * 1024 * 1024) {
      onError?.(t("libPlImportTooLarge", "Playlist JSON file is too large (max 2 MB)."));
      return;
    }
    try {
      const parsed = JSON.parse(await file.text());
      if (!parsed || parsed.format !== "chipforge-playlists" || !Array.isArray(parsed.playlists)) {
        throw new Error("Invalid ChipForge playlist backup file.");
      }
      const incoming = parsed.playlists.slice(0, 100);
      let importedCount = 0;
      let favAdded = 0;
      const fav = state.playlists.find((p) => p.id === PLAYLIST_FAVORITES_ID);
      for (const rawPl of incoming) {
        if (!rawPl || typeof rawPl !== "object" || !Array.isArray(rawPl.items)) continue;
        const cleanItems = [];
        const seenIds = new Set();
        for (const rawIt of rawPl.items.slice(0, 2000)) {
          const item = sanitizeImportedItem(rawIt);
          if (!item || seenIds.has(item.id)) continue;
          seenIds.add(item.id);
          cleanItems.push(item);
        }
        if (rawPl.id === PLAYLIST_FAVORITES_ID || rawPl.isDefault) {
          if (!fav) continue;
          const existing = new Set(fav.items.map((x) => x.id));
          for (const it of cleanItems) {
            if (!existing.has(it.id)) {
              fav.items.push(it);
              existing.add(it.id);
              favAdded++;
            }
          }
          await savePlaylistRecord(fav);
          continue;
        }
        const name = typeof rawPl.name === "string" ? rawPl.name.trim().slice(0, 64) : "";
        if (!name) continue;
        const now = Date.now();
        const id = `pl_${now.toString(36)}_${Math.random().toString(36).slice(2, 6)}_${importedCount}`;
        const pl = { id, name, isDefault: false, items: cleanItems, createdAt: now, updatedAt: now };
        state.playlists.push(pl);
        await savePlaylistRecord(pl);
        importedCount++;
      }
      rebuildFavSet();
      updateBadges();
      updateHeaderBars();
      applyFilters();
      const baseMsg = t("libPlImported", "Imported {0} playlist(s)", importedCount);
      onStatus?.("ok", favAdded ? `${baseMsg} (+${favAdded})` : baseMsg);
    } catch (e) {
      onError?.(t("libPlImportError", "Could not import playlists: {0}", e?.message || e));
    }
  }

  async function deleteActivePlaylist() {
    const pl = getActivePlaylist();
    if (!pl || pl.isDefault) return;
    if (!window.confirm(t("libConfirmDeletePl", "Delete playlist “{0}”?", pl.name))) return;
    state.playlists = state.playlists.filter((p) => p.id !== pl.id);
    state.activePlaylistId = PLAYLIST_FAVORITES_ID;
    await idbDeleteMany(state.db, STORE_PLAYLISTS, [pl.id]);
    updateBadges();
    updateHeaderBars();
    applyFilters();
    onStatus?.("idle", t("libPlDeleted", "Deleted playlist “{0}”", pl.name));
  }

  function updateBadges() {
    if (dom.badgeBuiltin) dom.badgeBuiltin.textContent = String(state.builtinEntries.length);
    if (dom.badgeLocal) {
      dom.badgeLocal.textContent = state.localEntries.length
        ? state.localEntries.length.toLocaleString()
        : state.localNeedsReconnect
          ? "!"
          : "0";
    }
    if (dom.badgeHvsc) {
      dom.badgeHvsc.textContent = state.hvscEntries.length
        ? state.hvscEntries.length.toLocaleString()
        : "0";
    }
    if (dom.badgePlaylists) {
      const totalSaved = state.playlists.reduce((acc, p) => acc + (p.items?.length || 0), 0);
      dom.badgePlaylists.textContent = String(totalSaved);
    }
  }

  function updateHeaderBars() {
    const tab = state.activeTab;
    for (const btn of dom.tabs) {
      const active = btn.dataset.libTab === tab;
      btn.classList.toggle("active", active);
      btn.setAttribute("aria-selected", String(active));
    }
    if (dom.localBar) dom.localBar.hidden = tab !== "local";
    if (dom.hvscBar) dom.hvscBar.hidden = tab !== "hvsc" || state.hvscEntries.length === 0;
    if (dom.plBar) dom.plBar.hidden = tab !== "playlists";
    if (dom.optin) dom.optin.hidden = tab !== "hvsc" || state.hvscEntries.length > 0;

    if (tab === "playlists") {
      const pl = getActivePlaylist();
      if (dom.plName && pl) {
        const n = pl.items.length;
        dom.plName.textContent = `${pl.name} · ${n} ${n === 1 ? "track" : "tracks"}`;
      }
      if (dom.btnPlPlay) dom.btnPlPlay.hidden = !pl || pl.items.length === 0;
      if (dom.btnPlSaveQ) {
        const qLen = typeof getQueueEntries === "function" ? getQueueEntries().length : 0;
        dom.btnPlSaveQ.hidden = qLen === 0;
      }
      if (dom.btnPlRename) dom.btnPlRename.hidden = !pl || Boolean(pl.isDefault);
      if (dom.btnPlDelete) dom.btnPlDelete.hidden = !pl || Boolean(pl.isDefault);
      let sel = dom.plBar?.querySelector(".lib-pl-select");
      if (dom.plBar && !sel) {
        sel = buildEl("select", "lib-pl-select");
        sel.setAttribute("aria-label", "Select playlist");
        sel.onchange = () => {
          state.activePlaylistId = sel.value;
          updateHeaderBars();
          applyFilters();
        };
        dom.plBar.insertBefore(sel, dom.plName);
      }
      if (sel) {
        sel.textContent = "";
        for (const p of state.playlists) {
          const opt = buildEl("option", "", `${p.name} (${p.items.length})`);
          opt.value = p.id;
          if (p.id === state.activePlaylistId) opt.selected = true;
          sel.appendChild(opt);
        }
      }
    }

    if (dom.localName) {
      if (state.localNeedsReconnect && state.localDirName) {
        dom.localName.textContent = `${state.localDirName} (click Reconnect)`;
      } else if (state.localDirName) {
        const mode = state.localFastPath ? "HVSC fast-index" : "folder scan";
        dom.localName.textContent = `${state.localDirName} · ${state.localEntries.length.toLocaleString()} songs (${mode})`;
      } else {
        dom.localName.textContent = t("libNoFolder", "No folder selected — works with C64Music or any .sid/.sng folder");
      }
    }
    if (dom.btnLocalReconnect) dom.btnLocalReconnect.hidden = !state.localNeedsReconnect;
    if (dom.btnLocalDisconnect) {
      dom.btnLocalDisconnect.hidden = !state.localDirHandle && state.localEntries.length === 0;
    }
    if (dom.hvscStatus && state.hvscMeta) {
      const dt = state.hvscMeta.fetchedAt
        ? new Date(state.hvscMeta.fetchedAt).toLocaleDateString()
        : "";
      const ver = state.hvscMeta.version > 0 ? ` #${state.hvscMeta.version}` : "";
      const hasUpdate = state.hvscLatestVersion > 0 && state.hvscLatestVersion > (state.hvscMeta.version || 0);
      const updSuffix = hasUpdate
        ? ` · ${t("hvscUpdateAvailable", "HVSC #{0} available").replace("{0}", String(state.hvscLatestVersion))}`
        : "";
      dom.hvscStatus.textContent = `${state.hvscEntries.length.toLocaleString()} HVSC${ver}${dt ? ` · ${dt}` : ""}${updSuffix}`;
      if (dom.btnHvscRefresh) {
        dom.btnHvscRefresh.classList.toggle("btn-amber", hasUpdate);
        dom.btnHvscRefresh.classList.toggle("btn-ghost", !hasUpdate);
      }
    } else if (dom.btnHvscRefresh) {
      dom.btnHvscRefresh.classList.remove("btn-amber");
      dom.btnHvscRefresh.classList.add("btn-ghost");
    }

    const hasLocalData = state.localEntries.length > 0 && !state.localNeedsReconnect;
    const isEmptyLocal = tab === "local" && !hasLocalData;
    const isEmptyHvsc = tab === "hvsc" && state.hvscEntries.length === 0;
    const isPl = tab === "playlists";
    const showToolbar = !isEmptyHvsc && !isEmptyLocal && (!isPl || (getActivePlaylist()?.items.length || 0) > 0);
    const showTree = tab !== "builtin" && !isEmptyHvsc && !isEmptyLocal;

    if (dom.toolbar) dom.toolbar.hidden = !showToolbar;
    if (dom.multiFilter) {
      dom.multiFilter.hidden = tab === "builtin" || isPl;
      dom.multiFilter.classList.toggle("active", state.multiOnly);
      dom.multiFilter.setAttribute("aria-pressed", String(state.multiOnly));
    }
    if (dom.breadcrumbs) dom.breadcrumbs.hidden = tab === "builtin" || isPl || isEmptyHvsc || isEmptyLocal;
    if (dom.body) dom.body.hidden = isEmptyHvsc;
    if (dom.tree) dom.tree.hidden = !showTree;
  }

  function activeEntries() {
    if (state.activeTab === "builtin") return state.builtinEntries;
    if (state.activeTab === "local") return state.localEntries;
    if (state.activeTab === "playlists") return getActivePlaylist()?.items || [];
    return state.hvscEntries;
  }

  function formatFolderLabel(rawName, prefix) {
    // Inside MUSICIANS/<letter>/, format composer folders like Hubbard_Rob -> Rob Hubbard
    const parts = prefix ? prefix.split("/") : [];
    if (parts.length === 2 && parts[0].toUpperCase() === "MUSICIANS") {
      return formatComposerName(rawName);
    }
    return rawName.replace(/_/g, " ");
  }

  function renderBreadcrumbs() {
    if (!dom.breadcrumbs || state.activeTab === "builtin") return;
    dom.breadcrumbs.textContent = "";
    const parts = state.dirPrefix ? state.dirPrefix.split("/").filter(Boolean) : [];

    const addCrumb = (label, prefix, isLast) => {
      const btn = buildEl("button", `lib-crumb${isLast ? " active" : ""}`, label);
      btn.type = "button";
      btn.onclick = () => {
        state.dirPrefix = prefix;
        state.trackLimit = MAX_PAGE_TRACKS;
        updateHeaderBars();
        applyFilters();
      };
      dom.breadcrumbs.appendChild(btn);
    };

    addCrumb("All", "", parts.length === 0);
    let acc = "";
    for (let i = 0; i < parts.length; i++) {
      dom.breadcrumbs.appendChild(buildEl("span", "lib-crumb-sep", "›"));
      acc = acc ? `${acc}/${parts[i]}` : parts[i];
      const lbl = i === 2 && parts[0].toUpperCase() === "MUSICIANS"
        ? formatComposerName(parts[i])
        : parts[i].replace(/_/g, " ");
      addCrumb(lbl, acc, i === parts.length - 1);
    }
  }

  function buildGroupedRows(items, showFolderHeaderLink = true) {
    const groups = new Map();
    for (let i = 0; i < items.length; i++) {
      const it = items[i];
      const key = it.dir || "(root)";
      let g = groups.get(key);
      if (!g) {
        g = {
          dir: it.dir,
          label: it.composer || it.dir || "Tracks",
          sub: it.category === "MUSICIANS" && it.dir ? it.dir.split("/").slice(0, 2).join("/") : "",
          items: []
        };
        groups.set(key, g);
      }
      g.items.push(it);
    }
    const rows = [];
    for (const g of groups.values()) {
      rows.push({
        kind: "header",
        label: g.label,
        sub: g.sub,
        count: g.items.length,
        dir: showFolderHeaderLink ? g.dir : ""
      });
      for (let i = 0; i < g.items.length; i++) {
        rows.push({ kind: "track", entry: g.items[i], hideSub: true });
      }
    }
    return rows;
  }

  function applyFilters() {
    const src = activeEntries();
    const q = state.query.trim().toLowerCase();
    const tokens = q ? q.split(/\s+/).filter(Boolean) : [];
    const prefix = state.dirPrefix;
    const prefixLower = prefix ? `${prefix.toLowerCase()}/` : "";
    const out = [];

    for (let i = 0; i < src.length; i++) {
      const item = src[i];
      if (state.multiOnly && !item.isMultiSid) continue;
      if (prefixLower) {
        const rp = item.relPath.toLowerCase();
        if (!rp.startsWith(prefixLower) && rp !== prefix.toLowerCase()) continue;
      }
      if (tokens.length) {
        let ok = true;
        for (let t = 0; t < tokens.length; t++) {
          if (!item.searchKey.includes(tokens[t])) {
            ok = false;
            break;
          }
        }
        if (!ok) continue;
      }
      out.push(item);
    }

    state.filtered = out;

    // Build clean, bounded display rows (no 2.6M px virtual scroll / no duplicated folders):
    // - Built-in: plain list of demo tracks
    // - Mobile (<=720px) browsing without search/Multi-SID: drill-down folder rows + direct files
    // - Desktop (>720px) browsing without search/Multi-SID:
    //     * direct files in the selected folder (if any), OR
    //     * a calm summary/quick-jump card when the folder only contains subfolders
    // - Search or Multi-SID filter: grouped by composer/folder, paginated in chunks of MAX_PAGE_TRACKS
    let rows = [];
    const hasFilter = tokens.length > 0 || state.multiOnly;
    if (state.activeTab === "builtin" || state.activeTab === "playlists") {
      rows = out.map((entry) => ({ kind: "track", entry, hideSub: false }));
    } else if (!hasFilter) {
      const depth = prefix ? prefix.split("/").length : 0;
      const folderCounts = new Map();
      const directFiles = [];
      for (let i = 0; i < out.length; i++) {
        const parts = out[i].relPath.split("/");
        if (parts.length > depth + 1) {
          const child = parts[depth];
          folderCounts.set(child, (folderCounts.get(child) || 0) + 1);
        } else {
          directFiles.push(out[i]);
        }
      }
      if (isMobileLayout()) {
        const sortedFolders = Array.from(folderCounts.entries()).sort((a, b) =>
          a[0].localeCompare(b[0], undefined, { numeric: true })
        );
        for (let i = 0; i < sortedFolders.length; i++) {
          const [name, cnt] = sortedFolders[i];
          const nextPrefix = prefix ? `${prefix}/${name}` : name;
          rows.push({
            kind: "folder",
            name,
            label: formatFolderLabel(name, prefix),
            prefix: nextPrefix,
            count: cnt
          });
        }
      }
      if (directFiles.length) {
        const headLabel = prefix
          ? formatFolderLabel(prefix.split("/").pop(), prefix.split("/").slice(0, -1).join("/"))
          : "Tracks";
        const visibleDirect = directFiles.slice(0, state.trackLimit);
        rows.push({ kind: "header", label: headLabel, sub: prefix, count: directFiles.length, dir: "" });
        for (let i = 0; i < visibleDirect.length; i++) {
          rows.push({ kind: "track", entry: visibleDirect[i], hideSub: true });
        }
        if (directFiles.length > visibleDirect.length) {
          rows.push({ kind: "more", remaining: directFiles.length - visibleDirect.length });
        }
      } else if (!isMobileLayout() && out.length > 0) {
        rows.push({
          kind: "guide",
          folderCount: folderCounts.size,
          trackCount: out.length,
          label: prefix ? formatFolderLabel(prefix.split("/").pop(), prefix.split("/").slice(0, -1).join("/")) : "Library"
        });
      }
    } else {
      const visible = out.slice(0, state.trackLimit);
      rows = buildGroupedRows(visible, true);
      if (out.length > visible.length) {
        rows.push({ kind: "more", remaining: out.length - visible.length });
      }
    }

    state.displayRows = rows;
    renderBreadcrumbs();
    renderTree(src);
    if (dom.listWrap) dom.listWrap.scrollTop = 0;
    renderList();
    updateFooter();
  }

  function updateFooter() {
    if (!dom.footStatus || state.busy) return;
    if (state.activeTab === "builtin") {
      dom.footStatus.textContent = `${state.filtered.length} built-in demo tracks`;
    } else if (state.activeTab === "playlists") {
      const pl = getActivePlaylist();
      dom.footStatus.textContent = pl
        ? `${pl.name}: ${state.filtered.length} ${state.filtered.length === 1 ? "track" : "tracks"} saved locally`
        : "No playlist selected.";
    } else if (state.activeTab === "local") {
      if (state.localNeedsReconnect) {
        dom.footStatus.textContent = t("libReconnectHint", "Click Reconnect to grant read access to your saved folder.");
      } else if (!state.localEntries.length) {
        dom.footStatus.textContent = "Select a local C64Music or .sng/.sid folder.";
      } else {
        dom.footStatus.textContent = `${state.filtered.length.toLocaleString()} / ${state.localEntries.length.toLocaleString()} local tracks${state.dirPrefix ? ` · ${state.dirPrefix}` : ""}`;
      }
    } else {
      if (!state.hvscEntries.length) {
        dom.footStatus.textContent = t("libHvscNotLoaded", "Online HVSC index not loaded (opt-in required).");
      } else {
        dom.footStatus.textContent = `${state.filtered.length.toLocaleString()} / ${state.hvscEntries.length.toLocaleString()} HVSC tracks${hasLocalConnected() ? " · local-first active" : ""}`;
      }
    }
  }

  function renderTree(src) {
    if (!dom.tree || state.activeTab === "builtin") return;
    dom.tree.textContent = "";
    if (state.activeTab === "playlists") {
      for (const pl of state.playlists) {
        const isActive = pl.id === state.activePlaylistId;
        const btn = buildEl("button", `lib-tree-item${isActive ? " active" : ""}`);
        btn.type = "button";
        btn.appendChild(buildEl("span", "lib-tree-name", pl.isDefault ? `★ ${pl.name}` : pl.name));
        btn.appendChild(buildEl("span", "lib-tree-count", String(pl.items.length)));
        btn.onclick = () => {
          state.activePlaylistId = pl.id;
          updateHeaderBars();
          applyFilters();
        };
        dom.tree.appendChild(btn);
      }
      return;
    }
    if (!src.length) return;

    const counts = new Map();
    const curPrefix = state.dirPrefix;
    const depth = curPrefix ? curPrefix.split("/").length : 0;
    const matchPrefix = curPrefix ? `${curPrefix.toLowerCase()}/` : "";

    for (let i = 0; i < src.length; i++) {
      const rp = src[i].relPath;
      if (matchPrefix && !rp.toLowerCase().startsWith(matchPrefix)) continue;
      const parts = rp.split("/");
      if (parts.length <= depth + 1) continue;
      const child = parts[depth];
      counts.set(child, (counts.get(child) || 0) + 1);
    }

    const addNode = (label, prefix, count, isActive, isUp = false) => {
      const btn = buildEl("button", `lib-tree-item${isActive ? " active" : ""}${isUp ? " up" : ""}`);
      btn.type = "button";
      const nameSpan = buildEl("span", "lib-tree-name", label);
      btn.appendChild(nameSpan);
      if (count !== null) {
        btn.appendChild(buildEl("span", "lib-tree-count", count.toLocaleString()));
      }
      btn.onclick = () => {
        state.dirPrefix = prefix;
        state.trackLimit = MAX_PAGE_TRACKS;
        updateHeaderBars();
        applyFilters();
      };
      dom.tree.appendChild(btn);
    };

    addNode("All folders", "", src.length, !curPrefix, false);
    if (curPrefix) {
      const parentParts = curPrefix.split("/");
      parentParts.pop();
      addNode(`↩ ${curPrefix.split("/").pop()}`, parentParts.join("/"), null, false, true);
    }

    const sorted = Array.from(counts.entries()).sort((a, b) =>
      a[0].localeCompare(b[0], undefined, { numeric: true })
    );
    const limit = 300;
    for (let i = 0; i < Math.min(sorted.length, limit); i++) {
      const [name, cnt] = sorted[i];
      const nextPrefix = curPrefix ? `${curPrefix}/${name}` : name;
      addNode(formatFolderLabel(name, curPrefix), nextPrefix, cnt, false, false);
    }
    if (sorted.length > limit) {
      dom.tree.appendChild(
        buildEl("div", "lib-tree-more", `+${sorted.length - limit} more — use search`)
      );
    }
  }

  function hasLocalMatch(relPath) {
    if (!hasLocalConnected() || !relPath) return false;
    return state.localRelPathLower.has(relPath.toLowerCase());
  }

  function makeFolderRow(rowData) {
    const btn = buildEl("button", "lib-row-folder");
    btn.type = "button";
    btn.title = rowData.prefix;
    btn.appendChild(buildSvgIcon("i-folder"));
    btn.appendChild(buildEl("span", "lib-folder-name", rowData.label));
    btn.appendChild(buildEl("span", "lib-folder-count", rowData.count.toLocaleString()));
    btn.appendChild(buildEl("span", "lib-folder-chev", "›"));
    btn.onclick = () => {
      state.dirPrefix = rowData.prefix;
      state.trackLimit = MAX_PAGE_TRACKS;
      updateHeaderBars();
      applyFilters();
    };
    return btn;
  }

  function makeGroupHeaderRow(rowData) {
    const isLink = Boolean(rowData.dir);
    const head = buildEl(isLink ? "button" : "div", `lib-group-head${isLink ? "" : " static"}`);
    if (isLink) {
      head.type = "button";
      head.title = `Open folder ${rowData.dir}`;
      head.onclick = () => {
        state.dirPrefix = rowData.dir;
        state.query = "";
        state.trackLimit = MAX_PAGE_TRACKS;
        if (dom.search) dom.search.value = "";
        if (dom.searchClear) dom.searchClear.hidden = true;
        updateHeaderBars();
        applyFilters();
      };
    }
    head.appendChild(buildEl("span", "lib-group-title", rowData.label));
    if (rowData.sub) head.appendChild(buildEl("span", "lib-group-sub", rowData.sub));
    head.appendChild(buildEl("span", "lib-group-count", rowData.count.toLocaleString()));
    return head;
  }

  function makeRowElement(entry, hideSub = false) {
    const row = buildEl("div", "lib-row");

    const playArea = buildEl("button", "lib-row-main");
    playArea.type = "button";
    playArea.title = entry.relPath;
    playArea.onclick = () => handlePlayEntry(entry);

    const titleWrap = buildEl("div", "lib-row-titles");
    titleWrap.appendChild(buildEl("span", "lib-row-title", entry.displayName));
    if (entry.composer && !hideSub) {
      titleWrap.appendChild(buildEl("span", "lib-row-sub", entry.composer));
    }
    playArea.appendChild(titleWrap);

    const meta = buildEl("div", "lib-row-meta");
    if (entry.subtuneCount > 1) {
      meta.appendChild(buildEl("span", "lib-pill", `${entry.subtuneCount}×`));
    }
    if (entry.isMultiSid) {
      meta.appendChild(buildEl("span", "lib-pill lib-pill-amber", "MULTI"));
    }
    if (entry.totalSec > 0) {
      meta.appendChild(buildEl("span", "lib-row-dur", formatDuration(entry.totalSec)));
    }
    const isLocalHit = entry.source === "local" || (entry.source === "hvsc" && hasLocalMatch(entry.relPath));
    const badgeLabel = entry.source === "builtin" ? "DEMO" : isLocalHit ? "LOCAL" : "HVSC";
    const badgeCls = entry.source === "builtin" ? "lib-badge-demo" : isLocalHit ? "lib-badge-local" : "lib-badge-hvsc";
    meta.appendChild(buildEl("span", `lib-src-badge ${badgeCls}`, badgeLabel));
    playArea.appendChild(meta);
    row.appendChild(playArea);

    const actions = buildEl("div", "lib-row-actions");
    const isFav = state.favIdSet.has(entry.id);
    if (state.activeTab === "playlists") {
      const pl = getActivePlaylist();
      const canReorder = Boolean(pl && !state.query.trim() && pl.items.length > 1);
      if (canReorder) {
        const plIdx = pl.items.findIndex((x) => x.id === entry.id);
        if (plIdx >= 0) {
          const upBtn = buildEl("button", "lib-icon-btn");
          upBtn.type = "button";
          upBtn.title = "Move up";
          upBtn.setAttribute("aria-label", `Move ${entry.displayName} up`);
          upBtn.disabled = plIdx === 0;
          upBtn.appendChild(buildSvgIcon("i-up"));
          upBtn.onclick = (e) => {
            e.stopPropagation();
            movePlaylistItem(entry.id, -1);
          };
          actions.appendChild(upBtn);

          const dnBtn = buildEl("button", "lib-icon-btn");
          dnBtn.type = "button";
          dnBtn.title = "Move down";
          dnBtn.setAttribute("aria-label", `Move ${entry.displayName} down`);
          dnBtn.disabled = plIdx === pl.items.length - 1;
          dnBtn.appendChild(buildSvgIcon("i-down"));
          dnBtn.onclick = (e) => {
            e.stopPropagation();
            movePlaylistItem(entry.id, 1);
          };
          actions.appendChild(dnBtn);
        }
      }
      const rmBtn = buildEl("button", "lib-icon-btn");
      rmBtn.type = "button";
      rmBtn.title = "Remove from playlist";
      rmBtn.setAttribute("aria-label", `Remove ${entry.displayName}`);
      rmBtn.appendChild(buildSvgIcon("i-close"));
      rmBtn.onclick = (e) => {
        e.stopPropagation();
        removeFromActivePlaylist(entry.id);
      };
      actions.appendChild(rmBtn);
    } else {
      const favBtn = buildEl("button", `lib-icon-btn${isFav ? " fav-on" : ""}`);
      favBtn.type = "button";
      favBtn.title = isFav ? "Remove from Favorites" : "Add to Favorites";
      favBtn.setAttribute("aria-label", `${isFav ? "Remove" : "Add"} ${entry.displayName} ${isFav ? "from" : "to"} Favorites`);
      favBtn.setAttribute("aria-pressed", String(isFav));
      favBtn.appendChild(buildSvgIcon(isFav ? "i-star-fill" : "i-star"));
      favBtn.onclick = (e) => {
        e.stopPropagation();
        toggleFavorite(entry);
      };
      actions.appendChild(favBtn);
    }

    const addBtn = buildEl("button", "lib-icon-btn");
    addBtn.type = "button";
    addBtn.title = "Add to playback queue";
    addBtn.setAttribute("aria-label", `Add ${entry.displayName} to playback queue`);
    addBtn.appendChild(buildSvgIcon("i-plus"));
    addBtn.onclick = (e) => {
      e.stopPropagation();
      if (state.query.trim()) recordSearchTerm(state.query);
      onQueueEntry?.(entry);
    };
    actions.appendChild(addBtn);

    if (entry.isHvscCompatible || entry.source === "builtin") {
      const shareBtn = buildEl("button", "lib-icon-btn");
      shareBtn.type = "button";
      shareBtn.title = entry.source === "builtin" ? "Copy demo link" : "Copy ?hvsc= link";
      shareBtn.setAttribute("aria-label", `Copy share link for ${entry.displayName}`);
      shareBtn.appendChild(buildSvgIcon("i-share"));
      shareBtn.onclick = (e) => {
        e.stopPropagation();
        onShareHvsc?.(entry);
      };
      actions.appendChild(shareBtn);
    }

    row.appendChild(actions);
    return row;
  }

  function recordSearchTerm(rawTerm) {
    const term = String(rawTerm || "").trim().slice(0, 64);
    if (term.length < 2) return;
    const key = term.toLowerCase();
    const now = Date.now();
    const list = state.searchHistory.slice();
    const idx = list.findIndex((x) => x.term.toLowerCase() === key);
    if (idx >= 0) {
      list[idx] = { term, count: (list[idx].count || 1) + 1, lastUsed: now };
    } else {
      list.push({ term, count: 1, lastUsed: now });
    }
    list.sort((a, b) => (b.count - a.count) || ((b.lastUsed || 0) - (a.lastUsed || 0)));
    if (list.length > SEARCH_HISTORY_MAX_STORED) {
      list.length = SEARCH_HISTORY_MAX_STORED;
    }
    state.searchHistory = list;
    saveSearchHistory(list);
  }

  function clearSearchHistory() {
    state.searchHistory = [];
    saveSearchHistory([]);
    applyFilters();
  }

  function getTopQuickSearches() {
    const sorted = state.searchHistory
      .slice()
      .sort((a, b) => (b.count - a.count) || ((b.lastUsed || 0) - (a.lastUsed || 0)));
    const seen = new Set();
    const out = [];
    for (let i = 0; i < sorted.length && out.length < SEARCH_HISTORY_TOP_SHOW; i++) {
      const k = sorted[i].term.toLowerCase();
      if (seen.has(k)) continue;
      seen.add(k);
      out.push({ term: sorted[i].term, count: sorted[i].count, isHistory: true });
    }
    if (state.activeTab === "hvsc" && out.length < DEFAULT_QUICK_SEARCHES.length) {
      for (const term of DEFAULT_QUICK_SEARCHES) {
        if (out.length >= SEARCH_HISTORY_TOP_SHOW) break;
        const k = term.toLowerCase();
        if (seen.has(k)) continue;
        seen.add(k);
        out.push({ term, count: 0, isHistory: false });
      }
    }
    return out;
  }

  function makeGuideCard(rowData) {
    const card = buildEl("div", "lib-guide");
    card.appendChild(buildEl("div", "lib-guide-title", rowData.label));
    card.appendChild(
      buildEl(
        "div",
        "lib-guide-sub",
        `${rowData.trackCount.toLocaleString()} tracks in ${rowData.folderCount.toLocaleString()} subfolders — pick a folder on the left or search above.`
      )
    );
    if (!state.dirPrefix && (state.activeTab === "hvsc" || state.searchHistory.length > 0)) {
      const suggestions = getTopQuickSearches();
      if (suggestions.length) {
        const hasHistory = suggestions.some((s) => s.isHistory);
        const label = buildEl(
          "div",
          "lib-guide-label",
          hasHistory ? "Top searches" : "Quick searches"
        );
        card.appendChild(label);
        const quick = buildEl("div", "lib-guide-chips");
        for (const item of suggestions) {
          const chip = buildEl("button", `chip${item.isHistory ? " lib-hist-chip" : ""}`);
          chip.type = "button";
          chip.textContent = item.term;
          if (item.isHistory) {
            chip.title = `Searched ${item.count}×`;
            if (item.count > 1) {
              chip.appendChild(buildEl("span", "lib-hist-cnt", String(item.count)));
            }
          }
          chip.onclick = () => {
            recordSearchTerm(item.term);
            state.query = item.term;
            state.trackLimit = MAX_PAGE_TRACKS;
            if (dom.search) dom.search.value = item.term;
            if (dom.searchClear) dom.searchClear.hidden = false;
            applyFilters();
          };
          quick.appendChild(chip);
        }
        if (hasHistory) {
          const clr = buildEl("button", "lib-hist-clear", "Clear");
          clr.type = "button";
          clr.title = "Clear saved search history";
          clr.onclick = clearSearchHistory;
          quick.appendChild(clr);
        }
        card.appendChild(quick);
      }
    }
    return card;
  }

  function makeMoreButton(remaining) {
    const step = Math.min(MAX_PAGE_TRACKS, remaining);
    const btn = buildEl(
      "button",
      "lib-more-btn",
      `Show ${step.toLocaleString()} more (${remaining.toLocaleString()} remaining)`
    );
    btn.type = "button";
    btn.onclick = () => {
      const prevTop = dom.listWrap ? dom.listWrap.scrollTop : 0;
      state.trackLimit += MAX_PAGE_TRACKS;
      applyFiltersKeepingScroll(prevTop);
    };
    return btn;
  }

  function applyFiltersKeepingScroll(scrollTop) {
    applyFilters();
    if (dom.listWrap) dom.listWrap.scrollTop = scrollTop;
  }

  function renderList() {
    if (!dom.listWrap || !dom.listViewport) return;
    const total = state.displayRows.length;
    if (dom.emptyMsg) {
      dom.emptyMsg.hidden = total > 0 || (state.activeTab === "hvsc" && !state.hvscEntries.length);
      if (total === 0) {
        if (state.activeTab === "playlists") {
          dom.emptyMsg.textContent = t("libPlEmpty", "This playlist is empty — click ★ on any track to save it to Favorites.");
        } else if (state.activeTab === "local" && !state.localEntries.length) {
          dom.emptyMsg.textContent = state.localNeedsReconnect
            ? "Saved folder needs permission — click Reconnect above."
            : "Choose a local C64Music or .sng/.sid folder above to browse offline.";
        } else {
          dom.emptyMsg.textContent = t("libNoMatches", "No matching tracks found.");
        }
      }
    }
    if (!total) {
      dom.listViewport.textContent = "";
      return;
    }

    const frag = document.createDocumentFragment();
    for (let i = 0; i < total; i++) {
      const r = state.displayRows[i];
      if (r.kind === "folder") frag.appendChild(makeFolderRow(r));
      else if (r.kind === "header") frag.appendChild(makeGroupHeaderRow(r));
      else if (r.kind === "guide") frag.appendChild(makeGuideCard(r));
      else if (r.kind === "more") frag.appendChild(makeMoreButton(r.remaining));
      else frag.appendChild(makeRowElement(r.entry, r.hideSub));
    }
    dom.listViewport.textContent = "";
    dom.listViewport.appendChild(frag);
  }

  async function resolveHandleByRelPath(rootHandle, relPath) {
    const parts = normalizeRelPath(relPath).split("/").filter(Boolean);
    if (!parts.length) return null;
    let cur = rootHandle;
    for (let i = 0; i < parts.length - 1; i++) {
      cur = await cur.getDirectoryHandle(parts[i]);
    }
    const fh = await cur.getFileHandle(parts[parts.length - 1]);
    return fh.getFile();
  }

  async function tryGetChildFile(dirHandle, names) {
    for (const name of names) {
      try {
        const fh = await dirHandle.getFileHandle(name);
        return await fh.getFile();
      } catch { /* try next */ }
    }
    return null;
  }

  async function tryGetChildDir(dirHandle, names) {
    for (const name of names) {
      try {
        return await dirHandle.getDirectoryHandle(name);
      } catch { /* try next */ }
    }
    return null;
  }

  async function tryResolveLocalHvsc(relPath) {
    const canTryHandle = Boolean(state.localDirHandle && !state.localNeedsReconnect);
    if ((!hasLocalConnected() && !canTryHandle) || !relPath) return null;
    const norm = normalizeRelPath(relPath);
    const exactKey = state.localRelPathLower.get(norm.toLowerCase()) || norm;
    const memHit = state.localFileMap.get(exactKey) || state.localFileMapLower.get(norm.toLowerCase())?.file;
    if (memHit) return memHit;
    if (state.localDirHandle) {
      try {
        return await resolveHandleByRelPath(state.localDirHandle, exactKey);
      } catch {
        return null;
      }
    }
    return null;
  }

  async function readLocalEntryFile(entry) {
    if (entry.source === "local") {
      const f = await tryResolveLocalHvsc(entry.relPath);
      if (f) return f;
      throw new Error(`Could not read local file: ${entry.relPath}`);
    }
    return null;
  }

  let prunePromise = null;

  async function pruneLruCache(db) {
    if (prunePromise) return prunePromise;
    prunePromise = (async () => {
      const rows = await idbGetAllEntries(db, STORE_LRU);
      if (!rows.length) return;
      let totalBytes = 0;
      for (const [, val] of rows) totalBytes += val?.bytes?.byteLength || 0;
      if (rows.length <= LRU_MAX_ENTRIES && totalBytes <= LRU_MAX_BYTES) return;
      rows.sort((a, b) => (a[1]?.ts || 0) - (b[1]?.ts || 0));
      const toDelete = [];
      while (rows.length > 0 && (rows.length > LRU_MAX_ENTRIES || totalBytes > LRU_MAX_BYTES)) {
        const [key, val] = rows.shift();
        totalBytes -= val?.bytes?.byteLength || 0;
        toDelete.push(key);
      }
      await idbDeleteMany(db, STORE_LRU, toDelete);
    })();
    try {
      await prunePromise;
    } finally {
      prunePromise = null;
    }
  }

  async function readOnlineHvscBytes(relPath) {
    const normalized = normalizeHvscPath ? normalizeHvscPath(relPath) : null;
    if (!normalized) {
      throw new Error(t("hvscInvalidPath", "Invalid ?hvsc= path. Expected a relative path to a .sid, .psid, or .rsid file in C64Music."));
    }
    const cached = await idbGet(state.db, STORE_LRU, normalized.relPath);
    if (cached?.bytes instanceof ArrayBuffer && cached.bytes.byteLength > 0) {
      idbPut(state.db, STORE_LRU, normalized.relPath, { bytes: cached.bytes, ts: Date.now() });
      return { buf: cached.bytes.slice(0), url: "", relPath: normalized.relPath, fromCache: true };
    }
    if (typeof resolveHvscApi !== "function") {
      throw new Error(t("hvscApiError", "Could not reach the HVSC API ({0}).").replace("{0}", "unavailable"));
    }
    const mirror = await resolveHvscApi();
    updateDisclaimerLink(mirror);
    const fileUrl = `${mirror.baseUrl}${normalized.encodedPath}`;
    const fetchOpts = { referrerPolicy: "no-referrer" };
    if (typeof AbortSignal !== "undefined" && AbortSignal.timeout) {
      fetchOpts.signal = AbortSignal.timeout(fetchTimeoutMs);
    }
    const resp = await fetch(fileUrl, fetchOpts);
    if (!resp.ok) throw new Error(`Could not fetch HVSC song (${resp.status})`);
    if (resp.url && typeof isAllowedHvscMirrorUrl === "function" && !isAllowedHvscMirrorUrl(resp.url, mirror)) {
      throw new Error(t("hvscRedirectBlocked", "Blocked unexpected redirect outside the HVSC mirror."));
    }
    const buf = await readResponseWithLimit(resp, maxSongBytes);
    if (buf.byteLength <= LRU_MAX_BYTES / 2) {
      idbPut(state.db, STORE_LRU, normalized.relPath, { bytes: buf.slice(0), ts: Date.now() }).then(() =>
        pruneLruCache(state.db)
      );
    }
    return { buf, url: fileUrl, relPath: normalized.relPath, fromCache: false };
  }

  function updateDisclaimerLink(mirror) {
    if (!dom.disclaimerLink || typeof mirror?.baseUrl !== "string") return;
    try {
      const u = new URL(`${mirror.baseUrl}DOCUMENTS/Disclaimer.txt`);
      if (u.protocol === "https:") dom.disclaimerLink.href = u.href;
    } catch { /* ignore */ }
  }

  async function maybeCheckHvscUpdate() {
    if (state.hvscUpdateChecked || typeof resolveHvscApi !== "function" || !state.hvscEntries.length) return;
    state.hvscUpdateChecked = true;
    try {
      const info = await resolveHvscApi();
      updateDisclaimerLink(info);
      if (info?.version > 0) {
        state.hvscLatestVersion = info.version;
        if (state.activeTab === "hvsc") updateHeaderBars();
      }
    } catch { /* silent background check only when user opened HVSC tab */ }
  }

  async function handlePlayEntry(entry) {
    if (state.query.trim()) recordSearchTerm(state.query);
    try {
      const ctx = state.activeTab === "playlists" ? (getActivePlaylist()?.items || null) : null;
      await onPlayEntry?.(entry, ctx);
    } catch (e) {
      onError?.(String(e));
    }
  }

  async function scanDirectoryHandle(dirHandle) {
    setBusy(true, t("libLocalScanning", "Scanning {0}…", dirHandle.name));
    state.localFileMap.clear();
    state.localFileMapLower.clear();
    state.localFastPath = false;
    state.localMd5Map = null;
    state.localStilFile = null;
    state.localStilMap = null;

    try {
      // Resolve C64Music subfolder upfront so both fast-path and generic walk use the same root handle.
      let effectiveHandle = dirHandle;
      let docsDir = await tryGetChildDir(effectiveHandle, ["DOCUMENTS", "documents", "Documents"]);
      let hasHvscTree = Boolean(
        docsDir && await tryGetChildDir(effectiveHandle, ["MUSICIANS", "GAMES", "DEMOS", "musicians", "games", "demos"])
      );
      if (!hasHvscTree) {
        const subHvsc = await tryGetChildDir(dirHandle, ["C64Music", "c64music", "C64MUSIC"]);
        if (subHvsc) {
          effectiveHandle = subHvsc;
          docsDir = await tryGetChildDir(subHvsc, ["DOCUMENTS", "documents", "Documents"]);
          hasHvscTree = Boolean(
            docsDir && await tryGetChildDir(subHvsc, ["MUSICIANS", "GAMES", "DEMOS", "musicians", "games", "demos"])
          );
        }
      }

      if (hasHvscTree && docsDir) {
        const md5File = await tryGetChildFile(docsDir, ["Songlengths.md5", "songlengths.md5"]);
        if (md5File && md5File.size <= maxMd5Bytes) {
          const text = await md5File.text();
          const parsed = parseHvscCatalogFromMd5(text, "local");
          if (parsed.entries.length > 0) {
            state.localEntries = parsed.entries;
            state.localDirHandle = effectiveHandle;
            state.localDirName = effectiveHandle.name;
            state.localNeedsReconnect = false;
            state.localFastPath = true;
            state.localMd5Map = parsed.md5Map;
            indexLocalRelPaths();
            await idbPut(state.db, STORE_HANDLES, HANDLE_KEY_LOCAL_DIR, effectiveHandle);
            onSonglengthsParsed?.(parsed.md5Map);
            setBusy(false);
            updateBadges();
            updateHeaderBars();
            applyFilters();
            onStatus?.("ok", `Connected local HVSC (${parsed.entries.length.toLocaleString()} entries)`);
            trackOnce?.("/player/event/library_local_hvsc");
            return;
          }
        }
      }

      // Generic recursive scan for arbitrary local .sid/.sng folders (skips unreadable subdirs)
      const entries = [];
      let scanned = 0;
      const walk = async (handle, prefix) => {
        let iter;
        try {
          iter = handle.entries();
        } catch {
          return;
        }
        try {
          for await (const [name, child] of iter) {
            const rel = prefix ? `${prefix}/${name}` : name;
            if (child.kind === "directory") {
              if (name === ".git" || name === "node_modules") continue;
              await walk(child, rel);
            } else if (child.kind === "file") {
              if (SONG_EXT_RE.test(name)) {
                entries.push(deriveEntryMeta(rel, "local"));
              } else if (/^songlengths\.md5$/i.test(name)) {
                try {
                  const mf = await child.getFile();
                  if (mf.size <= maxMd5Bytes) {
                    const text = await mf.text();
                    const parsed = parseHvscCatalogFromMd5(text, "local");
                    state.localMd5Map = parsed.md5Map;
                    onSonglengthsParsed?.(parsed.md5Map);
                  }
                } catch { /* ignore */ }
              } else if (/^stil\.txt$/i.test(name) && (!state.localStilFile || /documents\//i.test(rel))) {
                try {
                  const sf = await child.getFile();
                  if (sf.size <= MAX_STIL_BYTES) state.localStilFile = sf;
                } catch { /* ignore */ }
              }
              scanned++;
              if (scanned % 250 === 0 && dom.footStatus) {
                dom.footStatus.textContent = `Scanning… ${entries.length.toLocaleString()} songs found (${scanned.toLocaleString()} files)`;
                await new Promise((r) => setTimeout(r, 0));
              }
            }
          }
        } catch {
          // Skip unreadable subdirectories without aborting the entire scan
        }
      };

      await walk(effectiveHandle, "");
      entries.sort((a, b) => (a.relPath < b.relPath ? -1 : a.relPath > b.relPath ? 1 : 0));
      state.localEntries = entries;
      state.localDirHandle = effectiveHandle;
      state.localDirName = effectiveHandle.name;
      state.localNeedsReconnect = false;
      indexLocalRelPaths();
      await idbPut(state.db, STORE_HANDLES, HANDLE_KEY_LOCAL_DIR, effectiveHandle);
      onStatus?.("ok", t("libLocalConnected", "Connected local folder ({0} songs)", entries.length.toLocaleString()));
      trackOnce?.("/player/event/library_local_folder");
    } finally {
      setBusy(false);
      updateBadges();
      updateHeaderBars();
      applyFilters();
    }
  }

  async function pickLocalFolder() {
    if (typeof window.showDirectoryPicker === "function") {
      try {
        const handle = await window.showDirectoryPicker({ mode: "read" });
        await scanDirectoryHandle(handle);
        return;
      } catch (e) {
        if (e?.name === "AbortError") return;
        onError?.(String(e));
        return;
      }
    }
    // Cross-browser fallback (Firefox / Safari / Mobile)
    dom.dirInput?.click();
  }

  async function reconnectLocalFolder() {
    if (!state.localDirHandle) {
      await pickLocalFolder();
      return;
    }
    try {
      const perm = await state.localDirHandle.requestPermission({ mode: "read" });
      if (perm !== "granted") {
        onStatus?.("idle", t("libLocalPermDenied", "Folder read permission declined"));
        return;
      }
      await scanDirectoryHandle(state.localDirHandle);
    } catch (e) {
      onError?.(String(e));
    }
  }

  async function disconnectLocalFolder() {
    state.localDirHandle = null;
    state.localDirName = "";
    state.localNeedsReconnect = false;
    state.localEntries = [];
    state.localFileMap.clear();
    state.localFileMapLower.clear();
    state.localRelPathLower.clear();
    state.localFastPath = false;
    state.localMd5Map = null;
    state.localStilFile = null;
    state.localStilMap = null;
    state.dirPrefix = "";
    await idbDeleteMany(state.db, STORE_HANDLES, [HANDLE_KEY_LOCAL_DIR]);
    updateBadges();
    updateHeaderBars();
    applyFilters();
    onStatus?.("idle", t("libLocalDisconnected", "Local folder disconnected"));
  }

  async function importNormalizedFileEntries(pairs, rootName, eventName) {
    if (!pairs.length) return;
    setBusy(true, t("libLocalIndexing", "Indexing selected folder…"));
    state.localDirHandle = null;
    state.localNeedsReconnect = false;
    state.localFileMap.clear();
    state.localFileMapLower.clear();
    state.localFastPath = false;
    state.localMd5Map = null;
    state.localStilFile = null;
    state.localStilMap = null;

    try {
      let md5File = null;
      const seenRel = new Set();
      const entries = [];
      for (let i = 0; i < pairs.length; i++) {
        const { file: f, rel } = pairs[i];
        if (!rel) continue;
        if (/^songlengths\.md5$/i.test(f.name) && (!md5File || /documents\//i.test(rel))) {
          md5File = f;
        }
        if (/^stil\.txt$/i.test(f.name) && f.size <= MAX_STIL_BYTES && (!state.localStilFile || /documents\//i.test(rel))) {
          state.localStilFile = f;
        }
        if (SONG_EXT_RE.test(f.name)) {
          const lower = rel.toLowerCase();
          if (seenRel.has(lower)) continue;
          seenRel.add(lower);
          state.localFileMap.set(rel, f);
          state.localFileMapLower.set(lower, { relPath: rel, file: f });
          entries.push(deriveEntryMeta(rel, "local"));
        }
      }

      if (md5File && md5File.size <= maxMd5Bytes) {
        const text = await md5File.text();
        const parsed = parseHvscCatalogFromMd5(text, "local");
        state.localMd5Map = parsed.md5Map;
        onSonglengthsParsed?.(parsed.md5Map);
        const metaByLower = new Map();
        for (const pe of parsed.entries) metaByLower.set(pe.relPath.toLowerCase(), pe);
        for (let i = 0; i < entries.length; i++) {
          const hit = metaByLower.get(entries[i].relPath.toLowerCase());
          if (hit) {
            entries[i].md5 = hit.md5;
            entries[i].durationsSec = hit.durationsSec;
            entries[i].totalSec = hit.totalSec;
            entries[i].subtuneCount = hit.subtuneCount;
          }
        }
      }

      entries.sort((a, b) => (a.relPath < b.relPath ? -1 : a.relPath > b.relPath ? 1 : 0));
      state.localEntries = entries;
      state.localDirName = rootName;
      indexLocalRelPaths();
      onStatus?.("ok", t("libLocalIndexed", "Indexed {0} local songs", entries.length.toLocaleString()));
      if (eventName) trackOnce?.(eventName);
    } catch (e) {
      onError?.(String(e));
    } finally {
      setBusy(false);
      updateBadges();
      updateHeaderBars();
      applyFilters();
    }
  }

  async function importWebkitDirectoryFiles(fileList) {
    const files = Array.from(fileList || []).filter(Boolean);
    if (!files.length) return;
    const firstRel = files[0].webkitRelativePath || files[0].name;
    const rootName = firstRel.includes("/") ? firstRel.split("/")[0] : "Local folder";
    const pairs = files.map((file) => {
      const raw = (file.webkitRelativePath || file.name).replace(/\\/g, "/");
      const stripped = raw.startsWith(`${rootName}/`) ? raw.slice(rootName.length + 1) : raw;
      return { file, rel: normalizeRelPath(stripped) };
    });
    await importNormalizedFileEntries(pairs, rootName, "/player/event/library_local_webkitdir");
  }

  async function importDroppedFiles(relFiles, rootName = "Dropped folder") {
    const items = Array.isArray(relFiles) ? relFiles : [];
    if (!items.length) return;
    const pairs = items
      .filter((it) => it?.file)
      .map((it) => {
        const raw = String(it.relPath || it.file.name).replace(/\\/g, "/");
        const stripped = rootName && raw.startsWith(`${rootName}/`) ? raw.slice(rootName.length + 1) : raw;
        return { file: it.file, rel: normalizeRelPath(stripped) };
      });
    await importNormalizedFileEntries(pairs, rootName, "/player/event/library_local_drop");
  }

  async function loadOnlineHvscIndex(forceRefresh = false) {
    if (state.busy) return;
    setBusy(true, forceRefresh ? t("libHvscRefreshing", "Refreshing HVSC index…") : t("libHvscDownloading", "Downloading Songlengths.md5 (~5.3 MB)…"));
    if (dom.optinMeta) dom.optinMeta.textContent = t("hvscCheckingUpdate", "Checking HVSC version…");
    try {
      if (typeof resolveHvscApi !== "function") {
        throw new Error(t("hvscApiError", "Could not reach the HVSC API ({0}).").replace("{0}", "unavailable"));
      }
      const mirror = await resolveHvscApi();
      updateDisclaimerLink(mirror);
      state.hvscLatestVersion = mirror.version;
      state.hvscUpdateChecked = true;
      if (dom.optinMeta) dom.optinMeta.textContent = t("hvscIndexDownloading", "Downloading index from HVSC mirror…");
      const songlengthsUrl = `${mirror.baseUrl}DOCUMENTS/Songlengths.md5`;
      const fetchOpts = { referrerPolicy: "no-referrer" };
      if (typeof AbortSignal !== "undefined" && AbortSignal.timeout) {
        fetchOpts.signal = AbortSignal.timeout(30000);
      }
      const resp = await fetch(songlengthsUrl, fetchOpts);
      if (!resp.ok) throw new Error(`Could not fetch Songlengths.md5 (${resp.status})`);
      if (resp.url && typeof isAllowedHvscMirrorUrl === "function" && !isAllowedHvscMirrorUrl(resp.url, mirror)) {
        throw new Error(t("hvscRedirectBlocked", "Blocked unexpected redirect outside the HVSC mirror."));
      }
      const buf = await readResponseWithLimit(resp, maxMd5Bytes);
      const text = new TextDecoder("utf-8", { fatal: false }).decode(buf);
      const parsed = parseHvscCatalogFromMd5(text, "hvsc");
      if (!parsed.entries.length) throw new Error("Songlengths.md5 contained no HVSC entries.");
      const meta = {
        fetchedAt: Date.now(),
        etag: resp.headers.get("etag") || "",
        lastModified: resp.headers.get("last-modified") || "",
        entryCount: parsed.entries.length,
        source: "online",
        version: mirror.version || 0
      };
      state.hvscEntries = parsed.entries;
      state.hvscMeta = meta;
      const savedOk = await idbPut(state.db, STORE_ENTRIES, HVSC_ONLINE_MD5_KEY, text);
      if (savedOk) {
        await idbPut(state.db, STORE_META, META_HVSC_KEY, meta);
      } else if (state.db) {
        onStatus?.("idle", "Loaded HVSC index (storage full — not persisted offline)");
      }
      onSonglengthsParsed?.(parsed.md5Map);
      if (dom.optinMeta) dom.optinMeta.textContent = "";
      if (savedOk || !state.db) {
        const verTag = meta.version > 0 ? ` #${meta.version}` : "";
        onStatus?.("ok", t("libHvscLoaded", "Loaded HVSC{0} index ({1} SIDs)", verTag, parsed.entries.length.toLocaleString()));
      }
      trackOnce?.("/player/event/library_hvsc_loaded");
    } catch (e) {
      const msg = String(e);
      if (dom.optinMeta) dom.optinMeta.textContent = msg;
      onError?.(msg);
    } finally {
      setBusy(false);
      updateBadges();
      updateHeaderBars();
      applyFilters();
    }
  }

  async function ensureLocalStilMap() {
    if (state.localStilMap) return state.localStilMap;
    let file = state.localStilFile;
    if (!file && state.localDirHandle) {
      const docsDir = await tryGetChildDir(state.localDirHandle, ["DOCUMENTS", "documents", "Documents"]);
      if (docsDir) file = await tryGetChildFile(docsDir, ["STIL.txt", "stil.txt"]);
      if (!file) file = await tryGetChildFile(state.localDirHandle, ["STIL.txt", "stil.txt"]);
      if (file && file.size <= MAX_STIL_BYTES) state.localStilFile = file;
      else file = null;
    }
    if (!file || file.size > MAX_STIL_BYTES) return null;
    try {
      const buf = await file.arrayBuffer();
      const text = new TextDecoder("iso-8859-1", { fatal: false }).decode(buf);
      state.localStilMap = parseStilText(text);
      return state.localStilMap;
    } catch {
      return null;
    }
  }

  async function ensureOnlineStilMap(allowFetch) {
    if (state.onlineStilMap) return { map: state.onlineStilMap, meta: state.onlineStilMeta, fetched: false };
    if (state.db) {
      const [meta, rawText] = await Promise.all([
        idbGet(state.db, STORE_META, META_STIL_KEY),
        idbGet(state.db, STORE_ENTRIES, HVSC_ONLINE_STIL_KEY)
      ]);
      if (typeof rawText === "string" && rawText.length) {
        state.onlineStilMap = parseStilText(rawText);
        state.onlineStilMeta = meta || { source: "online", version: 0, fetchedAt: 0 };
        return { map: state.onlineStilMap, meta: state.onlineStilMeta, fetched: false };
      }
    }
    if (!allowFetch) return null;
    if (state.stilFetchInflight) return state.stilFetchInflight;
    const promise = (async () => {
      try {
        if (typeof resolveHvscApi !== "function") {
          throw new Error(t("hvscApiError", "Could not reach the HVSC API ({0}).").replace("{0}", "unavailable"));
        }
        const mirror = await resolveHvscApi();
        updateDisclaimerLink(mirror);
        const stilUrl = `${mirror.baseUrl}DOCUMENTS/STIL.txt`;
        const fetchOpts = { referrerPolicy: "no-referrer" };
        if (typeof AbortSignal !== "undefined" && AbortSignal.timeout) {
          fetchOpts.signal = AbortSignal.timeout(30000);
        }
        const resp = await fetch(stilUrl, fetchOpts);
        if (!resp.ok) throw new Error(`Could not fetch STIL.txt (${resp.status})`);
        if (resp.url && typeof isAllowedHvscMirrorUrl === "function" && !isAllowedHvscMirrorUrl(resp.url, mirror)) {
          throw new Error(t("hvscRedirectBlocked", "Blocked unexpected redirect outside the HVSC mirror."));
        }
        const buf = await readResponseWithLimit(resp, MAX_STIL_BYTES);
        const text = new TextDecoder("iso-8859-1", { fatal: false }).decode(buf);
        const parsed = parseStilText(text);
        if (!parsed.size) throw new Error("STIL.txt contained no recognizable entries.");
        const meta = {
          source: "online",
          version: mirror.version || 0,
          fetchedAt: Date.now(),
          entryCount: parsed.size
        };
        state.onlineStilMap = parsed;
        state.onlineStilMeta = meta;
        const savedOk = await idbPut(state.db, STORE_ENTRIES, HVSC_ONLINE_STIL_KEY, text);
        if (savedOk) await idbPut(state.db, STORE_META, META_STIL_KEY, meta);
        trackOnce?.("/player/event/stil_loaded_online");
        return { map: parsed, meta, fetched: true };
      } finally {
        state.stilFetchInflight = null;
      }
    })();
    state.stilFetchInflight = promise;
    return promise;
  }

  async function lookupStilInfo(relPath, { allowFetch = false } = {}) {
    const normalized = normalizeRelPath(relPath);
    if (!normalized) return null;
    const key = normalized.toLowerCase();

    const localMap = await ensureLocalStilMap();
    if (localMap) {
      const raw = localMap.get(key) || "";
      return {
        found: Boolean(raw),
        source: "local",
        version: 0,
        relPath: normalized,
        raw,
        sections: raw ? formatStilEntry(raw) : [],
        cached: true
      };
    }

    const online = await ensureOnlineStilMap(allowFetch);
    if (!online) return null;
    const raw = online.map.get(key) || "";
    return {
      found: Boolean(raw),
      source: "online",
      version: Number(online.meta?.version) || 0,
      relPath: normalized,
      raw,
      sections: raw ? formatStilEntry(raw) : [],
      cached: !online.fetched
    };
  }

  async function clearOnlineHvscIndex() {
    state.hvscEntries = [];
    state.hvscMeta = null;
    state.onlineStilMap = null;
    state.onlineStilMeta = null;
    state.dirPrefix = "";
    await idbDeleteMany(state.db, STORE_ENTRIES, [HVSC_ONLINE_MD5_KEY, HVSC_ONLINE_STIL_KEY]);
    await idbDeleteMany(state.db, STORE_META, [META_HVSC_KEY, META_STIL_KEY]);
    if (typeof onHvscIndexCleared === "function") await onHvscIndexCleared();
    if (state.localMd5Map && state.localMd5Map.size > 0) {
      onSonglengthsParsed?.(state.localMd5Map);
    }
    updateBadges();
    updateHeaderBars();
    applyFilters();
    onStatus?.("idle", t("libHvscCleared", "Cleared cached HVSC index"));
  }

  function switchTab(tab) {
    if (tab !== "builtin" && tab !== "local" && tab !== "hvsc" && tab !== "playlists") return;
    state.activeTab = tab;
    state.dirPrefix = "";
    state.trackLimit = MAX_PAGE_TRACKS;
    updateHeaderBars();
    applyFilters();
    if (tab === "hvsc") maybeCheckHvscUpdate();
  }

  function open(preferredTab = null) {
    if (!dom.drawer || !dom.backdrop) return;
    state.prevFocus = document.activeElement;
    state.open = true;
    dom.drawer.hidden = false;
    dom.backdrop.hidden = false;
    if (preferredTab) state.activeTab = preferredTab;
    updateBadges();
    updateHeaderBars();
    applyFilters();
    if (state.activeTab === "hvsc") maybeCheckHvscUpdate();
    trackOnce?.("/player/event/library_opened");
    setTimeout(() => dom.search?.focus(), 0);
  }

  function close() {
    if (!dom.drawer || !dom.backdrop) return;
    state.open = false;
    dom.drawer.hidden = true;
    dom.backdrop.hidden = true;
    const prev = state.prevFocus;
    const fallback = document.getElementById("btn-library");
    if (prev && prev.isConnected && typeof prev.focus === "function") {
      try { prev.focus(); } catch { /* ignore */ }
    } else if (fallback && typeof fallback.focus === "function") {
      try { fallback.focus(); } catch { /* ignore */ }
    }
  }

  function isOpen() {
    return state.open;
  }

  let deferredLocalHandle = null;

  async function init(opts = {}) {
    state.db = typeof getDb === "function" ? await getDb() : null;

    // One-time cleanup of the short-lived prototype database (never shipped on main).
    if (state.db && typeof indexedDB?.deleteDatabase === "function") {
      const cleaned = await idbGet(state.db, STORE_META, META_CLEANUP_KEY);
      if (!cleaned) {
        try { indexedDB.deleteDatabase(LEGACY_LIB_DB_NAME); } catch { /* ignore */ }
        await idbPut(state.db, STORE_META, META_CLEANUP_KEY, true);
      }
    }

    // Restore cached HVSC API mirror URL for the Disclaimer link without contacting the network.
    if (typeof readCachedHvscApiInfo === "function") {
      try {
        const cachedApi = await readCachedHvscApiInfo();
        if (cachedApi) {
          updateDisclaimerLink(cachedApi);
          if (cachedApi.version > 0) state.hvscLatestVersion = cachedApi.version;
        }
      } catch { /* ignore */ }
    }

    // Restore cached online HVSC index (no network call on page load).
    const hvscMeta = await idbGet(state.db, STORE_META, META_HVSC_KEY);
    if (hvscMeta?.source === "online") {
      const rawMd5 = await idbGet(state.db, STORE_ENTRIES, HVSC_ONLINE_MD5_KEY);
      if (typeof rawMd5 === "string" && rawMd5.length) {
        try {
          const parsed = parseHvscCatalogFromMd5(rawMd5, "hvsc");
          state.hvscEntries = parsed.entries;
          state.hvscMeta = {
            fetchedAt: hvscMeta.fetchedAt || 0,
            etag: hvscMeta.etag || "",
            lastModified: hvscMeta.lastModified || "",
            entryCount: parsed.entries.length,
            source: "online",
            version: Number(hvscMeta.version) || 0
          };
          onSonglengthsParsed?.(parsed.md5Map);
        } catch { /* ignore corrupt cache */ }
      }
    }

    // Restore playlists (ensuring default Favorites always exists)
    const savedPlaylists = await idbGetAllEntries(state.db, STORE_PLAYLISTS);
    if (savedPlaylists.length) {
      const loaded = savedPlaylists
        .map(([, v]) => v)
        .filter((p) => p && typeof p.id === "string" && typeof p.name === "string" && Array.isArray(p.items));
      if (!loaded.some((p) => p.id === PLAYLIST_FAVORITES_ID)) {
        loaded.unshift({
          id: PLAYLIST_FAVORITES_ID,
          name: "Favorites",
          isDefault: true,
          items: [],
          createdAt: 0,
          updatedAt: 0
        });
      }
      loaded.sort((a, b) => (b.isDefault ? 1 : 0) - (a.isDefault ? 1 : 0) || (a.createdAt || 0) - (b.createdAt || 0));
      state.playlists = loaded;
    }
    rebuildFavSet();

    // Restore saved Chromium directory handle without prompting
    const savedHandle = await idbGet(state.db, STORE_HANDLES, HANDLE_KEY_LOCAL_DIR);
    if (savedHandle && typeof savedHandle.queryPermission === "function") {
      state.localDirHandle = savedHandle;
      state.localDirName = savedHandle.name || "Saved folder";
      try {
        const perm = await savedHandle.queryPermission({ mode: "read" });
        if (perm === "granted") {
          if (opts.deferLocalScan) {
            deferredLocalHandle = savedHandle;
          } else {
            await scanDirectoryHandle(savedHandle);
          }
        } else {
          state.localNeedsReconnect = true;
        }
      } catch {
        state.localNeedsReconnect = true;
      }
    }

    updateBadges();
    updateHeaderBars();
    applyFilters();
  }

  function startDeferredLocalScan() {
    if (!deferredLocalHandle) return;
    const h = deferredLocalHandle;
    deferredLocalHandle = null;
    scanDirectoryHandle(h).catch(() => { /* errors handled inside */ });
  }

  // Focus trap inside modal drawer
  dom.drawer?.addEventListener("keydown", (e) => {
    if (e.key !== "Tab" || !state.open) return;
    const focusables = Array.from(
      dom.drawer.querySelectorAll('button:not([disabled]):not([hidden]), input:not([disabled]):not([hidden]), select:not([disabled]):not([hidden]), a[href]')
    ).filter((el) => el.offsetParent !== null);
    if (!focusables.length) return;
    const first = focusables[0];
    const last = focusables[focusables.length - 1];
    if (e.shiftKey && document.activeElement === first) {
      e.preventDefault();
      last.focus();
    } else if (!e.shiftKey && document.activeElement === last) {
      e.preventDefault();
      first.focus();
    }
  });

  // Bind UI events
  dom.closeBtn?.addEventListener("click", close);
  dom.backdrop?.addEventListener("click", close);
  for (const btn of dom.tabs) {
    btn.addEventListener("click", () => switchTab(btn.dataset.libTab));
  }
  dom.multiFilter?.addEventListener("click", () => {
    state.multiOnly = !state.multiOnly;
    state.trackLimit = MAX_PAGE_TRACKS;
    updateHeaderBars();
    applyFilters();
  });
  mobileMq?.addEventListener?.("change", () => {
    if (state.open) applyFilters();
  });
  dom.search?.addEventListener("input", () => {
    const val = dom.search.value;
    if (dom.searchClear) dom.searchClear.hidden = !val;
    if (state.searchTimer) clearTimeout(state.searchTimer);
    state.searchTimer = setTimeout(() => {
      state.query = val;
      state.trackLimit = MAX_PAGE_TRACKS;
      applyFilters();
    }, 60);
  });
  dom.search?.addEventListener("keydown", (e) => {
    if (e.key === "Enter" && dom.search.value.trim()) {
      recordSearchTerm(dom.search.value);
      state.query = dom.search.value;
      state.trackLimit = MAX_PAGE_TRACKS;
      applyFilters();
    }
  });
  dom.searchClear?.addEventListener("click", () => {
    if (dom.search) dom.search.value = "";
    dom.searchClear.hidden = true;
    state.query = "";
    state.trackLimit = MAX_PAGE_TRACKS;
    applyFilters();
    dom.search?.focus();
  });
  dom.btnLocalPick?.addEventListener("click", () => pickLocalFolder());
  dom.btnLocalReconnect?.addEventListener("click", () => reconnectLocalFolder());
  dom.btnLocalDisconnect?.addEventListener("click", () => disconnectLocalFolder());
  dom.dirInput?.addEventListener("change", () => {
    const files = dom.dirInput.files ? Array.from(dom.dirInput.files) : [];
    dom.dirInput.value = "";
    importWebkitDirectoryFiles(files);
  });
  dom.optinBtn?.addEventListener("click", () => loadOnlineHvscIndex(false));
  dom.btnHvscRefresh?.addEventListener("click", () => loadOnlineHvscIndex(true));
  dom.btnHvscClear?.addEventListener("click", () => clearOnlineHvscIndex());
  dom.btnPlPlay?.addEventListener("click", () => {
    const pl = getActivePlaylist();
    if (pl?.items.length) handlePlayEntry(pl.items[0]);
  });
  dom.btnPlSaveQ?.addEventListener("click", () => saveQueueAsPlaylist());
  dom.btnPlNew?.addEventListener("click", () => createNewPlaylist());
  dom.btnPlRename?.addEventListener("click", () => renameActivePlaylist());
  dom.btnPlExport?.addEventListener("click", () => exportPlaylistsJson());
  dom.btnPlImport?.addEventListener("click", () => dom.plImportInput?.click());
  dom.plImportInput?.addEventListener("change", () => {
    const f = dom.plImportInput.files?.[0] || null;
    dom.plImportInput.value = "";
    importPlaylistsJson(f);
  });
  dom.btnPlDelete?.addEventListener("click", () => deleteActivePlaylist());

  function makeHvscEntry(relPath) {
    const normalized = normalizeHvscPath ? normalizeHvscPath(relPath) : null;
    if (!normalized) return null;
    const hit = state.hvscEntries.find((e) => e.relPath.toLowerCase() === normalized.relPath.toLowerCase());
    if (hit) return hit;
    return deriveEntryMeta(normalized.relPath, "hvsc");
  }

  return {
    init,
    startDeferredLocalScan,
    open,
    close,
    isOpen,
    switchTab,
    refreshLabels: () => updateHeaderBars(),
    tryResolveLocalHvsc,
    readLocalEntryFile,
    readOnlineHvscBytes,
    importDroppedFiles,
    lookupStilInfo,
    makeHvscEntry,
    hasLocalConnected
  };
}
