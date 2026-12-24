// Wires the theme switch and mobile navigation disclosure across all site-next pages.
// Theme follows prefers-color-scheme by default; choosing the system's own theme clears
// storage so the page returns to tracking the system automatically.
(() => {
  "use strict";

  // Progressive enhancement for the zero-JS <details class="nav-menu"> menu:
  // close on Escape (returning focus to summary), outside click, or focus leaving.
  const menu = document.querySelector("details.nav-menu");
  if (menu) {
    const summary = menu.querySelector("summary");
    document.addEventListener("keydown", (e) => {
      if (e.key === "Escape" && menu.open) {
        menu.open = false;
        summary?.focus();
      }
    });
    document.addEventListener("click", (e) => {
      if (menu.open && !menu.contains(e.target)) {
        menu.open = false;
      }
    });
    menu.addEventListener("focusout", (e) => {
      if (menu.open && !menu.contains(e.relatedTarget)) {
        menu.open = false;
      }
    });
  }

  const STORAGE_KEY = "nimbus-theme";
  const root = document.documentElement;
  const toggle = document.getElementById("themeToggle");
  const label = document.getElementById("themeLabel");
  const icon = document.getElementById("themeIcon");
  if (!toggle || !label || !icon) return;
  if (!window.CSS?.supports?.("color", "light-dark(black, white)")) return;

  const mediaLight = window.matchMedia("(prefers-color-scheme: light)");

  function systemTheme() {
    return mediaLight.matches ? "light" : "dark";
  }

  function currentTheme() {
    const explicit = root.getAttribute("data-theme");
    if (explicit === "light" || explicit === "dark") return explicit;
    return systemTheme();
  }

  function syncUi() {
    const isLight = currentTheme() === "light";
    label.textContent = isLight ? "Dark" : "Light";
    toggle.setAttribute("aria-label", isLight ? "Switch to dark theme" : "Switch to light theme");
    icon.innerHTML = isLight
      ? '<path d="M12.5 9.8A5 5 0 0 1 6.2 3.5a5.5 5.5 0 1 0 6.3 6.3Z" stroke="currentColor" stroke-width="1.5" stroke-linejoin="round"/>'
      : '<circle cx="8" cy="8" r="3" stroke="currentColor" stroke-width="1.5"/><path d="M8 1.5v1.8M8 12.7v1.8M1.5 8h1.8M12.7 8h1.8M3.4 3.4l1.3 1.3M11.3 11.3l1.3 1.3M3.4 12.6l1.3-1.3M11.3 4.7l1.3-1.3" stroke="currentColor" stroke-width="1.5" stroke-linecap="round"/>';
  }

  toggle.addEventListener("click", () => {
    const next = currentTheme() === "light" ? "dark" : "light";
    if (next === systemTheme()) {
      root.removeAttribute("data-theme");
      try {
        localStorage.removeItem(STORAGE_KEY);
      } catch {
        // Ignore storage errors in restricted environments.
      }
    } else {
      root.setAttribute("data-theme", next);
      try {
        localStorage.setItem(STORAGE_KEY, next);
      } catch {
        // Ignore storage errors in restricted environments.
      }
    }
    syncUi();
  });

  mediaLight.addEventListener("change", () => {
    if (!root.hasAttribute("data-theme")) syncUi();
  });

  toggle.hidden = false;
  syncUi();
})();
