using System.Diagnostics.Metrics;
using System.Text.Json;
using ArchiveTeam.Exporter.ApiService.Models;
using ArchiveTeam.Exporter.ApiService.Options;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Prometheus;

namespace ArchiveTeam.Exporter.ApiService.Services;

public class ProjectService : IProjectService
{
    // Static because the gauges are process-wide while this service is created per request.
    private static readonly Lock LeaderboardLock = new();

    private readonly HttpClient _httpClient;
    private readonly ArchiveTeamOptions _options;
    private readonly ILogger<ProjectService> _logger;
    private readonly Gauge _projectInfoGauge;
    private readonly Gauge _projectTotalItemsGauge;
    private readonly Gauge _projectItemsDoneGauge;
    private readonly Gauge _projectItemsTodoGauge;
    private readonly Gauge _projectItemsOutGauge;
    private readonly Gauge _projectTotalBytesGauge;
    private readonly Gauge _projectUserBytesGauge;
    private readonly Gauge _projectUserItemsGauge;
    private readonly Gauge _projectUserRankGauge;
    private readonly Gauge _projectDownloadersGauge;
    private readonly Gauge _leaderboardBytesGauge;
    private readonly Gauge _leaderboardRankGauge;
    private readonly Gauge _cacheLastRefreshGauge;
    private readonly IMemoryCache _memoryCache;
    private readonly SemaphoreSlim _cacheLock = new(1, 1);
    private readonly JsonSerializerOptions _jsonSerializerOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
    };

    public ProjectService(
        HttpClient httpClient,
        IOptions<ArchiveTeamOptions> options,
        ILogger<ProjectService> logger,
        IMemoryCache memoryCache)
    {
        _httpClient = httpClient;
        _options = options.Value;
        _logger = logger;
        _memoryCache = memoryCache;

        _projectInfoGauge = Metrics
            .CreateGauge(
                "archiveteam_projects_info",
                "Information about ArchiveTeam projects. Data is cached; see archiveteam_cache_last_refresh_timestamp_seconds for cache age.",
                new GaugeConfiguration
                {
                    LabelNames = ["name", "title"]
                });

        _projectTotalItemsGauge = Metrics
            .CreateGauge(
                "archiveteam_project_total_items",
                "Total items in the project. Data is cached; see archiveteam_cache_last_refresh_timestamp_seconds for cache age.",
                new GaugeConfiguration
                {
                    LabelNames = ["name"]
                });

        _projectItemsDoneGauge = Metrics
            .CreateGauge(
                "archiveteam_project_items_done",
                "Completed items in the project. Data is cached; see archiveteam_cache_last_refresh_timestamp_seconds for cache age.",
                new GaugeConfiguration
                {
                    LabelNames = ["name"]
                });

        _projectItemsTodoGauge = Metrics
            .CreateGauge(
                "archiveteam_project_items_todo",
                "Remaining items to do in the project. Data is cached; see archiveteam_cache_last_refresh_timestamp_seconds for cache age.",
                new GaugeConfiguration
                {
                    LabelNames = ["name"]
                });

        _projectItemsOutGauge = Metrics
            .CreateGauge(
                "archiveteam_project_items_out",
                "Items currently being worked on in the project. Data is cached; see archiveteam_cache_last_refresh_timestamp_seconds for cache age.",
                new GaugeConfiguration
                {
                    LabelNames = ["name"]
                });

        _projectTotalBytesGauge = Metrics
            .CreateGauge(
                "archiveteam_project_total_bytes",
                "Total bytes processed by the project. Data is cached; see archiveteam_cache_last_refresh_timestamp_seconds for cache age.",
                new GaugeConfiguration
                {
                    LabelNames = ["name"]
                });

        _projectUserBytesGauge = Metrics
            .CreateGauge(
                "archiveteam_project_user_bytes",
                "Bytes downloaded by user for project. Data is cached; see archiveteam_cache_last_refresh_timestamp_seconds for cache age.",
                new GaugeConfiguration
                {
                    LabelNames = ["name", "username"]
                });

        _projectUserItemsGauge = Metrics
            .CreateGauge(
                "archiveteam_project_user_items",
                "Items downloaded by user for project. Data is cached; see archiveteam_cache_last_refresh_timestamp_seconds for cache age.",
                new GaugeConfiguration
                {
                    LabelNames = ["name", "username"]
                });

        _projectUserRankGauge = Metrics
            .CreateGauge(
                "archiveteam_project_user_rank",
                "User's rank in the project by bytes downloaded; 1 is the top. Data is cached; see archiveteam_cache_last_refresh_timestamp_seconds for cache age.",
                new GaugeConfiguration
                {
                    LabelNames = ["name", "username"]
                });

        _projectDownloadersGauge = Metrics
            .CreateGauge(
                "archiveteam_project_downloaders",
                "Number of downloaders on the project leaderboard. Data is cached; see archiveteam_cache_last_refresh_timestamp_seconds for cache age.",
                new GaugeConfiguration
                {
                    LabelNames = ["name"]
                });

        _leaderboardBytesGauge = Metrics
            .CreateGauge(
                "archiveteam_project_leaderboard_bytes",
                "Bytes downloaded by the user and their nearest neighbors on the project leaderboard. Data is cached; see archiveteam_cache_last_refresh_timestamp_seconds for cache age.",
                new GaugeConfiguration
                {
                    LabelNames = ["name", "username"]
                });

        _leaderboardRankGauge = Metrics
            .CreateGauge(
                "archiveteam_project_leaderboard_rank",
                "Rank by bytes downloaded of the user and their nearest neighbors on the project leaderboard. Data is cached; see archiveteam_cache_last_refresh_timestamp_seconds for cache age.",
                new GaugeConfiguration
                {
                    LabelNames = ["name", "username"]
                });

        _cacheLastRefreshGauge = Metrics
            .CreateGauge(
                "archiveteam_cache_last_refresh_timestamp_seconds",
                "Unix timestamp of the last successful data refresh from the ArchiveTeam API. Results are cached; this metric indicates when the cached data was last updated.",
                new GaugeConfiguration
                {
                    LabelNames = ["source"]
                });
    }

    public async Task<ProjectStatsResponse?> FetchProjectStatsAsync(string projectName, CancellationToken cancellationToken)
    {
        var cacheKey = $"stats_{projectName}";

        if (_memoryCache.TryGetValue(cacheKey, out ProjectStatsResponse? cachedStats))
        {
            _logger.LogInformation("Cache hit: returning cached stats for project {ProjectName}", projectName);
            return cachedStats;
        }

        await _cacheLock.WaitAsync(cancellationToken);
        try
        {
            if (_memoryCache.TryGetValue(cacheKey, out cachedStats))
            {
                _logger.LogInformation("Cache hit after lock: returning cached stats for project {ProjectName}", projectName);
                return cachedStats;
            }

            _logger.LogInformation("Cache miss: fetching stats for project {ProjectName} from API", projectName);

            var statsUrl = $"https://v1.api.tracker.archiveteam.org/{projectName}/stats.json";

            var response = await _httpClient.GetAsync(statsUrl, cancellationToken);
            response.EnsureSuccessStatusCode();

            var statsResponse = await response.Content.ReadFromJsonAsync<ProjectStatsResponse>(_jsonSerializerOptions, cancellationToken);

            if (statsResponse == null)
            {
                _logger.LogWarning("Received null stats response for project {ProjectName}", projectName);
                return null;
            }

            var cacheOptions = new MemoryCacheEntryOptions()
                .SetAbsoluteExpiration(_options.StatsCacheDuration);

            _memoryCache.Set(cacheKey, statsResponse, cacheOptions);

            _logger.LogInformation("Cached stats for project {ProjectName} for {CacheDuration}", projectName, _options.StatsCacheDuration);

            _cacheLastRefreshGauge
                .WithLabels("stats")
                .Set(DateTimeOffset.UtcNow.ToUnixTimeSeconds());

            return statsResponse;
        }
        finally
        {
            _cacheLock.Release();
        }
    }

    public async Task<ArchiveTeamProject[]> GetProjectGaugesAsync(CancellationToken cancellationToken)
    {
        var projectEntries = _options.Projects.Split(',', StringSplitOptions.RemoveEmptyEntries);
        var projects = projectEntries
            .Select(entry => entry.Trim())
            .Where(entry => !string.IsNullOrEmpty(entry))
            .Select(entry => new ArchiveTeamProject { Name = entry, Title = entry })
            .ToArray();

        foreach (var project in projects)
        {
            var name = SanitizeLabel(project.Name);
            var title = SanitizeLabel(project.Title);

            _projectInfoGauge
                .WithLabels(name, title)
                .Set(1);

            var stats = await FetchProjectStatsAsync(project.Name, cancellationToken);

            if (stats == null)
            {
                _logger.LogWarning("No stats available for project {ProjectName}", project.Name);
                continue;
            }

            _projectTotalItemsGauge
                .WithLabels(name)
                .Set(stats.TotalItems);

            _projectItemsDoneGauge
                .WithLabels(name)
                .Set(stats.TotalItemsDone);

            _projectItemsTodoGauge
                .WithLabels(name)
                .Set(stats.TotalItemsTodo);

            _projectItemsOutGauge
                .WithLabels(name)
                .Set(stats.TotalItemsOut);

            _projectTotalBytesGauge
                .WithLabels(name)
                .Set(stats.DomainBytes.Data);

            if (!string.IsNullOrWhiteSpace(_options.Username))
            {
                if (stats.DownloaderBytes.TryGetValue(_options.Username, out var userBytes))
                {
                    _projectUserBytesGauge
                        .WithLabels(name, SanitizeLabel(_options.Username))
                        .Set(userBytes);
                }

                if (stats.DownloaderCount.TryGetValue(_options.Username, out var userItems))
                {
                    _projectUserItemsGauge
                        .WithLabels(name, SanitizeLabel(_options.Username))
                        .Set(userItems);
                }

                lock (LeaderboardLock)
                {
                    UpdateLeaderboard(name, stats);
                }
            }
        }

        return projects;
    }

    private void UpdateLeaderboard(string projectName, ProjectStatsResponse stats)
    {
        var leaderboard = Leaderboard.Rank(stats.DownloaderBytes);
        var userIndex = Array.FindIndex(leaderboard, e => e.Username == _options.Username);

        _projectDownloadersGauge
            .WithLabels(projectName)
            .Set(leaderboard.Length);

        var username = SanitizeLabel(_options.Username);
        if (userIndex >= 0)
        {
            _projectUserRankGauge
                .WithLabels(projectName, username)
                .Set(leaderboard[userIndex].Rank);
        }
        else
        {
            _projectUserRankGauge.RemoveLabelled(projectName, username);
        }

        LeaderboardEntry[] visible = [];
        if (userIndex >= 0 && _options.LeaderboardNeighbors > 0)
        {
            var first = Math.Max(0, userIndex - _options.LeaderboardNeighbors);
            var end = Math.Min(leaderboard.Length, userIndex + _options.LeaderboardNeighbors + 1);
            visible = leaderboard[first..end];
        }

        // Usernames are deliberately not sanitized here: stripping punctuation could merge two people.
        foreach (var entry in visible)
        {
            _leaderboardBytesGauge.WithLabels(projectName, entry.Username).Set(entry.Bytes);
            _leaderboardRankGauge.WithLabels(projectName, entry.Username).Set(entry.Rank);
        }

        var visibleUsernames = visible.Select(e => e.Username).ToHashSet();
        RemoveStaleUsers(_leaderboardBytesGauge, projectName, visibleUsernames);
        RemoveStaleUsers(_leaderboardRankGauge, projectName, visibleUsernames);
    }

    private static void RemoveStaleUsers(Gauge gauge, string projectName, HashSet<string> visibleUsernames)
    {
        foreach (var labels in gauge.GetAllLabelValues())
        {
            if (labels[0] == projectName && !visibleUsernames.Contains(labels[1]))
            {
                gauge.RemoveLabelled(labels);
            }
        }
    }

    private static string SanitizeLabel(string value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return "";
        }

        return new string(value
            .Where(c => char.IsLetterOrDigit(c) || c == '_')
            .ToArray());
    }
}
