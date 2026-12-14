(() => {
    // Narrow screens show a field and its values together. Keep the original
    // headers for assistive technology, print and the scrollable fallback.
    for (const table of document.querySelectorAll(".article-body table")) {
        const headers = table.tHead?.rows[0]?.cells;
        if (!headers || (headers.length < 3 && !table.querySelector("td:first-child code"))) continue;
        if (table.querySelector("[rowspan], [colspan]")) continue;
        const labels = Array.from(headers, cell => cell.textContent.trim());
        for (const cell of table.querySelectorAll("tbody td:not(:first-child)")) {
            cell.dataset.label = labels[cell.cellIndex] ?? "";
        }
        table.classList.add("field-table");
    }

    // The diagram and the guide links are native Folio navigation, even without JS.
    const home = document.querySelector(".home-content");
    if (!home) return;

    function icon(path) {
        const ns = "http://www.w3.org/2000/svg";
        const svg = document.createElementNS(ns, "svg");
        svg.setAttribute("viewBox", "0 0 24 24");
        svg.setAttribute("aria-hidden", "true");
        svg.classList.add("guide-icon");
        const shape = document.createElementNS(ns, "path");
        shape.setAttribute("d", path);
        svg.append(shape);
        return svg;
    }

    const intro = home.querySelector(".hero-content");
    const start = intro?.querySelector(".hero-cta");
    const platform = home.querySelector(".profile-desc");
    const tools = home.querySelector(".profile nav");
    tools?.setAttribute("aria-label", "工具参数");
    const download = tools?.querySelector('a[href$="/releases/latest"]');
    if (start && download && platform) {
        const actions = document.createElement("div");
        actions.className = "start-links";
        download.prepend(icon("M12 3v12m-5-5 5 5 5-5M4 15v4a2 2 0 0 0 2 2h12a2 2 0 0 0 2-2v-4"));
        actions.append(start, download);
        intro.prepend(platform);
        intro.append(actions);
    }

    // These undated pages are sorted by URL in Folio. Keep tab order and
    // visual order together, leaving any new guides at the end.
    const guides = [
        ["README.html", "M13 3 4 14h7l-1 7 10-12h-8z"],
        ["docs/usage.html", "M12 6q-4-3-10-1v14q6-2 10 1 4-3 10-1V5q-6-2-10 1v14"],
        ["docs/configuration.html", "M4 7h3m5 0h8M4 17h8m5 0h3M7 7a2.5 2.5 0 1 0 5 0 2.5 2.5 0 1 0-5 0m5 10a2.5 2.5 0 1 0 5 0 2.5 2.5 0 1 0-5 0"],
        ["docs/windows.html", "M3 5l18-2v18L3 19zM3 12h18M11 5v14"],
        ["docs/linux.html", "M5 4h14q2 0 2 2v12q0 2-2 2H5q-2 0-2-2V6q0-2 2-2zM7 9l3 3-3 3m6 0h4"],
        ["docs/cloudflare.html", "M7 19a5 5 0 0 1-1-9.9 6.5 6.5 0 0 1 12.6 1.5A4.2 4.2 0 0 1 18 19Z"],
        ["docs/security.html", "M12 2 3.5 5.5v5q0 7 8.5 11.5 8.5-4.5 8.5-11.5v-5zM8 12l3 3 5-6"],
        ["docs/troubleshooting.html", "M18 10.5a7.5 7.5 0 1 1-15 0 7.5 7.5 0 1 1 15 0ZM16 16l5 5M10.5 7v4m0 3v.1"],
        ["tests/README.html", "M8 5H5v16h14V5h-3M8 3h8v4H8zM9 14l2 2 4-5"],
    ];
    const list = home.querySelector(".article-list");
    if (!list) return;
    const cards = new Map();
    for (const link of list.querySelectorAll("h3 a")) {
        const path = link.getAttribute("href").replace(/^(\.\.?\/)+/, "");
        cards.set(path, link.closest("li"));
    }
    const ordered = document.createDocumentFragment();
    for (const [path, drawing] of guides) {
        const card = cards.get(path);
        if (!card) continue;
        card.querySelector("h3").prepend(icon(drawing));
        ordered.append(card);
    }
    list.prepend(ordered);
})();
