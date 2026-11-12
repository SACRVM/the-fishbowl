/**
 * <fb-calendar-view>  (mounted at #/calendar)
 *
 * Month calendar over /api/v1/events, on the kit's <sac-split>:
 *   - List pane: month navigation (‹ month year ›), agenda of the visible
 *     month grouped by day, today-jump + new-event actions. An event's row
 *     has a delete on hover (always shown on touch) and a context menu, as
 *     in Notes and Todos.
 *   - Main pane: 6-week Monday-first month grid with event chips. Selecting
 *     an event (chip or agenda row) swaps the grid for an inline editor;
 *     the ribbon toolbar carries "back" + "delete" while editing.
 * On a phone the split shows one pane at a time: the agenda is the phone's
 * calendar (the month grid needs a monitor's width), opening an event
 * brings the editor forward, and the split's back bar closes it again.
 *
 * New events start as client-side drafts (id === null) because the server
 * rejects title-less events — the POST happens on the first save that has
 * a title, so abandoning a draft leaves no junk row behind.
 *
 * Recurrence: the editor offers RRULE presets (daily/weekly/…); the server
 * expands rules into per-occurrence instances on range reads, so the grid
 * and agenda show every occurrence. Instances share the master's id —
 * opening one loads the master, and edits apply to the whole series.
 *
 * Light-DOM so the kit's tokens and classes apply; all view-specific CSS
 * scoped with `fb-calendar-view`.
 */
class FbCalendarView extends HTMLElement {
    constructor() {
        super();
        this.events = [];          // events within the visible 6-week grid
        const now = new Date();
        this.cursor = new Date(now.getFullYear(), now.getMonth(), 1);
        this.selectedDay = FbCalendarView.dayKey(now);
        this.editing = null;       // event open in the editor (draft when id === null)
        this._saveDebounce = null;
        this._loadSeq = 0;         // the newest month load — an older one landing late is dropped
    }

    static dayKey(d) {
        const pad = n => String(n).padStart(2, "0");
        return `${d.getFullYear()}-${pad(d.getMonth() + 1)}-${pad(d.getDate())}`;
    }

    /** A `YYYY-MM-DD` key moved by n days — pure date math (UTC), never
     *  through the local clock, so an all-day date is the same day everywhere. */
    static addDays(key, n) {
        const [y, m, d] = key.split("-").map(Number);
        const t = new Date(Date.UTC(y, m - 1, d + n));
        return t.toISOString().slice(0, 10);
    }

    /** A date key as a local Date at midnight (for the date fields). */
    static localDate(key) {
        const [y, m, d] = key.split("-").map(Number);
        return new Date(y, m - 1, d);
    }

    /** A contact's birthday as a calendar entry: all day, read-only, its id
     *  "bday:<contact>:<date>"; opening it shows the person in brief. */
    static birthdayEntry(b) {
        return {
            id: `bday:${b.contactId}:${b.date}`,
            _birthday: b,
            title: b.age != null ? fb.t("fb.calendar.birthday-age", "{name} ({age})", { name: b.name, age: b.age }) : b.name,
            allDay: true,
            startDate: b.date,
            endDate: FbCalendarView.addDays(b.date, 1),
            startAt: `${b.date}T00:00:00`,
        };
    }

    /** An entry from a space shown in the personal calendar (spaces as
     *  sources): its colour as the entry's --accent, so chip and dot follow
     *  the space — a space without a colour is grey, never "personal". */
    static sourceStyle(e) {
        if (!e._source) return "";
        const colour = e._source.color ? fb.accents.cssVar(e._source.color) : "var(--text-muted)";
        return ` style="--accent: ${colour}"`;
    }

    /** The mark before an entry's title, the same everywhere (grid, agenda,
     *  "+N more"): the gift for a birthday, the repeat arrows for a series. */
    static mark(e) {
        if (e._birthday) return `<sac-icon class="cv-mark" name="fb-gift" title="${fb.t("fb.calendar.birthday", "Birthday")}"></sac-icon>`;
        return e.rRule ? `<sac-icon class="cv-mark" name="fb-repeat" title="${fb.t("fb.calendar.repeats", "Repeats")}"></sac-icon>` : "";
    }

    async connectedCallback() {
        // The workspace this view shows, pinned: a save flushed on leaving
        // still goes there, not to the workspace the hash moved on to.
        this.workspace = fb.api.workspace();
        this.api = fb.api.events.in(this.workspace);
        // A format change remounts the view, so this follows the setting.
        const longTime = fb.format.time(new Date(2000, 0, 1, 22, 0)).length > 5
            || fb.t("fb.calendar.all-day-short", "all day").length > 7;   // "ganztägig"
        this.style.setProperty("--cv-time-w", longTime ? "66px" : "52px");
        this.render();
        // The agenda's keys and marks (kit 2.30): an arrow opens the next
        // event, Shift marks, Delete asks for the marked ones (else the one
        // open). An occurrence is its own row (the key adds its start), a
        // multi-day event's later days, birthdays and spaces' events aren't
        // rows to it — they open a card, not the editor.
        const agenda = this.querySelector("#cv-agenda");
        this.sel = sac.selection.attach(agenda, {
            rows: ".cv-agenda-item:not(.cont):not(.birthday):not(.from-space)",
            id: (row) => row.dataset.key,
            current: () => this.agendaKey(),
            disabled: () => !this.writable,
            onChange: () => this.paintListHead(),
            keyboard: true,
            onCursor: (key, row) => { this._agendaKey = key; this.openById(row.dataset.id); },
        });
        agenda.addEventListener("sac:request-remove", (e) => this.removeMany(e.detail.ids));
        this.querySelector("#cv-delete-marked").addEventListener("click", () => this.removeMany(this.sel.marked));
        this.querySelector("#cv-clear-marks").addEventListener("click", () => this.sel.clear());
        // A space Reader gets no write actions (the server would refuse them):
        // no new events, and the editor only shows.
        this.writable = await fb.access.canWrite();
        // A row's own menu (kit 2.29): a right-click or a long press — Open,
        // and Delete for an event of this workspace. On an event's row a
        // writer gets "Select" first, which starts marking; a birthday, a
        // space's entry or a multi-day event's later day isn't a row to
        // the selection, so its menu has no "Select".
        this._rowMenu = sac.contextMenu(agenda, {
            targets: ".cv-agenda-item:not(.cont):not(.birthday):not(.from-space)",
            selection: this.writable ? this.sel : undefined,
            items: (row) => this._rowItems(row),
        });
        this._entryMenu = sac.contextMenu(agenda, {
            targets: ".cv-agenda-item.cont, .cv-agenda-item.birthday, .cv-agenda-item.from-space",
            items: (row) => this._rowItems(row),
        });
        // The personal calendar can show spaces too (spaces as sources).
        if (this.workspace === "personal") {
            await this.loadSources();
            this._onSpaces = async () => { await this.loadSources(); if (!this.editing) this.paintToolbar(); this.loadEvents(); };
            window.addEventListener("fb:spaces-changed", this._onSpaces);
        }
        this.paintListHead();
        this.querySelector("#cv-editor-wrap").toggleAttribute("inert", !this.writable);
        await this.loadEvents();
        if (!this.isConnected) return;   // left during the load — don't hook a dead view
        if (!this.editing) this.paintToolbar();
        // "New event" from the Ctrl-K palette; an event opened from the
        // personal calendar in its space (fb.desktop.go).
        this._onIntent = () => {
            const it = fb.desktop?.takeIntent("calendar");
            if (it?.action === "create" && this.canCreate()) this.createEvent();
            else if (it?.action === "open" && it.id) this.openEvent(it.id);
        };
        window.addEventListener("fb:intent", this._onIntent);
        this._onIntent();
    }

    disconnectedCallback() {
        if (this._onIntent) window.removeEventListener("fb:intent", this._onIntent);
        if (this._onSpaces) window.removeEventListener("fb:spaces-changed", this._onSpaces);
        this.sel?.destroy();
        this._rowMenu?.destroy();
        this._entryMenu?.destroy();
        this.flushSave();
        if (window.fb?.toolbar) fb.toolbar.clear();
    }

    /** Monday on/before the 1st of the cursor month. */
    _gridStart() {
        const first = new Date(this.cursor.getFullYear(), this.cursor.getMonth(), 1);
        const offset = (first.getDay() + 6) % 7; // Monday-first week
        return new Date(first.getFullYear(), first.getMonth(), 1 - offset);
    }

    // ------------------------------------------------------- sources --
    // The personal calendar shows its own events and those of the spaces
    // switched on (docs/superpowers/specs/2026-10-07-space-sources-design.md):
    // read live from each space for the range on screen, never copied, and
    // read-only here. Which ones is per user, on the server.

    async loadSources() {
        try {
            const [sources, spaces] = await Promise.all([fb.api.me.sources(), fb.api.spaces.list()]);
            this.sources = sources?.calendar || ["personal"];
            this.spaces = Array.isArray(spaces) ? spaces : [];
        } catch (err) {
            console.error("[fb-calendar-view] sources failed:", err);
            this.sources = ["personal"];
            this.spaces = [];
        }
    }

    /** The spaces switched on, in the switcher's order (personal view only). */
    sourceSpaces() {
        if (this.workspace !== "personal" || !this.sources) return [];
        return (this.spaces || []).filter((s) => this.sources.includes(s.id));
    }

    showsPersonal() { return this.workspace !== "personal" || !this.sources || this.sources.includes("personal"); }

    /** New events go to the workspace on screen — in the personal view only
     *  while personal is shown, or a new event would vanish on save. */
    canCreate() { return this.writable !== false && this.showsPersonal(); }

    async toggleSource(source) {
        const on = !this.sources.includes(source);
        try {
            this.sources = (await fb.api.me.setSource("calendar", source, on)).calendar;
        } catch (err) {
            sac.toast?.(fb.errors.text(err, fb.t("fb.calendar.sources-failed", "Couldn't change what the calendar shows.")), { kind: "error" });
            return;
        }
        this.paintListHead();
        if (!this.editing) this.paintToolbar();
        await this.loadEvents();
    }

    async loadEvents() {
        const from = this._gridStart();
        const to = new Date(from.getFullYear(), from.getMonth(), from.getDate() + 42);
        const seq = ++this._loadSeq;
        // One workspace's range: its events and — never stored events — its
        // contacts' birthdays as read-only all-day entries, each marked with
        // the space it came from (none for this view's own).
        const range = async (api, source) => {
            const [list, bdays] = await Promise.all([
                api.list({ from, to }),
                api.birthdays(FbCalendarView.dayKey(from), FbCalendarView.dayKey(to)).catch(() => null),
            ]);
            const all = (Array.isArray(list) ? list : []).concat((bdays?.birthdays || []).map(FbCalendarView.birthdayEntry));
            if (source) for (const e of all) e._source = source;
            return all;
        };
        let events = [];
        if (this.showsPersonal()) {
            try { events = await range(this.api, null); }
            catch (err) { console.error("[fb-calendar-view] list failed:", err); }
        }
        const failed = new Set();
        const theirs = await Promise.all(this.sourceSpaces().map((s) =>
            range(fb.api.events.in(`space:${s.slug}`), s).catch((err) => {
                console.error(`[fb-calendar-view] ${s.slug} failed:`, err);
                failed.add(s.id);
                return [];
            })));
        events = events.concat(...theirs).sort((a, b) => new Date(a.startAt) - new Date(b.startAt));
        if (seq !== this._loadSeq) return;   // another month was asked for meanwhile
        this.events = events;
        this.renderMonth();
        const wasFailing = this._failedSources?.size;
        this._failedSources = failed;
        if ((failed.size || wasFailing) && !this.editing) this.paintToolbar();
    }

    /** An event opened in this workspace by id (the personal calendar's Open
     *  in <space>): its month on screen, then the editor on its master. */
    async openEvent(id) {
        try {
            const ev = await this.api.get(id);
            if (!ev) return;
            const d = ev.allDay && ev.startDate ? new Date(`${ev.startDate}T00:00`) : new Date(ev.startAt);
            this.cursor = new Date(d.getFullYear(), d.getMonth(), 1);
            this.selectedDay = FbCalendarView.dayKey(d);
            await this.loadEvents();
            this._openEditor(ev);
        } catch (err) {
            console.error("[fb-calendar-view] open failed:", err);
        }
    }

    render() {
        this.innerHTML = `
            <style>
                /* The view fills the space below the fixed nav; the split
                   inside takes it over (sac-split sizes to its parent). */
                fb-calendar-view {
                    display: block;
                    height: calc(100vh - 50px);
                    height: calc(100dvh - 50px - env(safe-area-inset-top, 0px));
                    background: var(--bg);
                }
                fb-calendar-view [hidden] { display: none !important; }

                /* --- LIST PANE ------------------------------------------------ */
                fb-calendar-view .cv-list-pane {
                    /* Exactly the pane's height: the search and the header stay, only the list scrolls. */
                    height: 100%;
                    background: var(--panel);
                    display: flex;
                    flex-direction: column;
                }
                fb-calendar-view .cv-month-nav {
                    display: flex;
                    align-items: center;
                    gap: 4px;
                    padding: 12px 12px 0;
                }
                fb-calendar-view .cv-month-title {
                    flex: 1;
                    text-align: center;
                    font-family: 'Outfit', sans-serif;
                    font-weight: 700;
                    font-size: 14px;
                    color: var(--text);
                }
                /* Pane buttons are the kit's .icon-btn (44px hit area on touch). */
                fb-calendar-view .cv-list-pane .icon-btn { color: var(--text-muted); }

                fb-calendar-view .cv-list-header {
                    display: flex;
                    align-items: center;
                    padding: 12px 12px 6px 24px;
                    gap: 2px;
                }
                fb-calendar-view .cv-list-title {
                    flex: 1;
                    font-family: 'Outfit', sans-serif;
                    font-weight: 700;
                    font-size: 11px;
                    text-transform: uppercase;
                    letter-spacing: 0.1em;
                    color: var(--text-muted);
                }
                fb-calendar-view .cv-items {
                    flex: 1;
                    min-height: 0;
                    overflow-y: auto;
                    padding: 2px 12px 12px;
                }
                fb-calendar-view .cv-agenda-day-header {
                    padding: 10px 12px 4px;
                    font-family: 'Outfit', sans-serif;
                    font-weight: 700;
                    font-size: 11px;
                    text-transform: uppercase;
                    letter-spacing: 0.08em;
                    color: var(--text-muted);
                }
                fb-calendar-view .cv-agenda-day-header.today { color: var(--accent); }
                fb-calendar-view .cv-chip.cont,
                fb-calendar-view .cv-agenda-item.cont { opacity: 0.8; }
                fb-calendar-view .cv-agenda-item {
                    position: relative;
                    display: flex;
                    align-items: baseline;
                    gap: 8px;
                    padding: 8px 10px;
                    border-radius: var(--radius-m);
                    cursor: pointer;
                    border: 1px solid transparent;
                    transition: background 0.12s, border-color 0.12s;
                }
                fb-calendar-view #cv-agenda:focus { outline: none; }
                fb-calendar-view .cv-agenda-item:hover { background: var(--hover); }
                fb-calendar-view .cv-agenda-item.selected {
                    background: var(--accent-tint);
                    border-color: color-mix(in srgb, var(--accent) 28%, transparent);
                }
                @media (pointer: coarse) {
                    fb-calendar-view .cv-agenda-item { min-height: 44px; align-items: center; }
                }
                fb-calendar-view .cv-agenda-time {
                    flex-shrink: 0;
                    /* One column width for the whole agenda: 12-hour times
                       ("10:00 AM") get a wider one (set on connect). */
                    width: var(--cv-time-w, 52px);
                    white-space: nowrap;
                    font-size: 12px;
                    color: var(--text-muted);
                    font-variant-numeric: tabular-nums;
                }
                fb-calendar-view .cv-agenda-title {
                    flex: 1;
                    font-weight: 600;
                    font-size: 13px;
                    color: var(--text);
                    overflow: hidden;
                    text-overflow: ellipsis;
                    white-space: nowrap;
                }
                fb-calendar-view .cv-agenda-loc {
                    font-size: 11px;
                    color: var(--text-muted);
                    overflow: hidden;
                    text-overflow: ellipsis;
                    white-space: nowrap;
                    max-width: 90px;
                }
                /* A row's delete, as in Notes and Todos: the kit's
                   .reveal-on-hover / .hover-reveal pair keeps it quiet until
                   the row is hovered or focused, always shown on a touch
                   screen (in the row, at its end — the kit's halo gives it
                   44px without making the row taller). */
                fb-calendar-view .cv-item-actions {
                    display: flex;
                    flex-shrink: 0;
                    align-self: center;
                    margin: -4px -6px -4px 0;
                }
                fb-calendar-view .cv-item-action {
                    --icon-btn-size: 22px;
                    --icon-btn-icon: 13px;
                    color: var(--text-muted);
                }
                /* Mouse: nothing reserved — title and place run to the row's
                   end; on hover / focus the delete lays over it on a fade of
                   the row's own colour. */
                @media (hover: hover) and (pointer: fine) {
                    fb-calendar-view .cv-agenda-item { --cv-row-bg: var(--panel); }
                    fb-calendar-view .cv-agenda-item:hover { --cv-row-bg: var(--hover); }
                    fb-calendar-view .cv-agenda-item.selected { --cv-row-bg: var(--accent-tint); }
                    fb-calendar-view .cv-item-action { --icon-btn-size: 26px; --icon-btn-icon: 14px; }
                    fb-calendar-view .cv-item-actions {
                        position: absolute;
                        top: 50%;
                        right: 4px;
                        transform: translateY(-50%);
                        margin: 0;
                        padding-left: 24px;
                        border-radius: var(--radius-m);
                        /* A tint (hover / selection) is translucent: lay it
                           over the pane colour so the fade hides the text. */
                        background:
                            linear-gradient(to right, transparent, var(--cv-row-bg) 20px),
                            linear-gradient(to right, transparent, var(--panel) 20px);
                    }
                    fb-calendar-view .cv-agenda-item:not(:hover):not(:focus-within) .cv-item-actions { display: none; }
                }
                fb-calendar-view .cv-empty-list {
                    padding: 10px 12px;
                    color: var(--text-muted);
                    font-size: 13px;
                }

                /* --- MAIN PANE: MONTH GRID ------------------------------------ */
                fb-calendar-view .cv-main-pane {
                    height: 100%;
                    display: flex;
                    flex-direction: column;
                    min-width: 0;
                }
                /* Collapsed (phone): the split's pane scrolls under its
                   sticky back bar, so the editor flows at natural height —
                   and the back bar replaces the editor's own back button. */
                fb-calendar-view sac-split[collapsed] .cv-main-pane {
                    height: auto;
                    min-height: 100%;
                }
                fb-calendar-view sac-split[collapsed] .cv-editor-body {
                    flex: 1 0 auto;
                    overflow: visible;
                }
                fb-calendar-view sac-split[collapsed] .cv-back-btn { display: none; }
                fb-calendar-view .cv-grid-wrap {
                    flex: 1;
                    display: flex;
                    flex-direction: column;
                    padding: 16px 20px 20px;
                    min-height: 0;
                }
                fb-calendar-view .cv-weekdays {
                    display: grid;
                    grid-template-columns: repeat(7, 1fr);
                    gap: 6px;
                    margin-bottom: 6px;
                }
                fb-calendar-view .cv-weekday {
                    font-family: 'Outfit', sans-serif;
                    font-weight: 700;
                    font-size: 10px;
                    text-transform: uppercase;
                    letter-spacing: 0.1em;
                    color: var(--text-muted);
                    text-align: center;
                    padding: 4px 0;
                }
                fb-calendar-view .cv-grid {
                    flex: 1;
                    display: grid;
                    grid-template-columns: repeat(7, 1fr);
                    grid-auto-rows: 1fr;
                    gap: 6px;
                    min-height: 0;
                    overflow-y: auto;
                }
                fb-calendar-view .cv-day {
                    background: var(--panel);
                    border: 1px solid var(--border);
                    border-radius: var(--radius-m);
                    padding: 6px;
                    min-height: 86px;
                    cursor: pointer;
                    display: flex;
                    flex-direction: column;
                    gap: 3px;
                    overflow: hidden;
                    transition: background 0.12s, border-color 0.12s;
                }
                fb-calendar-view .cv-day:hover { background: var(--hover); }
                fb-calendar-view .cv-day.other-month { opacity: 0.45; }
                fb-calendar-view .cv-day.selected {
                    border-color: color-mix(in srgb, var(--accent) 45%, transparent);
                    background: color-mix(in srgb, var(--accent) 8%, transparent);
                }
                fb-calendar-view .cv-day-num {
                    align-self: flex-end;
                    width: 22px;
                    height: 22px;
                    border-radius: 50%;
                    display: flex;
                    align-items: center;
                    justify-content: center;
                    font-size: 12px;
                    font-weight: 600;
                    color: var(--text-muted);
                    flex-shrink: 0;
                }
                fb-calendar-view .cv-day.today .cv-day-num {
                    background: var(--accent-fill);
                    color: var(--on-accent);
                }
                fb-calendar-view .cv-chip {
                    font-size: 11px;
                    line-height: 1.4;
                    padding: 2px 6px;
                    border-radius: var(--radius-s);
                    background: color-mix(in srgb, var(--accent) 15%, transparent);
                    border-left: 2px solid var(--accent);
                    color: var(--text);
                    white-space: nowrap;
                    overflow: hidden;
                    text-overflow: ellipsis;
                    cursor: pointer;
                    flex-shrink: 0;
                }
                fb-calendar-view .cv-chip:hover { background: color-mix(in srgb, var(--accent) 28%, transparent); }
                fb-calendar-view .cv-mark, #cv-more-menu .cv-mark { --icon-size: 12px; vertical-align: -1px; margin-right: 4px; color: var(--accent); flex: none; }
                #cv-feeds-dialog .cv-feeds { display: flex; flex-direction: column; gap: 12px; }
                #cv-feeds-dialog .cv-feeds:empty { display: none; }
                #cv-feeds-dialog .cv-feed-row { display: flex; align-items: center; gap: 8px; }
                #cv-feeds-dialog .cv-feed-row > span { flex: 1; min-width: 0; }
                #cv-feeds-dialog .btn { width: auto; flex: none; }
                #cv-feeds-dialog #cv-feed-new { align-self: flex-start; }
                #cv-feeds-dialog .cv-feed-url { flex: 1; min-width: 0; width: auto; }
                #cv-feeds-dialog p { margin: 0; }
                .cv-card .cv-card-body { display: flex; flex-direction: column; gap: 10px; min-width: min(340px, 75vw); max-width: 520px; }
                .cv-card .cv-card-line { display: flex; align-items: flex-start; gap: 10px; color: var(--text-muted); text-decoration: none; overflow-wrap: anywhere; white-space: pre-line; }
                .cv-card .cv-card-line sac-icon { --icon-size: 16px; flex: none; margin-top: 2px; }
                .cv-card .cv-card-line.lead { color: var(--text); font-weight: 600; }
                .cv-card .cv-card-line.lead sac-icon, .cv-card .cv-card-line.src sac-icon { color: var(--accent); }
                .cv-card a.cv-card-line:hover span { color: var(--text); text-decoration: underline; }
                /* A space's entry: its colour on the chip (sourceStyle), a dot in the agenda. */
                fb-calendar-view .cv-src-dot { display: inline-block; width: 8px; height: 8px; border-radius: 50%; background: var(--accent); margin-right: 6px; vertical-align: 1px; }
                fb-calendar-view .cv-chip-time {
                    color: var(--text-muted);
                    margin-right: 4px;
                    font-variant-numeric: tabular-nums;
                }
                fb-calendar-view .cv-more {
                    font: inherit;
                    font-size: 10px;
                    color: var(--text-muted);
                    padding: 0 0 0 6px;
                    flex-shrink: 0;
                    align-self: flex-start;
                    background: none;
                    border: 0;
                    cursor: pointer;
                }
                fb-calendar-view .cv-more:hover,
                fb-calendar-view .cv-more:focus-visible { color: var(--text); text-decoration: underline; }

                /* --- MAIN PANE: EDITOR ---------------------------------------- */
                fb-calendar-view .cv-back-btn {
                    display: inline-flex;
                    align-items: center;
                    gap: 6px;
                    align-self: flex-start;
                    background: var(--hover);
                    border: 1px solid var(--border);
                    border-radius: var(--radius-m);
                    color: var(--text-muted);
                    font-family: inherit;
                    font-size: 12px;
                    font-weight: 600;
                    padding: 6px 14px 6px 8px;
                    cursor: pointer;
                    margin-bottom: 22px;
                    transition: background 0.15s, color 0.15s, border-color 0.15s;
                }
                fb-calendar-view .cv-back-btn:hover {
                    background: var(--accent-tint);
                    color: var(--text);
                    border-color: var(--accent);
                }
                fb-calendar-view .cv-back-btn sac-icon { --icon-size: 14px; }
                fb-calendar-view .cv-editor-wrap {
                    flex: 1;
                    display: flex;
                    flex-direction: column;
                    min-height: 0;
                }
                fb-calendar-view .cv-editor-body {
                    flex: 1;
                    overflow: auto;
                    /* clamp(), not a breakpoint: roomy on a monitor, tight
                       on a phone. */
                    padding: clamp(1.25rem, 4vw, 36px) clamp(1rem, 5vw, 56px);
                }
                fb-calendar-view .cv-title-input {
                    width: 100%;
                    font-family: 'Outfit', sans-serif;
                    font-weight: 800;
                    font-size: 1.75rem;
                    letter-spacing: -0.02em;
                    background: none;
                    border: none;
                    color: var(--text);
                    outline: none;
                    margin-bottom: 18px;
                    padding: 0;
                }
                fb-calendar-view .cv-title-input::placeholder {
                    color: var(--text-muted);
                    opacity: 0.4;
                }
                fb-calendar-view .cv-field {
                    display: flex;
                    flex-direction: column;
                    gap: 6px;
                    margin-bottom: 16px;
                }
                fb-calendar-view .cv-field label {
                    font-family: 'Outfit', sans-serif;
                    font-weight: 700;
                    font-size: 10px;
                    text-transform: uppercase;
                    letter-spacing: 0.1em;
                    color: var(--text-muted);
                }
                fb-calendar-view .cv-field-row {
                    display: flex;
                    gap: 20px;
                    flex-wrap: wrap;
                }
                /* Phone: the row wraps into a column; the fields' own bottom
                   margin is the spacing, no row gap on top of it. */
                @media (max-width: 768px) {
                    fb-calendar-view .cv-field-row { row-gap: 0; }
                }
                /* Field look (16px on touch) and the select chevron come from
                   the kit's global form rules — only sizing lives here. */
                fb-calendar-view .cv-date-input,
                fb-calendar-view .cv-text-input {
                    outline: none;
                    max-width: 260px;
                }
                fb-calendar-view .cv-select-wrap { max-width: 260px; }
                fb-calendar-view .cv-text-input { max-width: 420px; width: 100%; }
                /* The kit's switch sizes to its label; a gap keeps the
                   switch off the text. */
                fb-calendar-view .cv-allday-toggle {
                    display: inline-flex;
                    gap: 12px;
                    margin-bottom: 16px;
                }
                fb-calendar-view .cv-desc-input {
                    display: block;
                    width: 100%;
                    min-height: 160px;
                    background: var(--field);
                    border: 1px solid var(--border);
                    border-radius: var(--radius-m);
                    color: var(--text);
                    font-family: inherit;
                    font-size: 14px;
                    line-height: 1.6;
                    outline: none;
                    resize: none;
                    padding: 12px 14px;
                    overflow: hidden;
                    transition: border-color 0.15s;
                }
                fb-calendar-view .cv-desc-input:focus { border-color: var(--accent); }
                fb-calendar-view .cv-desc-input::placeholder {
                    color: var(--text-muted);
                    opacity: 0.55;
                }
                fb-calendar-view .cv-editor-footer {
                    display: flex;
                    align-items: center;
                    gap: 12px;
                    min-height: 32px;
                    padding: 8px clamp(1rem, 4vw, 20px);
                    padding-bottom: calc(8px + env(safe-area-inset-bottom, 0px));
                    border-top: 1px solid var(--border);
                    background: var(--panel);
                    font-size: 11px;
                    color: var(--text-muted);
                    flex-shrink: 0;
                }
                fb-calendar-view .cv-hint { color: var(--accent-warm); }
            </style>

            <sac-split class="cv-split" id="split" collapse show="start"
                       position="${this._splitPosition()}" min-start="260px" min-end="480px"
                       back-label="${fb.t("fb.route.calendar", "Calendar")}" aria-label="${fb.t("fb.calendar.resize", "Resize the agenda")}">
                <aside class="cv-list-pane" slot="start">
                    <div class="cv-month-nav">
                        <button class="icon-btn" id="cv-prev" title="${fb.t("fb.calendar.prev", "Previous month")}" aria-label="${fb.t("fb.calendar.prev", "Previous month")}"><sac-icon name="chevron-left"></sac-icon></button>
                        <div class="cv-month-title" id="cv-month-title"></div>
                        <button class="icon-btn" id="cv-next" title="${fb.t("fb.calendar.next", "Next month")}" aria-label="${fb.t("fb.calendar.next", "Next month")}"><sac-icon name="chevron-right"></sac-icon></button>
                    </div>
                    <div class="cv-list-header">
                        <span class="cv-list-title" id="cv-list-title">${fb.t("fb.calendar.agenda", "Agenda")}</span>
                        <button class="icon-btn" id="cv-today-btn" title="${fb.t("fb.calendar.today", "Jump to today")}" aria-label="${fb.t("fb.calendar.today", "Jump to today")}"><sac-icon name="clock"></sac-icon></button>
                        <button class="icon-btn" id="cv-new-btn" title="${fb.t("fb.calendar.new", "New event")}" aria-label="${fb.t("fb.calendar.new", "New event")}"><sac-icon name="plus"></sac-icon></button>
                        <button class="icon-btn danger" id="cv-delete-marked" hidden title="${fb.t("fb.calendar.delete-marked", "Delete selected")}" aria-label="${fb.t("fb.calendar.delete-marked", "Delete selected")}"><sac-icon name="trash"></sac-icon></button>
                        <button class="icon-btn" id="cv-clear-marks" hidden title="${fb.t("fb.calendar.clear-marks", "Clear selection")}" aria-label="${fb.t("fb.calendar.clear-marks", "Clear selection")}"><sac-icon name="close"></sac-icon></button>
                    </div>
                    <div class="cv-items fb-scroll-fade" id="cv-agenda"></div>
                </aside>

                <main class="cv-main-pane" slot="end">
                    <div class="cv-grid-wrap" id="cv-grid-wrap">
                        <div class="cv-weekdays" id="cv-weekdays"></div>
                        <div class="cv-grid" id="cv-grid"></div>
                    </div>
                    <div class="cv-editor-wrap" id="cv-editor-wrap" hidden>
                        <div class="cv-editor-body">
                            <button class="cv-back-btn" id="cv-back" type="button">
                                <sac-icon name="chevron-left"></sac-icon> ${fb.t("fb.calendar.back", "Back to calendar")}
                            </button>
                            <input id="cv-title" class="cv-title-input" placeholder="${fb.t("fb.calendar.title-placeholder", "What's happening?")}"/>
                            <sac-toggle id="cv-allday" class="cv-allday-toggle" label="${fb.t("fb.calendar.all-day", "All day")}"></sac-toggle>
                            <div class="cv-field-row">
                                <div class="cv-field">
                                    <label for="cv-start">${fb.t("fb.calendar.starts", "Starts")}</label>
                                    <input id="cv-start" class="cv-date-input"/>
                                </div>
                                <div class="cv-field">
                                    <label for="cv-end">${fb.t("fb.calendar.ends", "Ends")}</label>
                                    <input id="cv-end" class="cv-date-input"/>
                                </div>
                                <div class="cv-field">
                                    <label for="cv-reminder">${fb.t("fb.calendar.reminder", "Reminder")}</label>
                                    <span class="select cv-select-wrap"><select id="cv-reminder" class="cv-select">
                                        <option value="">${fb.t("fb.calendar.rem-none", "No reminder")}</option>
                                        <option value="0">${fb.t("fb.calendar.rem-start", "At start")}</option>
                                        <option value="5">${fb.t("fb.calendar.rem-min", "{n} minutes before", { n: 5 })}</option>
                                        <option value="15">${fb.t("fb.calendar.rem-min", "{n} minutes before", { n: 15 })}</option>
                                        <option value="30">${fb.t("fb.calendar.rem-min", "{n} minutes before", { n: 30 })}</option>
                                        <option value="60">${fb.t("fb.calendar.rem-hour", "1 hour before")}</option>
                                        <option value="120">${fb.t("fb.calendar.rem-hours", "{n} hours before", { n: 2 })}</option>
                                        <option value="1440">${fb.t("fb.calendar.rem-day", "1 day before")}</option>
                                    </select></span>
                                </div>
                                <div class="cv-field">
                                    <label for="cv-repeat">${fb.t("fb.calendar.repeat", "Repeat")}</label>
                                    <span class="select cv-select-wrap"><select id="cv-repeat" class="cv-select">
                                        <option value="">${fb.t("fb.calendar.rep-never", "Never")}</option>
                                        <option value="FREQ=DAILY">${fb.t("fb.calendar.rep-daily", "Daily")}</option>
                                        <option value="FREQ=WEEKLY">${fb.t("fb.calendar.rep-weekly", "Weekly")}</option>
                                        <option value="FREQ=WEEKLY;INTERVAL=2">${fb.t("fb.calendar.rep-2weeks", "Every 2 weeks")}</option>
                                        <option value="FREQ=MONTHLY">${fb.t("fb.calendar.rep-monthly", "Monthly")}</option>
                                        <option value="FREQ=YEARLY">${fb.t("fb.calendar.rep-yearly", "Yearly")}</option>
                                    </select></span>
                                </div>
                            </div>
                            <div class="cv-field">
                                <label for="cv-location">${fb.t("fb.calendar.location", "Location")}</label>
                                <input id="cv-location" class="cv-text-input" placeholder="${fb.t("fb.calendar.location-placeholder", "Where?")}"/>
                            </div>
                            <div class="cv-field">
                                <label for="cv-desc">${fb.t("fb.calendar.notes", "Notes")}</label>
                                <textarea id="cv-desc" class="cv-desc-input" placeholder="${fb.t("fb.calendar.notes-placeholder", "Anything else worth remembering?")}"></textarea>
                            </div>
                        </div>
                        <footer class="cv-editor-footer">
                            <span id="cv-timestamp"></span>
                            <span class="cv-hint" id="cv-hint"></span>
                        </footer>
                    </div>
                </main>
            </sac-split>
        `;
        this.attachHandlers();
    }

    /** The divider position the user left last time (per browser), else the
     *  default. A convenience only — storage may be unavailable. */
    _splitPosition() {
        try { return localStorage.getItem("fb.calendar.split") || "28%"; }
        catch { return "28%"; }
    }

    attachHandlers() {
        const split = this.querySelector("#split");
        split.addEventListener("sac:resize", (e) => {
            try { localStorage.setItem("fb.calendar.split", e.detail.position); } catch { /* ignore */ }
        });
        // Collapsed (phone): the back bar closes the editor — the same as
        // the editor's own back button on a wide screen.
        split.addEventListener("sac:split-back", () => { if (this.editing) this.closeEditor(); });

        this.querySelector("#cv-prev").addEventListener("click", () => this.navMonth(-1));
        this.querySelector("#cv-next").addEventListener("click", () => this.navMonth(1));
        this.querySelector("#cv-today-btn").addEventListener("click", () => this.goToday());
        this.querySelector("#cv-new-btn").addEventListener("click", () => this.createEvent());
        this.querySelector("#cv-back").addEventListener("click", () => this.closeEditor());

        const debounced = ["#cv-title", "#cv-location", "#cv-desc"];
        for (const sel of debounced) {
            const el = this.querySelector(sel);
            el.addEventListener("input", () => {
                if (sel === "#cv-desc") this.autosizeDesc();
                this.scheduleAutoSave();
            });
            el.addEventListener("blur", () => this.flushSave());
        }
        fb.format.attachInput(this.querySelector("#cv-start"), { time: true });
        fb.format.attachInput(this.querySelector("#cv-end"), { time: true });
        this.querySelector("#cv-start").addEventListener("change", () => this.saveEditing());
        this.querySelector("#cv-end").addEventListener("change", () => this.saveEditing());
        this.querySelector("#cv-reminder").addEventListener("change", () => this.saveEditing());
        this.querySelector("#cv-repeat").addEventListener("change", () => this.saveEditing());
        this.querySelector("#cv-allday").addEventListener("sac:change", (e) => {
            const allDay = e.detail.value;
            // All day on, then off again: the times come back, not 09:00.
            if (allDay) this._rememberTimes();
            this._applyAllDayMode(allDay);
            if (!allDay) this._restoreTimes();
            this.saveEditing();
        });
    }

    navMonth(delta) {
        this.cursor = new Date(this.cursor.getFullYear(), this.cursor.getMonth() + delta, 1);
        this.loadEvents();
    }

    goToday() {
        const now = new Date();
        this.cursor = new Date(now.getFullYear(), now.getMonth(), 1);
        this.selectedDay = FbCalendarView.dayKey(now);
        this.loadEvents();
    }

    _eventsByDay() {
        const map = new Map();
        const put = (key, e) => {
            if (!map.has(key)) map.set(key, []);
            map.get(key).push(e);
        };
        for (const e of this.events) {
            // All-day events are dates (startDate .. endDate, end exclusive):
            // placed by the date strings, never through a time zone.
            if (e.allDay && e.startDate) {
                const end = e.endDate || FbCalendarView.addDays(e.startDate, 1);
                let key = e.startDate;
                for (let i = 0; key < end && i < 62; i++, key = FbCalendarView.addDays(key, 1))
                    put(key, i === 0 ? e : { ...e, _cont: true });
                continue;
            }
            // Every day the event touches: the first carries it as is, the
            // following ones a `_cont` copy (no start time, dimmed).
            const s = new Date(e.startAt);
            const end = e.endAt ? new Date(e.endAt) : s;
            // A timed event ending at midnight doesn't touch that day.
            const last = new Date(end.getTime() - (e.allDay || end.getTime() === s.getTime() ? 0 : 1));
            const d = new Date(s.getFullYear(), s.getMonth(), s.getDate());
            for (let i = 0; d <= last && i < 62; i++, d.setDate(d.getDate() + 1))
                put(FbCalendarView.dayKey(d), i === 0 ? e : { ...e, _cont: true });
        }
        // Within a day: all-day and continuing events first, then by time.
        const rank = (e) => (e.allDay || e._cont ? 0 : 1);
        for (const list of map.values())
            list.sort((a, b) => rank(a) - rank(b) || new Date(a.startAt) - new Date(b.startAt));
        return map;
    }

    renderMonth() {
        this.querySelector("#cv-month-title").textContent =
            fb.format.monthYear(this.cursor);
        this.renderGrid();
        this.renderAgenda();
    }

    renderGrid() {
        // Weekday header — derive localized names from a known Monday.
        const weekdaysEl = this.querySelector("#cv-weekdays");
        const someMonday = new Date(2024, 0, 1); // Mon Jan 1 2024
        weekdaysEl.innerHTML = Array.from({ length: 7 }, (_, i) => {
            const d = new Date(someMonday.getFullYear(), someMonday.getMonth(), someMonday.getDate() + i);
            return `<div class="cv-weekday">${fb.format.weekday(d)}</div>`;
        }).join("");

        const byDay = this._eventsByDay();
        const start = this._gridStart();
        const todayKey = FbCalendarView.dayKey(new Date());
        const month = this.cursor.getMonth();
        const MAX_CHIPS = 3;

        const cells = [];
        for (let i = 0; i < 42; i++) {
            const d = new Date(start.getFullYear(), start.getMonth(), start.getDate() + i);
            const key = FbCalendarView.dayKey(d);
            const dayEvents = byDay.get(key) || [];
            const classes = [
                "cv-day",
                d.getMonth() !== month ? "other-month" : "",
                key === todayKey ? "today" : "",
                key === this.selectedDay ? "selected" : "",
            ].filter(Boolean).join(" ");

            const chips = dayEvents.slice(0, MAX_CHIPS).map(e => {
                const time = e.allDay || e._cont ? "" : fb.format.time(e.startAt);
                const mark = FbCalendarView.mark(e);
                const from = e._source ? ` · ${escapeHtml(e._source.name || e._source.slug)}` : "";
                return `<div class="cv-chip ${e.allDay ? "all-day" : ""} ${e._cont ? "cont" : ""} ${e._birthday ? "birthday" : ""} ${e._source ? "from-space" : ""}" data-id="${e.id}"${FbCalendarView.sourceStyle(e)} title="${escapeHtml(e.title || fb.t("fb.calendar.untitled", "Untitled"))}${from}">
                            ${time ? `<span class="cv-chip-time">${time}</span>` : ""}${mark}${escapeHtml(e.title || fb.t("fb.calendar.untitled", "Untitled"))}
                        </div>`;
            }).join("");
            const more = dayEvents.length - MAX_CHIPS;

            cells.push(`
                <div class="${classes}" data-key="${key}">
                    <div class="cv-day-num">${d.getDate()}</div>
                    ${chips}
                    ${more > 0 ? `<button type="button" class="cv-more" aria-label="${fb.t("fb.calendar.all-events", "All {n} events", { n: dayEvents.length })}">${fb.t("fb.calendar.more", "+{n} more", { n: more })}</button>` : ""}
                </div>
            `);
        }
        const grid = this.querySelector("#cv-grid");
        grid.innerHTML = cells.join("");

        grid.querySelectorAll(".cv-day").forEach(cell => {
            cell.addEventListener("click", (e) => {
                if (e.target.closest(".cv-chip")) return;
                this.selectedDay = cell.dataset.key;
                this.renderGrid();
                this.renderAgenda();
            });
            cell.addEventListener("dblclick", (e) => {
                if (e.target.closest(".cv-chip") || !this.canCreate()) return;
                this.selectedDay = cell.dataset.key;
                this.createEvent(cell.dataset.key);
            });
            cell.querySelectorAll(".cv-chip").forEach(chip => {
                chip.addEventListener("click", (e) => {
                    e.stopPropagation();
                    this.openById(chip.dataset.id);
                });
            });
            cell.querySelector(".cv-more")?.addEventListener("click", (e) => {
                e.stopPropagation();
                this._moreMenu(cell, e.currentTarget);
            });
            cell.querySelector(".cv-more")?.addEventListener("dblclick", (e) => e.stopPropagation());
        });
    }

    /** "+N more": a kit menu at the day listing all its events; picking
     *  one opens it. Escape / a click elsewhere closes it (sac-menu). */
    _moreMenu(cell, anchor) {
        this.querySelector("#cv-more-menu")?.remove();
        const menu = document.createElement("sac-menu");
        menu.id = "cv-more-menu";
        for (const ev of this._eventsByDay().get(cell.dataset.key) || []) {
            const b = document.createElement("button");
            b.type = "button";
            b.dataset.action = ev.id;
            const t = ev.allDay || ev._cont ? fb.t("fb.calendar.all-day-short", "all day") : fb.format.time(ev.startAt);
            b.innerHTML = `<span class="cv-chip-time">${t}</span> ${FbCalendarView.mark(ev)}${escapeHtml(ev.title || fb.t("fb.calendar.untitled", "Untitled"))}`;
            menu.appendChild(b);
        }
        menu.addEventListener("sac:select", (ev) => {
            menu.remove();
            this.openById(ev.detail.action);
        });
        this.appendChild(menu);
        const r = anchor.getBoundingClientRect();
        requestAnimationFrame(() => {
            menu.openAt({ clientX: r.left, clientY: r.bottom });
            menu.querySelector("button")?.focus();
        });
    }

    renderAgenda() {
        const byDay = this._eventsByDay();
        const month = this.cursor.getMonth();
        const todayKey = FbCalendarView.dayKey(new Date());

        // Only cursor-month days, chronological.
        const dayKeys = [...byDay.keys()]
            .filter(k => new Date(k + "T00:00").getMonth() === month)
            .sort();

        const agenda = this.querySelector("#cv-agenda");
        if (dayKeys.length === 0) {
            agenda.innerHTML = `<div class="cv-empty-list">${fb.t("fb.calendar.empty-month", "No events this month.")}</div>`;
            return;
        }

        // With spaces on, every row carries its source's dot (personal's in the accent).
        const dots = this.sourceSpaces().length > 0;
        agenda.innerHTML = dayKeys.map(key => {
            const d = new Date(key + "T00:00");
            const header = `${fb.format.weekday(d)} ${fb.format.dayMonth(d)}`;
            const rows = byDay.get(key).map(e => {
                // A multi-day event's following days: no start time again,
                // dimmed like its grid chip.
                const time = e.allDay || e._cont ? fb.t("fb.calendar.all-day-short", "all day") : fb.format.time(e.startAt);
                const mark = FbCalendarView.mark(e);
                // Only an event of this workspace has a delete — a birthday
                // is the contact's, a space's entry is read-only here.
                const deletable = this.canDelete(e);
                return `
                    <div class="cv-agenda-item ${deletable ? "reveal-on-hover" : ""} ${e.id === this.editing?.id ? "selected" : ""} ${e._cont ? "cont" : ""} ${e._birthday ? "birthday" : ""} ${e._source ? "from-space" : ""}" data-id="${e.id}" data-key="${escapeHtml(`${e.id}@${e.startAt}`)}"${FbCalendarView.sourceStyle(e)}>
                        <span class="cv-agenda-time">${time}</span>
                        <span class="cv-agenda-title">${dots ? `<span class="cv-src-dot" title="${escapeHtml(e._source ? e._source.name || e._source.slug : fb.t("fb.shell.personal", "Personal"))}"></span>` : ""}${mark}${escapeHtml(e.title || fb.t("fb.calendar.untitled", "Untitled"))}</span>
                        ${e.location ? `<span class="cv-agenda-loc">${escapeHtml(e.location)}</span>` : ""}
                        ${deletable ? `<div class="cv-item-actions">
                            <button type="button" class="icon-btn hover-reveal danger cv-item-action delete" data-action="delete" title="${fb.t("fb.common.delete", "Delete")}" aria-label="${fb.t("fb.common.delete", "Delete")}"><sac-icon name="trash"></sac-icon></button>
                        </div>` : ""}
                    </div>
                `;
            }).join("");
            return `
                <div class="cv-agenda-day">
                    <div class="cv-agenda-day-header ${key === todayKey ? "today" : ""}">${header}</div>
                    ${rows}
                </div>
            `;
        }).join("");

        agenda.querySelectorAll(".cv-agenda-item").forEach(el => {
            el.addEventListener("click", (e) => {
                if (e.target.closest(".cv-item-action")) return;
                this._agendaKey = el.dataset.key;
                this.openById(el.dataset.id);
            });
        });
        agenda.querySelectorAll(".cv-item-action.delete").forEach(btn => {
            btn.addEventListener("click", (e) => {
                e.stopPropagation();
                this.removeMany([btn.closest(".cv-agenda-item").dataset.key]);
            });
        });
    }

    /** An event this workspace may delete: its own (not a birthday, not a
     *  space's entry), for a writer. */
    canDelete(e) {
        return !!this.writable && !!e && !e._birthday && !e._source;
    }

    /** An agenda row's context menu: Open, and for an event of this
     *  workspace Delete (the marked ones when several). */
    _rowItems(row) {
        const e = this.events.find((x) => x.id === row.dataset.id);
        if (!e) return null;
        const items = [{ id: "open", label: fb.t("fb.common.open", "Open"), icon: "document",
                         onClick: () => { this._agendaKey = row.dataset.key; this.openById(e.id); } }];
        if (!this.canDelete(e)) return items;
        const marked = this.sel?.marked || [];
        items.push("-", marked.length > 1 && marked.includes(row.dataset.key)
            ? { id: "delete", label: fb.t("fb.calendar.delete-marked", "Delete selected"), icon: "trash", danger: true, onClick: () => this.removeMany(marked) }
            : { id: "delete", label: fb.t("fb.calendar.delete", "Delete event"), icon: "trash", danger: true, onClick: () => this.removeMany([row.dataset.key]) });
        return items;
    }

    /** The agenda row of the open event: the occurrence last opened there,
     *  else its first row. */
    agendaKey() {
        const id = this.editing?.id;
        if (!id) return null;
        if (this._agendaKey?.startsWith(id + "@")) return this._agendaKey;
        return this.querySelector(`#cv-agenda .cv-agenda-item[data-id="${CSS.escape(id)}"]`)?.dataset.key ?? null;
    }

    /** "Agenda" — or, while events are marked, how many, with Delete and
     *  Clear in place of Today and "+". */
    paintListHead() {
        const n = this.sel?.marked.length || 0;
        this.querySelector("#cv-list-title").textContent = n
            ? (n === 1 ? fb.t("fb.calendar.marked-1", "1 selected") : fb.t("fb.calendar.marked", "{n} selected", { n }))
            : fb.t("fb.calendar.agenda", "Agenda");
        this.querySelector("#cv-today-btn").hidden = n > 0;
        this.querySelector("#cv-new-btn").hidden = !this.canCreate() || n > 0;
        this.querySelector("#cv-delete-marked").hidden = n === 0;
        this.querySelector("#cv-clear-marks").hidden = n === 0;
    }

    /** Delete on the keys or the head's trash: the marked events (an
     *  occurrence stands for its series), asked once. */
    async removeMany(keys) {
        if (!this.writable) return;
        const ids = [...new Set(keys.map((k) => k.slice(0, k.indexOf("@"))))];
        const events = ids.map((id) => this.events.find((e) => e.id === id)).filter(Boolean);
        if (!events.length) return;
        if (events.length === 1 && events[0].id === this.editing?.id) { await this.deleteEditing(); this.sel.clear(); return; }
        const one = events.length === 1;
        const series = events.some((e) => e.rRule);
        const result = await sac.dialog.confirm({
            title: one ? fb.t("fb.calendar.delete-title", "Delete this event?") : fb.t("fb.calendar.delete-title-n", "Delete {n} events?", { n: events.length }),
            message: one
                ? (series
                    ? fb.t("fb.calendar.delete-msg-series", "This event repeats — the whole series moves to the trash; its reminders are dropped.")
                    : fb.t("fb.calendar.delete-msg", "This event moves to the trash; its reminders are dropped."))
                : (series
                    ? fb.t("fb.calendar.delete-msg-n-series", "They move to the trash — a repeating one with its whole series; their reminders are dropped.")
                    : fb.t("fb.calendar.delete-msg-n", "They move to the trash; their reminders are dropped.")),
            buttons: [
                { action: "cancel", label: fb.t("fb.common.cancel", "Cancel"), kind: "default" },
                { action: "delete", label: fb.t("fb.common.delete", "Delete"), kind: "destructive", armAfterMs: 2000 },
            ],
        });
        if (result !== "delete") return;
        const open = this.editing?.id && ids.includes(this.editing.id);
        if (open) {
            clearTimeout(this._saveDebounce);
            this._saveDebounce = null;
            await this._saving;   // nothing of it may land after the delete
        }
        let done = 0, firstError = null;
        for (const e of events) {
            try { await this.api.delete(e.id); done++; }
            catch (err) { firstError ??= err; }
        }
        this.sel.clear();
        if (open) this._discardEditor();
        await this.loadEvents();
        const failed = (err) => fb.errors.text(err, fb.t("fb.calendar.delete-failed", "Couldn't delete the event."));
        if (firstError && one) window.sac?.toast?.(failed(firstError), { kind: "error" });
        else if (firstError) window.sac?.toast?.(fb.t("fb.calendar.delete-some-failed", "{done} moved to the trash; {failed} couldn't be deleted: {reason}",
            { done, failed: events.length - done, reason: failed(firstError) }), { kind: "error" });
        else if (!one) window.sac?.toast?.(fb.t("fb.calendar.deleted-n", "{n} events moved to the trash.", { n: done }));
    }

    async openById(id) {
        await this.flushSave();
        const evt = this.events.find(e => e.id === id);
        if (!evt) return;
        // A birthday is the contact's: a brief card, the contact one click away.
        if (evt._birthday) { this.birthdayDialog(evt._birthday, evt._source); return; }
        // A space's event is read-only here: a brief card, its space one click away.
        if (evt._source) { this.sourceDialog(evt); return; }
        if (evt.isRecurringInstance) {
            // Instances share the master's id and carry a shifted startAt —
            // editing must happen on the master or a blur would silently
            // move the whole series' start to this occurrence.
            try {
                const master = await this.api.get(id);
                if (master) { this._openEditor(master); return; }
            } catch (err) {
                console.error("[fb-calendar-view] master fetch failed:", err);
                return;
            }
        }
        this._openEditor(evt);
    }

    createEvent(dayStr) {
        const key = dayStr || this.selectedDay || FbCalendarView.dayKey(new Date());
        const now = new Date();
        let start;
        if (key === FbCalendarView.dayKey(now)) {
            start = new Date(now);
            start.setMinutes(0, 0, 0);
            start.setHours(start.getHours() + 1);
        } else {
            const [y, m, d] = key.split("-").map(Number);
            start = new Date(y, m - 1, d, 9, 0, 0, 0);
        }
        const end = new Date(start.getTime() + 3600_000);
        const draft = {
            id: null,
            title: "",
            allDay: false,
            startAt: start.toISOString(),
            endAt: end.toISOString(),
            location: null,
            reminderMinutes: null,
            rRule: null,
            description: null,
        };
        this._openEditor(draft);
    }

    _openEditor(evt) {
        this.editing = evt;
        this._fillEditor(evt);
        this.querySelector("#cv-grid-wrap").hidden = true;
        this.querySelector("#cv-editor-wrap").hidden = false;
        // Collapsed (phone): bring the editor forward over the agenda.
        this.querySelector("#split").show = "end";
        this._refreshFooter();
        fb.toolbar.set([
            {
                icon:    "chevron-left",
                title:   fb.t("fb.calendar.back", "Back to calendar"),
                onClick: () => this.closeEditor()
            },
            ...(this.writable === false ? [] : [{
                icon:    "trash",
                title:   fb.t("fb.calendar.delete", "Delete event"),
                onClick: () => this.deleteEditing()
            }])
        ]);
        if (!evt.id && this.writable !== false) this.querySelector("#cv-title").focus();
        requestAnimationFrame(() => this.autosizeDesc());
        this.renderAgenda();
    }

    _fillEditor(e) {
        // The times to bring back when All day is switched off: a saved
        // all-day event keeps its stored time only if it has one (they are
        // stored at local midnight, which is no time at all).
        this._timeMemo = null;
        this.querySelector("#cv-title").value = e.title || "";
        this.querySelector("#cv-allday").checked = !!e.allDay;
        this._applyAllDayMode(!!e.allDay);
        const start = this.querySelector("#cv-start");
        const end = this.querySelector("#cv-end");
        if (e.allDay && e.startDate) {
            // Dates, shown as they are: the end field is the last day
            // (the stored end is exclusive).
            const last = e.endDate ? FbCalendarView.addDays(e.endDate, -1) : e.startDate;
            fb.format.writeInput(start, FbCalendarView.localDate(e.startDate));
            fb.format.writeInput(end,   FbCalendarView.localDate(last < e.startDate ? e.startDate : last));
        } else {
            fb.format.writeInput(start, e.startAt ? new Date(e.startAt) : null);
            fb.format.writeInput(end,   e.endAt   ? new Date(e.endAt)   : null);
        }
        this.querySelector("#cv-reminder").value = e.reminderMinutes ?? "";
        this._fillRepeat(e.rRule);
        this.querySelector("#cv-location").value = e.location || "";
        this.querySelector("#cv-desc").value = e.description || "";
    }

    /** Map the event's rrule onto a preset; unknown rules (e.g. imported
     *  BYDAY combinations) get a transient "Custom" option so saving
     *  doesn't clobber them. */
    _fillRepeat(rrule) {
        const select = this.querySelector("#cv-repeat");
        select.querySelector("option[data-custom]")?.remove();
        const value = rrule || "";
        if (value && ![...select.options].some(o => o.value === value)) {
            const opt = document.createElement("option");
            opt.value = value;
            opt.textContent = fb.t("fb.calendar.rep-custom", "Custom rule");
            opt.setAttribute("data-custom", "");
            select.appendChild(opt);
        }
        select.value = value;
    }

    /** Keep the start/end times the editor shows before All day hides them. */
    _rememberTimes() {
        const time = (sel) => this.querySelector(sel)?._fbTime?.value || null;
        const start = time("#cv-start");
        if (start) this._timeMemo = { start, end: time("#cv-end") };
    }

    /** All day switched off: put the remembered times back (else the
     *  default stays). */
    _restoreTimes() {
        const memo = this._timeMemo;
        if (!memo) return;
        for (const [sel, hhmm] of [["#cv-start", memo.start], ["#cv-end", memo.end]]) {
            const field = this.querySelector(sel);
            const day = fb.format.readInput(field);
            if (!day || !hhmm) continue;
            const [h, m] = hhmm.split(":").map(Number);
            fb.format.writeInput(field, new Date(day.getFullYear(), day.getMonth(), day.getDate(), h, m));
        }
    }

    /** Switch start/end between a date and a date + time, keeping the day. */
    _applyAllDayMode(allDay) {
        for (const sel of ["#cv-start", "#cv-end"]) {
            fb.format.setInputTime(this.querySelector(sel), !allDay);
        }
    }

    async closeEditor() {
        await this.flushSave();
        this._discardEditor();
    }

    _discardEditor() {
        clearTimeout(this._saveDebounce);
        this._saveDebounce = null;
        this.editing = null;
        this.querySelector("#cv-editor-wrap").hidden = true;
        this.querySelector("#cv-grid-wrap").hidden = false;
        // Collapsed (phone): the agenda is the calendar — back to it.
        this.querySelector("#split").show = "start";
        this.paintToolbar();
        this.renderMonth();
    }

    /** The calendar's own actions while no event is open: .ics in (writers)
     *  and out, and the subscription links. */
    paintToolbar() {
        const items = [];
        // What the personal calendar shows: personal and each space, ✓ when on.
        if (this.workspace === "personal" && this.spaces?.length) {
            const failed = this._failedSources || new Set();
            items.push({
                id: "cv-sources", icon: "layers", title: fb.t("fb.calendar.sources", "Calendars shown"),
                menu: [
                    { action: "personal", label: fb.t("fb.shell.personal", "Personal"), icon: "user", color: "var(--accent)", checked: this.sources.includes("personal") },
                    "-",
                    ...this.spaces.map((s) => ({
                        action: s.id,
                        label: (s.name || s.slug) + (failed.has(s.id) ? ` — ${fb.t("fb.calendar.source-failed", "not loaded")}` : ""),
                        icon: "users",
                        color: s.color ? fb.accents.cssVar(s.color) : "var(--text-muted)",
                        checked: this.sources.includes(s.id),
                    })),
                ],
                onSelect: (source) => this.toggleSource(source),
            });
        }
        if (this.writable) items.push({ id: "cv-import", icon: "upload", title: fb.t("fb.calendar.import", "Import an .ics file"), onClick: () => this.importIcs() });
        items.push({ id: "cv-export", icon: "download", title: fb.t("fb.calendar.export", "Export as an .ics file"), onClick: () => this.exportIcs() });
        items.push({ id: "cv-feeds", icon: "link", title: fb.t("fb.calendar.feeds", "Subscription links"), onClick: () => this.feedsDialog() });
        fb.toolbar.set(items);
    }

    exportIcs() {
        const a = document.createElement("a");
        a.href = this.api.exportUrl();
        a.download = "calendar.ics";
        document.body.appendChild(a);
        a.click();
        a.remove();
    }

    importIcs() {
        const input = document.createElement("input");
        input.type = "file";
        input.accept = ".ics,.ical,.ifb,text/calendar";
        input.addEventListener("change", async () => {
            const file = input.files?.[0];
            if (!file) return;
            try {
                // Floating times (no zone in the file) are this browser's.
                const tz = Intl.DateTimeFormat().resolvedOptions().timeZone;
                const r = await this.api.import(await file.text(), tz);
                const one = r.created === 1;
                sac.toast?.(r.skipped
                    ? (one ? fb.t("fb.calendar.imported-skipped-1", "Imported 1 event; {skipped} were already here or are changed single occurrences.", { skipped: r.skipped })
                        : fb.t("fb.calendar.imported-skipped", "Imported {n} events; {skipped} were already here or are changed single occurrences.", { n: r.created, skipped: r.skipped }))
                    : one ? fb.t("fb.calendar.imported-1", "Imported 1 event.") : fb.t("fb.calendar.imported", "Imported {n} events.", { n: r.created }));
                await this.loadEvents();
            } catch (err) {
                sac.toast?.(fb.errors.text(err, fb.t("fb.calendar.import-failed", "Couldn't import the file.")), { kind: "error" });
            }
        });
        input.click();
    }

    /** A brief read-only card over the calendar (sac-dialog): a title, lines
     *  of [icon, text, href?, lead?, class?] — the first one leading in the
     *  entry's colour — and Close plus one way on. */
    card({ id, title, accent, lines, go, onGo }) {
        const line = ([icon, text, href, lead, cls]) => {
            const el = document.createElement(href ? "a" : "div");
            el.className = "cv-card-line" + (lead ? " lead" : "") + (cls ? ` ${cls}` : "");
            if (href) el.href = href;
            el.innerHTML = `<sac-icon name="${icon}"></sac-icon><span></span>`;
            el.querySelector("span").textContent = text;
            return el;
        };
        const body = document.createElement("div");
        body.className = "cv-card-body";
        if (accent) body.style.setProperty("--accent", accent);
        body.append(...lines.filter(Boolean).map(line));
        const dlg = document.createElement("sac-dialog");
        dlg.id = id;
        dlg.className = "cv-card";
        dlg.setAttribute("title", title);
        dlg.appendChild(body);
        dlg.buttons = [
            { action: "close", label: fb.t("fb.common.close", "Close"), kind: "default" },
            { action: "go", label: go, kind: "primary" },
        ];
        dlg.addEventListener("sac:action", (e) => {
            if (e.detail?.action === "go") onGo();
            dlg.addEventListener("sac:closed", () => dlg.remove(), { once: true });
        });
        document.body.appendChild(dlg);
        setTimeout(() => dlg.open?.(), 0);
    }

    /** A space's line on a card: its name, in its colour. */
    static sourceLine(source) {
        return source ? ["users", source.name || source.slug, null, false, "src"] : null;
    }

    // A birthday in brief: the day and the age, what the person does, how to
    // reach them (mail and phone as links) — and Go to contact, in the space
    // the contact lives in. The details come from the contact; without them
    // the card shows the day alone.
    async birthdayDialog(b, source) {
        const t = (k, f, v) => fb.t(`fb.calendar.${k}`, f, v);
        const ws = source ? `space:${source.slug}` : this.workspace;
        const contacts = fb.api.contacts.in(ws);
        let c = null, org = null;
        try {
            c = await contacts.get(b.contactId);
            if (c?.organisationId) org = await contacts.get(c.organisationId).catch(() => null);
        } catch { /* the day alone */ }
        const [y, m, d] = b.date.split("-").map(Number);
        const when = `${fb.format.longDate(new Date(y, m - 1, d))} ${y}`;
        const age = b.age == null ? null
            : b.date < FbCalendarView.dayKey(new Date()) ? t("bday-turned", "Turned {n}", { n: b.age }) : t("bday-turns", "Turns {n}", { n: b.age });
        const email = (c?.emails || []).find((e) => e.value)?.value;
        const phone = (c?.phones || []).find((p) => p.value)?.value;
        this.card({
            id: "cv-bday-dialog",
            title: b.name,
            accent: source ? (source.color ? fb.accents.cssVar(source.color) : "var(--text-muted)") : null,
            lines: [
                ["fb-gift", [age, when].filter(Boolean).join(" · "), null, true],
                [c?.role, org?.name].some(Boolean) ? ["users", [c?.role, org?.name].filter(Boolean).join(" · ")] : null,
                email ? ["mail", email, `mailto:${email}`] : null,
                phone ? ["fb-phone", phone, `tel:${phone.replace(/[^\d+]/g, "")}`] : null,
                FbCalendarView.sourceLine(source),
            ],
            go: t("bday-open", "Go to contact"),
            onGo: () => fb.desktop.go("contacts", "open", b.contactId, source ? ws : undefined),
        });
    }

    // A space's event in the personal calendar, read-only: when, how often,
    // where, its notes, its space — and Open in <space>, where it is edited.
    sourceDialog(e) {
        const t = (k, f, v) => fb.t(`fb.calendar.${k}`, f, v);
        const s = e._source;
        const dayOf = (key) => { const [y, m, d] = key.split("-").map(Number); return new Date(y, m - 1, d); };
        let when;
        if (e.allDay && e.startDate) {
            const last = FbCalendarView.addDays(e.endDate || FbCalendarView.addDays(e.startDate, 1), -1);
            when = last > e.startDate ? `${fb.format.longDate(dayOf(e.startDate))} – ${fb.format.longDate(dayOf(last))}` : fb.format.longDate(dayOf(e.startDate));
        } else {
            const start = new Date(e.startAt), end = e.endAt ? new Date(e.endAt) : null;
            const sameDay = end && FbCalendarView.dayKey(start) === FbCalendarView.dayKey(end);
            when = `${fb.format.longDate(start)}, ${fb.format.time(start)}`
                + (end ? (sameDay ? ` – ${fb.format.time(end)}` : ` – ${fb.format.longDate(end)}, ${fb.format.time(end)}`) : "");
        }
        this.card({
            id: "cv-source-dialog",
            title: e.title || fb.t("fb.calendar.untitled", "Untitled"),
            accent: s.color ? fb.accents.cssVar(s.color) : "var(--text-muted)",
            lines: [
                ["clock", when, null, true],
                e.rRule ? ["calendar", t("repeats", "Repeats")] : null,
                e.location ? ["pin", e.location] : null,
                e.description ? ["document", e.description] : null,
                FbCalendarView.sourceLine(s),
            ],
            go: t("source-open", "Open in {space}", { space: s.name || s.slug }),
            onGo: () => fb.desktop.go("calendar", "open", e.id, `space:${s.slug}`),
        });
    }

    /** The caller's subscription links of this workspace: each with when it
     *  was made and Revoke; "New link" shows the URL once. */
    async feedsDialog() {
        const dlg = document.createElement("sac-dialog");
        dlg.id = "cv-feeds-dialog";
        dlg.setAttribute("title", fb.t("fb.calendar.feeds", "Subscription links"));
        const body = document.createElement("div");
        body.className = "cv-feeds";
        const fresh = document.createElement("div");
        fresh.className = "cv-feeds";
        const list = document.createElement("div");
        list.className = "cv-feeds";
        let freshId = null;   // the link whose URL is on show — revoking it takes the URL away
        const fill = async () => {
            let feeds = [];
            try { feeds = (await this.api.feeds.list()).feeds || []; }
            catch (err) { sac.toast?.(fb.errors.text(err, fb.t("fb.calendar.feeds-failed", "Couldn't load the links.")), { kind: "error" }); }
            list.replaceChildren(...feeds.map((f) => {
                const row = document.createElement("div");
                row.className = "cv-feed-row";
                const when = document.createElement("span");
                when.textContent = fb.t("fb.calendar.feed-made", "Link made {date}", { date: fb.format.date(new Date(f.createdAt)) });
                const revoke = document.createElement("button");
                revoke.type = "button";
                revoke.className = "btn";
                revoke.dataset.id = f.id;
                revoke.textContent = fb.t("fb.calendar.feed-revoke", "Revoke");
                revoke.addEventListener("click", async () => {
                    try {
                        await this.api.feeds.remove(f.id);
                        if (f.id === freshId) { freshId = null; fresh.replaceChildren(); }
                        await fill();
                    }
                    catch (err) { sac.toast?.(fb.errors.text(err, fb.t("fb.calendar.feeds-failed", "Couldn't load the links.")), { kind: "error" }); }
                });
                row.append(when, revoke);
                return row;
            }));
        };
        const make = document.createElement("button");
        make.type = "button";
        make.className = "btn";
        make.id = "cv-feed-new";
        make.textContent = fb.t("fb.calendar.feed-new", "New link");
        make.addEventListener("click", async () => {
            try {
                const r = await this.api.feeds.create();
                const url = document.createElement("input");
                url.readOnly = true;
                url.value = r.url;
                url.className = "cv-feed-url";
                url.addEventListener("focus", () => url.select());
                const copy = document.createElement("sac-copy-button");
                copy.setAttribute("value", r.url);
                const row = document.createElement("div");
                row.className = "cv-feed-row";
                row.append(url, copy);
                const note = document.createElement("p");
                note.className = "muted";
                note.textContent = fb.t("fb.calendar.feed-once",
                    "Shown once. Add it in your calendar app as a subscription (by URL). Anyone with the link can read this calendar until you revoke it.");
                fresh.replaceChildren(row, note);
                freshId = r.id;
                await fill();
            } catch (err) {
                sac.toast?.(fb.errors.text(err, fb.t("fb.calendar.feed-failed", "Couldn't make a link.")), { kind: "error" });
            }
        });
        body.append(make, fresh, list);
        dlg.appendChild(body);
        dlg.buttons = [{ action: "close", label: fb.t("fb.common.close", "Close"), kind: "default" }];
        dlg.addEventListener("sac:closed", () => dlg.remove(), { once: true });
        document.body.appendChild(dlg);
        await fill();
        setTimeout(() => dlg.open?.(), 0);
    }

    scheduleAutoSave() {
        clearTimeout(this._saveDebounce);
        this._saveDebounce = setTimeout(() => this.saveEditing(), 700);
    }

    async flushSave() {
        clearTimeout(this._saveDebounce);
        this._saveDebounce = null;
        await this.saveEditing();
    }

    autosizeDesc() {
        const el = this.querySelector("#cv-desc");
        if (!el || this.querySelector("#cv-editor-wrap").hidden) return;
        el.style.height = "auto";
        el.style.height = el.scrollHeight + "px";
    }

    _collectForm() {
        const hint = this.querySelector("#cv-hint");
        const title = this.querySelector("#cv-title").value.trim();
        const allDay = this.querySelector("#cv-allday").checked;
        const startAt = fb.format.readInput(this.querySelector("#cv-start"));
        let endAt = fb.format.readInput(this.querySelector("#cv-end"));

        if (!title) {
            hint.textContent = fb.t("fb.calendar.hint-title", "Add a title to save");
            return null;
        }
        if (!startAt) {
            hint.textContent = fb.t("fb.calendar.hint-start", "Start is required");
            return null;
        }
        if (endAt && endAt < startAt) {
            hint.textContent = fb.t("fb.calendar.hint-end", "End can't be before start");
            return null;
        }
        hint.textContent = "";
        const reminderVal = this.querySelector("#cv-reminder").value;
        // All day: the dates the fields show (end exclusive for the server).
        const startDate = allDay ? FbCalendarView.dayKey(startAt) : null;
        const endDate = allDay ? FbCalendarView.addDays(FbCalendarView.dayKey(endAt || startAt), 1) : null;
        return {
            title,
            allDay,
            startAt: startAt.toISOString(),
            endAt: endAt ? endAt.toISOString() : null,
            startDate,
            endDate,
            location: this.querySelector("#cv-location").value.trim() || null,
            reminderMinutes: reminderVal === "" ? null : parseInt(reminderVal, 10),
            rRule: this.querySelector("#cv-repeat").value || null,
            description: this.querySelector("#cv-desc").value || null,
            // The zone the series repeats in: its wall-clock time holds
            // across DST (the server expands recurring events in it).
            timeZone: Intl.DateTimeFormat().resolvedOptions().timeZone || null,
        };
    }

    /** Saves run one after another: a second change while a new event's
     *  first save is still in flight must PUT to the id that save gets back,
     *  never POST a second event. The form is read now; the write waits for
     *  the save ahead of it. */
    saveEditing() {
        if (!this.editing) return Promise.resolve();
        clearTimeout(this._saveDebounce);
        this._saveDebounce = null;
        const e = this.editing;
        const form = this._collectForm();
        if (!form) return Promise.resolve(); // invalid — hint shown, keep local state untouched
        const run = () => this._writeEvent(e, form);
        const next = (this._saving || Promise.resolve()).then(run, run);
        this._saving = next.catch(() => {});
        return next;
    }

    async _writeEvent(e, form) {
        // ISO formats differ between server ("o", 7 fractional digits) and
        // toISOString (3 digits) — compare instants, not strings, so an
        // open-then-close without edits doesn't fire a no-op PUT.
        const sameInstant = (a, b) => {
            if (!a && !b) return true;
            if (!a || !b) return false;
            return new Date(a).getTime() === new Date(b).getTime();
        };
        const unchanged = e.id
            && form.title === e.title
            && form.allDay === !!e.allDay
            && (form.allDay
                ? form.startDate === (e.startDate || null) && form.endDate === (e.endDate || null)
                : sameInstant(form.startAt, e.startAt) && sameInstant(form.endAt, e.endAt))
            && form.location === (e.location || null)
            && form.reminderMinutes === (e.reminderMinutes ?? null)
            && form.rRule === (e.rRule || null)
            && form.description === (e.description || null);
        if (unchanged) return;

        Object.assign(e, form);
        try {
            if (!e.id) {
                const created = await this.api.create(e);
                if (created && created.id) e.id = created.id;
            } else {
                await this.api.update(e.id, e);
            }
            e.updatedAt = new Date().toISOString();
            this._refreshFooter();
            // Re-fetch instead of patching locally: recurring rules fan a
            // single row out into many grid instances only the server
            // computes. renderMonth runs inside loadEvents.
            await this.loadEvents();
        } catch (err) {
            console.error("[fb-calendar-view] save failed:", err);
            this.querySelector("#cv-hint").textContent = fb.t("fb.calendar.save-failed", "Save failed — will retry on next change");
        }
    }

    _refreshFooter() {
        const ts = this.querySelector("#cv-timestamp");
        const hint = this.querySelector("#cv-hint");
        if (!this.editing) { ts.textContent = ""; hint.textContent = ""; return; }
        if (!this.editing.id) {
            ts.textContent = "";
            hint.textContent = fb.t("fb.calendar.hint-unsaved", "Not saved yet — add a title");
        } else {
            ts.textContent = fb.t("fb.calendar.updated", "Updated {when}", { when: this.formatFullTimestamp(this.editing.updatedAt) })
                + (this.editing.rRule ? fb.t("fb.calendar.series-note", " · repeats — edits apply to the whole series") : "");
            hint.textContent = "";
        }
    }

    async deleteEditing() {
        const e = this.editing;
        if (!e) return;
        // Clicking Trash blurs the title, and the blur saves: a new event's
        // first POST may be under way. Its outcome decides — dropping the
        // draft now would let the event land after and come back.
        await this._saving;
        if (this.editing !== e) return;
        if (!e.id) { this._discardEditor(); return; } // unsaved draft — just drop it

        const result = await sac.dialog.confirm({
            title:   fb.t("fb.calendar.delete-title", "Delete this event?"),
            message: e.rRule
                ? fb.t("fb.calendar.delete-msg-series", "This event repeats — the whole series moves to the trash; its reminders are dropped.")
                : fb.t("fb.calendar.delete-msg", "This event moves to the trash; its reminders are dropped."),
            buttons: [
                { action: "cancel", label: fb.t("fb.common.cancel", "Cancel"), kind: "default" },
                { action: "delete", label: fb.t("fb.common.delete", "Delete"), kind: "destructive", armAfterMs: 2000 },
            ],
        });
        if (result !== "delete") return;

        clearTimeout(this._saveDebounce);
        this._saveDebounce = null;
        await this._saving;   // nothing of it may land after the delete
        try {
            await this.api.delete(e.id);
            this.events = this.events.filter(x => x.id !== e.id);
            this._discardEditor();
        } catch (err) {
            console.error("[fb-calendar-view] delete failed:", err);
            window.sac?.toast?.(fb.errors.text(err, fb.t("fb.calendar.delete-failed", "Couldn't delete the event.")), { kind: "error" });
        }
    }

    formatFullTimestamp(iso) {
        return iso ? fb.format.dateTime(iso) : "";
    }
}

function escapeHtml(s) {
    return String(s).replace(/[&<>"']/g, c => ({"&":"&amp;","<":"&lt;",">":"&gt;","\"":"&quot;","'":"&#39;"}[c]));
}

customElements.define("fb-calendar-view", FbCalendarView);
sac.router.register("#/calendar", "fb-calendar-view", { label: "Calendar", icon: "calendar", palette: false });
