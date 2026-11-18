/**
 * <fb-photos-view>  (mounted at #/photos, personal and space)
 *
 * The Photos app (spec docs/superpowers/specs/2026-10-30-photos-design.md):
 * every photo and video under the workspace's Photos/ folder as one
 * timeline, by month, newest first — on the kit's <sac-split>: the library,
 * the favourites and the albums on the left, the grid on the right.
 *
 * The grid is the app's own code (the kit has no grid that scrolls tens of
 * thousands of pictures): only the months near the view are fetched and
 * only the cells on screen exist; the scroll height comes from the months'
 * counts, so the scrollbar is the whole library from the first paint.
 *
 *   click            opens the viewer (a maximised window: the large
 *                    preview, ←/→ walk the timeline, i the info)
 *   Ctrl/⌘+click     marks; Shift+click marks a range; a long press opens
 *                    the cell's menu, whose Select starts marking
 *   keys             ←/→/↑/↓, PgUp/PgDn, Home/End move the cursor (Shift
 *                    marks), Enter or Space opens, F favourites, Delete asks
 *                    and sends the files to the trash, Ctrl/⌘+A marks the
 *                    loaded ones, Esc lets go, +/− zoom
 *
 * Marked photos get Favourite, Add to album, Remove from the album and
 * Delete in the bar. Upload: "+" or a drop on the grid (writers); the
 * server files each by the day it was taken. A space Reader looks only.
 * Light DOM: the kit's tokens and classes apply; CSS scoped with the tag.
 */
(function () {
    const GAP = 2;
    const HEAD = 48;                       // a month's heading
    const ZOOM = [84, 120, 172, 248];      // a cell's target edge, px
    const KEEP = 1.5;                      // viewports kept above and below
    const ACCEPT = "image/*,video/*,.heic,.heif,.avif,.dng,.cr2,.cr3,.nef,.arw,.orf,.rw2,.raf,.mov,.m4v";

    const clamp = (v, lo, hi) => Math.max(lo, Math.min(hi, v));
    const esc = (s) => String(s ?? "").replace(/[&<>"']/g, (c) => ({ "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;", "'": "&#39;" }[c]));

    /** The camera's own clock as a Date the browser formats as local time. */
    function wallClock(photo) {
        const utc = Date.parse(photo.takenAt);
        const wall = new Date(utc + (photo.offset ?? 0) * 60000);
        return new Date(wall.getTime() + wall.getTimezoneOffset() * 60000);
    }

    // A town in the UI's language (GeoNames' German name where it differs)
    // and its country as the browser names it.
    const uiLang = () => window.sac?.lang?.get?.() || "en";
    function placeName(p) { return (uiLang() === "de" && p?.nameDe) || p?.name || ""; }
    function countryName(cc) {
        try { return new Intl.DisplayNames([uiLang()], { type: "region" }).of(cc) || cc; } catch { return cc || ""; }
    }

    function duration(seconds) {
        if (!seconds && seconds !== 0) return "";
        const s = Math.round(seconds);
        const h = Math.floor(s / 3600), m = Math.floor((s % 3600) / 60), r = s % 60;
        return h ? `${h}:${String(m).padStart(2, "0")}:${String(r).padStart(2, "0")}` : `${m}:${String(r).padStart(2, "0")}`;
    }

    class FbPhotosView extends HTMLElement {
        constructor() {
            super();
            this.view = { kind: "library", album: null };
            this.months = [];            // [{ month, count }]
            this.data = new Map();       // month → photos[] (loaded)
            this.loading = new Map();    // month → Promise
            this.blocks = [];
            this.total = 0;
            this.albums = [];
            this.marks = new Set();      // photo ids
            this.cursor = -1;            // global index
            this.anchor = -1;
            this.nodes = new Map();      // key → element
            this._raf = 0;
        }

        t(key, fallback, vars) { return fb.t(`fb.photos.${key}`, fallback, vars); }

        async connectedCallback() {
            this.api = fb.api.photos.in(fb.api.workspace());
            this.files = fb.api.files.in(this.api.workspace);
            try { this.zoom = clamp(Number(localStorage.getItem("fb.photos.zoom") ?? 1), 0, ZOOM.length - 1); }
            catch { this.zoom = 1; }
            if (!Number.isFinite(this.zoom)) this.zoom = 1;
            this.render();
            this.writable = await fb.access.canWrite();
            if (!this.isConnected) return;
            this.toggleAttribute("readonly", !this.writable);
            this._menu = sac.contextMenu(this.canvas, {
                targets: ".pv-cell[data-id]",
                items: (cell) => this._cellItems(cell),
            });
            const albumItems = (el) => this.writable ? [
                { id: "rename", label: this.t("album-rename", "Rename…"), icon: "pencil", onClick: () => this.renameAlbum(el.dataset.album) },
                ...(this.albums.find((a) => a.id === el.dataset.album)?.coverChosen
                    ? [{ id: "cover-reset", label: this.t("cover-reset", "Newest photo as cover"), icon: "image", onClick: () => this.setCover(el.dataset.album, null) }]
                    : []),
                "-",
                { id: "delete", label: this.t("album-delete", "Delete album…"), icon: "trash", danger: true, onClick: () => this.deleteAlbum(el.dataset.album) },
            ] : null;
            this._albumMenu = sac.contextMenu(this.querySelector("#pv-albums"), { targets: ".pv-row[data-album]", items: albumItems });
            this._cardMenu = sac.contextMenu(this.querySelector("#pv-cards"), { targets: ".pv-card[data-album]", items: albumItems });
            this._resize = new ResizeObserver(() => this.relayout());
            this._resize.observe(this.scroller);
            await Promise.all([this.loadAlbums(), this.loadPlaces(), this.reload()]);
            this.loadDupes();
            if (!this.isConnected) return;
            this.paintToolbar();
            this._statusTimer = setInterval(() => this.checkStatus(), 10000);
            this.checkStatus();
            this._onIntent = () => {
                const it = fb.desktop?.takeIntent("photos");
                if (it?.action === "create" && this.writable) this.pick();
            };
            window.addEventListener("fb:intent", this._onIntent);
            this._onIntent();
        }

        disconnectedCallback() {
            if (this._onIntent) window.removeEventListener("fb:intent", this._onIntent);
            clearInterval(this._statusTimer);
            clearTimeout(this._searchTimer);
            cancelAnimationFrame(this._raf);
            this._resize?.disconnect();
            this._menu?.destroy();
            this._albumMenu?.destroy();
            this._cardMenu?.destroy();
            this._viewer?.close?.();
            if (window.fb?.toolbar) fb.toolbar.clear();
        }

        // ───────────────────────────── markup ─────────────────────────────

        render() {
            const t = (k, f) => this.t(k, f);
            this.innerHTML = `
                <style>
                    fb-photos-view {
                        display: block;
                        height: calc(100vh - 50px);
                        height: calc(100dvh - 50px - env(safe-area-inset-top, 0px));
                        background: var(--bg);
                    }
                    fb-photos-view [hidden] { display: none !important; }
                    fb-photos-view .pv-side { height: 100%; background: var(--panel); display: flex; flex-direction: column; }
                    fb-photos-view .pv-sections { padding: 12px 12px 4px; display: grid; gap: 2px; }
                    fb-photos-view .pv-search { padding: 12px 12px 0; }
                    fb-photos-view .pv-search input { width: 100%; box-sizing: border-box; }
                    fb-photos-view .pv-head { display: flex; align-items: center; gap: 2px; padding: 14px 12px 6px 24px; }
                    fb-photos-view .pv-head-title {
                        flex: 1; font-family: 'Outfit', sans-serif; font-weight: 700; font-size: 11px;
                        text-transform: uppercase; letter-spacing: 0.1em; color: var(--text-muted);
                    }
                    fb-photos-view .pv-head .icon-btn { color: var(--text-muted); }
                    fb-photos-view .pv-albums { flex: 1; min-height: 0; overflow-y: auto; padding: 2px 12px 12px; display: grid; align-content: start; gap: 2px; }
                    fb-photos-view .pv-row {
                        display: flex; align-items: center; gap: 10px; width: 100%;
                        padding: 8px 12px; border: 1px solid transparent; border-radius: var(--radius-m);
                        background: none; color: var(--text); font: inherit; text-align: left; cursor: pointer;
                    }
                    fb-photos-view .pv-row:hover { background: var(--hover); }
                    fb-photos-view .pv-row.selected { background: var(--accent-tint); border-color: color-mix(in srgb, var(--accent) 28%, transparent); }
                    fb-photos-view .pv-row sac-icon { color: var(--text-muted); flex: none; }
                    fb-photos-view .pv-row.selected sac-icon { color: var(--accent); }
                    fb-photos-view .pv-row-name { flex: 1; min-width: 0; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
                    fb-photos-view .pv-row-count { color: var(--text-muted); font-size: 0.8125rem; font-variant-numeric: tabular-nums; }
                    fb-photos-view .pv-albums-empty { color: var(--text-muted); font-size: 0.8125rem; padding: 4px 12px; }
                    fb-photos-view .pv-cover {
                        flex: none; width: 28px; height: 28px; border-radius: var(--radius-s); object-fit: cover;
                        background: var(--field); display: grid; place-items: center; overflow: hidden;
                    }
                    fb-photos-view .pv-row .pv-cover { margin: -4px 0; }
                    fb-photos-view .pv-head-link {
                        flex: 1; display: flex; padding: 0; border: 0; background: none; cursor: pointer; text-align: left;
                    }
                    fb-photos-view .pv-head-link:hover .pv-head-title, fb-photos-view .pv-head-link.selected .pv-head-title { color: var(--text); }
                    fb-photos-view .pv-head-link:focus-visible { outline: 2px solid var(--accent); outline-offset: 2px; border-radius: var(--radius-s); }
                    /* The albums overview: a card per album with its cover. */
                    fb-photos-view .pv-cards {
                        flex: 1; min-height: 0; overflow-y: auto; padding: 8px 24px 24px;
                        display: grid; grid-template-columns: repeat(auto-fill, minmax(168px, 1fr)); gap: 20px 16px; align-content: start;
                    }
                    fb-photos-view .pv-card {
                        display: flex; flex-direction: column; gap: 8px; padding: 0; border: 0; background: none;
                        color: var(--text); font: inherit; text-align: left; cursor: pointer; min-width: 0;
                    }
                    fb-photos-view .pv-card-cover {
                        aspect-ratio: 1; width: 100%; border-radius: var(--radius-l); overflow: hidden; background: var(--field);
                        display: grid; place-items: center; color: var(--text-muted); --icon-size: 32px;
                        transition: transform 160ms ease, box-shadow 160ms ease;
                    }
                    fb-photos-view .pv-card-cover img { width: 100%; height: 100%; object-fit: cover; display: block; }
                    fb-photos-view .pv-card:hover .pv-card-cover { transform: translateY(-2px); box-shadow: 0 6px 18px rgba(0,0,0,.25); }
                    fb-photos-view .pv-card:focus-visible { outline: none; }
                    fb-photos-view .pv-card:focus-visible .pv-card-cover { outline: 2px solid var(--accent); outline-offset: 2px; }
                    fb-photos-view .pv-card-name { font-weight: 600; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
                    fb-photos-view .pv-card-count { color: var(--text-muted); font-size: 0.8125rem; margin-top: -6px; }
                    fb-photos-view .pv-card.new .pv-card-cover { border: 1px dashed var(--border); background: none; }
                    @media (prefers-reduced-motion: reduce) { fb-photos-view .pv-card-cover { transition: none; } }
                    @media (max-width: 768px) { fb-photos-view .pv-cards { padding: 8px 12px 16px; grid-template-columns: repeat(auto-fill, minmax(140px, 1fr)); } }
                    /* Duplicates: a group a section, its photos side by side,
                       the one kept marked; the group's actions under it. */
                    fb-photos-view .pv-dupes { flex: 1; min-height: 0; overflow-y: auto; padding: 4px 24px 24px; display: grid; gap: 28px; align-content: start; }
                    fb-photos-view .pv-dupe-head { display: flex; align-items: baseline; gap: 10px; margin-bottom: 10px; }
                    fb-photos-view .pv-dupe-head strong { font-size: 0.95rem; }
                    fb-photos-view .pv-dupe-head span { color: var(--text-muted); font-size: 0.8125rem; }
                    fb-photos-view .pv-dupe-row { display: grid; grid-template-columns: repeat(auto-fill, minmax(180px, 1fr)); gap: 12px; }
                    fb-photos-view .pv-twin {
                        position: relative; display: flex; flex-direction: column; gap: 6px; padding: 6px; text-align: left;
                        border: 1px solid var(--border); border-radius: var(--radius-l); background: none; color: var(--text); font: inherit; cursor: pointer;
                    }
                    fb-photos-view .pv-twin:hover { background: var(--hover); }
                    fb-photos-view .pv-twin.keep { border-color: var(--accent); box-shadow: 0 0 0 1px var(--accent) inset; }
                    fb-photos-view .pv-twin:focus-visible { outline: 2px solid var(--accent); outline-offset: 2px; }
                    fb-photos-view .pv-twin-pic { aspect-ratio: 4 / 3; border-radius: var(--radius-m); overflow: hidden; background: var(--field); display: grid; place-items: center; }
                    fb-photos-view .pv-twin-pic img { width: 100%; height: 100%; object-fit: cover; display: block; }
                    fb-photos-view .pv-twin-meta { font-size: 0.8125rem; display: grid; gap: 2px; min-width: 0; }
                    fb-photos-view .pv-twin-meta .path { color: var(--text-muted); overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
                    fb-photos-view .pv-twin-keep {
                        position: absolute; top: 12px; left: 12px; display: none; align-items: center; gap: 4px;
                        padding: 2px 8px 2px 4px; border-radius: var(--radius-m); background: var(--accent); color: #fff;
                        font-size: 0.75rem; font-weight: 600; --icon-size: 13px;
                    }
                    fb-photos-view .pv-twin.keep .pv-twin-keep { display: inline-flex; }
                    fb-photos-view .pv-dupe-actions { display: flex; flex-wrap: wrap; gap: 8px; margin-top: 10px; }
                    @media (max-width: 768px) { fb-photos-view .pv-dupes { padding: 4px 12px 16px; } fb-photos-view .pv-dupe-row { grid-template-columns: repeat(2, minmax(0, 1fr)); } }

                    fb-photos-view .pv-main { position: relative; height: 100%; display: flex; flex-direction: column; min-width: 0; }
                    fb-photos-view .pv-bar { display: flex; align-items: center; gap: 8px; padding: 12px 16px 8px 24px; min-height: 56px; box-sizing: border-box; }
                    fb-photos-view .pv-titles { flex: 1; min-width: 0; }
                    fb-photos-view .pv-title { margin: 0; font-size: 1.25rem; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
                    fb-photos-view .pv-sub { color: var(--text-muted); font-size: 0.8125rem; white-space: nowrap; overflow: hidden; text-overflow: ellipsis; }
                    fb-photos-view .pv-tools, fb-photos-view .pv-marktools { display: flex; align-items: center; gap: 2px; flex: none; }
                    fb-photos-view .pv-marked-count { font-weight: 600; margin-right: 6px; white-space: nowrap; }
                    fb-photos-view sac-progress { margin: 0 24px 6px; }

                    fb-photos-view .pv-scrollwrap { position: relative; flex: 1; min-height: 0; display: flex; }
                    fb-photos-view .pv-scroller { flex: 1; min-height: 0; overflow-y: auto; overflow-x: hidden; position: relative; }
                    /* The years rail stands in for the scrollbar. */
                    fb-photos-view .pv-scroller.railed { scrollbar-width: none; }
                    fb-photos-view .pv-scroller.railed::-webkit-scrollbar { display: none; }
                    fb-photos-view .pv-rail {
                        position: absolute; top: 0; right: 0; bottom: 0; width: 52px; z-index: 2;
                        touch-action: none; user-select: none; cursor: ns-resize;
                    }
                    fb-photos-view .pv-rail-year {
                        position: absolute; right: 12px; transform: translateY(-50%);
                        font-size: 11px; font-weight: 600; color: var(--text-muted); font-variant-numeric: tabular-nums;
                        pointer-events: none; transition: color 120ms;
                    }
                    fb-photos-view .pv-rail:hover .pv-rail-year, fb-photos-view .pv-rail.dragging .pv-rail-year { color: var(--text); }
                    fb-photos-view .pv-rail-thumb {
                        position: absolute; right: 3px; width: 4px; height: 24px; margin-top: -12px;
                        border-radius: var(--radius-s); background: var(--text-muted); opacity: 0.55; pointer-events: none;
                    }
                    fb-photos-view .pv-rail.dragging .pv-rail-thumb { background: var(--accent); opacity: 1; }
                    fb-photos-view .pv-rail-line {
                        position: absolute; left: 0; right: 0; height: 1px; background: var(--accent); opacity: 0; pointer-events: none;
                    }
                    fb-photos-view .pv-rail-bubble {
                        position: absolute; right: 58px; transform: translateY(-50%);
                        padding: 4px 10px; border: 1px solid var(--border); border-radius: var(--radius-m);
                        background: var(--panel); color: var(--text); font-size: 0.8125rem; font-weight: 600; white-space: nowrap;
                        box-shadow: 0 4px 14px rgba(0,0,0,.25); pointer-events: none; opacity: 0; transition: opacity 120ms;
                    }
                    fb-photos-view .pv-rail.show .pv-rail-bubble, fb-photos-view .pv-rail.show .pv-rail-line { opacity: 1; }
                    @media (hover: none) { fb-photos-view .pv-rail-year { display: none; } fb-photos-view .pv-rail { width: 36px; } }
                    fb-photos-view .pv-scroller:focus { outline: none; }
                    fb-photos-view .pv-scroller:focus-visible .pv-cell.cursor { outline: 2px solid var(--accent); outline-offset: -2px; }
                    fb-photos-view .pv-canvas { position: relative; width: 100%; }
                    fb-photos-view .pv-month {
                        position: absolute; left: 0; right: 0; height: ${HEAD}px; box-sizing: border-box;
                        padding: 18px 24px 0; font-weight: 700; font-size: 0.95rem;
                    }
                    fb-photos-view .pv-month-count { color: var(--text-muted); font-weight: 400; font-size: 0.8125rem; margin-left: 8px; }
                    fb-photos-view .pv-cell {
                        position: absolute; box-sizing: border-box; overflow: hidden; cursor: pointer;
                        background: var(--field); border-radius: var(--radius-s);
                        display: grid; place-items: center; color: var(--text-muted);
                    }
                    fb-photos-view .pv-cell img { position: absolute; inset: 0; width: 100%; height: 100%; object-fit: cover; display: block; }
                    fb-photos-view .pv-cell.cursor { outline: 2px solid color-mix(in srgb, var(--accent) 70%, transparent); outline-offset: -2px; }
                    fb-photos-view .pv-cell.marked::after {
                        content: ""; position: absolute; inset: 0;
                        box-shadow: inset 0 0 0 3px var(--accent); background: color-mix(in srgb, var(--accent) 18%, transparent);
                    }
                    fb-photos-view .pv-badge {
                        position: absolute; z-index: 1; display: flex; align-items: center; gap: 4px;
                        color: #fff; font-size: 0.75rem; font-weight: 600; text-shadow: 0 1px 2px rgba(0,0,0,.6);
                        --icon-size: 14px;
                    }
                    fb-photos-view .pv-badge.br { right: 6px; bottom: 4px; }
                    fb-photos-view .pv-badge.bl { left: 6px; bottom: 4px; }
                    fb-photos-view .pv-badge.tl { left: 6px; top: 5px; }
                    fb-photos-view .pv-badge.tr { right: 5px; top: 5px; }
                    fb-photos-view .pv-check {
                        width: 20px; height: 20px; border-radius: 50%; display: grid; place-items: center;
                        background: var(--accent); color: #fff; --icon-size: 13px;
                    }
                    fb-photos-view .pv-empty { margin: auto; max-width: 460px; text-align: center; }
                    fb-photos-view[readonly] .pv-write { display: none !important; }
                    @media (max-width: 768px) {
                        fb-photos-view .pv-bar { padding: 10px 8px 6px 12px; }
                        fb-photos-view .pv-month { padding: 16px 12px 0; }
                    }
                </style>
                <sac-split id="pv-split" collapse show="end" position="${this._splitPosition()}" min-start="200px" min-end="360px"
                           aria-label="${t("resize", "Resize the albums list")}">
                    <aside class="pv-side" slot="start">
                        <div class="pv-search">
                            <input type="search" id="pv-search" autocomplete="off" spellcheck="false"
                                   placeholder="${t("search", "Search: Lisbon, July 2019, Canon…")}" aria-label="${t("search-label", "Search photos")}">
                        </div>
                        <nav class="pv-sections" aria-label="${t("sections", "Library")}">
                            <button type="button" class="pv-row" data-view="library">
                                <sac-icon name="image"></sac-icon><span class="pv-row-name">${t("library", "Library")}</span><span class="pv-row-count" id="pv-count-library"></span>
                            </button>
                            <button type="button" class="pv-row" data-view="favorites">
                                <sac-icon name="fb-heart"></sac-icon><span class="pv-row-name">${t("favorites", "Favourites")}</span>
                            </button>
                            <button type="button" class="pv-row" data-view="onthisday">
                                <sac-icon name="clock"></sac-icon><span class="pv-row-name">${t("on-this-day", "On this day")}</span>
                            </button>
                            <button type="button" class="pv-row" data-view="duplicates">
                                <sac-icon name="copy"></sac-icon><span class="pv-row-name">${t("duplicates", "Duplicates")}</span><span class="pv-row-count" id="pv-count-dupes"></span>
                            </button>
                            <button type="button" class="pv-row" data-view="places">
                                <sac-icon name="globe"></sac-icon><span class="pv-row-name">${t("places", "Places")}</span><span class="pv-row-count" id="pv-count-places"></span>
                            </button>
                        </nav>
                        <div class="pv-head">
                            <button type="button" class="pv-head-link" id="pv-albums-link" data-view="albums"
                                    title="${t("all-albums", "All albums")}"><span class="pv-head-title">${t("albums", "Albums")}</span></button>
                            <button type="button" class="icon-btn pv-write" id="pv-new-album" title="${t("new-album", "New album")}" aria-label="${t("new-album", "New album")}"><sac-icon name="plus"></sac-icon></button>
                        </div>
                        <div class="pv-albums fb-scroll-fade" id="pv-albums"></div>
                    </aside>
                    <main class="pv-main" slot="end">
                        <div class="pv-bar">
                            <div class="pv-titles">
                                <h2 class="pv-title" id="pv-title"></h2>
                                <div class="pv-sub" id="pv-sub"></div>
                            </div>
                            <div class="pv-marktools" id="pv-marktools" hidden>
                                <span class="pv-marked-count" id="pv-marked-count"></span>
                                <button type="button" class="icon-btn tool" id="pv-mark-show" title="${t("slideshow", "Slideshow")}" aria-label="${t("slideshow", "Slideshow")}"><sac-icon name="play"></sac-icon></button>
                                <button type="button" class="icon-btn tool" id="pv-mark-download" title="${t("download-zip", "Download as ZIP")}" aria-label="${t("download-zip", "Download as ZIP")}"><sac-icon name="download"></sac-icon></button>
                                <button type="button" class="icon-btn tool pv-write" id="pv-mark-fav" title="${t("favorite", "Favourite")}" aria-label="${t("favorite", "Favourite")}"><sac-icon name="fb-heart"></sac-icon></button>
                                <sac-menu id="pv-mark-album" class="pv-write">
                                    <button slot="trigger" type="button" class="icon-btn tool" title="${t("add-to-album", "Add to album")}" aria-label="${t("add-to-album", "Add to album")}"><sac-icon name="fb-album"></sac-icon></button>
                                </sac-menu>
                                <button type="button" class="icon-btn tool pv-write" id="pv-mark-unalbum" hidden title="${t("remove-from-album", "Remove from this album")}" aria-label="${t("remove-from-album", "Remove from this album")}"><sac-icon name="close"></sac-icon></button>
                                <button type="button" class="icon-btn tool danger pv-write" id="pv-mark-delete" title="${t("delete", "Delete")}" aria-label="${t("delete", "Delete")}"><sac-icon name="trash"></sac-icon></button>
                                <button type="button" class="icon-btn tool" id="pv-mark-clear" title="${t("clear-marks", "Clear selection")}" aria-label="${t("clear-marks", "Clear selection")}"><sac-icon name="check"></sac-icon></button>
                            </div>
                            <div class="pv-tools" id="pv-tools">
                                <button type="button" class="icon-btn tool" id="pv-zoom-out" title="${t("zoom-out", "Smaller")}" aria-label="${t("zoom-out", "Smaller")}"><sac-icon name="zoom-out"></sac-icon></button>
                                <button type="button" class="icon-btn tool" id="pv-zoom-in" title="${t("zoom-in", "Larger")}" aria-label="${t("zoom-in", "Larger")}"><sac-icon name="zoom-in"></sac-icon></button>
                                <button type="button" class="icon-btn tool" id="pv-show" title="${t("slideshow", "Slideshow")}" aria-label="${t("slideshow", "Slideshow")}"><sac-icon name="play"></sac-icon></button>
                                <button type="button" class="icon-btn tool pv-write" id="pv-add" title="${t("add", "Add photos")}" aria-label="${t("add", "Add photos")}"><sac-icon name="plus"></sac-icon></button>
                                <button type="button" class="btn pv-write" id="pv-dupes-all" hidden><sac-icon name="check"></sac-icon> ${t("dupes-all", "Keep the best of each…")}</button>
                            </div>
                        </div>
                        <sac-progress id="pv-progress" hidden></sac-progress>
                        <div class="pv-cards" id="pv-cards" hidden></div>
                        <div class="pv-dupes" id="pv-dupes" hidden></div>
                        <div class="pv-scrollwrap" id="pv-scrollwrap">
                            <div class="pv-scroller fb-scroll-fade" id="pv-scroller" tabindex="0" role="grid" aria-label="${t("grid", "Photos")}">
                                <div class="pv-canvas" id="pv-canvas"></div>
                            </div>
                            <div class="pv-rail" id="pv-rail" hidden aria-hidden="true">
                                <div class="pv-rail-marks"></div>
                                <div class="pv-rail-thumb"></div>
                                <div class="pv-rail-line"></div>
                                <div class="pv-rail-bubble"></div>
                            </div>
                        </div>
                        <div class="empty-state pv-empty" id="pv-empty" hidden></div>
                        <input type="file" id="pv-file" multiple accept="${ACCEPT}" hidden>
                        <sac-drop-zone overlay multiple accept="${ACCEPT}" id="pv-drop" class="pv-write"
                                       label="${t("drop", "Drop photos and videos to add them")}" hint=""></sac-drop-zone>
                    </main>
                </sac-split>`;

            this.scroller = this.querySelector("#pv-scroller");
            this.canvas = this.querySelector("#pv-canvas");
            this.split = this.querySelector("#pv-split");

            for (const row of this.querySelectorAll(".pv-sections [data-view]"))
                row.addEventListener("click", () => this.show({ kind: row.dataset.view, album: null }));
            this.querySelector("#pv-albums").addEventListener("click", (e) => {
                const row = e.target.closest(".pv-row[data-album]");
                if (row) this.show({ kind: "album", album: row.dataset.album });
            });
            this.querySelector("#pv-new-album").addEventListener("click", () => this.newAlbum());
            this.querySelector("#pv-dupes").addEventListener("click", (e) => this.onDupeClick(e));
            this.querySelector("#pv-dupes-all").addEventListener("click", () => this.resolveAllDupes());
            // The search narrows as you type; empty, the library again.
            const search = this.querySelector("#pv-search");
            search.addEventListener("input", () => {
                clearTimeout(this._searchTimer);
                this._searchTimer = setTimeout(() => {
                    const q = search.value.trim();
                    if (q) this.show({ kind: "search", album: null, q }, { keepFocus: true });
                    else if (this.view.kind === "search") this.show({ kind: "library", album: null }, { keepFocus: true });
                }, 300);
            });
            search.addEventListener("keydown", (e) => {
                if (e.key === "ArrowDown" || e.key === "Enter") { e.preventDefault(); this.scroller.focus({ preventScroll: true }); if (this.cursor < 0 && this.total) { this.cursor = 0; this.paint(); } }
                if (e.key === "Escape" && search.value) { e.preventDefault(); e.stopPropagation(); search.value = ""; search.dispatchEvent(new Event("input")); }
            });
            this.querySelector("#pv-albums-link").addEventListener("click", () => this.show({ kind: "albums", album: null }));
            this.querySelector("#pv-cards").addEventListener("click", (e) => {
                const card = e.target.closest(".pv-card");
                if (!card) return;
                if (card.classList.contains("new")) this.newAlbum();
                else if (card.dataset.place) this.show({ kind: "place", album: null, place: card.dataset.place });
                else this.show({ kind: "album", album: card.dataset.album });
            });
            this.split.addEventListener("sac:resize", (e) => {
                try { localStorage.setItem("fb.photos.split", e.detail.position); } catch { /* storage off */ }
            });

            this.scroller.addEventListener("scroll", () => { this.schedule(); this.paintRailThumb(); }, { passive: true });
            this.rail = this.querySelector("#pv-rail");
            this.wireRail();
            this.scroller.addEventListener("keydown", (e) => this.onKey(e));
            this.canvas.addEventListener("click", (e) => this.onCellClick(e));

            this.querySelector("#pv-zoom-in").addEventListener("click", () => this.setZoom(this.zoom + 1));
            this.querySelector("#pv-zoom-out").addEventListener("click", () => this.setZoom(this.zoom - 1));
            this.querySelector("#pv-add").addEventListener("click", () => this.pick());
            const input = this.querySelector("#pv-file");
            input.addEventListener("change", () => { const f = [...input.files]; input.value = ""; this.upload(f); });
            this.querySelector("#pv-drop").addEventListener("sac:files", (e) => this.upload(e.detail?.files || e.detail || []));

            this.querySelector("#pv-mark-fav").addEventListener("click", () => this.favoriteMarked());
            this.querySelector("#pv-show").addEventListener("click", () => this.slideshow(Math.max(0, this.cursor)));
            this.querySelector("#pv-mark-show").addEventListener("click", () => this.slideshow(0, [...this.marks]));
            this.querySelector("#pv-mark-download").addEventListener("click", () => this.downloadZip([...this.marks]));
            this.querySelector("#pv-mark-delete").addEventListener("click", () => this.trash([...this.marks]));
            this.querySelector("#pv-mark-clear").addEventListener("click", () => this.clearMarks());
            this.querySelector("#pv-mark-unalbum").addEventListener("click", () => this.removeFromAlbum([...this.marks]));
            this.querySelector("#pv-mark-album").addEventListener("sac:select", (e) => this.onAlbumPick(e, [...this.marks]));
            this.paintSections();
            this.paintBar();
        }

        _splitPosition() {
            try { const v = localStorage.getItem("fb.photos.split"); return v && v.endsWith("%") ? v : "22%"; } catch { return "22%"; }
        }

        paintToolbar() {
            // The pane's own bar holds the actions; the nav toolbar stays free.
            fb.toolbar?.clear?.();
        }

        // ───────────────────────────── sections ─────────────────────────────

        async loadAlbums() {
            try { this.albums = (await this.api.albums.list()).albums || []; }
            catch (err) { console.error("[fb-photos-view] albums failed:", err); this.albums = []; }
            if (this.view.kind === "album" && !this.albums.some((a) => a.id === this.view.album))
                this.view = { kind: "library", album: null };
            this.paintSections();
            this.paintAlbumMenu();
        }

        paintSections() {
            for (const row of this.querySelectorAll(".pv-sections [data-view]")) {
                const on = this.view.kind === row.dataset.view || (row.dataset.view === "places" && this.view.kind === "place");
                row.classList.toggle("selected", on);
                row.setAttribute("aria-current", on ? "page" : "false");
            }
            const list = this.querySelector("#pv-albums");
            if (!list) return;
            list.innerHTML = this.albums.length === 0
                ? `<div class="pv-albums-empty">${esc(this.t("no-albums", "No albums yet"))}</div>`
                : this.albums.map((a) => `
                    <button type="button" class="pv-row${this.view.album === a.id ? " selected" : ""}" data-album="${esc(a.id)}"
                            aria-current="${this.view.album === a.id ? "page" : "false"}">
                        ${this.coverHtml(a, "pv-cover")}<span class="pv-row-name">${esc(a.name)}</span><span class="pv-row-count">${a.count}</span>
                    </button>`).join("");
            const link = this.querySelector("#pv-albums-link");
            link?.classList.toggle("selected", this.view.kind === "albums");
            link?.setAttribute("aria-current", this.view.kind === "albums" ? "page" : "false");
            if (this.view.kind === "albums" || this.view.kind === "places") this.paintCards();
            const dupesCount = this.querySelector("#pv-count-dupes");
            if (dupesCount) dupesCount.textContent = this.dupes?.length ? String(this.dupes.length) : "";
            const placesCount = this.querySelector("#pv-count-places");
            if (placesCount) placesCount.textContent = this.places?.length ? String(this.places.length) : "";
        }

        // ───────────────────────────── download, slideshow ─────────────────────────────

        /** The originals of `ids` as one ZIP, through a short-lived link. */
        async downloadZip(ids) {
            if (!ids.length) return;
            try {
                const { url } = await this.api.zip(ids);
                const a = document.createElement("a");
                a.href = url;
                a.download = "";
                document.body.appendChild(a);
                a.click();
                a.remove();
                sac.toast?.(ids.length === 1 ? this.t("zip-1", "Downloading 1 photo…") : this.t("zip-n", "Downloading {n} photos as a ZIP…", { n: ids.length }));
            } catch (err) { sac.toast?.(fb.errors.text(err, this.t("failed", "That didn't work.")), { kind: "error" }); }
        }

        /**
         * The photos full screen, one after another: the view's from `start`,
         * or the marked ones. Videos are passed over (a Live Photo shows its
         * still). ←/→ walk, Space pauses, Escape (or ×) ends; the controls
         * show while the mouse moves. Without motion wanted, no crossfade.
         */
        async slideshow(start = 0, ids = null) {
            const marked = ids ? ids.map((id) => this.photoById(id)).filter(Boolean) : null;
            const total = marked ? marked.length : this.total;
            if (!total) return;
            const at = async (k) => (marked ? marked[k] : this.at(k) ?? await this.fetchAt(k));
            const STEP = 5000;
            if (!document.getElementById("fb-photos-show-css")) {
                const style = document.createElement("style");
                style.id = "fb-photos-show-css";
                style.textContent = `
                    .pv-show { position: fixed; inset: 0; z-index: 2000; background: black; outline: none; cursor: none; }
                    .pv-show.awake { cursor: default; }
                    .pv-show img { position: absolute; inset: 0; width: 100%; height: 100%; object-fit: contain; opacity: 0; transition: opacity 900ms ease; }
                    .pv-show img.on { opacity: 1; }
                    .pv-show-caption {
                        position: absolute; left: 24px; bottom: 22px; color: white; font-size: 0.9rem; opacity: 0.8;
                        text-shadow: 0 1px 3px rgba(0,0,0,.7); pointer-events: none;
                    }
                    .pv-show-bar {
                        position: absolute; left: 50%; bottom: 18px; transform: translateX(-50%); display: flex; gap: 6px;
                        padding: 6px; border-radius: var(--radius-l); background: color-mix(in srgb, var(--panel) 80%, transparent);
                        opacity: 0; transition: opacity 200ms ease; pointer-events: none;
                    }
                    .pv-show.awake .pv-show-bar { opacity: 1; pointer-events: auto; }
                    @media (prefers-reduced-motion: reduce) { .pv-show img, .pv-show-bar { transition: none; } }`;
                document.head.appendChild(style);
            }
            const show = document.createElement("div");
            show.className = "pv-show";
            show.tabIndex = -1;
            show.setAttribute("role", "dialog");
            show.setAttribute("aria-label", this.t("slideshow", "Slideshow"));
            show.innerHTML = `<img alt=""><img alt=""><div class="pv-show-caption"></div>
                <div class="pv-show-bar">
                    <button type="button" class="icon-btn tool" data-act="prev" aria-label="${esc(this.t("previous", "Previous"))}"><sac-icon name="chevron-left"></sac-icon></button>
                    <button type="button" class="icon-btn tool" data-act="pause" aria-label="${esc(this.t("pause", "Pause"))}"><sac-icon name="pause"></sac-icon></button>
                    <button type="button" class="icon-btn tool" data-act="next" aria-label="${esc(this.t("next", "Next"))}"><sac-icon name="chevron-right"></sac-icon></button>
                    <button type="button" class="icon-btn tool" data-act="close" aria-label="${esc(this.t("end-slideshow", "End the slideshow"))}"><sac-icon name="close"></sac-icon></button>
                </div>`;
            document.body.appendChild(show);
            const [imgA, imgB] = show.querySelectorAll("img");
            const caption = show.querySelector(".pv-show-caption");
            const pauseBtn = show.querySelector('[data-act="pause"]');
            let k = clamp(start, 0, total - 1), front = imgA, paused = false, timer = 0, sleepTimer = 0, done = false;

            const seek = async (from, dir) => {
                for (let n = 0, i = from; n < total; n++, i = (i + dir + total) % total) {
                    const p = await at(i);
                    if (p && p.kind !== "video" && p.preview) return { i, p };
                }
                return null;
            };
            const paint = async (dir = 1) => {
                const found = await seek(k, dir);
                if (!found || done) return;
                k = found.i;
                const url = this.api.previewUrl(found.p, "l");
                const back = front === imgA ? imgB : imgA;
                await new Promise((r) => { back.onload = back.onerror = r; back.src = url; });
                if (done) return;
                back.classList.add("on");
                front.classList.remove("on");
                front = back;
                caption.textContent = fb.format.dateTime(wallClock(found.p));
                const nxt = await at((k + 1) % total);   // the next one ahead
                if (nxt?.preview && nxt.kind !== "video") new Image().src = this.api.previewUrl(nxt, "l");
                schedule();
            };
            const schedule = () => { clearTimeout(timer); if (!paused) timer = setTimeout(() => { k = (k + 1) % total; paint(1); }, STEP); };
            const wake = () => {
                show.classList.add("awake");
                clearTimeout(sleepTimer);
                sleepTimer = setTimeout(() => show.classList.remove("awake"), 2500);
            };
            const setPaused = (p) => {
                paused = p;
                pauseBtn.querySelector("sac-icon").setAttribute("name", paused ? "play" : "pause");
                pauseBtn.setAttribute("aria-label", paused ? this.t("play", "Play") : this.t("pause", "Pause"));
                if (paused) clearTimeout(timer); else schedule();
            };
            const end = () => {
                if (done) return;
                done = true;
                clearTimeout(timer);
                clearTimeout(sleepTimer);
                document.removeEventListener("fullscreenchange", onFull);
                if (document.fullscreenElement === show) document.exitFullscreen?.().catch(() => {});
                show.remove();
                this.scroller?.focus({ preventScroll: true });
            };
            show.addEventListener("click", (e) => {
                const act = e.target.closest("[data-act]")?.dataset.act;
                if (act === "close") end();
                else if (act === "pause") setPaused(!paused);
                else if (act === "next") { k = (k + 1) % total; paint(1); }
                else if (act === "prev") { k = (k - 1 + total) % total; paint(-1); }
                wake();
            });
            show.addEventListener("mousemove", wake);
            show.addEventListener("keydown", (e) => {
                if (e.key === "Escape") { e.preventDefault(); end(); }
                else if (e.key === " ") { e.preventDefault(); setPaused(!paused); wake(); }
                else if (e.key === "ArrowRight") { e.preventDefault(); k = (k + 1) % total; paint(1); }
                else if (e.key === "ArrowLeft") { e.preventDefault(); k = (k - 1 + total) % total; paint(-1); }
            });
            // Leaving full screen (the browser's own Escape) ends it too.
            const onFull = () => { if (!document.fullscreenElement && !done && show.dataset.full) end(); };
            document.addEventListener("fullscreenchange", onFull);
            try { await show.requestFullscreen?.(); show.dataset.full = "1"; } catch { /* a window will do */ }
            show.focus();
            wake();
            paint(1);
            return show;
        }

        // ───────────────────────────── duplicates ─────────────────────────────

        async loadDupes() {
            try { this.dupes = (await this.api.duplicates.list()).groups || []; }
            catch (err) { console.error("[fb-photos-view] duplicates failed:", err); this.dupes = []; }
            // The one to keep: the server's choice until the person picks another.
            this._keep = new Map((this.dupes || []).map((g, i) => [i, this._keep?.get(i) ?? g.keep]));
            this.paintSections();
            if (this.view.kind === "duplicates") { this.paintDupes(); this.paintBar(); }
        }

        paintDupes() {
            const box = this.querySelector("#pv-dupes");
            if (!box) return;
            const groups = this.dupes || [];
            if (!groups.length) {
                box.innerHTML = `<div class="empty-state"><sac-icon name="copy"></sac-icon><h3>${esc(this.t("dupes-none", "No duplicates found"))}</h3>
                    <p>${esc(this.t("dupes-none-hint", "Copies of a file and pictures that look the same show here."))}</p></div>`;
                return;
            }
            const size = (p) => [p.width && p.height ? `${p.width} × ${p.height}` : "", p.size ? fb.format.bytes(p.size) : ""].filter(Boolean).join(" · ");
            box.innerHTML = groups.map((g, i) => {
                const keep = this._keep.get(i);
                const when = wallClock(g.photos[0]);
                return `<section class="pv-dupe" data-group="${i}">
                    <div class="pv-dupe-head">
                        <strong>${esc(g.exact ? this.t("dupes-exact", "The same file") : this.t("dupes-same", "The same picture"))}</strong>
                        <span>${esc(fb.format.dateTime(when))} · ${esc(g.photos.length === 2 ? this.t("dupes-two", "2 copies") : this.t("dupes-copies", "{n} copies", { n: g.photos.length }))}</span>
                    </div>
                    <div class="pv-dupe-row">${g.photos.map((p) => `
                        <button type="button" class="pv-twin${p.id === keep ? " keep" : ""}" data-id="${esc(p.id)}"
                                aria-pressed="${p.id === keep}" title="${esc(this.t("dupes-pick", "Keep this one"))}">
                            <span class="pv-twin-pic">${p.preview ? `<img alt="" loading="lazy" decoding="async" draggable="false" src="${esc(this.api.previewUrl(p, "s"))}">` : `<sac-icon name="image"></sac-icon>`}</span>
                            <span class="pv-twin-keep"><sac-icon name="check"></sac-icon>${esc(this.t("dupes-keep", "Keep"))}</span>
                            <span class="pv-twin-meta">
                                <span>${esc(size(p))}</span>
                                <span class="path" title="${esc(p.path)}">${esc(p.path.replace(/^Photos\//, ""))}</span>
                                ${p.favorite || p.albums ? `<span>${p.favorite ? "♥ " : ""}${p.albums ? esc(p.albums === 1 ? this.t("dupes-album-1", "in 1 album") : this.t("dupes-albums", "in {n} albums", { n: p.albums })) : ""}</span>` : ""}
                            </span>
                        </button>`).join("")}
                    </div>
                    ${this.writable ? `<div class="pv-dupe-actions">
                        <button type="button" class="btn primary" data-act="keep">${esc(this.t("dupes-keep-marked", "Keep the marked one, delete the others"))}</button>
                        <button type="button" class="btn" data-act="ignore">${esc(this.t("dupes-ignore", "Not duplicates"))}</button>
                    </div>` : ""}
                </section>`;
            }).join("");
        }

        async onDupeClick(e) {
            const section = e.target.closest(".pv-dupe");
            if (!section) return;
            const i = Number(section.dataset.group);
            const g = this.dupes?.[i];
            if (!g) return;
            const twin = e.target.closest(".pv-twin");
            if (twin && this.writable) {
                this._keep.set(i, twin.dataset.id);
                for (const b of section.querySelectorAll(".pv-twin")) {
                    const on = b.dataset.id === twin.dataset.id;
                    b.classList.toggle("keep", on);
                    b.setAttribute("aria-pressed", String(on));
                }
                return;
            }
            const act = e.target.closest("[data-act]")?.dataset.act;
            if (act === "keep") await this.resolveDupes([i]);
            if (act === "ignore") {
                try {
                    await this.api.duplicates.ignore(g.photos.map((p) => p.id));
                    sac.toast?.(this.t("dupes-ignored", "They won't be shown as duplicates again."));
                    this._keep = null;
                    await this.loadDupes();
                } catch (err) { sac.toast?.(fb.errors.text(err, this.t("failed", "That didn't work.")), { kind: "error" }); }
            }
        }

        /** Keeps the marked photo of each group in `indexes`; the others go
         *  to the Files trash, their favourite and albums to the one kept. */
        async resolveDupes(indexes) {
            let trashed = 0, failed = 0;
            for (const i of indexes) {
                const g = this.dupes?.[i];
                if (!g) continue;
                const keep = this._keep.get(i) ?? g.keep;
                try { trashed += (await this.api.duplicates.resolve(keep, g.photos.filter((p) => p.id !== keep).map((p) => p.id))).trashed || 0; }
                catch { failed++; }
            }
            sac.toast?.(failed ? this.t("failed", "That didn't work.")
                : trashed === 1 ? this.t("dupes-trashed-1", "1 photo moved to the trash.") : this.t("dupes-trashed", "{n} photos moved to the trash.", { n: trashed }),
                failed ? { kind: "error" } : undefined);
            this._keep = null;
            await this.loadDupes();
        }

        async resolveAllDupes() {
            const groups = this.dupes?.length ?? 0;
            if (!groups) return;
            const extra = this.dupes.reduce((n, g) => n + g.photos.length - 1, 0);
            const answer = await sac.dialog.confirm({
                title: this.t("dupes-all-title", "Keep the marked photo of every group?"),
                message: this.t("dupes-all-msg", "{n} photos go to the Files trash; their favourites and albums move to the one kept. Restored there, a photo comes back.", { n: extra }),
                buttons: [
                    { action: "cancel", label: fb.t("fb.common.cancel", "Cancel") },
                    { action: "ok", label: this.t("dupes-all-ok", "Delete {n}", { n: extra }), kind: "destructive" },
                ],
            });
            if (answer === "ok") await this.resolveDupes(this.dupes.map((_, i) => i));
        }

        async loadPlaces() {
            try { this.places = (await this.api.places()).places || []; }
            catch (err) { console.error("[fb-photos-view] places failed:", err); this.places = []; }
            this.paintSections();
            if (this.view.kind === "places" || this.view.kind === "place") this.paintBar();
        }

        coverHtml(album, cls) {
            const url = this.api.albums.coverUrl(album);
            return url
                ? `<img class="${cls}" alt="" loading="lazy" decoding="async" draggable="false" src="${esc(url)}">`
                : `<span class="${cls}"><sac-icon name="fb-album"></sac-icon></span>`;
        }

        /** The albums or places overview: a card each, its cover, name and size. */
        paintCards() {
            const cards = this.querySelector("#pv-cards");
            if (!cards) return;
            const n = (c) => c === 1 ? this.t("count-1", "1 item") : this.t("count", "{n} items", { n: fb.format.num(c) });
            const cover = (a, icon = "fb-album") => {
                const url = this.api.albums.coverUrl(a);
                return `<span class="pv-card-cover">${url
                    ? `<img alt="" loading="lazy" decoding="async" draggable="false" src="${esc(url)}">`
                    : `<sac-icon name="${icon}"></sac-icon>`}</span>`;
            };
            if (this.view.kind === "places") {
                const places = this.places || [];
                cards.innerHTML = places.length ? places.map((p) => `
                    <button type="button" class="pv-card" data-place="${esc(p.id)}">
                        ${cover(p, "globe")}
                        <span class="pv-card-name">${esc(placeName(p))}</span>
                        <span class="pv-card-count">${esc(countryName(p.country))} · ${esc(n(p.count))}</span>
                    </button>`).join("")
                    : `<p class="pv-albums-empty">${esc(this.t("no-places", "No photos with a place yet."))}</p>`;
                return;
            }
            cards.innerHTML = this.albums.map((a) => `
                <button type="button" class="pv-card" data-album="${esc(a.id)}">
                    ${cover(a)}
                    <span class="pv-card-name">${esc(a.name)}</span>
                    <span class="pv-card-count">${esc(n(a.count))}</span>
                </button>`).join("")
                + (this.writable ? `
                <button type="button" class="pv-card new">
                    <span class="pv-card-cover"><sac-icon name="plus"></sac-icon></span>
                    <span class="pv-card-name">${esc(this.t("new-album", "New album"))}</span>
                </button>` : "");
        }

        paintAlbumMenu() {
            const menu = this.querySelector("#pv-mark-album");
            if (!menu) return;
            for (const item of [...menu.querySelectorAll(":scope > button:not([slot])")]) item.remove();
            const add = (action, icon, label) => {
                const b = document.createElement("button");
                b.type = "button";
                b.dataset.action = action;
                b.innerHTML = `<sac-icon name="${icon}"></sac-icon> ${esc(label)}`;
                menu.appendChild(b);
            };
            for (const a of this.albums) add(`album:${a.id}`, "fb-album", a.name);
            add("new", "plus", this.t("new-album-with", "New album…"));
        }

        filter() {
            const v = this.view;
            return v.kind === "favorites" ? { favorites: true }
                : v.kind === "album" ? { album: v.album }
                : v.kind === "place" ? { place: v.place }
                : v.kind === "search" ? { q: v.q }
                : v.kind === "onthisday" ? { around: v.around, days: v.days, before: v.before } : {};
        }

        /** Today's day in earlier years: the day itself, else the week around it. */
        onThisDay() {
            const now = new Date();
            const pad = (n) => String(n).padStart(2, "0");
            return { kind: "onthisday", album: null, around: `${pad(now.getMonth() + 1)}-${pad(now.getDate())}`, days: 0, before: now.getFullYear() };
        }

        currentTitle() {
            if (this.view.kind === "favorites") return this.t("favorites", "Favourites");
            if (this.view.kind === "albums") return this.t("albums-title", "Albums");
            if (this.view.kind === "places") return this.t("places", "Places");
            if (this.view.kind === "search") return `“${this.view.q}”`;
            if (this.view.kind === "duplicates") return this.t("duplicates", "Duplicates");
            if (this.view.kind === "onthisday") return this.view.days ? this.t("this-week", "This week in earlier years") : this.t("on-this-day", "On this day");
            if (this.view.kind === "place") {
                const p = this.places?.find((x) => x.id === this.view.place);
                return p ? `${placeName(p)}, ${countryName(p.country)}` : this.t("place", "Place");
            }
            if (this.view.kind === "album") return this.albums.find((a) => a.id === this.view.album)?.name || this.t("album", "Album");
            return this.t("library", "Library");
        }

        async show(view, { keepFocus = false } = {}) {
            if (view.kind === "onthisday" && !view.around) view = this.onThisDay();
            if (view.kind !== "search") { const s = this.querySelector("#pv-search"); if (s && s.value) s.value = ""; }
            this.view = view;
            this.clearMarks(false);
            this.cursor = -1;
            this.scroller.scrollTop = 0;
            const overview = view.kind === "albums" || view.kind === "places";
            const dupes = view.kind === "duplicates";
            this.querySelector("#pv-cards").hidden = !overview;
            this.querySelector("#pv-dupes").hidden = !dupes;
            this.querySelector("#pv-scrollwrap").hidden = overview || dupes;
            if (dupes) {
                this.querySelector("#pv-empty").hidden = true;
                this.paintSections();
                if (this.split?.collapsed) this.split.show = "end";
                await this.loadDupes();
                this.paintBar();
                return;
            }
            this.paintSections();
            if (this.split?.collapsed) this.split.show = "end";
            if (overview) {
                this.querySelector("#pv-empty").hidden = true;
                if (view.kind === "places") await this.loadPlaces();
                this.paintBar();
                this.querySelector("#pv-cards .pv-card")?.focus({ preventScroll: true });
                return;
            }
            await this.reload();
            // Nothing on the day itself: the week around it.
            if (view.kind === "onthisday" && view.days === 0 && this.total === 0 && this.view === view) {
                this.view = { ...view, days: 3 };
                await this.reload();
            }
            if (!keepFocus) this.scroller.focus({ preventScroll: true });
        }

        // ───────────────────────────── data ─────────────────────────────

        async reload() {
            const f = this.filter();
            const key = JSON.stringify(f);
            this._key = key;
            let months = [];
            try { months = (await this.api.months(f)).months || []; }
            catch (err) { console.error("[fb-photos-view] months failed:", err); }
            if (this._key !== key) return;
            this.months = months;
            this.data.clear();
            this.loading.clear();
            for (const node of this.nodes.values()) node.remove();
            this.nodes.clear();
            if (this.view.kind === "library") {
                const el = this.querySelector("#pv-count-library");
                if (el) el.textContent = String(months.reduce((n, m) => n + m.count, 0));
            }
            this.relayout();
            this.paintBar();
        }

        loadMonth(month) {
            if (this.data.has(month)) return Promise.resolve(this.data.get(month));
            if (this.loading.has(month)) return this.loading.get(month);
            const key = this._key;
            const p = this.api.month(month, this.filter())
                .then((r) => {
                    if (this._key !== key) return [];
                    this.data.set(month, r.photos || []);
                    this.schedule();
                    return this.data.get(month);
                })
                .catch((err) => { console.error("[fb-photos-view] month failed:", err); return []; })
                .finally(() => this.loading.delete(month));
            this.loading.set(month, p);
            return p;
        }

        /** The photo at a global index, if its month is loaded. */
        at(index) {
            const b = this.blockOf(index);
            if (!b) return null;
            return this.data.get(b.month)?.[index - b.start] ?? null;
        }

        async fetchAt(index) {
            const b = this.blockOf(index);
            if (!b) return null;
            const list = await this.loadMonth(b.month);
            return list[index - b.start] ?? null;
        }

        indexOf(id) {
            for (const b of this.blocks) {
                const i = (this.data.get(b.month) || []).findIndex((p) => p.id === id);
                if (i >= 0) return b.start + i;
            }
            return -1;
        }

        blockOf(index) {
            if (index < 0 || index >= this.total) return null;
            let lo = 0, hi = this.blocks.length - 1;
            while (lo < hi) {
                const mid = (lo + hi + 1) >> 1;
                if (this.blocks[mid].start <= index) lo = mid; else hi = mid - 1;
            }
            return this.blocks[lo];
        }

        // ───────────────────────────── layout ─────────────────────────────

        relayout() {
            if (!this.scroller) return;
            const phone = window.matchMedia("(max-width: 768px)").matches;
            this.pad = phone ? 2 : 24;
            // Room on the right for the years rail once there is one (decided
            // by the height, so laid out twice at most).
            const railed = this.total > 0 && this._railed;
            this.padR = phone ? 2 : railed ? 56 : 24;
            const width = Math.max(0, this.scroller.clientWidth - this.pad - this.padR);
            const target = phone ? ZOOM[this.zoom] * 0.85 : ZOOM[this.zoom];
            this.cols = Math.max(1, Math.floor((width + GAP) / (target + GAP)));
            this.cell = this.cols > 0 ? (width - (this.cols - 1) * GAP) / this.cols : target;
            let y = 0, start = 0;
            this.blocks = this.months.map((m) => {
                const rows = Math.ceil(m.count / this.cols);
                const b = { month: m.month, count: m.count, top: y, start, rows };
                y += HEAD + rows * (this.cell + GAP);
                start += m.count;
                return b;
            });
            this.total = start;
            this.canvasHeight = Math.ceil(y + 24);
            this.canvas.style.height = `${this.canvasHeight}px`;
            const wantRail = this.total > 0 && this.canvasHeight > (this.scroller.clientHeight || 600) * 2.5;
            if (wantRail !== !!this._railed && !phone) { this._railed = wantRail; return this.relayout(); }
            this._railed = wantRail;
            for (const node of this.nodes.values()) node.remove();
            this.nodes.clear();
            const empty = this.querySelector("#pv-empty");
            const none = this.total === 0;
            empty.hidden = !none;
            this.scroller.hidden = none;
            if (none) this.paintEmpty(empty);
            this.paint();
            this.paintRail();
        }

        // ───────────────────────────── the years rail ─────────────────────────────
        // Beside the grid, in place of the scrollbar: the years where they
        // start, a thumb where the view is; a click or a drag goes there, and
        // a bubble says which month that is. A mouse's wheel and the keys
        // scroll the grid as before.

        railGeometry() {
            const h = this.rail.clientHeight || this.scroller.clientHeight || 1;
            const max = Math.max(1, (this.canvasHeight || 0) - this.scroller.clientHeight);
            return { h, max, inset: 10 };
        }

        railY(top) {
            const { h, max, inset } = this.railGeometry();
            return inset + clamp(top / max, 0, 1) * (h - 2 * inset);
        }

        railTop(y) {
            const { h, max, inset } = this.railGeometry();
            return clamp((y - inset) / Math.max(1, h - 2 * inset), 0, 1) * max;
        }

        monthAt(top) {
            let found = this.blocks[0];
            for (const b of this.blocks) { if (b.top <= top + HEAD) found = b; else break; }
            return found?.month;
        }

        monthLabel(month) {
            if (!month) return "";
            const [y, m] = month.split("-").map(Number);
            return fb.format.monthYear(new Date(y, m - 1, 1));
        }

        paintRail() {
            if (!this.rail) return;
            this.rail.hidden = !this._railed;
            this.scroller.classList.toggle("railed", !!this._railed);
            if (!this._railed) return;
            const years = new Set(this.blocks.map((b) => b.month.slice(0, 4)));
            const byMonth = years.size < 2;
            let prevKey = null, lastY = -Infinity;
            const marks = [];
            for (const b of this.blocks) {
                const key = byMonth ? b.month : b.month.slice(0, 4);
                if (key === prevKey) continue;
                prevKey = key;
                const y = this.railY(b.top);
                if (y - lastY < 18) continue;
                lastY = y;
                const text = byMonth ? fb.format.monthShort(new Date(Number(key.slice(0, 4)), Number(key.slice(5)) - 1, 1)) : key;
                marks.push(`<span class="pv-rail-year" style="top:${y}px">${esc(text)}</span>`);
            }
            this.rail.querySelector(".pv-rail-marks").innerHTML = marks.join("");
            this.paintRailThumb();
        }

        paintRailThumb() {
            if (!this._railed || !this.rail) return;
            this.rail.querySelector(".pv-rail-thumb").style.top = `${this.railY(this.scroller.scrollTop)}px`;
            if (this._railDrag) this.showRailBubble(this.railY(this.scroller.scrollTop));
        }

        showRailBubble(y) {
            const bubble = this.rail.querySelector(".pv-rail-bubble");
            bubble.textContent = this.monthLabel(this.monthAt(this.railTop(y)));
            const h = this.rail.clientHeight;
            bubble.style.top = `${clamp(y, 16, h - 16)}px`;
            this.rail.querySelector(".pv-rail-line").style.top = `${y}px`;
            this.rail.classList.add("show");
        }

        wireRail() {
            const rail = this.rail;
            const yOf = (e) => e.clientY - rail.getBoundingClientRect().top;
            const go = (e) => {
                this.scroller.scrollTop = this.railTop(yOf(e));
                this.schedule();
            };
            rail.addEventListener("pointerdown", (e) => {
                if (e.button !== 0) return;
                e.preventDefault();
                rail.setPointerCapture(e.pointerId);
                this._railDrag = true;
                rail.classList.add("dragging");
                go(e);
                this.showRailBubble(yOf(e));
            });
            rail.addEventListener("pointermove", (e) => {
                if (this._railDrag) { go(e); this.showRailBubble(clamp(yOf(e), 0, rail.clientHeight)); }
                else if (e.pointerType === "mouse") this.showRailBubble(yOf(e));
            });
            const end = (e) => {
                if (!this._railDrag) return;
                this._railDrag = false;
                rail.classList.remove("dragging");
                if (e.pointerType !== "mouse") rail.classList.remove("show");
                this.scroller.focus({ preventScroll: true });
            };
            rail.addEventListener("pointerup", end);
            rail.addEventListener("pointercancel", end);
            rail.addEventListener("pointerleave", () => { if (!this._railDrag) rail.classList.remove("show"); });
            // The wheel over the rail scrolls the grid, as over the grid itself.
            rail.addEventListener("wheel", (e) => { this.scroller.scrollTop += e.deltaY; }, { passive: true });
        }

        paintEmpty(el) {
            const writer = this.writable;
            if (this.view.kind === "library") {
                el.innerHTML = `
                    <sac-icon name="image"></sac-icon>
                    <h3>${esc(this.t("empty", "No photos yet"))}</h3>
                    <p>${esc(this.t("empty-hint", "Every photo and video in the Photos folder of Files shows here."))}</p>
                    ${writer ? `<button type="button" class="btn primary" id="pv-empty-add"><sac-icon name="plus"></sac-icon> ${esc(this.t("add", "Add photos"))}</button>` : ""}`;
                el.querySelector("#pv-empty-add")?.addEventListener("click", () => this.pick());
            } else {
                const k = this.view.kind;
                const [icon, text] = k === "favorites" ? ["fb-heart", this.t("empty-favorites", "No favourites yet")]
                    : k === "search" ? ["search", this.t("empty-search", "Nothing found for “{q}”.", { q: this.view.q })]
                    : k === "onthisday" ? ["clock", this.t("empty-on-this-day", "No photos from these days in earlier years.")]
                    : ["fb-album", this.t("empty-album", "This album is empty")];
                el.innerHTML = `<sac-icon name="${icon}"></sac-icon><h3>${esc(text)}</h3>`;
            }
        }

        schedule() {
            if (this._raf) return;
            this._raf = requestAnimationFrame(() => { this._raf = 0; this.paint(); });
        }

        paint() {
            if (!this.blocks.length) return;
            const top = this.scroller.scrollTop;
            const h = this.scroller.clientHeight || 600;
            const lo = top - h * KEEP, hi = top + h * (1 + KEEP);
            const step = this.cell + GAP;
            const want = new Set();

            for (const b of this.blocks) {
                const bottom = b.top + HEAD + b.rows * step;
                if (bottom < lo || b.top > hi) continue;
                const list = this.data.get(b.month);
                if (!list) this.loadMonth(b.month);

                const hk = `h:${b.month}`;
                want.add(hk);
                if (!this.nodes.has(hk)) {
                    const el = document.createElement("div");
                    el.className = "pv-month";
                    el.style.top = `${b.top}px`;
                    const [y, m] = b.month.split("-").map(Number);
                    // In "On this day" a section is a year: how long ago it is.
                    const ago = this.view.kind === "onthisday" ? new Date().getFullYear() - y : 0;
                    const label = ago > 0
                        ? `${y} · ${ago === 1 ? this.t("year-ago", "1 year ago") : this.t("years-ago", "{n} years ago", { n: ago })}`
                        : fb.format.monthYear(new Date(y, m - 1, 1));
                    el.innerHTML = `${esc(label)}<span class="pv-month-count">${b.count}</span>`;
                    this.canvas.appendChild(el);
                    this.nodes.set(hk, el);
                }

                const r0 = clamp(Math.floor((lo - b.top - HEAD) / step), 0, b.rows - 1);
                const r1 = clamp(Math.floor((hi - b.top - HEAD) / step), 0, b.rows - 1);
                for (let i = r0 * this.cols; i < Math.min(b.count, (r1 + 1) * this.cols); i++) {
                    const index = b.start + i;
                    const photo = list?.[i] ?? null;
                    const key = `c:${index}`;
                    want.add(key);
                    let el = this.nodes.get(key);
                    if (!el) {
                        el = document.createElement("div");
                        el.className = "pv-cell";
                        el.setAttribute("role", "gridcell");
                        el.dataset.index = String(index);
                        el.id = `pv-cell-${index}`;
                        this.canvas.appendChild(el);
                        this.nodes.set(key, el);
                    }
                    el.style.left = `${this.pad + (i % this.cols) * step}px`;
                    el.style.top = `${b.top + HEAD + Math.floor(i / this.cols) * step}px`;
                    el.style.width = el.style.height = `${this.cell}px`;
                    this.fill(el, photo);
                    el.classList.toggle("cursor", index === this.cursor);
                }
            }
            for (const [key, el] of this.nodes) if (!want.has(key)) { el.remove(); this.nodes.delete(key); }
            if (this.cursor >= 0) this.scroller.setAttribute("aria-activedescendant", `pv-cell-${this.cursor}`);
        }

        fill(el, photo) {
            const stamp = photo ? `${photo.id}|${photo.version}|${photo.favorite}|${this.marks.has(photo.id)}` : "";
            if (el.dataset.stamp === stamp) return;
            el.dataset.stamp = stamp;
            if (!photo) {
                el.removeAttribute("data-id");
                el.classList.remove("marked");
                el.innerHTML = "";
                el.removeAttribute("aria-label");
                return;
            }
            el.dataset.id = photo.id;
            const marked = this.marks.has(photo.id);
            el.classList.toggle("marked", marked);
            el.setAttribute("aria-selected", String(marked));
            const when = wallClock(photo);
            el.setAttribute("aria-label", `${photo.kind === "video" ? this.t("video", "Video") : this.t("photo", "Photo")}, ${fb.format.dateTime(when)}`);
            const img = photo.preview
                ? `<img alt="" loading="lazy" decoding="async" draggable="false" src="${esc(this.api.previewUrl(photo, "s"))}">`
                : `<sac-icon name="${photo.kind === "video" ? "film" : "image"}"></sac-icon>`;
            const badges = [
                photo.kind === "video" ? `<span class="pv-badge br"><sac-icon name="play"></sac-icon>${esc(duration(photo.duration))}</span>` : "",
                photo.kind === "live" ? `<span class="pv-badge tl" title="Live"><sac-icon name="fb-live"></sac-icon></span>` : "",
                photo.favorite ? `<span class="pv-badge bl"><sac-icon name="fb-heart-fill"></sac-icon></span>` : "",
                marked ? `<span class="pv-badge tr"><span class="pv-check"><sac-icon name="check"></sac-icon></span></span>` : "",
            ].join("");
            el.innerHTML = img + badges;
        }

        setZoom(z) {
            const next = clamp(z, 0, ZOOM.length - 1);
            if (next === this.zoom) return;
            // Keep the cursor's photo (else the top row) in view.
            const keep = this.cursor >= 0 ? this.cursor : this.firstVisible();
            this.zoom = next;
            try { localStorage.setItem("fb.photos.zoom", String(next)); } catch { /* storage off */ }
            this.relayout();
            if (keep >= 0) this.reveal(keep, "start");
            this.paintBar();
        }

        firstVisible() {
            const top = this.scroller.scrollTop;
            for (const b of this.blocks) {
                const bottom = b.top + HEAD + b.rows * (this.cell + GAP);
                if (bottom > top) return b.start + Math.max(0, Math.floor((top - b.top - HEAD) / (this.cell + GAP))) * this.cols;
            }
            return -1;
        }

        cellTop(index) {
            const b = this.blockOf(index);
            if (!b) return 0;
            return b.top + HEAD + Math.floor((index - b.start) / this.cols) * (this.cell + GAP);
        }

        reveal(index, where = "nearest") {
            const y = this.cellTop(index);
            const h = this.scroller.clientHeight;
            if (where === "start") this.scroller.scrollTop = Math.max(0, y - HEAD);
            else if (y < this.scroller.scrollTop + 4) this.scroller.scrollTop = Math.max(0, y - (this.blockOf(index)?.start === index - ((index - this.blockOf(index).start) % this.cols) ? HEAD : 8));
            else if (y + this.cell > this.scroller.scrollTop + h - 4) this.scroller.scrollTop = y + this.cell - h + 8;
            this.paint();
        }

        // ───────────────────────────── the bar ─────────────────────────────

        paintBar() {
            const title = this.querySelector("#pv-title");
            if (!title) return;
            title.textContent = this.currentTitle();
            const dupes = this.view.kind === "duplicates";
            const overview = this.view.kind === "albums" || this.view.kind === "places" || dupes;
            this.querySelector("#pv-zoom-in").hidden = this.querySelector("#pv-zoom-out").hidden = overview;
            this.querySelector("#pv-add").hidden = overview;
            this.querySelector("#pv-show").hidden = overview || this.total === 0;
            this.querySelector("#pv-dupes-all").hidden = !dupes || !(this.dupes?.length > 1);
            if (dupes) {
                const groups = this.dupes?.length ?? 0;
                const extra = (this.dupes || []).reduce((n, g) => n + g.photos.length - 1, 0);
                this.querySelector("#pv-sub").textContent = groups === 0 ? this.t("dupes-none", "No duplicates found")
                    : `${groups === 1 ? this.t("dupes-1", "1 group") : this.t("dupes-n", "{n} groups", { n: fb.format.num(groups) })} · ${
                        extra === 1 ? this.t("dupes-extra-1", "1 photo could go") : this.t("dupes-extra", "{n} photos could go", { n: fb.format.num(extra) })}`;
                this.querySelector("#pv-marktools").hidden = true;
                this.querySelector("#pv-tools").hidden = false;
                return;
            }
            const n = this.view.kind === "albums" ? this.albums.length : this.view.kind === "places" ? (this.places?.length ?? 0) : this.total;
            const sub = this.view.kind === "albums"
                ? [n === 1 ? this.t("albums-1", "1 album") : this.t("albums-n", "{n} albums", { n: fb.format.num(n) })]
                : this.view.kind === "places"
                ? [n === 1 ? this.t("places-1", "1 place") : this.t("places-n", "{n} places", { n: fb.format.num(n) })]
                : [n === 1 ? this.t("count-1", "1 item") : this.t("count", "{n} items", { n: fb.format.num(n) })];
            if (this._previewsToMake > 0) sub.push(this.t("previews", "making previews… {n} to go", { n: fb.format.num(this._previewsToMake) }));
            this.querySelector("#pv-sub").textContent = sub.join(" · ");
            const marking = this.marks.size > 0;
            this.querySelector("#pv-marktools").hidden = !marking;
            this.querySelector("#pv-tools").hidden = marking;
            if (marking) {
                this.querySelector("#pv-marked-count").textContent = this.marks.size === 1
                    ? this.t("marked-1", "1 selected") : this.t("marked", "{n} selected", { n: fb.format.num(this.marks.size) });
                this.querySelector("#pv-mark-unalbum").hidden = this.view.kind !== "album";
                const allFav = [...this.marks].every((id) => this.photoById(id)?.favorite);
                const fav = this.querySelector("#pv-mark-fav");
                fav.querySelector("sac-icon").setAttribute("name", allFav ? "fb-heart-fill" : "fb-heart");
                const label = allFav ? this.t("unfavorite", "Remove from favourites") : this.t("favorite", "Favourite");
                fav.title = label;
                fav.setAttribute("aria-label", label);
            }
            this.querySelector("#pv-zoom-in").disabled = this.zoom >= ZOOM.length - 1;
            this.querySelector("#pv-zoom-out").disabled = this.zoom <= 0;
        }

        async checkStatus() {
            if (document.hidden) return;
            let s;
            try { s = await this.api.status(); } catch { return; }
            const before = this._previewsToMake ?? 0;
            this._previewsToMake = s.previewsToMake || 0;
            // Previews came: the months on screen again, with their pictures.
            if (before !== this._previewsToMake) {
                for (const b of this.blocks) {
                    if (!this.data.has(b.month)) continue;
                    const node = this.nodes.get(`h:${b.month}`);
                    if (node) { this.data.delete(b.month); this.loadMonth(b.month); }
                }
            }
            this.paintBar();
        }

        photoById(id) {
            for (const list of this.data.values()) {
                const p = list.find((x) => x.id === id);
                if (p) return p;
            }
            return null;
        }

        // ───────────────────────────── marking ─────────────────────────────

        clearMarks(paint = true) {
            this.marks.clear();
            this.anchor = -1;
            if (paint) { this.paint(); this.paintBar(); }
        }

        toggleMark(index) {
            const p = this.at(index);
            if (!p) return;
            if (this.marks.has(p.id)) this.marks.delete(p.id); else this.marks.add(p.id);
            this.anchor = index;
        }

        async markRange(from, to) {
            const [a, b] = from <= to ? [from, to] : [to, from];
            for (let i = a; i <= b; i++) {
                const p = this.at(i) ?? await this.fetchAt(i);
                if (p) this.marks.add(p.id);
            }
            this.paint();
            this.paintBar();
        }

        async onCellClick(e) {
            const cell = e.target.closest(".pv-cell");
            if (!cell) return;
            const index = Number(cell.dataset.index);
            if (e.shiftKey && this.anchor >= 0) {
                this.cursor = index;
                await this.markRange(this.anchor, index);
                return;
            }
            if (e.ctrlKey || e.metaKey || this.marks.size > 0) {
                this.cursor = index;
                this.toggleMark(index);
                this.paint();
                this.paintBar();
                return;
            }
            this.cursor = index;
            this.anchor = index;
            this.paint();
            this.openViewer(index);
        }

        _cellItems(cell) {
            const index = Number(cell.dataset.index);
            const p = this.at(index);
            if (!p) return null;
            const several = this.marks.size > 1 && this.marks.has(p.id);
            const ids = several ? [...this.marks] : [p.id];
            const items = [
                { id: "open", label: this.t("open", "Open"), icon: "eye", onClick: () => this.openViewer(index) },
                { id: "show", label: several ? this.t("slideshow-marked", "Slideshow of these") : this.t("slideshow-here", "Slideshow from here"), icon: "play",
                  onClick: () => (several ? this.slideshow(0, ids) : this.slideshow(index)) },
                { id: "zip", label: several ? this.t("download-n", "Download {n} as ZIP", { n: ids.length }) : this.t("download", "Download"), icon: "download",
                  onClick: () => this.downloadZip(ids) },
            ];
            if (!this.writable) return items;
            items.push({
                id: "select", label: this.marks.has(p.id) ? this.t("unselect", "Deselect") : this.t("select", "Select"), icon: "check",
                onClick: () => { this.toggleMark(index); this.cursor = index; this.paint(); this.paintBar(); },
            });
            items.push("-");
            const allFav = ids.every((id) => this.photoById(id)?.favorite);
            items.push({
                id: "fav", label: allFav ? this.t("unfavorite", "Remove from favourites") : this.t("favorite", "Favourite"),
                icon: allFav ? "fb-heart-fill" : "fb-heart", onClick: () => this.setFavorite(ids, !allFav),
            });
            for (const a of this.albums.filter((x) => x.id !== this.view.album).slice(0, 12))
                items.push({ id: `album:${a.id}`, label: this.t("add-to", "Add to “{name}”", { name: a.name }), icon: "fb-album", onClick: () => this.addToAlbum(a.id, ids) });
            items.push({ id: "new-album", label: this.t("add-to-new", "Add to a new album…"), icon: "plus", onClick: () => this.addToNewAlbum(ids) });
            if (this.view.kind === "album") {
                items.push({ id: "unalbum", label: this.t("remove-from-album", "Remove from this album"), icon: "close", onClick: () => this.removeFromAlbum(ids) });
                if (!several) items.push({ id: "cover", label: this.t("cover-set", "Use as album cover"), icon: "image", onClick: () => this.setCover(this.view.album, p.id) });
            }
            items.push("-");
            items.push({
                id: "delete", label: several ? this.t("delete-n", "Delete {n}…", { n: ids.length }) : this.t("delete-one", "Delete…"),
                icon: "trash", danger: true, onClick: () => this.trash(ids),
            });
            return items;
        }

        // ───────────────────────────── keys ─────────────────────────────

        async onKey(e) {
            if (e.target !== this.scroller) return;
            const mod = e.ctrlKey || e.metaKey;
            const rows = Math.max(1, Math.floor(this.scroller.clientHeight / (this.cell + GAP)));
            let next = null;
            switch (e.key) {
                case "ArrowRight": next = this.cursor + 1; break;
                case "ArrowLeft":  next = this.cursor - 1; break;
                case "ArrowDown":  next = this.moveRows(1); break;
                case "ArrowUp":    next = this.moveRows(-1); break;
                case "PageDown":   next = this.moveRows(rows); break;
                case "PageUp":     next = this.moveRows(-rows); break;
                case "Home":       next = 0; break;
                case "End":        next = this.total - 1; break;
                case "Enter":
                case " ":
                    if (this.cursor >= 0) { e.preventDefault(); this.openViewer(this.cursor); }
                    return;
                case "Escape":
                    if (this.marks.size) { e.preventDefault(); this.clearMarks(); }
                    return;
                case "Delete":
                case "Backspace":
                    if (e.key === "Backspace" && !mod) return;
                    if (!this.writable) return;
                    e.preventDefault();
                    if (this.marks.size) this.trash([...this.marks]);
                    else if (this.at(this.cursor)) this.trash([this.at(this.cursor).id]);
                    return;
                case "+": case "=": if (!mod) { e.preventDefault(); this.setZoom(this.zoom + 1); } return;
                case "-": if (!mod) { e.preventDefault(); this.setZoom(this.zoom - 1); } return;
                default:
                    if (mod && e.key.toLowerCase() === "a" && this.writable) {
                        e.preventDefault();
                        for (const list of this.data.values()) for (const p of list) this.marks.add(p.id);
                        this.paint();
                        this.paintBar();
                        return;
                    }
                    if (!mod && e.key.toLowerCase() === "f" && this.writable) {
                        const ids = this.marks.size ? [...this.marks] : this.at(this.cursor) ? [this.at(this.cursor).id] : [];
                        if (ids.length) {
                            e.preventDefault();
                            this.setFavorite(ids, !ids.every((id) => this.photoById(id)?.favorite));
                        }
                    }
                    return;
            }
            if (next === null || this.total === 0) return;
            e.preventDefault();
            if (this.cursor < 0) next = Math.max(0, this.firstVisible());
            next = clamp(next, 0, this.total - 1);
            const from = this.anchor >= 0 ? this.anchor : this.cursor >= 0 ? this.cursor : next;
            this.cursor = next;
            if (e.shiftKey && this.writable) {
                this.anchor = from;
                this.marks.clear();
                await this.markRange(from, next);
            } else this.anchor = next;
            this.reveal(next);
            this.paintBar();
        }

        // Up/down within a month keeps the column; across months it lands on
        // the same column of the neighbouring month's nearest row.
        moveRows(n) {
            if (this.cursor < 0) return 0;
            let index = this.cursor;
            for (let k = 0; k < Math.abs(n); k++) {
                const b = this.blockOf(index);
                const i = index - b.start;
                const col = i % this.cols;
                if (n > 0) {
                    if (i + this.cols < b.count) index += this.cols;
                    else {
                        const nb = this.blocks[this.blocks.indexOf(b) + 1];
                        if (!nb) { index = this.total - 1; break; }
                        index = nb.start + Math.min(col, nb.count - 1);
                    }
                } else {
                    if (i - this.cols >= 0) index -= this.cols;
                    else {
                        const pb = this.blocks[this.blocks.indexOf(b) - 1];
                        if (!pb) { index = 0; break; }
                        const lastRow = Math.floor((pb.count - 1) / this.cols) * this.cols;
                        index = pb.start + Math.min(lastRow + col, pb.count - 1);
                    }
                }
            }
            return index;
        }

        // ───────────────────────────── changes ─────────────────────────────

        async setFavorite(ids, favorite) {
            try { await this.api.favorite(ids, favorite); }
            catch (err) { sac.toast(fb.errors.text(err, this.t("err-favorite", "Couldn't change the favourites.")), { kind: "error" }); return; }
            for (const id of ids) { const p = this.photoById(id); if (p) p.favorite = favorite; }
            if (this.view.kind === "favorites") await this.reload();
            else { this.paint(); this.paintBar(); }
            this._viewerSync?.();
        }

        favoriteMarked() {
            const ids = [...this.marks];
            this.setFavorite(ids, !ids.every((id) => this.photoById(id)?.favorite));
        }

        async trash(ids) {
            if (!this.writable || ids.length === 0) return false;
            const answer = await sac.dialog.confirm({
                title: ids.length === 1 ? this.t("delete-title-1", "Delete this photo?") : this.t("delete-title", "Delete {n} photos?", { n: ids.length }),
                message: this.t("delete-msg", "Its files move to the trash of Files — restored there, a photo comes back with its albums."),
                buttons: [
                    { action: "cancel", label: fb.t("fb.common.cancel", "Cancel"), kind: "default" },
                    { action: "delete", label: fb.t("fb.common.delete", "Delete"), kind: "destructive" },
                ],
            });
            if (answer !== "delete") return false;
            try { await this.api.trash(ids); }
            catch (err) { sac.toast(fb.errors.text(err, this.t("err-delete", "Couldn't delete that.")), { kind: "error" }); return false; }
            for (const id of ids) this.marks.delete(id);
            await Promise.all([this.reload(), this.loadAlbums()]);
            sac.toast(ids.length === 1 ? this.t("deleted-1", "Moved to the trash.") : this.t("deleted", "{n} moved to the trash.", { n: ids.length }));
            return true;
        }

        async onAlbumPick(e, ids) {
            const action = e.detail?.action || e.detail?.item?.dataset?.action || "";
            if (action === "new") return this.addToNewAlbum(ids);
            if (action.startsWith("album:")) return this.addToAlbum(action.slice(6), ids);
        }

        async addToAlbum(albumId, ids) {
            try {
                const r = await this.api.albums.add(albumId, ids);
                const name = this.albums.find((a) => a.id === albumId)?.name || "";
                sac.toast(this.t("added-to", "Added to “{name}”.", { name, n: r.added }));
            } catch (err) { sac.toast(fb.errors.text(err, this.t("err-album", "Couldn't change the album.")), { kind: "error" }); return; }
            this.clearMarks();
            await this.loadAlbums();
            this._viewerSync?.();
        }

        async askAlbumName(title, value = "") {
            return sac.dialog.prompt({
                title,
                label: this.t("album-name", "Name"),
                value,
                select: "all",
                validate: (v) => v.trim() ? (v.trim().length > 200 ? this.t("name-too-long", "At most 200 characters.") : null)
                    : this.t("name-required", "An album needs a name."),
            });
        }

        async newAlbum() {
            const name = await this.askAlbumName(this.t("new-album", "New album"));
            if (!name) return null;
            try {
                const album = await this.api.albums.create(name.trim());
                await this.loadAlbums();
                return album;
            } catch (err) { sac.toast(fb.errors.text(err, this.t("err-album", "Couldn't change the album.")), { kind: "error" }); return null; }
        }

        async addToNewAlbum(ids) {
            const album = await this.newAlbum();
            if (album) await this.addToAlbum(album.id, ids);
        }

        async removeFromAlbum(ids) {
            if (this.view.kind !== "album") return;
            try { await this.api.albums.take(this.view.album, ids); }
            catch (err) { sac.toast(fb.errors.text(err, this.t("err-album", "Couldn't change the album.")), { kind: "error" }); return; }
            this.clearMarks(false);
            await Promise.all([this.reload(), this.loadAlbums()]);
        }

        async setCover(albumId, photoId) {
            try {
                await this.api.albums.cover(albumId, photoId);
                await this.loadAlbums();
                sac.toast?.(photoId ? this.t("cover-done", "That's the album's cover now.") : this.t("cover-reset-done", "The newest photo is the cover again."));
            } catch (err) { sac.toast?.(fb.errors.text(err, this.t("failed", "That didn't work.")), { kind: "error" }); }
        }

        async renameAlbum(id) {
            const album = this.albums.find((a) => a.id === id);
            if (!album) return;
            const name = await this.askAlbumName(this.t("album-rename-title", "Rename album"), album.name);
            if (!name || name.trim() === album.name) return;
            try { await this.api.albums.rename(id, name.trim()); }
            catch (err) { sac.toast(fb.errors.text(err, this.t("err-album", "Couldn't change the album.")), { kind: "error" }); return; }
            await this.loadAlbums();
            this.paintBar();
        }

        async deleteAlbum(id) {
            const album = this.albums.find((a) => a.id === id);
            if (!album) return;
            const answer = await sac.dialog.confirm({
                title: this.t("album-delete-title", "Delete “{name}”?", { name: album.name }),
                message: this.t("album-delete-msg", "Its photos stay in the library."),
                buttons: [
                    { action: "cancel", label: fb.t("fb.common.cancel", "Cancel"), kind: "default" },
                    { action: "delete", label: fb.t("fb.common.delete", "Delete"), kind: "destructive" },
                ],
            });
            if (answer !== "delete") return;
            try { await this.api.albums.remove(id); }
            catch (err) { sac.toast(fb.errors.text(err, this.t("err-album", "Couldn't change the album.")), { kind: "error" }); return; }
            if (this.view.album === id) this.view = { kind: "library", album: null };
            await Promise.all([this.loadAlbums(), this.reload()]);
        }

        // ───────────────────────────── upload ─────────────────────────────

        pick() {
            if (!this.writable) return;
            this.querySelector("#pv-file")?.click();
        }

        async upload(files) {
            files = [...files].filter(Boolean);
            if (!this.writable || files.length === 0) return;
            const bar = this.querySelector("#pv-progress");
            const total = files.reduce((n, f) => n + (f.size || 0), 0) || 1;
            let sent = 0, added = 0, failed = 0, firstError = null;
            bar.hidden = false;
            bar.value = 0;
            for (const file of files) {
                try {
                    await this.api.upload(file, { onProgress: (loaded) => { bar.value = Math.min(100, 100 * (sent + loaded) / total); } });
                    added++;
                } catch (err) { failed++; firstError ??= err; }
                sent += file.size || 0;
                bar.value = Math.min(100, 100 * sent / total);
            }
            bar.hidden = true;
            await this.reload();
            if (failed) sac.toast(fb.errors.text(firstError, this.t("err-upload", "Couldn't add {n} of them.", { n: failed })), { kind: "error" });
            if (added) sac.toast(added === 1 ? this.t("added-1", "1 added.") : this.t("added", "{n} added.", { n: added }));
        }

        // ───────────────────────────── the viewer ─────────────────────────────

        async openViewer(index) {
            const photo = this.at(index) ?? await this.fetchAt(index);
            if (!photo) return;
            if (this._viewer?.isConnected) { this._viewer.close(); }
            let current = index;
            let detail = null;
            const win = document.createElement("sac-window");
            win.className = "fb-photo-viewer";
            win.setAttribute("escape-closes", "");
            win.setAttribute("controls", "max close");
            win.setAttribute("title", this.t("photo", "Photo"));
            win.innerHTML = `
                <style>
                    sac-window.fb-photo-viewer .pvw { display: flex; height: 100%; min-height: 0; gap: 0; }
                    sac-window.fb-photo-viewer .pvw-stage { position: relative; flex: 1; min-width: 0; height: 100%; }
                    sac-window.fb-photo-viewer sac-quick-look { width: 100%; height: 100%; }
                    /* A Live Photo's movie over its still: once through, then gone. */
                    sac-window.fb-photo-viewer .pvw-live {
                        position: absolute; inset: 0; width: 100%; height: 100%; object-fit: contain;
                        background: var(--panel); opacity: 0; transition: opacity 160ms ease; pointer-events: none;
                    }
                    sac-window.fb-photo-viewer .pvw-live.on { opacity: 1; pointer-events: auto; }
                    @media (prefers-reduced-motion: reduce) { sac-window.fb-photo-viewer .pvw-live { transition: none; } }
                    sac-window.fb-photo-viewer .pvw-info { width: 300px; flex: none; overflow-y: auto; padding: 4px 4px 4px 20px; border-left: 1px solid var(--border); }
                    sac-window.fb-photo-viewer .pvw-info dl { display: grid; grid-template-columns: auto 1fr; gap: 6px 12px; margin: 0; font-size: 0.875rem; }
                    sac-window.fb-photo-viewer .pvw-info dt { color: var(--text-muted); }
                    sac-window.fb-photo-viewer .pvw-info dd { margin: 0; overflow-wrap: anywhere; }
                    sac-window.fb-photo-viewer .pvw-info h3 { margin: 0 0 12px; font-size: 1rem; }
                    sac-window.fb-photo-viewer .pvw-chips { display: flex; flex-wrap: wrap; gap: 4px; }
                    sac-window.fb-photo-viewer .wa-bar .btn.on sac-icon { color: var(--accent); }
                    @media (max-width: 768px) { sac-window.fb-photo-viewer .pvw-info { display: none; } }
                </style>
                <div class="toolbar wa-bar" slot="toolbar">
                    <button type="button" class="btn pv-write" data-act="fav"><sac-icon name="fb-heart"></sac-icon> <span>${esc(this.t("favorite", "Favourite"))}</span></button>
                    <button type="button" class="btn" data-act="live" hidden><sac-icon name="fb-live"></sac-icon> Live</button>
                    <button type="button" class="btn" data-act="info"><sac-icon name="info"></sac-icon> ${esc(this.t("info", "Info"))}</button>
                    <a class="btn" data-act="download" download><sac-icon name="download"></sac-icon> ${esc(this.t("download", "Download"))}</a>
                    <button type="button" class="btn danger pv-write" data-act="delete"><sac-icon name="trash"></sac-icon> ${esc(fb.t("fb.common.delete", "Delete"))}</button>
                </div>
                <div class="pvw">
                    <div class="pvw-stage">
                        <sac-quick-look></sac-quick-look>
                        <video class="pvw-live" playsinline preload="none" aria-hidden="true"></video>
                    </div>
                    <aside class="pvw-info" id="pvw-info"></aside>
                </div>`;
            if (!this.writable) for (const el of win.querySelectorAll(".pv-write")) el.remove();
            const look = win.querySelector("sac-quick-look");
            const liveVideo = win.querySelector(".pvw-live");
            const info = win.querySelector("#pvw-info");
            let showInfo = true;
            try { showInfo = localStorage.getItem("fb.photos.info") !== "0"; } catch { /* storage off */ }
            info.hidden = !showInfo;
            const btn = (act) => win.querySelector(`[data-act="${act}"]`);

            const sourceFor = (p, d) => {
                const part = (role) => d?.parts?.find((x) => x.role === role);
                if (p.kind === "video") {
                    const path = d?.path ?? part("original")?.path;
                    return path ? { url: this.files.contentUrl(path, { inline: true }), type: /\.mp4$|\.m4v$/i.test(path) ? "video/mp4" : "video/quicktime", name: path.split("/").pop() } : null;
                }
                if (p.preview) return { url: this.api.previewUrl(p, "l"), type: "image/webp", name: (d?.path || "").split("/").pop() || "photo.webp" };
                // No preview yet: a picture the browser shows itself, as it is.
                if (d?.path && /\.(jpe?g|png|gif|webp|avif)$/i.test(d.path))
                    return { url: this.files.contentUrl(d.path, { inline: true }), type: "", name: d.path.split("/").pop() };
                return null;
            };

            const paintInfo = () => {
                const p = this.at(current) || photo;
                if (!detail || detail.id !== p.id) { info.innerHTML = ""; return; }
                const when = wallClock(detail);
                const rows = [
                    [this.t("taken", "Taken"), `${fb.format.longDate(when)} ${when.getFullYear()}, ${fb.format.time(when)}`],
                    detail.camera ? [this.t("camera", "Camera"), detail.camera] : null,
                    detail.width && detail.height ? [this.t("size", "Size"), `${detail.width} × ${detail.height}`] : null,
                    detail.duration ? [this.t("length", "Length"), duration(detail.duration)] : null,
                    detail.latitude != null ? [this.t("place", "Place"),
                        `<a href="https://www.openstreetmap.org/?mlat=${detail.latitude}&mlon=${detail.longitude}#map=15/${detail.latitude}/${detail.longitude}" target="_blank" rel="noopener noreferrer"
                            title="${detail.latitude.toFixed(5)}, ${detail.longitude.toFixed(5)}">${esc(detail.place
                                ? `${placeName(detail.place)}, ${countryName(detail.place.country)}`
                                : `${detail.latitude.toFixed(5)}, ${detail.longitude.toFixed(5)}`)}</a>`, true] : null,
                    [this.t("files", "Files"), detail.parts.map((x) => esc(x.path)).join("<br>"), true],
                ].filter(Boolean);
                const albums = this.albums.filter((a) => detail.albums.includes(a.id));
                info.innerHTML = `
                    <h3>${esc(detail.title || (detail.path || "").split("/").pop())}</h3>
                    <dl>${rows.map(([k, v, html]) => `<dt>${esc(k)}</dt><dd>${html ? v : esc(v)}</dd>`).join("")}</dl>
                    ${albums.length ? `<h3 style="margin-top:18px">${esc(this.t("albums", "Albums"))}</h3>
                        <div class="pvw-chips">${albums.map((a) => `<sac-chip>${esc(a.name)}</sac-chip>`).join("")}</div>` : ""}`;
            };

            const paint = async () => {
                const p = this.at(current) ?? await this.fetchAt(current);
                if (!p) return;
                const when = wallClock(p);
                win.setAttribute("title", fb.format.dateTime(when));
                look.setAttribute("nav", current <= 0 ? (this.total > 1 ? "next" : "") : current >= this.total - 1 ? "prev" : "");
                if (this.total < 2) look.removeAttribute("nav");
                const fav = btn("fav");
                if (fav) {
                    fav.classList.toggle("on", !!p.favorite);
                    fav.querySelector("sac-icon").setAttribute("name", p.favorite ? "fb-heart-fill" : "fb-heart");
                    fav.querySelector("span").textContent = p.favorite ? this.t("unfavorite", "Remove from favourites") : this.t("favorite", "Favourite");
                }
                btn("info").classList.toggle("on", !info.hidden);
                const id = p.id;
                const still = () => (this.at(current)?.id ?? id) === id;
                if (!detail || detail.id !== id) {
                    detail = null;
                    stopLive();
                    // At once the small preview the grid already holds; the
                    // large one replaces it once it is here (below).
                    look.source = p.preview && p.kind !== "video"
                        ? { url: this.api.previewUrl(p, "s"), type: "image/webp", name: "photo.webp" }
                        : sourceFor(p, null);
                    try { detail = await this.api.get(id); } catch { detail = null; }
                    if (!still()) return;
                }
                btn("live").hidden = !detail?.parts?.some((x) => x.role === "live");
                const src = sourceFor(p, detail);
                if (src && look.source?.url !== src.url) {
                    if (src.type === "image/webp") await preload(src.url);
                    if (!still()) return;
                    look.source = src;
                }
                // The neighbours' large previews, so ← and → show at once.
                for (const n of [current + 1, current - 1]) {
                    const q = this.at(n);
                    if (q?.preview && q.kind !== "video") preload(this.api.previewUrl(q, "l"));
                }
                const original = detail?.parts?.find((x) => x.role === "original") || detail?.parts?.[0];
                const dl = btn("download");
                if (original) { dl.href = this.files.contentUrl(original.path); dl.setAttribute("download", original.path.split("/").pop()); }
                paintInfo();
            };
            this._viewerSync = () => { detail = null; paint(); };

            // A large preview fetched and decoded before it is shown: the
            // small one stays until then, never an empty stage.
            // Loaded, then decoded if the browser gets to it soon (a page in
            // the background may never decode) — and never waited on longer
            // than a few seconds: then the large one is simply set.
            const preloaded = new Map();
            const within = (ms, p) => Promise.race([p, new Promise((r) => setTimeout(r, ms))]);
            function preload(url) {
                if (!preloaded.has(url)) {
                    const img = new Image();
                    img.decoding = "async";
                    const loaded = new Promise((done) => { img.onload = img.onerror = () => done(); });
                    img.src = url;
                    preloaded.set(url, within(5000, loaded.then(() => within(400, img.decode().catch(() => {})))));
                    if (preloaded.size > 12) preloaded.delete(preloaded.keys().next().value);
                }
                return preloaded.get(url);
            }

            // Live: the movie once over the still, with its sound, then the
            // still again (Apple's press-and-hold). A click or Escape stops it.
            function stopLive() {
                liveVideo.classList.remove("on");
                liveVideo.pause();
                btn("live")?.classList.remove("on");
            }
            const playLive = async () => {
                const movie = detail?.parts?.find((x) => x.role === "live");
                if (!movie) return;
                const url = this.files.contentUrl(movie.path, { inline: true });
                if (liveVideo.dataset.src !== url) { liveVideo.dataset.src = url; liveVideo.src = url; }
                liveVideo.currentTime = 0;
                liveVideo.classList.add("on");
                btn("live").classList.add("on");
                try { await liveVideo.play(); } catch { stopLive(); }
            };
            liveVideo.addEventListener("ended", stopLive);
            liveVideo.addEventListener("click", stopLive);

            look.addEventListener("sac:nav", (e) => {
                const next = clamp(current + e.detail.direction, 0, this.total - 1);
                if (next === current) return;
                current = next;
                this.cursor = current;
                this.reveal(current);
                paint();
            });
            look.addEventListener("sac:dismiss", () => win.close());
            // Escape stops a playing Live movie first (capture: before the
            // window's own Escape and the quick look's dismiss see it).
            win.addEventListener("keydown", (e) => {
                if (e.key !== "Escape" || !liveVideo.classList.contains("on")) return;
                e.preventDefault();
                e.stopPropagation();
                stopLive();
            }, true);
            win.addEventListener("keydown", (e) => {
                if (e.target.closest?.("input, textarea")) return;
                if (e.key === "i" && !e.ctrlKey && !e.metaKey) { e.preventDefault(); btn("info").click(); }
                else if (e.key === "l" && !e.ctrlKey && !e.metaKey && !btn("live").hidden) { e.preventDefault(); btn("live").click(); }
                else if (e.key === "f" && !e.ctrlKey && !e.metaKey && btn("fav")) { e.preventDefault(); btn("fav").click(); }
                else if ((e.key === "Delete" || (e.key === "Backspace" && (e.metaKey || e.ctrlKey))) && btn("delete")) { e.preventDefault(); btn("delete").click(); }
            });
            btn("info").addEventListener("click", () => {
                info.hidden = !info.hidden;
                try { localStorage.setItem("fb.photos.info", info.hidden ? "0" : "1"); } catch { /* storage off */ }
                paint();
            });
            btn("live").addEventListener("click", () => (liveVideo.classList.contains("on") ? stopLive() : playLive()));
            btn("fav")?.addEventListener("click", async () => {
                const p = this.at(current);
                if (p) { await this.setFavorite([p.id], !p.favorite); paint(); }
            });
            btn("delete")?.addEventListener("click", async () => {
                const p = this.at(current);
                if (!p) return;
                const total = this.total;
                if (!(await this.trash([p.id]))) return;
                if (total <= 1) { win.close(); return; }
                current = clamp(current, 0, this.total - 1);
                detail = null;
                paint();
            });
            win.addEventListener("sac:close", () => {
                stopLive();
                liveVideo.removeAttribute("src");
                win.remove();
                this._viewer = null;
                this._viewerSync = null;
                this.scroller.focus({ preventScroll: true });
            }, { once: true });

            document.body.appendChild(win);
            this._viewer = win;
            setTimeout(() => {
                win.open();
                win.maximize?.();
                paint();
                look.focus?.();
            }, 0);
        }
    }

    customElements.define("fb-photos-view", FbPhotosView);
    sac.router.register("#/photos", "fb-photos-view", { label: "Photos", icon: "image", palette: false });
})();
