using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;
using CoubDownloader.Application.Services;
using CoubDownloader.Domain.Exceptions;
using CoubDownloader.Infrastructure.Integration;
using CoubDownloader.Infrastructure.Repositories;
using FluentAssertions;
using Moq;
using Xunit;

namespace CoubDownloader.Tests;

/// <summary>
/// Tests the resumable download path of <see cref="CoubDownloadService.DownloadVideoFileAsync"/>:
/// the <c>.part</c> file, HTTP Range requests, status-code handling and size verification.
/// Each test gets its own temporary directory, removed on dispose.
/// </summary>
public class CoubDownloadServiceResumeTests : IDisposable
{
    private const string SourceUrl = "https://media-source.coub.com/videos/123/webm/high.webm";

    private readonly string _tempDir;
    private readonly ScriptedHttpMessageHandler _handler;
    private readonly HttpClient _httpClient;
    private readonly CoubDownloadService _sut;

    public CoubDownloadServiceResumeTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"coub-resume-{Guid.NewGuid():N}");
        _handler = new ScriptedHttpMessageHandler();
        _httpClient = new HttpClient(_handler);

        _sut = new CoubDownloadService(
            _httpClient,
            new Mock<ICoubVideoRepository>().Object,
            new Mock<ICoubApiClient>().Object);
    }

    public void Dispose()
    {
        _httpClient.Dispose();
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task DownloadVideoFileAsync_FreshDownloadWithContentLength_WritesFileReportsFullProgressAndRemovesPart()
    {
        // Arrange
        var payload = CreatePayload(10, seed: 1);
        var outputPath = Path.Combine(_tempDir, "video.webm");
        var progress = new ProgressRecorder();
        _handler.Enqueue(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(payload) });

        // Act
        var result = await _sut.DownloadVideoFileAsync(SourceUrl, outputPath, progress);

        // Assert
        result.Should().Be(outputPath);
        File.ReadAllBytes(outputPath).Should().Equal(payload);
        File.Exists(outputPath + ".part").Should().BeFalse();
        progress.Values.Should().NotBeEmpty();
        progress.Values[^1].Should().Be(100);
        _handler.RangeHeaders.Should().ContainSingle().Which.Should().BeNull();
    }

    [Fact]
    public async Task DownloadVideoFileAsync_ResponseWithoutContentLength_ReportsNoProgress()
    {
        // Arrange
        var payload = CreatePayload(10, seed: 2);
        var outputPath = Path.Combine(_tempDir, "video.webm");
        var progress = new ProgressRecorder();
        _handler.Enqueue(new HttpResponseMessage(HttpStatusCode.OK) { Content = new UnsizedContent(payload) });

        // Act
        await _sut.DownloadVideoFileAsync(SourceUrl, outputPath, progress);

        // Assert
        File.ReadAllBytes(outputPath).Should().Equal(payload);
        progress.Values.Should().BeEmpty();
    }

    [Fact]
    public async Task DownloadVideoFileAsync_ExistingPartFile_SendsRangeHeaderAndAppendsRemainder()
    {
        // Arrange
        var full = CreatePayload(10, seed: 3);
        var prefix = full[..4];
        var remainder = full[4..];
        var outputPath = Path.Combine(_tempDir, "video.webm");
        Directory.CreateDirectory(_tempDir);
        File.WriteAllBytes(outputPath + ".part", prefix);
        var progress = new ProgressRecorder();
        _handler.Enqueue(PartialContentResponse(remainder, from: 4, total: 10));

        // Act
        await _sut.DownloadVideoFileAsync(SourceUrl, outputPath, progress);

        // Assert
        var range = _handler.RangeHeaders.Should().ContainSingle().Subject;
        range.Should().NotBeNull();
        range!.Unit.Should().Be("bytes");
        range.Ranges.Should().ContainSingle().Which.From.Should().Be(4);
        range.Ranges.Single().To.Should().BeNull();
        File.ReadAllBytes(outputPath).Should().Equal(full);
        File.Exists(outputPath + ".part").Should().BeFalse();
        progress.Values.Should().NotBeEmpty();
        progress.Values[^1].Should().Be(100);
    }

    [Fact]
    public async Task DownloadVideoFileAsync_RangeIgnoredWith200_RewritesFileFromScratch()
    {
        // Arrange
        var full = CreatePayload(10, seed: 4);
        var outputPath = Path.Combine(_tempDir, "video.webm");
        Directory.CreateDirectory(_tempDir);
        File.WriteAllBytes(outputPath + ".part", new byte[] { 0xEE, 0xEE, 0xEE, 0xEE });
        _handler.Enqueue(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(full) });

        // Act
        await _sut.DownloadVideoFileAsync(SourceUrl, outputPath);

        // Assert
        _handler.RangeHeaders.Should().ContainSingle().Which.Should().NotBeNull();
        File.ReadAllBytes(outputPath).Should().Equal(full);
        File.Exists(outputPath + ".part").Should().BeFalse();
    }

    [Fact]
    public async Task DownloadVideoFileAsync_PartialContentAtDifferentOffset_DeletesPartAndRetryDownloadsCleanly()
    {
        // Arrange
        var full = CreatePayload(10, seed: 5);
        var outputPath = Path.Combine(_tempDir, "video.webm");
        var partPath = outputPath + ".part";
        Directory.CreateDirectory(_tempDir);
        File.WriteAllBytes(partPath, full[..4]);
        _handler.Enqueue(PartialContentResponse(full[2..], from: 2, total: 10));
        _handler.Enqueue(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(full) });

        // Act
        await _sut.DownloadVideoFileAsync(SourceUrl, outputPath);

        // Assert
        _handler.RangeHeaders.Should().HaveCount(2);
        _handler.RangeHeaders[0]!.Ranges.Single().From.Should().Be(4);
        _handler.RangeHeaders[1].Should().BeNull("the .part file was deleted before the retry");
        File.ReadAllBytes(outputPath).Should().Equal(full);
        File.Exists(partPath).Should().BeFalse();
    }

    [Fact]
    public async Task DownloadVideoFileAsync_RangeNotSatisfiable_DeletesStalePartAndNextAttemptSucceeds()
    {
        // Arrange
        var full = CreatePayload(10, seed: 6);
        var outputPath = Path.Combine(_tempDir, "video.webm");
        var partPath = outputPath + ".part";
        Directory.CreateDirectory(_tempDir);
        File.WriteAllBytes(partPath, new byte[] { 0x01, 0x02, 0x03, 0x04, 0x05, 0x06, 0x07, 0x08, 0x09, 0x0A, 0x0B, 0x0C });
        _handler.Enqueue(new HttpResponseMessage(HttpStatusCode.RequestedRangeNotSatisfiable));
        _handler.Enqueue(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(full) });

        // Act
        await _sut.DownloadVideoFileAsync(SourceUrl, outputPath);

        // Assert
        _handler.RangeHeaders.Should().HaveCount(2);
        _handler.RangeHeaders[1].Should().BeNull("the stale .part file was deleted before the retry");
        File.ReadAllBytes(outputPath).Should().Equal(full);
        File.Exists(partPath).Should().BeFalse();
    }

    [Fact]
    public async Task DownloadVideoFileAsync_BodyShorterThanContentLength_ThrowsSizeMismatchAndRemovesPart()
    {
        // Arrange
        var outputPath = Path.Combine(_tempDir, "video.webm");
        var partPath = outputPath + ".part";
        var shortContent = new StreamContent(new MemoryStream(CreatePayload(5, seed: 7)));
        shortContent.Headers.ContentLength = 10;
        _handler.Enqueue(new HttpResponseMessage(HttpStatusCode.OK) { Content = shortContent });

        // Act
        var act = () => _sut.DownloadVideoFileAsync(SourceUrl, outputPath);

        // Assert
        await act.Should().ThrowAsync<VideoDownloadException>()
            .WithMessage("*Size mismatch: expected 10 bytes, got 5*");
        File.Exists(partPath).Should().BeFalse();
        File.Exists(outputPath).Should().BeFalse();
        _handler.RangeHeaders.Should().ContainSingle();
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    public async Task DownloadVideoFileAsync_ClientErrorStatus_ThrowsVideoDownloadExceptionWithoutRetrying(HttpStatusCode statusCode)
    {
        // Arrange
        var outputPath = Path.Combine(_tempDir, "video.webm");
        _handler.Enqueue(new HttpResponseMessage(statusCode));

        // Act
        var act = () => _sut.DownloadVideoFileAsync(SourceUrl, outputPath);

        // Assert
        var exception = await act.Should().ThrowAsync<VideoDownloadException>();
        exception.Which.HttpStatusCode.Should().Be((int)statusCode);
        _handler.RangeHeaders.Should().HaveCount(1);
    }

    [Fact]
    public async Task DownloadVideoFileAsync_ServiceUnavailableThenOk_SucceedsOnSecondAttempt()
    {
        // Arrange
        var payload = CreatePayload(10, seed: 8);
        var outputPath = Path.Combine(_tempDir, "video.webm");
        _handler.Enqueue(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        _handler.Enqueue(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(payload) });

        // Act
        await _sut.DownloadVideoFileAsync(SourceUrl, outputPath);

        // Assert
        _handler.RangeHeaders.Should().HaveCount(2);
        File.ReadAllBytes(outputPath).Should().Equal(payload);
        File.Exists(outputPath + ".part").Should().BeFalse();
    }

    [Fact]
    public async Task DownloadVideoFileAsync_MissingOutputDirectory_CreatesDirectory()
    {
        // Arrange
        var payload = CreatePayload(10, seed: 9);
        var outputPath = Path.Combine(_tempDir, "nested", "deeper", "video.webm");
        _handler.Enqueue(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(payload) });

        // Act
        await _sut.DownloadVideoFileAsync(SourceUrl, outputPath);

        // Assert
        Directory.Exists(Path.GetDirectoryName(outputPath)).Should().BeTrue();
        File.ReadAllBytes(outputPath).Should().Equal(payload);
    }

    private static byte[] CreatePayload(int length, byte seed) =>
        Enumerable.Range(0, length).Select(i => (byte)(seed + i)).ToArray();

    private static HttpResponseMessage PartialContentResponse(byte[] body, long from, long total)
    {
        var response = new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = new ByteArrayContent(body) };
        response.Content.Headers.ContentRange = new ContentRangeHeaderValue(from, from + body.Length - 1, total);
        return response;
    }

    /// <summary>
    /// Records the request's Range header on every send and answers with pre-queued responses in FIFO order.
    /// An unexpected extra request fails the send, so a retry the test did not plan for surfaces as a failure.
    /// </summary>
    private sealed class ScriptedHttpMessageHandler : HttpMessageHandler
    {
        private readonly Queue<HttpResponseMessage> _responses = new();

        public List<RangeHeaderValue?> RangeHeaders { get; } = new();

        public void Enqueue(HttpResponseMessage response) => _responses.Enqueue(response);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RangeHeaders.Add(request.Headers.Range);

            if (_responses.Count == 0)
            {
                return Task.FromException<HttpResponseMessage>(
                    new InvalidOperationException("Unexpected request: no scripted response left"));
            }

            return Task.FromResult(_responses.Dequeue());
        }
    }

    /// <summary>
    /// Synchronous <see cref="IProgress{T}"/> so reports are visible immediately after the call returns.
    /// </summary>
    private sealed class ProgressRecorder : IProgress<int>
    {
        public List<int> Values { get; } = new();

        public void Report(int value) => Values.Add(value);
    }

    /// <summary>
    /// Body whose length is unknown, so the response carries no Content-Length (as with chunked transfer).
    /// A seekable <see cref="StreamContent"/> would report a length, so it cannot be used here.
    /// </summary>
    private sealed class UnsizedContent : HttpContent
    {
        private readonly byte[] _body;

        public UnsizedContent(byte[] body) => _body = body;

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            await stream.WriteAsync(_body);

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }
}
