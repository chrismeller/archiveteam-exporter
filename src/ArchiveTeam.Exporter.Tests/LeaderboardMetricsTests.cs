using System.ComponentModel.DataAnnotations;
using System.Text;
using System.Text.Json;
using ArchiveTeam.Exporter.ApiService.Options;
using ArchiveTeam.Exporter.ApiService.Services;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Prometheus;

namespace ArchiveTeam.Exporter.Tests;

public class LeaderboardMetricsTests
{
    // Metrics live in a process-wide registry, so each test gets its own project name.
    private readonly string _project = $"p{Guid.NewGuid():N}";

    private static readonly Dictionary<string, double> TenDownloaders =
        Enumerable.Range(1, 10).ToDictionary(i => $"user{i}", i => 1100.0 - i * 100);

    [Fact]
    public async Task ExportsRankByBytesAndDownloaderCount()
    {
        var lines = await ScrapeAsync(TenDownloaders, "user5");

        Assert.Contains($"archiveteam_project_user_rank{{name=\"{_project}\",username=\"user5\"}} 5", lines);
        Assert.Contains($"archiveteam_project_downloaders{{name=\"{_project}\"}} 10", lines);
    }

    [Fact]
    public async Task ExportsThreeNeighborsEachSideByDefault()
    {
        var lines = await ScrapeAsync(TenDownloaders, "user5");

        Assert.Equal(
            Enumerable.Range(2, 7).Select(i => RankLine($"user{i}", i)),
            Leaderboard(lines, "rank"));
        Assert.Equal(
            Enumerable.Range(2, 7).Select(i => BytesLine($"user{i}", 1100 - i * 100)),
            Leaderboard(lines, "bytes"));
    }

    [Theory]
    [InlineData("user1", 1, 4)]
    [InlineData("user10", 7, 4)]
    public async Task ExportsFewerNeighborsAtTheEdges(string username, int firstRank, int count)
    {
        var lines = await ScrapeAsync(TenDownloaders, username);

        Assert.Equal(
            Enumerable.Range(firstRank, count).Select(i => RankLine($"user{i}", i)).Order(),
            Leaderboard(lines, "rank"));
    }

    [Fact]
    public async Task ZeroNeighborsExportsRankOnly()
    {
        var lines = await ScrapeAsync(TenDownloaders, "user5", neighbors: 0);

        Assert.Contains($"archiveteam_project_user_rank{{name=\"{_project}\",username=\"user5\"}} 5", lines);
        Assert.Empty(Leaderboard(lines, "rank"));
        Assert.Empty(Leaderboard(lines, "bytes"));
    }

    [Fact]
    public async Task TiedUsersShareARank()
    {
        var lines = await ScrapeAsync(
            new() { ["d"] = 10, ["c"] = 50, ["b"] = 50, ["a"] = 100 }, "c");

        Assert.Equal(
            [RankLine("a", 1), RankLine("b", 2), RankLine("c", 2), RankLine("d", 4)],
            Leaderboard(lines, "rank"));
    }

    [Fact]
    public async Task RemovesUsersWhoMoveOutOfRange()
    {
        await ScrapeAsync(TenDownloaders, "user5", neighbors: 1);

        var lines = await ScrapeAsync(new(TenDownloaders) { ["user5"] = 5000 }, "user5", neighbors: 1);

        Assert.Equal([RankLine("user1", 2), RankLine("user5", 1)], Leaderboard(lines, "rank"));
        Assert.Equal([BytesLine("user1", 1000), BytesLine("user5", 5000)], Leaderboard(lines, "bytes"));
    }

    [Fact]
    public async Task ExportsNoRankWhenUserIsNotOnTheBoard()
    {
        await ScrapeAsync(TenDownloaders, "user5");

        var lines = await ScrapeAsync(new() { ["user1"] = 1 }, "user5");

        Assert.Contains($"archiveteam_project_downloaders{{name=\"{_project}\"}} 1", lines);
        Assert.DoesNotContain(lines, l => l.StartsWith($"archiveteam_project_user_rank{{name=\"{_project}\""));
        Assert.Empty(Leaderboard(lines, "rank"));
        Assert.Empty(Leaderboard(lines, "bytes"));
    }

    [Fact]
    public async Task KeepsLeaderboardUsernamesVerbatim()
    {
        var lines = await ScrapeAsync(new() { ["a-b"] = 3, ["a.b"] = 2, ["me"] = 1 }, "me");

        Assert.Equal(
            [RankLine("a-b", 1), RankLine("a.b", 2), RankLine("me", 3)],
            Leaderboard(lines, "rank"));
    }

    [Fact]
    public async Task ConcurrentScrapesNeverMixTwoSnapshots()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        string[] BoardOf(string prefix) => [.. Enumerable.Range(1, 50).Select(i => $"{prefix}{i:00}"), "me"];
        string[] boardA = BoardOf("a"), boardB = BoardOf("b");
        using var cacheA = new MemoryCache(new MemoryCacheOptions());
        using var cacheB = new MemoryCache(new MemoryCacheOptions());
        using var clientA = CreateClient(boardA.ToDictionary(u => u, u => u == "me" ? 1.0 : 2.0));
        using var clientB = CreateClient(boardB.ToDictionary(u => u, u => u == "me" ? 1.0 : 2.0));
        var options = new ArchiveTeamOptions { Username = "me", Projects = _project, LeaderboardNeighbors = 100 };
        var serviceA = CreateService(clientA, cacheA, options);
        var serviceB = CreateService(clientB, cacheB, options);
        using var barrier = new Barrier(2);

        Task Scrape(ProjectService service) => Task.Run(async () =>
        {
            barrier.SignalAndWait(cancellationToken);
            await service.GetProjectGaugesAsync(cancellationToken);
        }, cancellationToken);

        for (var i = 0; i < 200; i++)
        {
            await Task.WhenAll(Scrape(serviceA), Scrape(serviceB));

            var users = Leaderboard(await ExportAsync(cancellationToken), "rank")
                .Select(l => l.Split("username=\"")[1].Split('"')[0])
                .ToHashSet();
            Assert.True(users.SetEquals(boardA) || users.SetEquals(boardB), $"Mixed leaderboard: {string.Join(",", users)}");
        }
    }

    [Theory]
    [InlineData(-1, false)]
    [InlineData(0, true)]
    [InlineData(100, true)]
    [InlineData(101, false)]
    public void ValidatesNeighborRange(int neighbors, bool expected)
    {
        var options = new ArchiveTeamOptions { Username = "me", Projects = "p", LeaderboardNeighbors = neighbors };

        Assert.Equal(expected, Validator.TryValidateObject(options, new ValidationContext(options), null, true));
    }

    private string RankLine(string user, int rank) => Line("rank", user, rank);

    private string BytesLine(string user, double bytes) => Line("bytes", user, bytes);

    private string Line(string metric, string user, double value) =>
        $"archiveteam_project_leaderboard_{metric}{{name=\"{_project}\",username=\"{user}\"}} {value}";

    private string[] Leaderboard(string[] lines, string metric) =>
        lines.Where(l => l.StartsWith($"archiveteam_project_leaderboard_{metric}{{name=\"{_project}\"")).Order().ToArray();

    private async Task<string[]> ScrapeAsync(Dictionary<string, double> bytes, string username, int? neighbors = null)
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var options = new ArchiveTeamOptions { Username = username, Projects = _project };
        if (neighbors is { } n)
        {
            options.LeaderboardNeighbors = n;
        }

        using var httpClient = CreateClient(bytes);
        using var cache = new MemoryCache(new MemoryCacheOptions());
        await CreateService(httpClient, cache, options).GetProjectGaugesAsync(cancellationToken);

        return await ExportAsync(cancellationToken);
    }

    private static HttpClient CreateClient(Dictionary<string, double> bytes) =>
        new(new StubHandler(JsonSerializer.Serialize(new { downloader_bytes = bytes })));

    private static ProjectService CreateService(HttpClient httpClient, IMemoryCache cache, ArchiveTeamOptions options) =>
        new(httpClient, Microsoft.Extensions.Options.Options.Create(options), NullLogger<ProjectService>.Instance, cache);

    private static async Task<string[]> ExportAsync(CancellationToken cancellationToken)
    {
        using var stream = new MemoryStream();
        await Metrics.DefaultRegistry.CollectAndExportAsTextAsync(stream, cancellationToken);
        return Encoding.UTF8.GetString(stream.ToArray()).Split('\n');
    }

    private sealed class StubHandler(string json) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            });
    }
}
