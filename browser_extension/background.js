const DEFAULT_SETTINGS = {
  enabled: true,
  bridgePort: 16888,
  bridgeToken: "",
  minSizeMb: 0,
  extWhitelist: "",
  extBlacklist: "html,htm,torrent",
  siteWhitelist: "",
  desktopBlockedSites: [],
  desktopBypassKey: "Alt"
};

let bypassUntilMemory = 0;
let lastConfigSync = 0;

async function setBypassOnce(ttlMs = 3000) {
  const until = Date.now() + ttlMs;
  bypassUntilMemory = until;
  try {
    if (chrome.storage && chrome.storage.session) {
      await chrome.storage.session.set({ bypassUntil: until });
    }
  } catch (_err) {}
}

async function consumeBypassIfActive() {
  const now = Date.now();
  let until = bypassUntilMemory;
  try {
    if (chrome.storage && chrome.storage.session) {
      const res = await chrome.storage.session.get({ bypassUntil: 0 });
      until = Math.max(until, Number(res.bypassUntil) || 0);
    }
  } catch (_err) {}

  if (now <= until) {
    bypassUntilMemory = 0;
    try {
      if (chrome.storage && chrome.storage.session) {
        await chrome.storage.session.set({ bypassUntil: 0 });
      }
    } catch (_err) {}
    return true;
  }
  return false;
}

chrome.runtime.onMessage.addListener((msg, _sender, sendResponse) => {
  if (msg && msg.type === "BYPASS_ONCE") {
    void setBypassOnce(3000);
  } else if (msg && msg.type === "SYNC_DESKTOP_CONFIG") {
    syncDesktopConfig(true).then((cfg) => sendResponse({ ok: Boolean(cfg), config: cfg }));
    return true;
  }
});

async function getSettings() {
  const stored = await chrome.storage.local.get(DEFAULT_SETTINGS);
  return {
    enabled: Boolean(stored.enabled),
    bridgePort: Number(stored.bridgePort) || DEFAULT_SETTINGS.bridgePort,
    bridgeToken: String(stored.bridgeToken || "").trim(),
    minSizeMb: Number(stored.minSizeMb) || 0,
    extWhitelist: String(stored.extWhitelist || ""),
    extBlacklist: String(stored.extBlacklist || ""),
    siteWhitelist: String(stored.siteWhitelist || ""),
    desktopBlockedSites: Array.isArray(stored.desktopBlockedSites) ? stored.desktopBlockedSites : [],
    desktopBypassKey: String(stored.desktopBypassKey || "Alt")
  };
}

async function syncDesktopConfig(force = false) {
  const now = Date.now();
  if (!force && now - lastConfigSync < 10000) return null;
  lastConfigSync = now;

  const settings = await getSettings();
  const controller = new AbortController();
  const timer = setTimeout(() => controller.abort(), 1500);
  try {
    const headers = {};
    if (settings.bridgeToken) headers["X-FastDM-Token"] = settings.bridgeToken;
    const resp = await fetch(`http://127.0.0.1:${settings.bridgePort}/api/config`, {
      headers,
      signal: controller.signal
    });
    if (!resp.ok) return null;
    const data = await resp.json();
    if (data && data.ok && data.config) {
      const blockedSites = Array.isArray(data.config.blockedSites) ? data.config.blockedSites : [];
      const bypassKey = String(data.config.bypassKey || "Alt");
      await chrome.storage.local.set({
        desktopBlockedSites: blockedSites,
        desktopBypassKey: bypassKey
      });
      return { blockedSites, bypassKey };
    }
    return null;
  } catch (_err) {
    return null;
  } finally {
    clearTimeout(timer);
  }
}

function parseList(raw) {
  if (Array.isArray(raw)) {
    return raw.map((s) => String(s || "").trim().toLowerCase().replace(/^\.+/, "")).filter(Boolean);
  }
  return String(raw || "")
    .split(/[,;\n\r\s]+/)
    .map((s) => s.trim().toLowerCase().replace(/^\.+/, ""))
    .filter(Boolean);
}

function getExtensionFromNameOrUrl(filename, url) {
  const cleanName = (filename || "").split(/[\\/]/).pop() || "";
  let candidate = cleanName;
  if (!candidate || !candidate.includes(".")) {
    try {
      const u = new URL(url);
      candidate = decodeURIComponent(u.pathname.split("/").pop() || "");
    } catch (_e) {
      candidate = "";
    }
  }
  const idx = candidate.lastIndexOf(".");
  if (idx <= 0 || idx === candidate.length - 1) return "";
  return candidate.slice(idx + 1).toLowerCase();
}

function hostMatchesList(hostname, list) {
  if (!hostname || list.length === 0) return false;
  const h = hostname.toLowerCase();
  return list.some((rule) => h === rule || h.endsWith("." + rule));
}

function shouldTakeOver(url, filename, settings) {
  let hostname = "";
  try {
    hostname = new URL(url).hostname.toLowerCase();
  } catch (_e) {
    return false;
  }

  // 屏蔽网站列表统一由桌面端 FastDM 下发管理
  const desktopBlocked = parseList(settings.desktopBlockedSites);
  if (hostMatchesList(hostname, desktopBlocked)) return false;

  const siteWhite = parseList(settings.siteWhitelist);
  if (siteWhite.length > 0 && !hostMatchesList(hostname, siteWhite)) return false;

  const ext = getExtensionFromNameOrUrl(filename, url);
  const extBlack = parseList(settings.extBlacklist);
  if (ext && extBlack.includes(ext)) return false;

  const extWhite = parseList(settings.extWhitelist);
  if (extWhite.length > 0 && (!ext || !extWhite.includes(ext))) return false;

  return true;
}

async function getCookieHeader(url) {
  try {
    const cookies = await chrome.cookies.getAll({ url });
    if (!cookies || cookies.length === 0) return "";
    return cookies.map((c) => `${c.name}=${c.value}`).join("; ");
  } catch (_err) {
    return "";
  }
}

async function sendToFastDM(payload, bridgePort, bridgeToken) {
  const controller = new AbortController();
  const timer = setTimeout(() => controller.abort(), 2500);
  try {
    const headers = { "Content-Type": "application/json" };
    if (bridgeToken) headers["X-FastDM-Token"] = bridgeToken;
    const resp = await fetch(`http://127.0.0.1:${bridgePort}/api/download`, {
      method: "POST",
      headers,
      body: JSON.stringify(payload),
      signal: controller.signal
    });
    if (!resp.ok) return false;
    const data = await resp.json();
    if (data && data.blocked) {
      // 桌面端新增了屏蔽站点，顺便刷新一次本地缓存
      syncDesktopConfig(true);
      return false;
    }
    return Boolean(data && data.ok);
  } catch (_err) {
    return false;
  } finally {
    clearTimeout(timer);
  }
}

function isHttpUrl(url) {
  return typeof url === "string" && /^https?:\/\//i.test(url);
}

chrome.downloads.onDeterminingFilename.addListener((item, suggest) => {
  (async () => {
    try {
      // 拦截热路径不阻塞等待桌面端同步，异步后台刷新缓存，避免未启动软件时拖慢浏览器原生下载
      void syncDesktopConfig(false);
      const settings = await getSettings();
      if (!settings.enabled) {
        suggest();
        return;
      }

      // 桌面端配置的绕过快捷键触发（通过 chrome.storage.session 跨 MV3 Service Worker 休眠持久化）
      if (String(settings.desktopBypassKey).toLowerCase() !== "none" && await consumeBypassIfActive()) {
        suggest();
        return;
      }

      const url = item.finalUrl || item.url;
      if (!isHttpUrl(url)) {
        suggest();
        return;
      }

      if (
        settings.minSizeMb > 0 &&
        typeof item.fileSize === "number" &&
        item.fileSize > 0 &&
        item.fileSize < settings.minSizeMb * 1024 * 1024
      ) {
        suggest();
        return;
      }

      const filename = item.filename ? item.filename.split(/[\\/]/).pop() : "";
      if (!shouldTakeOver(url, filename, settings)) {
        suggest();
        return;
      }

      let cookies = await getCookieHeader(url);
      if (!cookies && item.url && item.url !== url && isHttpUrl(item.url)) {
        cookies = await getCookieHeader(item.url);
      }
      const accepted = await sendToFastDM(
        {
          url,
          filename,
          referrer: item.referrer || "",
          cookies,
          user_agent: navigator.userAgent || ""
        },
        settings.bridgePort,
        settings.bridgeToken
      );

      if (accepted) {
        suggest();
        try { await chrome.downloads.cancel(item.id); } catch (_e) {}
        try { await chrome.downloads.erase({ id: item.id }); } catch (_e) {}
      } else {
        suggest();
      }
    } catch (_err) {
      try { suggest(); } catch (_e) {}
    }
  })();

  return true;
});

chrome.runtime.onStartup.addListener(() => {
  syncDesktopConfig(true);
});

chrome.runtime.onInstalled.addListener(() => {
  syncDesktopConfig(true);
  chrome.contextMenus.removeAll(() => {
    chrome.contextMenus.create({
      id: "download-with-fastdm",
      title: "使用 FastDM 多线程下载此链接",
      contexts: ["link"]
    });
  });
});

chrome.contextMenus.onClicked.addListener(async (info, tab) => {
  if (info.menuItemId !== "download-with-fastdm") return;
  const url = info.linkUrl;
  if (!isHttpUrl(url)) return;

  const settings = await getSettings();
  const cookies = await getCookieHeader(url);
  await sendToFastDM(
    {
      url,
      filename: "",
      referrer: (tab && tab.url) || info.pageUrl || "",
      cookies,
      user_agent: navigator.userAgent || ""
    },
    settings.bridgePort,
    settings.bridgeToken
  );
});
