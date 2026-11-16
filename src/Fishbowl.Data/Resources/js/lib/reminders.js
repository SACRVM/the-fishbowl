/**
 * fb.reminders — the reminder choices an event offers, in one place: the
 * calendar's editor and Mail's "add to the calendar" ask with the same list.
 *
 *   fb.reminders.label(minutes)    "15 minutes before", "1 day before";
 *                                  null → "No reminder"
 *   fb.reminders.choices(...also)  [{ minutes, label }]: no reminder, then
 *                                  the presets, plus any other minutes named
 *                                  in `also` (an event's own, a file's) in
 *                                  order — so a stored reminder is never
 *                                  shown blank, and never lost by a save.
 */
(function () {
    if (!window.fb) return;

    const PRESETS = [0, 5, 15, 30, 60, 120, 1440];
    const t = (k, f, v) => fb.t(`fb.calendar.${k}`, f, v);

    function label(minutes) {
        if (minutes == null) return t("rem-none", "No reminder");
        if (minutes === 0) return t("rem-start", "At start");
        if (minutes % 1440 === 0) {
            const n = minutes / 1440;
            return n === 1 ? t("rem-day", "1 day before") : t("rem-days", "{n} days before", { n });
        }
        if (minutes % 60 === 0) {
            const n = minutes / 60;
            return n === 1 ? t("rem-hour", "1 hour before") : t("rem-hours", "{n} hours before", { n });
        }
        return minutes === 1 ? t("rem-min-1", "1 minute before") : t("rem-min", "{n} minutes before", { n: minutes });
    }

    function choices(...also) {
        const all = new Set(PRESETS);
        for (const m of also) if (Number.isInteger(m) && m >= 0) all.add(m);
        return [null, ...[...all].sort((a, b) => a - b)].map((minutes) => ({ minutes, label: label(minutes) }));
    }

    fb.reminders = { PRESETS, label, choices };
})();
