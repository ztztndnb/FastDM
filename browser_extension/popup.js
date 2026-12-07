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

const enabledEl = document.getElementById("enabled");
const portEl = document.getElementById("bridgePort");
const tokenEl = document.getElementById("bridgeToken");
const minSizeEl = document.getElementById("minSizeMb");
const extWhiteEl = document.getElementById("extWhitelist");
const extBlackEl = document.getElementById("extBlacklist");
const siteWhiteEl = document.getElementById("siteWhitelist");
const statusBox = document.getElementById("statusBox");
const desktopRulesBox = document.getElementById("desktopRulesBox");
const saveBtn = document.getElementById("saveBtn");
const pingBtn = document.getElementById("pingBtn");

function renderDesktopRules(bypassKey, blockedSites) {
  const keyText = String(bypassKey || "Alt").toLowerCase() === "none"
    ? "已禁用"
    : `${bypassKey} + 点击`;
  const count = Array.isArray(blockedSites) ? blockedSites.length : 0;
  desktopRulesBox.textContent = `桌面端规则已同步：绕过快捷键【${keyText}】 | 屏蔽网站【${count} 个】`;
}

async function checkConnection(port, token) {
  statusBox.className = "status";
  statusBox.textContent = "正在检测 FastDM 连接...";
  const controller = new AbortController();
  const timer = setTimeout(() => controller.abort(), 1500);
  try {
    const headers = {};
    if (token) headers["X-FastDM-Token"] = token;
    const resp = await fetch(`http://127.0.0.1:${port}/api/ping`, {
      headers,
      signal: controller.signal
    });
    if (resp.status === 401) throw new Error("Token 不匹配");
    if (!resp.ok) throw new Error("HTTP " + resp.status);
    const data = await resp.json();
    if (data && data.ok) {
      const stateText = data.busy ? `正在下载 ${data.active || 1} 个任务` : "空闲就绪";
      statusBox.className = "status ok";
      statusBox.textContent = `已连接 FastDM（端口 ${port}，${stateText}）`;
      if (data.config) {
        const blockedSites = Array.isArray(data.config.blockedSites) ? data.config.blockedSites : [];
        const bypassKey = String(data.config.bypassKey || "Alt");
        await chrome.storage.local.set({
          desktopBlockedSites: blockedSites,
          desktopBypassKey: bypassKey
        });
        renderDesktopRules(bypassKey, blockedSites);
      }
      return;
    }
    throw new Error("无效响应");
  } catch (err) {
    statusBox.className = "status err";
    statusBox.textContent =
      err && err.message === "Token 不匹配"
        ? "配对 Token 校验失败，请检查与 FastDM 设置是否一致"
        : `未连接到 FastDM（127.0.0.1:${port}），请先启动软件`;
  } finally {
    clearTimeout(timer);
  }
}

async function init() {
  const stored = await chrome.storage.local.get(DEFAULT_SETTINGS);
  enabledEl.checked = Boolean(stored.enabled);
  portEl.value = String(stored.bridgePort || DEFAULT_SETTINGS.bridgePort);
  tokenEl.value = String(stored.bridgeToken || "");
  minSizeEl.value = String(stored.minSizeMb || 0);
  extWhiteEl.value = String(stored.extWhitelist || "");
  extBlackEl.value = String(stored.extBlacklist || "");
  siteWhiteEl.value = String(stored.siteWhitelist || "");
  renderDesktopRules(stored.desktopBypassKey, stored.desktopBlockedSites);
  await checkConnection(Number(portEl.value) || DEFAULT_SETTINGS.bridgePort, tokenEl.value.trim());
}

saveBtn.addEventListener("click", async () => {
  const bridgePort = Math.min(65535, Math.max(1, Number(portEl.value) || 16888));
  const bridgeToken = tokenEl.value.trim();
  const minSizeMb = Math.max(0, Number(minSizeEl.value) || 0);
  portEl.value = String(bridgePort);
  minSizeEl.value = String(minSizeMb);
  await chrome.storage.local.set({
    enabled: enabledEl.checked,
    bridgePort,
    bridgeToken,
    minSizeMb,
    extWhitelist: extWhiteEl.value.trim(),
    extBlacklist: extBlackEl.value.trim(),
    siteWhitelist: siteWhiteEl.value.trim()
  });
  await checkConnection(bridgePort, bridgeToken);
});

pingBtn.addEventListener("click", async () => {
  await checkConnection(Number(portEl.value) || 16888, tokenEl.value.trim());
});

init();
