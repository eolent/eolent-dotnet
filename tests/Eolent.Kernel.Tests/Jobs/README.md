# Pinned holidays

`holidays.json` is a copy of `conformance/data/holidays.json` of the hub repository (commit `68d9e86`), [eolent/eolent](https://github.com/eolent/eolent): the public holidays of the built-in working-day calendars of `spec/jobs.md` section 6, for the current and the next year. `CalendarTests` checks the kernel's calendars against it, so a holiday library update that changes a day fails here. Copy the file again when the hub extends it (each year).
