const DEFAULT_SETTINGS = { enabled: true, bridgePort: 16888, minSizeMb: 0 };

const enabledEl = document.getElementById("enabled");
const portEl = document.getElementById("bridgePort");
const minSizeEl = document.getElementById("minSizeMb");
const statusBox = document.getElementById("statusBox");
const saveBtn = document.getElementById("saveBtn");
const pingBtn = document.getElementById("pingBtn");

async function checkConnection(port) {
  statusBox.className = "status";
  statusBox.textContent = "正在检测 FastDM 连接...";
  const controller = new AbortController();
  const timer = setTimeout(() => controller.abort(), 1500);
  try {
    const resp = await fetch(`http://127.0.0.1:${port}/api/ping`, { signal: controller.signal });
    if (!resp.ok) throw new Error("HTTP " + resp.status);
    const data = await resp.json();
    if (data && data.ok) {
      const stateText = data.busy ? `正在下载 ${data.active || 1} 个任务` : "空闲就绪";
      statusBox.className = "status ok";
      statusBox.textContent = `已连接 FastDM（端口 ${port}，${stateText}）`;
      return;
    }
    throw new Error("无效响应");
  } catch (_err) {
    statusBox.className = "status err";
    statusBox.textContent = `未连接到 FastDM（127.0.0.1:${port}），请先启动软件`;
  } finally {
    clearTimeout(timer);
  }
}

async function init() {
  const stored = await chrome.storage.local.get(DEFAULT_SETTINGS);
  enabledEl.checked = Boolean(stored.enabled);
  portEl.value = String(stored.bridgePort || DEFAULT_SETTINGS.bridgePort);
  minSizeEl.value = String(stored.minSizeMb || 0);
  await checkConnection(Number(portEl.value) || DEFAULT_SETTINGS.bridgePort);
}

saveBtn.addEventListener("click", async () => {
  const bridgePort = Math.min(65535, Math.max(1, Number(portEl.value) || 16888));
  const minSizeMb = Math.max(0, Number(minSizeEl.value) || 0);
  portEl.value = String(bridgePort);
  minSizeEl.value = String(minSizeMb);
  await chrome.storage.local.set({ enabled: enabledEl.checked, bridgePort, minSizeMb });
  await checkConnection(bridgePort);
});

pingBtn.addEventListener("click", async () => {
  await checkConnection(Number(portEl.value) || 16888);
});

init();
