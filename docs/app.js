(() => {
  const REPO = "AndreR/chipforge-studio";
  const RELEASES_URL = `https://github.com/${REPO}/releases`;

  const STAGE_VIEWS = {
    stage: {
      src: "screenshots/stage_vfd.png",
      alt: "ChipForge Studio SID Oscilloscope Stage in VFD mode showing live PWM waveforms, $D400 registers, Piano Roll, and 32-band Spectrum RTA",
      caption: "SID Oscilloscope Stage (F11) — live per-voice waveforms, $D400/$D420 register telemetry, Piano Roll, and 32-band Spectrum RTA.",
      code: "VIEW: STAGE · VFD"
    },
    timeline: {
      src: "screenshots/timeline_pianoroll.png",
      alt: "ChipForge Studio Timeline and Piano Roll showing multi-track bar sparklines and live SID voice monitor scopes",
      caption: "Bar-level Timeline & Piano Roll — switch between MIDI tracks and GT2 patterns with per-bar instrument, octave, dynamics, and ornament overrides.",
      code: "VIEW: TIMELINE · PIANO ROLL"
    },
    tracker: {
      src: "screenshots/tracker_editor.png",
      alt: "ChipForge Studio 3-to-9 channel SID Tracker with Order Matrix, Wave/Pulse/Filter tables, and live monitor dock",
      caption: "3/6/9-channel GoatTracker 2 Tracker — Order Matrix, live Wave/Pulse/Filter table dock, USB MIDI-In step recording, and C64 SONG-RAM / raster telemetry.",
      code: "VIEW: TRACKER · GTS5 / 6581·8580"
    },
    sidfont: {
      src: "screenshots/sidfont_tester.png",
      alt: "ChipForge Studio SidFont Visualizer and Tester showing 27-cell register/duration/velocity matrix, 8 tiers, and 128x96 ERB spectrograms",
      caption: ".sidfont v1 Visualizer & Tester — 27-cell matrix across register/duration/velocity, 8 polyphony/stereo tiers, and 128×96 SF2 vs. Live SID ERB spectrograms.",
      code: "VIEW: SIDFONT · 128×96 ERB"
    },
    forge: {
      src: "screenshots/sidfont_forge.png",
      alt: "ChipForge Studio SidFont Forge background optimizer and cell cluster map with GPU/CPU telemetry",
      caption: "SidFont Forge — multi-worker Simulated Annealing & CUDA optimizer with live cell cluster map and 1×/2×/4× cascade sync & backporting.",
      code: "VIEW: FORGE · CLUSTER MAP"
    }
  };

  function setupTabs() {
    const tablist = document.querySelector(".stage-tabs");
    const tabs = Array.from(document.querySelectorAll(".stage-tab"));
    const panel = document.getElementById("stage-panel");
    const img = document.getElementById("stage-img");
    const cap = document.getElementById("stage-caption-text");
    const code = document.getElementById("stage-caption-code");
    if (!tablist || !tabs.length || !panel || !img || !cap || !code) return;

    function activate(key, focusTab = false) {
      const data = STAGE_VIEWS[key];
      if (!data) return;
      tabs.forEach((t) => {
        const active = t.dataset.view === key;
        t.classList.toggle("active", active);
        t.setAttribute("aria-selected", active ? "true" : "false");
        t.setAttribute("tabindex", active ? "0" : "-1");
        if (active) {
          if (t.id) panel.setAttribute("aria-labelledby", t.id);
          if (focusTab) t.focus();
        }
      });
      img.src = data.src;
      img.alt = data.alt;
      cap.textContent = data.caption;
      code.textContent = data.code;
    }

    tabs.forEach((tab) => {
      tab.addEventListener("click", () => activate(tab.dataset.view));
    });

    tablist.addEventListener("keydown", (ev) => {
      const currentIdx = tabs.indexOf(document.activeElement);
      if (currentIdx < 0) return;

      let nextIdx = -1;
      if (ev.key === "ArrowRight") nextIdx = (currentIdx + 1) % tabs.length;
      else if (ev.key === "ArrowLeft") nextIdx = (currentIdx - 1 + tabs.length) % tabs.length;
      else if (ev.key === "Home") nextIdx = 0;
      else if (ev.key === "End") nextIdx = tabs.length - 1;

      if (nextIdx >= 0) {
        ev.preventDefault();
        activate(tabs[nextIdx].dataset.view, true);
      }
    });

    // Global 1-5 shortcuts when focus is outside editable controls
    const order = ["stage", "timeline", "tracker", "sidfont", "forge"];
    document.addEventListener("keydown", (ev) => {
      const target = ev.target;
      if (target && (["INPUT", "TEXTAREA", "SELECT"].includes(target.tagName) || target.isContentEditable)) {
        return;
      }
      const idx = Number(ev.key) - 1;
      if (idx >= 0 && idx < order.length && !ev.ctrlKey && !ev.altKey && !ev.metaKey) {
        activate(order[idx]);
      }
    });
  }

  async function detectTarget() {
    const ua = navigator.userAgent.toLowerCase();
    let os = "Unknown";
    if (ua.includes("win")) os = "Windows";
    else if (ua.includes("mac")) os = "macOS";
    else if (ua.includes("linux")) os = "Linux";

    let arch = ua.includes("arm64") || ua.includes("aarch64") ? "arm64" : "x64";
    if (os === "macOS") {
      arch = "arm64";
    } else if (navigator.userAgentData && typeof navigator.userAgentData.getHighEntropyValues === "function") {
      try {
        const hints = await navigator.userAgentData.getHighEntropyValues(["architecture"]);
        if (hints && hints.architecture === "arm") arch = "arm64";
        else if (hints && hints.architecture === "x86") arch = "x64";
      } catch {
        // Keep UA-derived fallback
      }
    }

    return { os, arch };
  }

  function setupCopyCli() {
    const btn = document.getElementById("copy-cli-btn");
    const block = document.getElementById("cli-snippet");
    if (!btn || !block) return;
    btn.addEventListener("click", async () => {
      try {
        await navigator.clipboard.writeText(block.innerText.trim());
        btn.textContent = "Copied";
        btn.classList.add("copied");
        setTimeout(() => {
          btn.textContent = "Copy";
          btn.classList.remove("copied");
        }, 1600);
      } catch {
        btn.textContent = "Select & Ctrl+C";
      }
    });
  }

  function selectPreferredAsset(map, target) {
    const { os, arch } = target;
    if (os === "Windows") {
      return arch === "arm64"
        ? (map.winSetupArm || map.winZipArm || map.winSetupX64 || map.winZipX64)
        : (map.winSetupX64 || map.winZipX64);
    }
    if (os === "Linux") {
      return arch === "arm64"
        ? (map.linuxDebArm || map.linuxTarArm || map.linuxDebX64 || map.linuxTarX64)
        : (map.linuxDebX64 || map.linuxTarX64);
    }
    if (os === "macOS") {
      return map.macDmgArm || map.macTarArm;
    }
    return null;
  }

  async function hydrateReleases() {
    const target = await detectTarget();
    const heroBtn = document.getElementById("hero-download-btn");
    const verChip = document.getElementById("release-version-chip");
    const vfdVer = document.getElementById("vfd-release-val");
    const relMeta = document.getElementById("release-meta");

    if (heroBtn) {
      heroBtn.href = RELEASES_URL;
      if (target.os !== "Unknown") {
        heroBtn.textContent = `Download for ${target.os} (${target.arch})`;
      }
    }

    try {
      // /releases?per_page=25 returns pre-releases too (unlike /releases/latest which returns 404 when only pre-releases exist)
      const resp = await fetch(`https://api.github.com/repos/${REPO}/releases?per_page=25`, {
        headers: { Accept: "application/vnd.github+json" }
      });
      if (!resp.ok) return;

      const releases = await resp.json();
      if (!Array.isArray(releases)) return;

      const published = releases.filter((r) => r && !r.draft && r.tag_name && !/^sidfont-assets-/i.test(r.tag_name));
      const data = published.find((r) => !r.prerelease) || published[0];
      if (!data) return;

      const tag = data.tag_name;
      const isPre = Boolean(data.prerelease);
      if (verChip) verChip.textContent = isPre ? `${tag} · Pre-release` : tag;
      if (vfdVer) vfdVer.textContent = tag.toUpperCase();
      if (relMeta && data.published_at) {
        relMeta.textContent = `${tag} · ${isPre ? "Pre-release" : "Release"} · ${data.published_at.slice(0, 10)}`;
      }

      const assets = Array.isArray(data.assets) ? data.assets : [];
      const findAsset = (re) => assets.find((a) => re.test(a.name) && !a.name.endsWith(".sha256"));

      const map = {
        winSetupX64: findAsset(/^ChipForgeStudio-Setup-.*-win-x64\.exe$/i),
        winZipX64: findAsset(/^chipforge-.*-win-x64\.zip$/i),
        winSetupArm: findAsset(/^ChipForgeStudio-Setup-.*-win-arm64\.exe$/i),
        winZipArm: findAsset(/^chipforge-.*-win-arm64\.zip$/i),
        linuxDebX64: findAsset(/^chipforge-studio_.*_amd64\.deb$/i),
        linuxTarX64: findAsset(/^chipforge-.*-linux-x64\.tar\.gz$/i),
        linuxDebArm: findAsset(/^chipforge-studio_.*_arm64\.deb$/i),
        linuxTarArm: findAsset(/^chipforge-.*-linux-arm64\.tar\.gz$/i),
        macDmgArm: findAsset(/^ChipForgeStudio-.*-osx-arm64\.dmg$/i),
        macTarArm: findAsset(/^chipforge-.*-osx-arm64\.tar\.gz$/i)
      };

      Object.entries(map).forEach(([id, asset]) => {
        const link = document.getElementById(`dl-${id}`);
        const sizeEl = document.getElementById(`sz-${id}`);
        if (link) {
          if (asset) {
            link.href = asset.browser_download_url;
            link.textContent = asset.name;
          } else {
            link.href = data.html_url || RELEASES_URL;
          }
        }
        if (sizeEl && asset && typeof asset.size === "number") {
          sizeEl.textContent = `${(asset.size / (1024 * 1024)).toFixed(1)} MB`;
        }
      });

      if (heroBtn) {
        const preferred = selectPreferredAsset(map, target);
        if (preferred) {
          heroBtn.href = preferred.browser_download_url;
          heroBtn.textContent = `Download ${tag} (${target.os} ${target.arch})`;
        } else {
          heroBtn.href = data.html_url || RELEASES_URL;
          heroBtn.textContent = `Download ${tag}`;
        }
      }
    } catch {
      // Static GitHub Releases fallback remains active
    }
  }

  function setupTutorials() {
    const items = Array.from(document.querySelectorAll(".tutorial-item"));
    const iframe = document.getElementById("tutorial-iframe");
    const cap = document.getElementById("tutorial-caption-text");
    const link = document.getElementById("tutorial-watch-link");
    if (!items.length || !iframe) return;

    items.forEach((btn) => {
      btn.addEventListener("click", () => {
        const vid = btn.dataset.videoId;
        if (!vid) return;
        items.forEach((el) => el.classList.toggle("active", el === btn));
        iframe.src = `https://www.youtube-nocookie.com/embed/${vid}?rel=0`;
        iframe.title = btn.dataset.title || "ChipForge Studio Tutorial";
        if (cap && btn.dataset.caption) cap.textContent = btn.dataset.caption;
        if (link) link.href = `https://youtu.be/${vid}`;
      });
    });
  }

  function setupAnalytics() {
    const endpoint = "https://vonblankenburg.goatcounter.com/count";
    if (navigator.doNotTrack === "1") return;
    const send = (path, isEvent = false) => {
      try {
        const q = isEvent ? `?p=${encodeURIComponent(path)}&e=true` : `?p=${encodeURIComponent(path)}`;
        fetch(`${endpoint}${q}`, { method: "GET", mode: "no-cors", keepalive: true }).catch(() => {});
      } catch {
        // Analytics must never break page interactions.
      }
    };
    send("/");
    document.addEventListener("click", (e) => {
      const a = e.target.closest?.("a[href]");
      if (!a) return;
      const href = a.getAttribute("href") || "";
      if (href === "./player/" || href === "player/") send("/event/home_player_clicked", true);
      else if (/github\.com\/AndreR\/chipforge-studio\/releases\/download\//i.test(href)) send("/event/home_download_clicked", true);
    });
  }

  setupTabs();
  setupTutorials();
  setupCopyCli();
  hydrateReleases();
  setupAnalytics();
})();
