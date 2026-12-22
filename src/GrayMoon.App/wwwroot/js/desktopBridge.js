// GrayMoon Desktop WebView2 bridge for correlated native commands (e.g. InstallHostPrerequisites, InstallWorker).
// Feature-detected: window.chrome.webview only exists inside the real GrayMoon Desktop host.
(function () {
  'use strict';

  var pending = Object.create(null);
  var listening = false;

  function isAvailable() {
    return !!(window.chrome && window.chrome.webview && typeof window.chrome.webview.postMessage === 'function');
  }

  function ensureListener() {
    if (listening || !isAvailable()) return;
    listening = true;
    window.chrome.webview.addEventListener('message', onNativeMessage);
  }

  function onNativeMessage(event) {
    var data = event && event.data;
    if (!data || data.type !== 'nativeCommandResult' || !data.id) return;

    var entry = pending[data.id];
    if (!entry) return;
    delete pending[data.id];

    if (entry.method === 'OnMcpTokenVariableResult') {
      try {
        entry.dotNetRef.invokeMethodAsync(
          'OnMcpTokenVariableResult',
          data.id,
          !!data.success,
          data.message || null,
          data.mcpClients || null);
      } catch (e) {
        // Circuit-scoped callback target may already be disposed (tab closed).
      }
      return;
    }

    if (entry.method === 'OnAgentIntegrationResult') {
      try {
        entry.dotNetRef.invokeMethodAsync(
          'OnAgentIntegrationResult',
          data.id,
          !!data.success,
          data.message || null,
          data.agentIntegration || null);
      } catch (e) {
        // Circuit-scoped callback target may already be disposed (tab closed).
      }
      return;
    }

    if (entry.method === 'OnSignInStartupResult') {
      try {
        entry.dotNetRef.invokeMethodAsync(
          'OnSignInStartupResult',
          data.id,
          !!data.success,
          data.message || null,
          data.signInStartup || null);
      } catch (e) {
        // Circuit-scoped callback target may already be disposed (tab closed).
      }
      return;
    }

    try {
      entry.dotNetRef.invokeMethodAsync(
        'OnNativeCommandResult',
        data.id,
        !!data.success,
        !!data.cancelled,
        data.message || null,
        data.failedPrerequisiteIds || []);
    } catch (e) {
      // Circuit-scoped callback target may already be disposed (tab closed).
    }
  }

  function postCommand(command, payload, id) {
    if (!isAvailable()) return false;
    ensureListener();
    window.chrome.webview.postMessage({
      command: command,
      version: 1,
      id: id || null,
      payload: payload || {}
    });
    return true;
  }

  // method: the [JSInvokable] that receives the reply. Omitted: OnNativeCommandResult (install and restart).
  // 'OnSignInStartupResult' receives (id, success, message, signInStartup).
  // 'OnMcpTokenVariableResult' receives (id, success, message, mcpClients).
  // 'OnAgentIntegrationResult' receives (id, success, message, agentIntegration).
  function registerPending(id, dotNetRef, method) {
    if (!id || !dotNetRef) return;
    ensureListener();
    pending[id] = { dotNetRef: dotNetRef, method: method || null };
  }

  function unregisterPending(id) {
    if (!id) return;
    delete pending[id];
  }

  function disposeAll(dotNetRef) {
    if (!dotNetRef) return;
    Object.keys(pending).forEach(function (id) {
      if (pending[id] && pending[id].dotNetRef === dotNetRef)
        delete pending[id];
    });
  }

  window.graymoonDesktopBridge = {
    isAvailable: isAvailable,
    postCommand: postCommand,
    registerPending: registerPending,
    unregisterPending: unregisterPending,
    disposeAll: disposeAll
  };
})();
