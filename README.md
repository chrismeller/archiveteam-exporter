# ArchiveTeam.Exporter
Prometheus exporter for ArchiveTeam stats.

## Leaderboard

Rank is by bytes downloaded.

| Metric | Labels | Value |
|---|---|---|
| `archiveteam_project_user_rank` | `name`, `username` | your rank, 1 = top |
| `archiveteam_project_downloaders` | `name` | number of downloaders |
| `archiveteam_project_leaderboard_bytes` | `name`, `username` | bytes for you and your nearest neighbors |
| `archiveteam_project_leaderboard_rank` | `name`, `username` | rank for the same people |

`LEADERBOARD_NEIGHBORS` sets how many people to show on each side of you (0-100, default 3; 0 turns the two
`leaderboard` metrics off).

Bytes between you and each neighbor (positive means they are ahead):

```promql
archiveteam_project_leaderboard_bytes - on(name) group_left archiveteam_project_user_bytes
```
