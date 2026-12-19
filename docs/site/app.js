document.documentElement.classList.add("js");

const menuButton = document.querySelector(".menu-toggle");
const navigation = document.querySelector("#site-nav");

function setMenuOpen(open) {
  menuButton.setAttribute("aria-expanded", String(open));
  menuButton.setAttribute("aria-label", open ? "Close navigation" : "Open navigation");
  navigation.classList.toggle("is-open", open);
}

menuButton.addEventListener("click", () => {
  setMenuOpen(menuButton.getAttribute("aria-expanded") !== "true");
});

navigation.addEventListener("click", (event) => {
  if (event.target.closest("a")) setMenuOpen(false);
});

document.addEventListener("keydown", (event) => {
  if (event.key === "Escape" && menuButton.getAttribute("aria-expanded") === "true") {
    setMenuOpen(false);
    menuButton.focus();
  }
});

document.addEventListener("click", (event) => {
  if (menuButton.getAttribute("aria-expanded") === "true" && !event.target.closest(".header-inner")) {
    setMenuOpen(false);
  }
});

const routeButtons = [...document.querySelectorAll("[data-route]")];
const routePanels = [...document.querySelectorAll("[data-route-panel]")];

function selectRoute(route) {
  routeButtons.forEach((button) => {
    button.setAttribute("aria-pressed", String(button.dataset.route === route));
  });
  routePanels.forEach((panel) => {
    panel.hidden = panel.dataset.routePanel !== route;
  });
}

routeButtons.forEach((button) => {
  button.addEventListener("click", () => selectRoute(button.dataset.route));
});
selectRoute("extension");

const copyStatus = document.querySelector("#copy-status");

async function copyText(value) {
  if (navigator.clipboard && window.isSecureContext) {
    try {
      await navigator.clipboard.writeText(value);
      return true;
    } catch (_) {
      // Local file pages may deny clipboard access. Use the selection fallback.
    }
  }

  const input = document.createElement("textarea");
  input.value = value;
  input.setAttribute("readonly", "");
  input.style.position = "fixed";
  input.style.opacity = "0";
  document.body.appendChild(input);
  input.select();
  let copied = false;
  try {
    copied = document.execCommand("copy");
  } catch (_) {
    copied = false;
  }
  input.remove();
  return copied;
}

document.querySelectorAll("[data-copy]").forEach((button) => {
  button.addEventListener("click", async () => {
    const source = document.getElementById(button.dataset.copy);
    const copied = await copyText(source.textContent.trim());
    if (!copied) {
      const selection = window.getSelection();
      const range = document.createRange();
      range.selectNodeContents(source);
      selection.removeAllRanges();
      selection.addRange(range);
    }
    const original = "Copy";
    button.textContent = copied ? "Copied" : "Selected";
    copyStatus.textContent = copied ? "Command copied to clipboard." : "Command selected. Press Control and C to copy it.";
    clearTimeout(button.resetTimer);
    button.resetTimer = setTimeout(() => { button.textContent = original; }, 2600);
  });
});
