using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using CoubDownloader.Application.Services;
using CoubDownloader.Domain.Exceptions;
using CoubDownloader.Domain.Models;
using CoubDownloader.Infrastructure.Middleware;
using FluentAssertions;
using Moq;
using Xunit;

namespace CoubDownloader.Tests;

/// <summary>
/// Contains unit tests for the <see cref="PlaylistProcessingService"/> class.
/// Covers playlist fetching (URL building, paging, limits, error mapping) and
/// queuing of fetched playlists into batch jobs.
/// </summary>
public class PlaylistProcessingServiceTests : IDisposable
{
    private const string ApiBase = "https://coub.com/api/v2";

    private readonly FakeHttpMessageHandler _handler;
    private readonly HttpClient _httpClient;
    private readonly Mock<IBatchProcessingService> _mockBatchService;
    private readonly Mock<ILoggingService> _mockLogger;
    private readonly PlaylistProcessingService _sut;

    public PlaylistProcessingServiceTests()
    {
        _handler = new FakeHttpMessageHandler();
        _httpClient = new HttpClient(_handler);
        _mockBatchService = new Mock<IBatchProcessingService>();
        _mockLogger = new Mock<ILoggingService>();
        _sut = new PlaylistProcessingService(_httpClient, _mockBatchService.Object, _mockLogger.Object);
    }

    public void Dispose()
    {
        _httpClient.Dispose();
        _handler.Dispose();
    }

    #region FetchPlaylistAsync - URL building and result shape

    [Fact]
    public async Task FetchPlaylistAsync_ChannelUrl_RequestsChannelEndpoint()
    {
        // Arrange
        _handler.Enqueue(HttpStatusCode.OK, Page(totalPages: 1));

        // Act
        await _sut.FetchPlaylistAsync("https://coub.com/somechannel");

        // Assert
        _handler.RequestedUrls.Should().Equal(
            $"{ApiBase}/channels/somechannel/coubs?page=1&per_page=25&order_by=newest");
    }

    [Fact]
    public async Task FetchPlaylistAsync_TagUrl_RequestsTagEndpoint()
    {
        // Arrange
        _handler.Enqueue(HttpStatusCode.OK, Page(totalPages: 1));

        // Act
        await _sut.FetchPlaylistAsync("https://coub.com/tags/cats");

        // Assert
        _handler.RequestedUrls.Should().Equal(
            $"{ApiBase}/tags/cats/coubs?page=1&per_page=25&order_by=newest");
    }

    [Fact]
    public async Task FetchPlaylistAsync_ValidResponse_ReturnsPlaylistWithIdAndViewUrls()
    {
        // Arrange
        var playlistUrl = "https://coub.com/somechannel";
        _handler.Enqueue(HttpStatusCode.OK, Page(totalPages: 1, "abc123", "def456"));

        // Act
        var result = await _sut.FetchPlaylistAsync(playlistUrl);

        // Assert
        result.Id.Should().Be("channel_somechannel");
        result.Title.Should().Be("somechannel");
        result.PlaylistUrl.Should().Be(playlistUrl);
        result.VideoUrls.Should().Equal(
            "https://coub.com/view/abc123",
            "https://coub.com/view/def456");
        result.FetchedAt.Should().NotBeNull();
    }

    [Fact]
    public async Task FetchPlaylistAsync_TagUrl_ReturnsTagPrefixedId()
    {
        // Arrange
        _handler.Enqueue(HttpStatusCode.OK, Page(totalPages: 1, "xyz"));

        // Act
        var result = await _sut.FetchPlaylistAsync("https://coub.com/tags/cats");

        // Assert
        result.Id.Should().Be("tag_cats");
        result.Title.Should().Be("cats");
    }

    [Fact]
    public async Task FetchPlaylistAsync_ItemsWithoutPermalink_AreSkipped()
    {
        // Arrange
        _handler.Enqueue(HttpStatusCode.OK, Page(totalPages: 1, "keep1", null, "", "keep2"));

        // Act
        var result = await _sut.FetchPlaylistAsync("https://coub.com/somechannel");

        // Assert
        result.VideoUrls.Should().Equal(
            "https://coub.com/view/keep1",
            "https://coub.com/view/keep2");
    }

    #endregion

    #region FetchPlaylistAsync - paging

    [Fact]
    public async Task FetchPlaylistAsync_FollowsPagesUntilTotalPagesReached()
    {
        // Arrange
        _handler.Enqueue(HttpStatusCode.OK, Page(totalPages: 3, "p1"));
        _handler.Enqueue(HttpStatusCode.OK, Page(totalPages: 3, "p2"));
        _handler.Enqueue(HttpStatusCode.OK, Page(totalPages: 3, "p3"));

        // Act
        var result = await _sut.FetchPlaylistAsync("https://coub.com/tags/cats");

        // Assert
        _handler.RequestedUrls.Should().Equal(
            $"{ApiBase}/tags/cats/coubs?page=1&per_page=25&order_by=newest",
            $"{ApiBase}/tags/cats/coubs?page=2&per_page=25&order_by=newest",
            $"{ApiBase}/tags/cats/coubs?page=3&per_page=25&order_by=newest");
        result.VideoUrls.Should().HaveCount(3);
    }

    [Fact]
    public async Task FetchPlaylistAsync_MaxPages_StopsBeforeTotalPages()
    {
        // Arrange
        _handler.Enqueue(HttpStatusCode.OK, Page(totalPages: 10, "p1"));
        _handler.Enqueue(HttpStatusCode.OK, Page(totalPages: 10, "p2"));

        // Act
        var result = await _sut.FetchPlaylistAsync("https://coub.com/somechannel", maxPages: 2);

        // Assert
        _handler.RequestedUrls.Should().HaveCount(2);
        result.VideoUrls.Should().HaveCount(2);
    }

    [Fact]
    public async Task FetchPlaylistAsync_StopsAtMaxFetchableVideoLimit()
    {
        // Arrange: 20 pages of 25 items reach the 500-video cap exactly.
        // Total pages is far larger, so only the cap can stop the loop.
        for (var page = 1; page <= 20; page++)
        {
            var permalinks = Enumerable.Range(1, 25).Select(i => $"v{page}_{i}").ToArray();
            _handler.Enqueue(HttpStatusCode.OK, Page(totalPages: 100, permalinks));
        }

        // Act
        var result = await _sut.FetchPlaylistAsync("https://coub.com/somechannel");

        // Assert
        _handler.RequestedUrls.Should().HaveCount(20);
        result.VideoUrls.Should().HaveCount(500);
    }

    [Fact]
    public async Task FetchPlaylistAsync_EmptyCoubsArray_StopsPaging()
    {
        // Arrange
        _handler.Enqueue(HttpStatusCode.OK, Page(totalPages: 5, "p1"));
        _handler.Enqueue(HttpStatusCode.OK, Page(totalPages: 5));

        // Act
        var result = await _sut.FetchPlaylistAsync("https://coub.com/somechannel");

        // Assert
        _handler.RequestedUrls.Should().HaveCount(2);
        result.VideoUrls.Should().Equal("https://coub.com/view/p1");
    }

    [Fact]
    public async Task FetchPlaylistAsync_MissingCoubsProperty_StopsPaging()
    {
        // Arrange
        _handler.Enqueue(HttpStatusCode.OK, "{\"total_pages\":5}");

        // Act
        var result = await _sut.FetchPlaylistAsync("https://coub.com/somechannel");

        // Assert
        _handler.RequestedUrls.Should().HaveCount(1);
        result.VideoUrls.Should().BeEmpty();
    }

    #endregion

    #region FetchPlaylistAsync - error handling

    [Theory]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.InternalServerError)]
    public async Task FetchPlaylistAsync_NonSuccessOnFirstPage_ThrowsNetworkExceptionWithStatusCode(HttpStatusCode status)
    {
        // Arrange
        _handler.Enqueue(status, "{}");

        // Act
        Func<Task> act = () => _sut.FetchPlaylistAsync("https://coub.com/unknownchannel");

        // Assert
        var exception = await act.Should().ThrowAsync<NetworkException>();
        exception.Which.HttpStatusCode.Should().Be((int)status);
        exception.Which.Url.Should().Be($"{ApiBase}/channels/unknownchannel/coubs?page=1&per_page=25&order_by=newest");
    }

    [Fact]
    public async Task FetchPlaylistAsync_NonSuccessOnLaterPage_KeepsPartialResult()
    {
        // Arrange
        _handler.Enqueue(HttpStatusCode.OK, Page(totalPages: 3, "p1"));
        _handler.Enqueue(HttpStatusCode.TooManyRequests, "{}");

        // Act
        var result = await _sut.FetchPlaylistAsync("https://coub.com/somechannel");

        // Assert
        _handler.RequestedUrls.Should().HaveCount(2);
        result.VideoUrls.Should().Equal("https://coub.com/view/p1");
    }

    [Fact]
    public async Task FetchPlaylistAsync_PreCancelledToken_ThrowsMappedException()
    {
        // Arrange
        var cancelled = new CancellationToken(canceled: true);

        // Act
        Func<Task> act = () => _sut.FetchPlaylistAsync("https://coub.com/somechannel", cancellationToken: cancelled);

        // Assert
        // Current behaviour: the OperationCanceledException raised by ThrowIfCancellationRequested
        // is caught by the catch-all at the end of FetchPlaylistAsync and wrapped in
        // MetadataExtractionException. The caller's cancellation is not propagated as-is here.
        await act.Should().ThrowAsync<MetadataExtractionException>();
        _handler.RequestedUrls.Should().BeEmpty();
    }

    [Fact]
    public async Task FetchPlaylistAsync_HttpRequestException_ThrowsNetworkException()
    {
        // Arrange
        _handler.EnqueueException(new HttpRequestException("connection refused"));

        // Act
        Func<Task> act = () => _sut.FetchPlaylistAsync("https://coub.com/somechannel");

        // Assert
        await act.Should().ThrowAsync<NetworkException>();
    }

    [Fact]
    public async Task FetchPlaylistAsync_MalformedJson_ThrowsProcessExecutionException()
    {
        // Arrange
        _handler.Enqueue(HttpStatusCode.OK, "not json at all");

        // Act
        Func<Task> act = () => _sut.FetchPlaylistAsync("https://coub.com/somechannel");

        // Assert
        await act.Should().ThrowAsync<ProcessExecutionException>();
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("/channels/somechannel")]
    [InlineData("coub.com/somechannel")]
    public async Task FetchPlaylistAsync_RelativeOrEmptyUrl_ThrowsValidationException(string playlistUrl)
    {
        // Act
        Func<Task> act = () => _sut.FetchPlaylistAsync(playlistUrl);

        // Assert
        await act.Should().ThrowAsync<ValidationException>();
        _handler.RequestedUrls.Should().BeEmpty();
    }

    #endregion

    #region QueuePlaylistAsync(CoubPlaylist, ...)

    [Fact]
    public async Task QueuePlaylistAsync_ValidPlaylist_CreatesNamedBatchAndAddsOneTaskPerUrl()
    {
        // Arrange
        var playlist = CreatePlaylist(
            "https://coub.com/view/first1",
            "https://coub.com/view/second2");
        var outputDirectory = "/tmp/out";

        _mockBatchService
            .Setup(b => b.CreateBatchJobAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<ConversionSettings?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BatchJob { Id = "batch-1", Name = "Playlist: somechannel", OutputDirectory = outputDirectory });

        List<DownloadTask>? addedTasks = null;
        _mockBatchService
            .Setup(b => b.AddTasksAsync(It.IsAny<string>(), It.IsAny<IEnumerable<DownloadTask>>(), It.IsAny<CancellationToken>()))
            .Callback<string, IEnumerable<DownloadTask>, CancellationToken>((_, tasks, _) => addedTasks = tasks.ToList())
            .Returns(Task.CompletedTask);

        // Act
        var batch = await _sut.QueuePlaylistAsync(playlist, outputDirectory);

        // Assert
        _mockBatchService.Verify(b => b.CreateBatchJobAsync(
            "Playlist: somechannel",
            outputDirectory,
            null,
            It.IsAny<CancellationToken>()), Times.Once);

        _mockBatchService.Verify(b => b.AddTasksAsync(
            "batch-1",
            It.IsAny<IEnumerable<DownloadTask>>(),
            It.IsAny<CancellationToken>()), Times.Once);

        batch.Id.Should().Be("batch-1");
        addedTasks.Should().NotBeNull();
        addedTasks!.Select(t => t.Url).Should().Equal(playlist.VideoUrls);
        addedTasks!.Select(t => t.VideoId).Should().Equal("first1", "second2");
        addedTasks.Should().AllSatisfy(t => t.BatchJobId.Should().Be("batch-1"));
        addedTasks.Should().AllSatisfy(t => t.OutputPath.Should().StartWith(outputDirectory));
    }

    [Fact]
    public async Task QueuePlaylistAsync_MaxVideos_OnlyQueuesEffectiveUrls()
    {
        // Arrange
        var playlist = CreatePlaylist(
            "https://coub.com/view/first1",
            "https://coub.com/view/second2",
            "https://coub.com/view/third3");
        playlist.MaxVideos = 1;

        _mockBatchService
            .Setup(b => b.CreateBatchJobAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<ConversionSettings?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BatchJob { Id = "batch-1" });

        List<DownloadTask>? addedTasks = null;
        _mockBatchService
            .Setup(b => b.AddTasksAsync(It.IsAny<string>(), It.IsAny<IEnumerable<DownloadTask>>(), It.IsAny<CancellationToken>()))
            .Callback<string, IEnumerable<DownloadTask>, CancellationToken>((_, tasks, _) => addedTasks = tasks.ToList())
            .Returns(Task.CompletedTask);

        // Act
        await _sut.QueuePlaylistAsync(playlist, "/tmp/out");

        // Assert
        addedTasks.Should().NotBeNull();
        addedTasks!.Select(t => t.Url).Should().Equal("https://coub.com/view/first1");
    }

    [Fact]
    public async Task QueuePlaylistAsync_InvalidPlaylist_ThrowsValidationExceptionAndCreatesNoBatch()
    {
        // Arrange: no video URLs, so IsValid() is false
        var playlist = CreatePlaylist();

        // Act
        Func<Task> act = () => _sut.QueuePlaylistAsync(playlist, "/tmp/out");

        // Assert
        await act.Should().ThrowAsync<ValidationException>();
        _mockBatchService.Verify(b => b.CreateBatchJobAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<ConversionSettings?>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    #endregion

    private static CoubPlaylist CreatePlaylist(params string[] videoUrls) => new()
    {
        Id = "channel_somechannel",
        Title = "somechannel",
        PlaylistUrl = "https://coub.com/somechannel",
        VideoUrls = videoUrls.ToList()
    };

    /// <summary>Builds a Coub API page body with the given permalinks; <c>null</c> entries become items without a permalink.</summary>
    private static string Page(int totalPages, params string?[] permalinks)
    {
        var items = permalinks.Select(p => p is null
            ? (object)new { title = "no permalink" }
            : new { permalink = p }).ToArray();

        return JsonSerializer.Serialize(new { coubs = items, total_pages = totalPages });
    }

    /// <summary>
    /// Test double for <see cref="HttpClient"/> that records every requested URL and answers
    /// with queued responses in FIFO order. Requesting more pages than were queued fails the test.
    /// </summary>
    private sealed class FakeHttpMessageHandler : HttpMessageHandler
    {
        private readonly Queue<Func<HttpResponseMessage>> _responses = new();

        public List<string> RequestedUrls { get; } = new();

        public void Enqueue(HttpStatusCode statusCode, string body) =>
            _responses.Enqueue(() => new HttpResponseMessage(statusCode)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            });

        public void EnqueueException(Exception exception) =>
            _responses.Enqueue(() => throw exception);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequestedUrls.Add(request.RequestUri!.AbsoluteUri);

            if (_responses.Count == 0)
            {
                throw new InvalidOperationException($"Unexpected request: {request.RequestUri}");
            }

            return Task.FromResult(_responses.Dequeue()());
        }
    }
}
