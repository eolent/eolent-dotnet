# Data from the application this one replaces

`eolent db import` describes the old database; `eolent load add` makes `src/<App>.Load` and `load/mapping.json` and lists what it could not fill in; `eolent load plan` shows what a run would do and writes nothing; `eolent load run`, `check` and `close` follow.

- Do not write a script that inserts rows: the load goes through the modules' creates and checks the result.
- Never commit `load/load-key.env`, `load/users.csv`, `load/merge.csv` or `load/report/`.
- Pass `--confirm` or `--confirm-changes` only with the consent of the owner of the data.
- Nobody writes in the application from the start of a check to the close.

Variables, commands and what to read in a large database: `docs/load.md` of eolent-dotnet.
