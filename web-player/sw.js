// Network-first app shell with offline fallback: deployments update immediately, the player still works offline.
const CACHE_NAME = "chipforge-sng-player-v2";
const APP_SHELL = [
  "./",
  "./index.html",
  "./styles.css",
  "./player.js",
  "./text-polyfill.js",
  "./worklet.js",
  "./manifest.webmanifest",
  "./fonts/DSEG14Classic-Regular.woff2",
  "./fonts/DSEG14Classic-Bold.woff2",
  "./pkg/chipforge_sng_wasm.js",
  "./pkg/chipforge_sng_wasm_bg.wasm",
  "./demos/chiptune_march.sng",
  "../assets/chipforge_icon_24.png",
  "../assets/chipforge_icon.png"
];

self.addEventListener("install", (event) => {
  event.waitUntil(caches.open(CACHE_NAME).then((cache) => cache.addAll(APP_SHELL)));
  self.skipWaiting();
});

self.addEventListener("activate", (event) => {
  event.waitUntil(
    caches.keys().then((keys) => Promise.all(keys.filter((k) => k !== CACHE_NAME).map((k) => caches.delete(k))))
  );
  self.clients.claim();
});

self.addEventListener("fetch", (event) => {
  const req = event.request;
  if (req.method !== "GET") return;
  if (new URL(req.url).origin !== self.location.origin) return;

  event.respondWith(
    fetch(req)
      .then((resp) => {
        if (resp.ok && resp.type === "basic") {
          const clone = resp.clone();
          caches.open(CACHE_NAME).then((cache) => cache.put(req, clone));
        }
        return resp;
      })
      .catch(() => caches.match(req).then((cached) => cached || Response.error()))
  );
});
