using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using CoubDownloader.Infrastructure.Integration;
using CoubDownloader.Infrastructure.Middleware;
using FluentAssertions;
using Moq;
using Xunit;

namespace CoubDownloader.Tests;

/// <summary>
/// Tests for WebhookManager delivery signing, failure accounting and event routing.
/// </summary>
public class WebhookManagerTests
{
    private const string TestSecret = "test-signing-secret";

    /// <summary>Snapshot of a request as seen by the fake handler.</summary>
    private sealed record CapturedRequest(
        Uri Uri,
        byte[] Body,
        IReadOnlyDictionary<string, string[]> Headers,
        string? ContentType);

    /// <summary>Fake HTTP handler that records requests and answers them with a scripted response.</summary>
    private sealed class FakeHttpMessageHandler : HttpMessageHandler
    {
        private readonly Func<CapturedRequest, HttpResponseMessage> _respond;
        private readonly object _lock = new();
        private readonly List<CapturedRequest> _requests = [];

        public FakeHttpMessageHandler(Func<CapturedRequest, HttpResponseMessage> respond)
        {
            _respond = respond;
        }

        public IReadOnlyList<CapturedRequest> Requests
        {
            get
            {
                lock (_lock)
                {
                    return _requests.ToList();
                }
            }
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null
                ? []
                : await request.Content.ReadAsByteArrayAsync(cancellationToken);

            var captured = new CapturedRequest(
                request.RequestUri!,
                body,
                request.Headers.ToDictionary(h => h.Key, h => h.Value.ToArray(), StringComparer.OrdinalIgnoreCase),
                request.Content?.Headers.ContentType?.MediaType);

            lock (_lock)
            {
                _requests.Add(captured);
            }

            return _respond(captured);
        }
    }

    private static HttpResponseMessage Ok() => new(HttpStatusCode.OK);

    private static HttpResponseMessage ServerError() =>
        new(HttpStatusCode.InternalServerError) { Content = new StringContent("internal error") };

    private static (WebhookManager Manager, FakeHttpMessageHandler Handler) CreateManager(
        Func<CapturedRequest, HttpResponseMessage> respond)
    {
        var handler = new FakeHttpMessageHandler(respond);
        var httpClient = new HttpClient(handler);
        var logger = new Mock<ILoggingService>();
        return (new WebhookManager(httpClient, logger.Object), handler);
    }

    private static string Header(CapturedRequest request, string name) =>
        request.Headers[name].Single();

    [Fact]
    public async Task SendEventAsync_SignatureHeader_MatchesIndependentHmacOfSentBody()
    {
        var (manager, handler) = CreateManager(_ => Ok());
        manager.Subscribe("https://hooks.example.com/coub", WebhookEventType.VideoDownloadCompleted, TestSecret);

        await manager.SendEventAsync(WebhookEventType.VideoDownloadCompleted, new { videoId = "abc" });

        var request = handler.Requests.Should().ContainSingle().Subject;
        var expected = "sha256=" + Convert.ToHexStringLower(
            new HMACSHA256(Encoding.UTF8.GetBytes(TestSecret)).ComputeHash(request.Body));

        Header(request, "X-Coub-Signature").Should().Be(expected);
        request.ContentType.Should().Be("application/json");
        Header(request, "X-Coub-Event").Should().Be(nameof(WebhookEventType.VideoDownloadCompleted));

        using var document = JsonDocument.Parse(request.Body);
        Header(request, "X-Coub-Delivery").Should().Be(document.RootElement.GetProperty("id").GetString());
    }

    [Fact]
    public async Task SendEventAsync_WithoutSecret_OmitsSignatureHeader()
    {
        var (manager, handler) = CreateManager(_ => Ok());
        manager.Subscribe("https://hooks.example.com/coub", WebhookEventType.VideoDownloadCompleted);

        await manager.SendEventAsync(WebhookEventType.VideoDownloadCompleted, new { videoId = "abc" });

        var request = handler.Requests.Should().ContainSingle().Subject;
        request.Headers.Should().NotContainKey("X-Coub-Signature");
    }

    [Fact]
    public async Task SendEventAsync_TenHttpFailures_DisablesSubscription()
    {
        var (manager, handler) = CreateManager(_ => ServerError());
        manager.Subscribe("https://hooks.example.com/coub", WebhookEventType.VideoDownloadCompleted, TestSecret);
        var subscription = manager.GetSubscriptions(WebhookEventType.VideoDownloadCompleted).Single();

        for (var i = 0; i < 9; i++)
        {
            await manager.SendEventAsync(WebhookEventType.VideoDownloadCompleted, new { i });
        }

        subscription.IsActive.Should().BeTrue();

        await manager.SendEventAsync(WebhookEventType.VideoDownloadCompleted, new { i = 9 });

        subscription.IsActive.Should().BeFalse();
        subscription.FailureCount.Should().Be(10);
        manager.GetSubscriptions(WebhookEventType.VideoDownloadCompleted).Should().BeEmpty();

        await manager.SendEventAsync(WebhookEventType.VideoDownloadCompleted, new { i = 10 });
        handler.Requests.Should().HaveCount(10);
    }

    [Fact]
    public async Task SendEventAsync_TenThrownExceptions_DisablesSubscription()
    {
        var (manager, handler) = CreateManager(_ => throw new HttpRequestException("connection refused"));
        manager.Subscribe("https://hooks.example.com/coub", WebhookEventType.VideoDownloadCompleted);
        var subscription = manager.GetSubscriptions(WebhookEventType.VideoDownloadCompleted).Single();

        for (var i = 0; i < 10; i++)
        {
            await manager.SendEventAsync(WebhookEventType.VideoDownloadCompleted, new { i });
        }

        subscription.IsActive.Should().BeFalse();
        subscription.FailureCount.Should().Be(10);

        await manager.SendEventAsync(WebhookEventType.VideoDownloadCompleted, new { i = 10 });
        handler.Requests.Should().HaveCount(10);
    }

    [Fact]
    public async Task SendEventAsync_Success_ResetsFailureCounter()
    {
        var fail = true;
        var (manager, _) = CreateManager(_ => fail ? ServerError() : Ok());
        manager.Subscribe("https://hooks.example.com/coub", WebhookEventType.VideoDownloadCompleted);
        var subscription = manager.GetSubscriptions(WebhookEventType.VideoDownloadCompleted).Single();

        for (var i = 0; i < 9; i++)
        {
            await manager.SendEventAsync(WebhookEventType.VideoDownloadCompleted, new { i });
        }

        fail = false;
        await manager.SendEventAsync(WebhookEventType.VideoDownloadCompleted, new { i = 9 });

        subscription.FailureCount.Should().Be(0);
        subscription.LastSuccessAt.Should().NotBeNull();

        fail = true;
        for (var i = 0; i < 9; i++)
        {
            await manager.SendEventAsync(WebhookEventType.VideoDownloadCompleted, new { i });
        }

        subscription.IsActive.Should().BeTrue();
        subscription.FailureCount.Should().Be(9);
    }

    [Fact]
    public async Task SendEventAsync_OnlyCallsSubscribersOfPublishedEventType()
    {
        var (manager, handler) = CreateManager(_ => Ok());
        manager.Subscribe("https://hooks.example.com/completed-1", WebhookEventType.VideoDownloadCompleted);
        manager.Subscribe("https://hooks.example.com/completed-2", WebhookEventType.VideoDownloadCompleted);
        manager.Subscribe("https://hooks.example.com/conversion", WebhookEventType.ConversionCompleted);

        await manager.SendEventAsync(WebhookEventType.VideoDownloadCompleted, new { videoId = "abc" });

        handler.Requests.Select(r => r.Uri.AbsoluteUri).Should().BeEquivalentTo(
            "https://hooks.example.com/completed-1",
            "https://hooks.example.com/completed-2");
    }

    [Theory]
    [InlineData("ftp://hooks.example.com/coub")]
    [InlineData("/relative/hook")]
    [InlineData("hooks.example.com/coub")]
    [InlineData("file:///etc/passwd")]
    [InlineData("")]
    public void Subscribe_NonHttpUrl_ThrowsArgumentException(string url)
    {
        var (manager, _) = CreateManager(_ => Ok());

        var act = () => manager.Subscribe(url, WebhookEventType.VideoDownloadCompleted);

        act.Should().Throw<ArgumentException>().WithParameterName("webhookUrl");
    }
}
