// Runs synchronously in <head> before paint so JS-only controls reserve space (CLS = 0)
// and a remembered theme never flashes.
document.documentElement.setAttribute("data-js", "1");
try {
  var saved = localStorage.getItem("nimbus-theme");
  if (saved === "light" || saved === "dark") {
    document.documentElement.setAttribute("data-theme", saved);
  }
} catch {
  // Storage may be unavailable; CSS prefers-color-scheme decides.
}
