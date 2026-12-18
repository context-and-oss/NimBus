(function () {
  try {
    var cssLinks = document.querySelectorAll('link[data-nb-css="1"]');
    for (var i = 0; i < cssLinks.length; i++) {
      (function (link) {
        var activate = function () {
          link.media = "all";
        };
        if (link.sheet) {
          activate();
        } else {
          link.addEventListener("load", activate, { once: true });
          link.addEventListener("error", activate, { once: true });
        }
      })(cssLinks[i]);
    }

    if (window.__nimbusBooted || typeof fetch !== "function") return;
    // The full-screen Monitor has no sidebar. A wall opened with a dashboard
    // token in the URL fragment must never issue cookie-authenticated requests.
    var path = location.pathname.toLowerCase().replace(/\/+$/, "");
    if (path === "/monitor") return;

    var store = {};
    var start = function (key, url) {
      var p = fetch(url, {
        credentials: "include",
        headers: { Accept: "application/json" },
      })
        .then(function (res) {
          if (!res.ok) throw new Error("HTTP " + res.status);
          return res.json();
        })
        .then(function (data) {
          // A consumer may already have taken the in-flight promise.
          if (store[key] === p) store[key + "Data"] = data;
          return data;
        });
      // Avoid unhandled rejection warnings if a route never reads a prefetched key.
      p.catch(function () {});
      store[key] = p;
    };

    // Every sidebar needs the counts. Start the slowest request first.
    start("statusCount", "/api/v1/endpoint/status/count");
    start("access", "/api/v1/access-control/me");
    if (path === "" || path === "/endpoints") {
      start("firing", "/api/v1/alert-rules/firing");
    }

    window.__nimbusPrefetch = store;
  } catch (_) {
    // Ignore prefetch errors; normal app code falls back to standard fetch.
  }
})();
