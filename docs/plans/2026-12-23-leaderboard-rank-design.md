# Leaderboard rank and neighbours

**Intent:** see my current rank on each project, and the people just above and
below me, so a Grafana panel can show how close I am to overtaking or being
overtaken.

## Goals

Rank is by bytes downloaded. All data comes from the `downloader_bytes` map in
the stats response that is already fetched; no extra API calls.

| Metric | Labels | Value |
|---|---|---|
| `archiveteam_project_user_rank` | `name`, `username` | configured user's position, 1 = top |
| `archiveteam_project_downloaders` | `name` | number of ranked downloaders |
| `archiveteam_project_leaderboard_bytes` | `name`, `username` | bytes for the user and neighbours |
| `archiveteam_project_leaderboard_rank` | `name`, `username` | rank for the same people |

- 3 neighbours each side by default; `LEADERBOARD_NEIGHBORS` changes it (0-100), and 0
  turns the leaderboard metrics off (rank and downloader count remain).
- Fewer neighbours are shown near the top or bottom.
- Tied users share a rank (1, 2, 2, 4). Ties are ordered by name, so output is stable.
- Series for people who move out of range are removed.
- If the user is not on a project's board, no rank or leaderboard series exist for it.
- Leaderboard usernames are exported verbatim. The existing sanitizing strips
  punctuation, which could merge two people into one series.

## Non-goals

Grafana dashboards; gap or overtake-time metrics (derivable in PromQL); any
change to existing metrics.

## Approaches

1. **Dedicated leaderboard metrics (chosen).** Bounded cardinality, existing
   dashboards unaffected.
2. Add neighbours to `archiveteam_project_user_bytes`. Fewer metrics, but
   existing queries that do not filter on username would start returning rivals.
3. Export every downloader and rank in PromQL. Simplest exporter, but thousands
   of series per project.
