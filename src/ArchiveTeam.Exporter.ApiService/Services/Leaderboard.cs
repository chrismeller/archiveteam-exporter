namespace ArchiveTeam.Exporter.ApiService.Services;

public sealed record LeaderboardEntry(string Username, double Bytes, int Rank);

public static class Leaderboard
{
    /// <summary>
    /// Ranks downloaders by bytes, highest first. Ties share a rank (1, 2, 2, 4) and are ordered by name.
    /// </summary>
    public static LeaderboardEntry[] Rank(IReadOnlyDictionary<string, double> downloaderBytes)
    {
        var sorted = downloaderBytes
            .OrderByDescending(d => d.Value)
            .ThenBy(d => d.Key, StringComparer.Ordinal)
            .ToArray();

        var entries = new LeaderboardEntry[sorted.Length];
        for (var i = 0; i < sorted.Length; i++)
        {
            var (username, bytes) = sorted[i];
            var rank = i > 0 && entries[i - 1].Bytes == bytes ? entries[i - 1].Rank : i + 1;
            entries[i] = new LeaderboardEntry(username, bytes, rank);
        }

        return entries;
    }
}
