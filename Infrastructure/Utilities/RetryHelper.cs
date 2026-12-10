#nullable enable
// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

namespace CoubDownloader.Infrastructure.Utilities;

/// <summary>Retry strategies for resilient operations</summary>
public static class RetryHelper
{
    /// <summary>Retry with exponential backoff</summary>
    /// <remarks>Never retries <see cref="OperationCanceledException"/>; it propagates immediately. Cancelling the token aborts the backoff delay with an <see cref="OperationCanceledException"/>.</remarks>
    public static async Task<T> ExecuteWithRetryAsync<T>(
        Func<Task<T>> operation,
        int maxRetries = 3,
        int initialDelayMs = 100,
        Func<Exception, int, bool>? shouldRetry = null,
        CancellationToken cancellationToken = default)
    {
        int attempt = 0;
        int delayMs = initialDelayMs;

        while (true)
        {
            try
            {
                return await operation();
            }
            catch (Exception ex) when (ex is not OperationCanceledException && attempt < maxRetries)
            {
                if (shouldRetry is not null && !shouldRetry(ex, attempt))
                {
                    throw;
                }

                attempt++;
                await Task.Delay(delayMs, cancellationToken);
                delayMs = (int)(delayMs * 1.5); // Exponential backoff
            }
        }
    }

    /// <summary>Retry with linear backoff</summary>
    /// <remarks>Never retries <see cref="OperationCanceledException"/>; it propagates immediately. Cancelling the token aborts the backoff delay with an <see cref="OperationCanceledException"/>.</remarks>
    public static async Task<T> ExecuteWithLinearRetryAsync<T>(
        Func<Task<T>> operation,
        int maxRetries = 3,
        int delayMs = 100,
        CancellationToken cancellationToken = default)
    {
        int attempt = 0;

        while (true)
        {
            try
            {
                return await operation();
            }
            catch (Exception ex) when (ex is not OperationCanceledException && attempt < maxRetries)
            {
                attempt++;
                await Task.Delay(delayMs, cancellationToken);
            }
        }
    }

    /// <summary>Retry with jitter (random delay)</summary>
    /// <remarks>Never retries <see cref="OperationCanceledException"/>; it propagates immediately. Cancelling the token aborts the backoff delay with an <see cref="OperationCanceledException"/>.</remarks>
    public static async Task<T> ExecuteWithJitterRetryAsync<T>(
        Func<Task<T>> operation,
        int maxRetries = 3,
        int baseDelayMs = 100,
        CancellationToken cancellationToken = default)
    {
        int attempt = 0;

        while (true)
        {
            try
            {
                return await operation();
            }
            catch (Exception ex) when (ex is not OperationCanceledException && attempt < maxRetries)
            {
                attempt++;
                var jitter = Random.Shared.Next(0, baseDelayMs);
                var delay = baseDelayMs + jitter;
                await Task.Delay(delay, cancellationToken);
            }
        }
    }

    /// <summary>Bulkhead pattern for circuit breaker</summary>
    public static async Task<T> ExecuteWithCircuitBreakerAsync<T>(
        Func<Task<T>> operation,
        int failureThreshold = 5,
        int resetTimeoutSeconds = 60)
    {
        // Simple implementation - can be extended with actual state management
        return await operation();
    }

    /// <summary>Timeout wrapper</summary>
    /// <remarks>The operation cannot observe the timeout; it keeps running in the background after <see cref="TimeoutException"/> is thrown. Use the <see cref="CancellationToken"/> overload to let it stop.</remarks>
    /// <exception cref="TimeoutException">Thrown when the operation does not complete within <paramref name="timeout"/>.</exception>
    public static async Task<T> ExecuteWithTimeoutAsync<T>(
        Func<Task<T>> operation,
        TimeSpan timeout)
    {
        return await ExecuteWithTimeoutAsync<T>(_ => operation(), timeout);
    }

    /// <summary>Timeout wrapper whose operation receives a token that is cancelled when the timeout elapses</summary>
    /// <exception cref="TimeoutException">Thrown when the operation does not complete within <paramref name="timeout"/>.</exception>
    /// <exception cref="OperationCanceledException">Thrown when the caller's token is cancelled before the operation completes.</exception>
    public static async Task<T> ExecuteWithTimeoutAsync<T>(
        Func<CancellationToken, Task<T>> operation,
        TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var operationTask = operation(timeoutCts.Token);

        try
        {
            return await operationTask.WaitAsync(timeout, cancellationToken);
        }
        catch (TimeoutException) when (!operationTask.IsCompleted)
        {
            timeoutCts.Cancel();
            throw new TimeoutException($"Operation timed out after {timeout.TotalSeconds} seconds");
        }
    }

    /// <summary>Retry with timeout</summary>
    /// <remarks>Each attempt is bounded by <paramref name="operationTimeoutMs"/>. A timed-out attempt is retried like any other failure; <see cref="OperationCanceledException"/> is not retried.</remarks>
    public static async Task<T> ExecuteWithRetryAndTimeoutAsync<T>(
        Func<Task<T>> operation,
        int maxRetries = 3,
        int operationTimeoutMs = 5000,
        int delayMs = 100,
        CancellationToken cancellationToken = default)
    {
        return await ExecuteWithRetryAndTimeoutAsync<T>(_ => operation(), maxRetries, operationTimeoutMs, delayMs, cancellationToken);
    }

    /// <summary>Retry with timeout whose operation receives a per-attempt token that is cancelled when that attempt times out</summary>
    /// <remarks>Each attempt is bounded by <paramref name="operationTimeoutMs"/>. A timed-out attempt is retried like any other failure; <see cref="OperationCanceledException"/> is not retried.</remarks>
    public static async Task<T> ExecuteWithRetryAndTimeoutAsync<T>(
        Func<CancellationToken, Task<T>> operation,
        int maxRetries = 3,
        int operationTimeoutMs = 5000,
        int delayMs = 100,
        CancellationToken cancellationToken = default)
    {
        int attempt = 0;

        while (true)
        {
            try
            {
                return await ExecuteWithTimeoutAsync(operation, TimeSpan.FromMilliseconds(operationTimeoutMs), cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException && attempt < maxRetries)
            {
                attempt++;
                await Task.Delay(delayMs, cancellationToken);
            }
        }
    }
}

/// <summary>Fallback execution pattern</summary>
public static class FallbackHelper
{
    /// <summary>Execute with fallback value</summary>
    public static async Task<T> ExecuteWithFallbackAsync<T>(
        Func<Task<T>> primaryOperation,
        Func<Task<T>> fallbackOperation,
        Func<Exception, bool>? shouldFallback = null)
    {
        try
        {
            return await primaryOperation();
        }
        catch (Exception ex) when (shouldFallback?.Invoke(ex) ?? true)
        {
            return await fallbackOperation();
        }
    }

    /// <summary>Execute with default fallback value</summary>
    public static async Task<T> ExecuteWithFallbackAsync<T>(
        Func<Task<T>> operation,
        T defaultValue)
    {
        try
        {
            return await operation();
        }
        catch
        {
            return defaultValue;
        }
    }

    /// <summary>Execute multiple operations and return first successful result</summary>
    public static async Task<T> ExecuteFirstSuccessAsync<T>(
        params Func<Task<T>>[] operations)
    {
        Exception? lastException = null;

        foreach (var operation in operations)
        {
            try
            {
                return await operation();
            }
            catch (Exception ex)
            {
                lastException = ex;
                continue;
            }
        }

        throw lastException ?? new InvalidOperationException("All operations failed");
    }
}
