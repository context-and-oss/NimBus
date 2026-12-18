import { StrictMode } from "react";
import { createRoot } from "react-dom/client";
import { BrowserRouter } from "react-router-dom";
import App from "./app";
import { isMonitorPath } from "lib/monitor-token";
import { prefetchEndpointStatusCounts } from "lib/endpoint-status-store";
import { prefetchAccess } from "hooks/use-access";
// Self-hosted variable fonts (woff2, font-display: swap) — two variable files
// cover every Manrope (200-800) and JetBrains Mono (100-800) weight in place of
// eight static per-weight font requests.
import "@fontsource-variable/manrope";
import "@fontsource-variable/jetbrains-mono";
import "./index.css";

window.__nimbusBooted = true;

// Kick off the critical shell + landing-page API calls before React mounts so
// network latency overlaps with initial render (never in dashboard-token Monitor
// mode, which may call only the monitor feed).
if (!isMonitorPath(window.location.pathname)) {
  prefetchEndpointStatusCounts();
  prefetchAccess();
}

const rootElement = document.getElementById("root");

if (!rootElement) {
  throw new Error("Root element not found");
}

const root = createRoot(rootElement);

const mountApp = () => {
  root.render(
    <StrictMode>
      <BrowserRouter>
        <App />
      </BrowserRouter>
    </StrictMode>,
  );
};

// Ensure any non-blocking app stylesheet has activated before React replaces
// the inline-styled boot shell, avoiding any flash of unstyled content.
const pendingStylesheets = Array.from(
  document.querySelectorAll<HTMLLinkElement>('link[data-nb-css="1"]'),
).filter((link) => {
  if (link.media === "all") return false;
  if (link.sheet) {
    link.media = "all";
    return false;
  }
  return true;
});

if (pendingStylesheets.length === 0) {
  mountApp();
} else {
  let mounted = false;
  const finish = () => {
    if (mounted) return;
    mounted = true;
    for (const link of pendingStylesheets) link.media = "all";
    mountApp();
  };
  let remaining = pendingStylesheets.length;
  const onDone = () => {
    remaining -= 1;
    if (remaining <= 0) finish();
  };
  for (const link of pendingStylesheets) {
    link.addEventListener("load", onDone, { once: true });
    link.addEventListener("error", onDone, { once: true });
  }
  window.setTimeout(finish, 2000);
}
