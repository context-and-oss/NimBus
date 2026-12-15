// A local illustration of per-session replay. No messages leave this page.
const panel = document.querySelector("#recovery .console");
const action = panel.querySelector("button");
const statusLine = panel.querySelector('[role="status"]');
// Only the blocked account's list replays. The other account is already done.
const states = [...panel.querySelector("ol").querySelectorAll("strong")];
const initialStates = states.map(state => state.textContent);
const initialMessage = statusLine.textContent;
const initialAction = action.textContent;

action.hidden = false;
action.addEventListener("click", async () => {
  if (action.getAttribute("aria-disabled") === "true") return;
  if (panel.classList.contains("recovered")) {
    panel.classList.remove("recovered");
    states.forEach((state, index) => {
      state.textContent = initialStates[index];
      state.classList.remove("complete");
    });
    action.textContent = initialAction;
    statusLine.textContent = initialMessage;
    return;
  }

  // Keep keyboard focus on the same button during replay.
  action.setAttribute("aria-disabled", "true");
  action.textContent = "Replaying…";
  statusLine.textContent = "Creating the customer before applying the updates.";
  for (const state of states) {
    if (!matchMedia("(prefers-reduced-motion: reduce)").matches) {
      await new Promise(resolve => setTimeout(resolve, 600));
    }
    state.textContent = "Completed";
    state.classList.add("complete");
  }
  panel.classList.add("recovered");
  statusLine.textContent = "Customer created. Both updates applied in order.";
  action.textContent = "Reset example";
  action.removeAttribute("aria-disabled");
});
