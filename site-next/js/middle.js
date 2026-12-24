// Theme-synced WebApp screenshots and keyboard-accessible lightbox dialog.
(() => {
  "use strict";

  const root = document.documentElement;
  const mobileMq = window.matchMedia("(max-width: 640px)");
  const lightMq = window.matchMedia("(prefers-color-scheme: light)");
  const pictures = [...document.querySelectorAll(".shot-picture")];
  const dialog = document.getElementById("shotDialog");
  const dialogBody = document.getElementById("shotDialogBody");
  const dialogImg = document.getElementById("shotDialogImg");
  const dialogCaption = document.getElementById("shotDialogCaption");
  const dialogClose = document.getElementById("shotDialogClose");
  let lastTrigger = null;
  let lastWidth = window.innerWidth;

  function activeTheme() {
    const explicit = root.getAttribute("data-theme");
    if (explicit === "light" || explicit === "dark") return explicit;
    return lightMq.matches ? "light" : "dark";
  }

  function closeIfOpen() {
    if (dialog?.open) dialog.close();
  }

  function syncPictures() {
    const explicit = root.getAttribute("data-theme");
    const theme = activeTheme();
    const isMobile = mobileMq.matches;

    for (const pic of pictures) {
      const hasMobile = Boolean(pic.querySelector('source[data-bp="mobile"]'));
      for (const src of pic.querySelectorAll("source[data-bp][data-mode]")) {
        const bp = src.getAttribute("data-bp");
        const mode = src.getAttribute("data-mode");
        let nextMedia;
        if (explicit === "light" || explicit === "dark") {
          nextMedia = mode !== explicit ? "not all" : bp === "mobile" ? "(max-width: 640px)" : "all";
        } else if (bp === "mobile") {
          nextMedia = mode === "light" ? "(max-width: 640px) and (prefers-color-scheme: light)" : "(max-width: 640px)";
        } else {
          nextMedia = mode === "light" ? "(prefers-color-scheme: light)" : "not all";
        }
        if (src.getAttribute("media") !== nextMedia) src.setAttribute("media", nextMedia);
      }

      const img = pic.querySelector("img");
      if (!img) continue;
      const alt = isMobile && hasMobile ? img.getAttribute("data-mobile-alt") : img.getAttribute("data-desktop-alt");
      if (alt && img.alt !== alt) img.alt = alt;

      const trigger = pic.closest(".shot-trigger");
      const activeBp = isMobile && hasMobile ? "mobile" : "desktop";
      const activeSource = pic.querySelector(`source[data-bp="${activeBp}"][data-mode="${theme}"]`);
      const href = activeSource?.getAttribute("srcset") || img.getAttribute("src");
      if (trigger && href && trigger.getAttribute("href") !== href) trigger.setAttribute("href", href);
    }
  }

  new MutationObserver(() => {
    closeIfOpen();
    syncPictures();
  }).observe(root, { attributes: true, attributeFilter: ["data-theme"] });

  mobileMq.addEventListener("change", () => {
    closeIfOpen();
    syncPictures();
  });
  lightMq.addEventListener("change", () => {
    closeIfOpen();
    syncPictures();
  });
  window.addEventListener("resize", () => {
    if (window.innerWidth !== lastWidth) {
      lastWidth = window.innerWidth;
      closeIfOpen();
    }
  });
  if (root.hasAttribute("data-theme") || mobileMq.matches || lightMq.matches) syncPictures();

  if (!dialog || !dialogBody || !dialogImg || !dialogCaption || !dialogClose || typeof dialog.showModal !== "function") return;

  for (const trigger of document.querySelectorAll(".shot-trigger")) {
    trigger.addEventListener("click", (e) => {
      if (e.metaKey || e.ctrlKey || e.shiftKey || e.altKey || e.button !== 0) return;
      e.preventDefault();
      const card = trigger.closest(".shot-card");
      const img = trigger.querySelector("img");
      const caption = card?.querySelector("figcaption")?.textContent?.trim() || "";
      lastTrigger = trigger;
      dialogImg.src = img?.currentSrc || trigger.getAttribute("href") || "";
      dialogImg.alt = img?.alt || "";
      if (img?.naturalWidth && img?.naturalHeight) {
        dialogImg.width = img.naturalWidth;
        dialogImg.height = img.naturalHeight;
      }
      dialogCaption.textContent = caption;
      dialog.showModal();
      dialogBody.scrollTop = 0;
      dialogBody.scrollLeft = 0;
      dialogClose.focus();
    });
  }

  dialogClose.addEventListener("click", () => dialog.close());
  dialog.addEventListener("click", (e) => {
    if (e.target === dialog) dialog.close();
  });
  dialog.addEventListener("close", () => {
    const target = lastTrigger;
    lastTrigger = null;
    if (target && target.getBoundingClientRect().width > 0 && getComputedStyle(target).display !== "none") {
      target.focus();
    } else {
      document.querySelector("#webapp .shot-hero .shot-trigger")?.focus();
    }
  });
})();
