const header = document.querySelector("[data-header]");

const syncHeader = () => header?.classList.toggle("scrolled", window.scrollY > 24);
syncHeader();
window.addEventListener("scroll", syncHeader, { passive: true });

document.querySelectorAll(".step > button").forEach((button) => {
    const initialOpen = button.closest(".step").classList.contains("active");
    button.setAttribute("aria-expanded", String(initialOpen));
    document.getElementById(button.getAttribute("aria-controls")).hidden = !initialOpen;
    button.addEventListener("click", () => {
        const step = button.closest(".step");
        const panel = document.getElementById(button.getAttribute("aria-controls"));
        const willOpen = !step.classList.contains("active");

        document.querySelectorAll(".step").forEach((candidate) => {
            candidate.classList.remove("active");
            const candidateButton = candidate.querySelector("button");
            const candidatePanel = document.getElementById(candidateButton.getAttribute("aria-controls"));
            candidateButton.setAttribute("aria-expanded", "false");
            candidatePanel.hidden = true;
        });

        if (willOpen) {
            step.classList.add("active");
            button.setAttribute("aria-expanded", "true");
            panel.hidden = false;
        }
    });
});

const topoTabs = [...document.querySelectorAll("[data-topo-tab]")];
const topoPanels = [...document.querySelectorAll("[data-topo-panel]")];

const activateTopologyTab = (mode) => {
    topoTabs.forEach((tab) => {
        const isActive = tab.dataset.topoTab === mode;
        tab.classList.toggle("active", isActive);
        tab.setAttribute("aria-selected", String(isActive));
        tab.setAttribute("tabindex", isActive ? "0" : "-1");
    });
    topoPanels.forEach((panel) => {
        const isActive = panel.dataset.topoPanel === mode;
        panel.hidden = !isActive;
        panel.classList.toggle("active", isActive);
    });
};

topoTabs.forEach((tab, index) => {
    tab.addEventListener("click", () => activateTopologyTab(tab.dataset.topoTab));
    tab.addEventListener("keydown", (event) => {
        if (event.key !== "ArrowRight" && event.key !== "ArrowLeft") return;
        event.preventDefault();
        const nextIndex = event.key === "ArrowRight"
            ? (index + 1) % topoTabs.length
            : (index - 1 + topoTabs.length) % topoTabs.length;
        topoTabs[nextIndex].focus();
        activateTopologyTab(topoTabs[nextIndex].dataset.topoTab);
    });
});

document.querySelectorAll("[data-copy], [data-copy-target]").forEach((button) => {
    button.addEventListener("click", async () => {
        const text = button.dataset.copyTarget
            ? document.getElementById(button.dataset.copyTarget)?.textContent?.trim() ?? ""
            : button.dataset.copy ?? "";
        if (!text) return;
        try {
            await navigator.clipboard.writeText(text);
            const previous = button.textContent;
            button.textContent = document.documentElement.lang === "en" ? "Copied" : "已复制";
            window.setTimeout(() => (button.textContent = previous), 1600);
        } catch {
            button.textContent = document.documentElement.lang === "en" ? "Copy manually" : "请手动复制";
        }
    });
});

// Preserve bookmarks from the former single-page site.
const legacyRoutes = { '#guide': 'guides/', '#docs': 'docs/', '#updates': 'releases/' };
if (document.body.dataset.page === 'home' && legacyRoutes[location.hash]) {
    location.replace(new URL(legacyRoutes[location.hash], location.href));
}
