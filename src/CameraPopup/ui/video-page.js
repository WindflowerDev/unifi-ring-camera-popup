"use strict";
// The pop-up's video page: hands messages between the app and CameraVideo
(() => {
  const host = window.chrome.webview;
  const cam = CameraVideo.create(document.getElementById("v"), document.getElementById("c"), m => host.postMessage(m));
  host.addEventListener("message", e => cam.message(e.data));
  host.postMessage({ ready: true });
})();
