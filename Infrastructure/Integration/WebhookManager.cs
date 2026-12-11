#nullable enable
// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CoubDownloader.Infrastructure.Middleware;

namespace CoubDownloader.Infrastructure.Integration;

/// <summary>Webhook manager for event notifications</summary>
public class WebhookManager
{
    private const int MaxConsecutiveFailures = 10;
    private const int MaxLoggedResponseBodyLength = 200;

    private readonly HttpClient _httpClient;
    private readonly ILoggingService _logger;
    private readonly List<WebhookSubscription> _subscriptions = [];
    private readonly object _lockObj = new();

    /// <summary>Initializes a new instance of the <see cref="WebhookManager"/> class</summary>
    /// <param name="httpClient">The HTTP client used to deliver webhook payloads</param>
    /// <param name="logger">The logging service used to record webhook activity</param>
    public WebhookManager(HttpClient httpClient, ILoggingService logger)
    {
        _httpClient = httpClient;
        _logger = logger;
    }

    /// <summary>Register a webhook subscription</summary>
    /// <param name="webhookUrl">Absolute http or https URL that receives the deliveries</param>
    /// <param name="eventType">The event type this subscription receives</param>
    /// <param name="secret">HMAC-SHA256 key for signing deliveries; null or empty sends them unsigned</param>
    /// <exception cref="ArgumentException">Thrown when webhookUrl is not an absolute http or https URI</exception>
    public void Subscribe(string webhookUrl, WebhookEventType eventType, string? secret = null)
    {
        if (!Uri.TryCreate(webhookUrl, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            throw new ArgumentException("Webhook URL must be an absolute http or https URI.", nameof(webhookUrl));
        }

        lock (_lockObj)
        {
            var subscription = new WebhookSubscription
            {
                Id = Guid.NewGuid().ToString(),
                Url = webhookUrl,
                EventType = eventType,
                Secret = secret,
                CreatedAt = DateTime.UtcNow,
                IsActive = true
            };

            _subscriptions.Add(subscription);
            _logger.LogInfo($"Webhook subscription created: {ToLoggableUrl(webhookUrl)} for {eventType}", "Webhooks");
        }
    }

    /// <summary>Unsubscribe from webhooks</summary>
    public bool Unsubscribe(string subscriptionId)
    {
        lock (_lockObj)
        {
            var subscription = _subscriptions.FirstOrDefault(s => s.Id == subscriptionId);
            if (subscription is null)
            {
                return false;
            }

            _subscriptions.Remove(subscription);
            _logger.LogInfo($"Webhook subscription removed: {subscriptionId}", "Webhooks");
            return true;
        }
    }

    /// <summary>Send webhook event to all subscribers</summary>
    /// <param name="eventType">The event type to deliver; only active subscribers of this type are called</param>
    /// <param name="eventData">The payload serialized into the delivery's "data" field</param>
    /// <param name="cancellationToken">Cancels in-flight deliveries; cancellation is rethrown and is not counted as a delivery failure</param>
    public async Task SendEventAsync(WebhookEventType eventType, object eventData, CancellationToken cancellationToken = default)
    {
        List<WebhookSubscription> subscribers;

        lock (_lockObj)
        {
            subscribers = _subscriptions
                .Where(s => s.EventType == eventType && s.IsActive)
                .ToList();
        }

        var tasks = subscribers.Select(sub => SendToWebhookAsync(sub, eventData, cancellationToken));
        await Task.WhenAll(tasks);
    }

    /// <summary>Disable a webhook subscription</summary>
    public void DisableSubscription(string subscriptionId)
    {
        lock (_lockObj)
        {
            var subscription = _subscriptions.FirstOrDefault(s => s.Id == subscriptionId);
            if (subscription is not null)
            {
                subscription.IsActive = false;
            }
        }
    }

    /// <summary>Get all active subscriptions</summary>
    public List<WebhookSubscription> GetSubscriptions(WebhookEventType? eventType = null)
    {
        lock (_lockObj)
        {
            return _subscriptions
                .Where(s => s.IsActive && (eventType is null || s.EventType == eventType))
                .ToList();
        }
    }

    private async Task SendToWebhookAsync(WebhookSubscription subscription, object eventData, CancellationToken cancellationToken)
    {
        var deliveryId = Guid.NewGuid().ToString();
        var target = ToLoggableUrl(subscription.Url);

        try
        {
            var payload = new
            {
                id = deliveryId,
                timestamp = DateTime.UtcNow,
                eventType = subscription.EventType,
                data = eventData
            };

            // Serialize once so the signature covers exactly the bytes that are sent
            var body = JsonSerializer.SerializeToUtf8Bytes(payload,
                new JsonSerializerOptions { PropertyNameCaseInsensitive = false });

            using var request = new HttpRequestMessage(HttpMethod.Post, subscription.Url)
            {
                Content = new ByteArrayContent(body)
            };
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            request.Headers.Add("X-Coub-Event", subscription.EventType.ToString());
            request.Headers.Add("X-Coub-Delivery", deliveryId);

            if (!string.IsNullOrEmpty(subscription.Secret))
            {
                var signature = HMACSHA256.HashData(Encoding.UTF8.GetBytes(subscription.Secret), body);
                request.Headers.Add("X-Coub-Signature", "sha256=" + Convert.ToHexStringLower(signature));
            }

            using var response = await _httpClient.SendAsync(request, cancellationToken);

            if (!response.IsSuccessStatusCode)
            {
                // Log only a short prefix of the response body
                string responseBody = string.Empty;
                try
                {
                    responseBody = await response.Content.ReadAsStringAsync(cancellationToken);
                }
                catch (Exception readEx)
                {
                    _logger.LogError($"Failed to read webhook response body for {target}", readEx, "Webhooks");
                }

                if (responseBody.Length > MaxLoggedResponseBodyLength)
                {
                    responseBody = responseBody[..MaxLoggedResponseBodyLength] + "...";
                }

                _logger.LogWarning(
                    $"Webhook delivery failed: {target} (HTTP {response.StatusCode}) Body: {responseBody}",
                    "Webhooks");

                RecordFailure(subscription, target);
            }
            else
            {
                lock (_lockObj)
                {
                    subscription.FailureCount = 0;
                    subscription.LastSuccessAt = DateTime.UtcNow;
                }

                _logger.LogDebug($"Webhook delivered successfully: {target}", "Webhooks");
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError($"Failed to send webhook to {target}", ex, "Webhooks");
            RecordFailure(subscription, target);
        }
    }

    private void RecordFailure(WebhookSubscription subscription, string target)
    {
        bool disabled = false;

        lock (_lockObj)
        {
            subscription.FailureCount++;

            if (subscription.FailureCount >= MaxConsecutiveFailures && subscription.IsActive)
            {
                subscription.IsActive = false;
                disabled = true;
            }
        }

        if (disabled)
        {
            _logger.LogWarning($"Webhook disabled after repeated failures: {target}", "Webhooks");
        }
    }

    /// <summary>Returns the scheme, host, port and path of a URL, without user info, query string or fragment</summary>
    private static string ToLoggableUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            return "<invalid URL>";
        }

        var port = uri.IsDefaultPort ? string.Empty : ":" + uri.Port;
        return $"{uri.Scheme}://{uri.Host}{port}{uri.AbsolutePath}";
    }
}

/// <summary>Webhook subscription information</summary>
public class WebhookSubscription
{
    /// <summary>Gets or sets the unique identifier of the subscription</summary>
    public string Id { get; set; } = "";
    /// <summary>Gets or sets the destination URL for webhook delivery</summary>
    public string Url { get; set; } = "";
    /// <summary>Gets or sets the event type this subscription listens for</summary>
    public WebhookEventType EventType { get; set; }
    /// <summary>Gets or sets the optional secret used to sign webhook payloads</summary>
    public string? Secret { get; set; }
    /// <summary>Gets or sets the timestamp when the subscription was created</summary>
    public DateTime CreatedAt { get; set; }
    /// <summary>Gets or sets the timestamp of the last successful delivery</summary>
    public DateTime? LastSuccessAt { get; set; }
    /// <summary>Gets or sets the number of consecutive delivery failures</summary>
    public int FailureCount { get; set; }
    /// <summary>Gets or sets a value indicating whether the subscription is active</summary>
    public bool IsActive { get; set; }
}

/// <summary>Webhook event types</summary>
public enum WebhookEventType
{
    /// <summary>Raised when a video download begins</summary>
    VideoDownloadStarted,
    /// <summary>Raised when a video download completes</summary>
    VideoDownloadCompleted,
    /// <summary>Raised when a video download fails</summary>
    VideoDownloadFailed,
    /// <summary>Raised when a video conversion begins</summary>
    ConversionStarted,
    /// <summary>Raised when a video conversion completes</summary>
    ConversionCompleted,
    /// <summary>Raised when a video conversion fails</summary>
    ConversionFailed,
    /// <summary>Raised when a batch job is created</summary>
    BatchJobCreated,
    /// <summary>Raised when a batch job completes</summary>
    BatchJobCompleted
}
