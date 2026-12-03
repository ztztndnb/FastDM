// 根据桌面端 FastDM 同步过来的绕过修饰键，监听鼠标点击并通知后台临时跳过一次接管
(function () {
  let bypassKey = "Alt";

  function loadBypassKey() {
    try {
      chrome.storage.local.get({ desktopBypassKey: "Alt" }, (res) => {
        if (res && typeof res.desktopBypassKey === "string") {
          bypassKey = res.desktopBypassKey;
        }
      });
    } catch (_err) {}
  }

  function matchesBypassKey(event, key) {
    switch (String(key || "Alt").toLowerCase()) {
      case "none":
        return false;
      case "ctrl+alt":
        return event.ctrlKey && event.altKey;
      case "shift+alt":
        return event.shiftKey && event.altKey;
      case "ctrl+shift":
        return event.ctrlKey && event.shiftKey;
      case "ctrl":
        return event.ctrlKey && !event.altKey && !event.shiftKey;
      case "shift":
        return event.shiftKey && !event.altKey && !event.ctrlKey;
      case "alt":
      default:
        return event.altKey && !event.ctrlKey && !event.shiftKey;
    }
  }

  function notifyBypassIfMatched(event) {
    if (!matchesBypassKey(event, bypassKey)) return;
    try {
      chrome.runtime.sendMessage({ type: "BYPASS_ONCE", ts: Date.now() });
    } catch (_err) {}
  }

  try {
    chrome.storage.onChanged.addListener((changes, area) => {
      if (area === "local" && changes.desktopBypassKey) {
        bypassKey = String(changes.desktopBypassKey.newValue || "Alt");
      }
    });
  } catch (_err) {}

  loadBypassKey();
  window.addEventListener("mousedown", notifyBypassIfMatched, true);
  window.addEventListener("click", notifyBypassIfMatched, true);
})();
