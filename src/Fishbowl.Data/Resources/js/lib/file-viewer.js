/**
 * fb.fileViewer — a file of a workspace's Files in a window over the desktop:
 * a PDF in the browser's own viewer (a frame on the inline content URL —
 * same origin, unsandboxed, so Chrome's viewer runs with print and
 * download), pictures, media and text in the kit's <sac-quick-look>,
 * anything else as its info card with Download. A window, not a tab:
 * installed, a new tab is an app window in window-controls-overlay mode
 * (manifest.webmanifest), which the PDF viewer can't be moved by and whose
 * window buttons cover its toolbar. A browser without an inline PDF viewer
 * (navigator.pdfViewerEnabled false — a phone) gets the PDF in a tab.
 *
 *   fb.fileViewer.open({ files, path, entry? })
 *     files — fb.api.files.in(<workspace>); entry — its stat, when the
 *     caller has it. The same file again brings its window to the front.
 *   fb.fileViewer.open({ source: { url, type, name, size }, download?, actions? })
 *     anything else the page can fetch (a mail's picture or PDF): a PDF in
 *     the browser's viewer as above (url must serve it inline), the rest in
 *     the quick look; download — the URL its Download button saves
 *     (default: url); actions — more buttons ({ icon, label, onClick }, a
 *     mail's Save to Files) in the window's toolbar, over the picture or
 *     PDF (the quick look shows its own actions only on its info card).
 */
(function () {
    const fb = window.fb;
    const t = (key, fallback, vars) => fb.t(key, fallback, vars);
    const isPdf = (entry) => /pdf/i.test(entry?.mime || entry?.type || "") || /\.pdf$/i.test(entry?.name || "");
    const open = new Map();   // "<workspace>|<path>" → its window

    async function show({ files, path, entry, source, download, actions = [] }) {
        if (source) {
            const key = `url|${source.url}`;
            const existing = open.get(key);
            if (existing?.isConnected) { existing.bringToFront?.(); return existing; }
            const pdf = isPdf(source);
            if (pdf && navigator.pdfViewerEnabled === false) {
                window.open(source.url, "_blank", "noopener");
                return null;
            }
            return place(key, source.name, pdf, (win) => {
                bar(win, actions);
                if (pdf) frame(win, source.url, source.name);
                else look(win, source, download || source.url, source.name);
            });
        }
        entry = entry || await files.stat(path);
        path = entry.path || path;
        const key = `${files.workspace}|${path}`;
        const existing = open.get(key);
        if (existing?.isConnected) { existing.bringToFront?.(); return existing; }

        const pdf = isPdf(entry);
        if (pdf && navigator.pdfViewerEnabled === false) {
            window.open(files.contentUrl(path, { inline: true }), "_blank", "noopener");
            return null;
        }

        return place(key, entry.name, pdf, (win) => {
            if (pdf) frame(win, files.contentUrl(path, { inline: true }), entry.name);
            else {
                look(win, { url: files.contentUrl(path), type: entry.mime || entry.type || "", name: entry.name, size: entry.size },
                    files.contentUrl(path), entry.name);
            }
        });
    }

    /** A PDF in the browser's own viewer: a same-origin, unsandboxed frame on its inline URL. */
    function frame(win, url, name) {
        const f = document.createElement("iframe");
        f.src = url;
        f.title = name || "";
        win.appendChild(f);
    }

    /** An action as a kit button. */
    function button({ icon, label, onClick }) {
        const b = document.createElement("button");
        b.type = "button";
        b.className = "btn";
        b.innerHTML = `<sac-icon name="${icon || "plus"}"></sac-icon> <span></span>`;
        b.querySelector("span").textContent = label || "";
        b.addEventListener("click", () => onClick?.());
        return b;
    }

    /** The caller's actions: the window's toolbar slot (kit 2.27), outside the viewer. */
    function bar(win, actions) {
        if (!actions.length) return;
        const row = document.createElement("div");
        row.className = "toolbar wa-bar";
        row.slot = "toolbar";
        row.append(...actions.map(button));
        win.appendChild(row);
    }

    /** The kit's quick look on a source in the window, with Download in its actions. */
    function look(win, source, downloadUrl, name) {
        const view = document.createElement("sac-quick-look");
        const dl = document.createElement("a");
        dl.className = "btn";
        dl.slot = "actions";
        dl.href = downloadUrl;
        dl.download = name || "";
        dl.innerHTML = `<sac-icon name="download"></sac-icon> ${t("fb.files.download", "Download")}`;
        view.appendChild(dl);
        view.addEventListener("sac:dismiss", () => win.close());
        win.appendChild(view);
        view.source = source;
    }

    /** The window over the desktop, filled by `fill`, kept under `key`. */
    function place(key, title, pdf, fill) {
        const win = document.createElement("sac-window");
        win.className = "fb-file-viewer";
        win.classList.toggle("pdf", pdf);
        win.setAttribute("title", title);
        win.setAttribute("escape-closes", "");
        win.setAttribute("controls", "max close");
        win.setAttribute("width", "min(960px, 94vw)");
        win.setAttribute("height", "calc(100vh - 76px)");
        win.setAttribute("top", "60px");
        win.setAttribute("left", "max(3vw, calc(50vw - 480px))");
        fill(win);
        win.addEventListener("sac:close", () => { win.remove(); open.delete(key); }, { once: true });
        document.body.appendChild(win);
        open.set(key, win);
        requestAnimationFrame(() => win.open());
        return win;
    }

    fb.fileViewer = { open: show, isPdf };
})();
