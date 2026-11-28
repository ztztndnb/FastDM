// 监听 Alt + 点击，通知后台临时绕过一次 FastDM 下载接管
(function () {
  function notifyBypassIfAlt(event) {
    if (!event.altKey) return;
    try {
      chrome.runtime.sendMessage({ type: "BYPASS_ONCE", ts: Date.now() });
    } catch (_err) {
      // 忽略扩展重载瞬间的通信错误
    }
  }

  window.addEventListener("mousedown", notifyBypassIfAlt, true);
  window.addEventListener("click", notifyBypassIfAlt, true);
})();
