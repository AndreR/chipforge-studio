// Network-first app shell with offline fallback (no skipWaiting/clients.claim to avoid
// mid-session worklet/WASM deploy skew on already-open tabs).
const CACHE_NAME = "chipforge-sng-player-v36";
const APP_SHELL = [
  "./",
  "./index.html",
  "./styles.css",
  "./vfd.js",
  "./catalog.js",
  "./player.js",
  "./text-polyfill.js",
  "./worklet.js",
  "./norm-worker.js",
  "./manifest.webmanifest",
  "./pkg/chipforge_sng_wasm.js",
  "./pkg/chipforge_sng_wasm_bg.wasm",
  "./demos/hamburger_ratsmusik_2sid.sng",
  "./demos/chiptune_march.sng",
  "./icons/icon-24.png",
  "./icons/icon-192.png",
  "./icons/icon-256.png",
  "./icons/icon-512.png",
  "./icons/icon-maskable-512.png"
];

self.addEventListener("install", (event) => {
  event.waitUntil(caches.open(CACHE_NAME).then((cache) => cache.addAll(APP_SHELL)));
});

self.addEventListener("activate", (event) => {
  event.waitUntil(
    caches.keys().then((keys) => Promise.all(keys.filter((k) => k !== CACHE_NAME).map((k) => caches.delete(k))))
  );
});

self.addEventListener("fetch", (event) => {
  const req = event.request;
  if (req.method !== "GET") return;
  if (new URL(req.url).origin !== self.location.origin) return;

  event.respondWith(
    fetch(req)
      .then((resp) => {
        if (resp.status === 200 && resp.type === "basic") {
          const clone = resp.clone();
          caches.open(CACHE_NAME).then((cache) => cache.put(req, clone)).catch(() => {});
        }
        return resp;
      })
      .catch(() =>
        caches
          .match(req)
          .then((cached) => cached || caches.match(req, { ignoreSearch: true }))
          .then((cached) => cached || (req.mode === "navigate" ? caches.match("./index.html") : null))
          .then((cached) => cached || Response.error())
      )
  );
});
