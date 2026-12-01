const DEFAULT_SETTINGS = {
  enabled: true,
  bridgePort: 16888,
  bridgeToken: "",
  minSizeMb: 0,
  altBypassEnabled: true,
  extWhitelist: "",
  extBlacklist: "html,htm,torrent",
  siteWhitelist: "",
  siteBlacklist: ""
};

let bypassUntil = 0;

chrome.runtime.onMessage.addListener((msg) => {
  if (msg && msg.type === "BYPASS_ONCE") {
    bypassUntil = Date.now() + 3000;
  }
});

async function getSettings() {
  const stored = await chrome.storage.local.get(DEFAULT_SETTINGS);
  return {
    enabled: Boolean(stored.enabled),
    bridgePort: Number(stored.bridgePort) || DEFAULT_SETTINGS.bridgePort,
    bridgeToken: String(stored.bridgeToken || "").trim(),
    minSizeMb: Number(stored.minSizeMb) || 0,
    altBypassEnabled: stored.altBypassEnabled !== false,
    extWhitelist: String(stored.extWhitelist || ""),
    extBlacklist: String(stored.extBlacklist || ""),
    siteWhitelist: String(stored.siteWhitelist || ""),
    siteBlacklist: String(stored.siteBlacklist || "")
  };
}

function parseList(raw) {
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

  const siteBlack = parseList(settings.siteBlacklist);
  if (hostMatchesList(hostname, siteBlack)) return false;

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

// 使用 onDeterminingFilename：此时浏览器已根据 Content-Disposition 与重定向解析出准确文件名
chrome.downloads.onDeterminingFilename.addListener((item, suggest) => {
  (async () => {
    try {
      const settings = await getSettings();
      if (!settings.enabled) {
        suggest();
        return;
      }

      // Alt + 点击临时绕过接管
      if (settings.altBypassEnabled && Date.now() <= bypassUntil) {
        bypassUntil = 0;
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

      const cookies = await getCookieHeader(url);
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

chrome.runtime.onInstalled.addListener(() => {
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
