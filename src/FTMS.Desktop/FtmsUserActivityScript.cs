namespace FTMS.Desktop;

internal static class FtmsUserActivityScript
{
    internal const string Value = """
        (() => {
          if (window.__ftmsCompanionActivityInstalled) return;
          window.__ftmsCompanionActivityInstalled = true;
          let lastSent = 0;
          const report = () => {
            const now = Date.now();
            window.__ftmsCompanionLastInputAt = now;
            try { if (window.top && window.top !== window) window.top.__ftmsCompanionLastInputAt = now; } catch { }
            if (now - lastSent < 300) return;
            lastSent = now;
            window.chrome?.webview?.postMessage('ftms-user-activity');
          };
          for (const eventName of ['pointerdown', 'keydown', 'input', 'compositionstart', 'compositionupdate', 'compositionend', 'touchstart', 'wheel', 'scroll'])
            document.addEventListener(eventName, report, { capture: true, passive: true });
          window.addEventListener('focus', report);
        })();
        """;
}
