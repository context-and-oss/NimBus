// Runs synchronously in <head> before paint so a remembered theme never flashes.
try {
  var saved = localStorage.getItem("nimbus-theme");
  if (saved === "light" || saved === "dark") {
    document.documentElement.setAttribute("data-theme", saved);
  }
} catch {
  // Storage may be unavailable; CSS prefers-color-scheme decides.
}
