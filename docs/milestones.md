# Milestones

How Shoko Scraper was built, and what is still to be checked on live servers. Releases are in
[CHANGELOG.md](../CHANGELOG.md).

## v1: identity files ([design](design-bible.md))

| Milestone | State |
|---|---|
| M0 — API spike | **done** |
| M1 — Shoko-free core | **done** |
| M2 — Plugin skeleton loading in Shoko 6 | **done**, checked on a live server |
| M3 — Identity resolver and dry-run audit | **done**, 5 real series audited |
| M4 — Worker, writes, bulk actions | **done**, owner's acceptance run good (2026-12-02) |
| M5 — Hardening and release (with the v1.1 dashboard folded in) | **done**: released as 1.1.0; T1 to T11 passed with v2 (A-T8) |

## v2: artwork and fanart.tv ([design](artwork-design-bible.md))

| Milestone | State |
|---|---|
| A0 — Artwork API and naming spike | **done**; two naming-table entries still to record (bible section 5) |
| F0/F1 — fanart.tv image contributor | **done** (F-T1 passed live) |
| A1 — Artwork core: image selector and planner | **done**: planner golden cases, selector and v1-contract tests |
| A2 — Image diff and ledger v2 | **done**: copy, hard link, stale, budget, purge and migration tests |
| A3 — Shoko images and the audit's artwork preview | **done** |
| A4 — Artwork written by the worker | **done**: A-T1 to A-T6 passed |
| A5 — Hardening and release | **done**: A-T7 to A-T9 and v1 T1 to T11 passed; **v2.0.0 released 2026-12-03** |

## Numbering modes ([design](numbering-modes-design.md))

| Milestone | State |
|---|---|
| N1 — Core (TMDB, absolute, AniDB) | **done**: golden cases per mode, mode-switch test |
| N2 — Resolver (absolute and AniDB numbers) | **done**: shown in the dry-run audit |
| N3 — Setting, page, artwork | **done**: shipped in 1.5.0 and 2.0.0 |
| N0, N-T1, N-T2 — Server checks and acceptance | **to do** on live servers: Jellyfin absolute display order, Plex absolute ordering, nested entry folders, Jellyfin's AniDB plugin, switching modes |
