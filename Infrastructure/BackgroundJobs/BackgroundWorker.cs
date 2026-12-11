#nullable enable
// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

namespace CoubDownloader.Infrastructure.BackgroundJobs;

/// <summary>Base class for background job workers</summary>
public abstract class BackgroundWorker
{
    // Guards _isRunning, _cancellationTokenSource and _workerTask. Never held while
    // calling ExecuteAsync-side code except for CancellationTokenSource.Cancel, which
    // may run continuations of the worker inline.
    private readonly object _gate = new();
    private CancellationTokenSource? _cancellationTokenSource;
    private Task? _workerTask;
    private bool _isRunning;

    /// <summary>True from Start until ExecuteAsync returns, throws or is cancelled to completion</summary>
    protected bool IsRunning
    {
        get
        {
            lock (_gate)
            {
                return _isRunning;
            }
        }
    }

    /// <summary>Start the background worker; a no-op while it is already running</summary>
    public void Start()
    {
        lock (_gate)
        {
            if (_isRunning)
            {
                return;
            }

            ReleaseCancellationSourceLocked();

            var cancellationTokenSource = new CancellationTokenSource();
            _cancellationTokenSource = cancellationTokenSource;
            _isRunning = true;
            _workerTask = Task.Run(() => RunAsync(cancellationTokenSource.Token));
        }
    }

    /// <summary>Stop the background worker gracefully and wait for ExecuteAsync to return</summary>
    /// <remarks>Does not throw when ExecuteAsync faulted; the failure is reported through <see cref="OnExecuteFailed"/>.</remarks>
    public async Task StopAsync()
    {
        Task? workerTask;

        lock (_gate)
        {
            if (!_isRunning)
            {
                ReleaseCancellationSourceLocked();
                return;
            }

            // Cancel under the lock so the source cannot be disposed concurrently
            // (disposal only happens when _isRunning is false).
            _cancellationTokenSource?.Cancel();
            workerTask = _workerTask;
        }

        if (workerTask is not null)
        {
            await workerTask.ConfigureAwait(false);
        }

        lock (_gate)
        {
            ReleaseCancellationSourceLocked();
        }
    }

    /// <summary>Execute the background work</summary>
    protected abstract Task ExecuteAsync(CancellationToken cancellationToken);

    /// <summary>Called when ExecuteAsync throws anything other than its own cancellation</summary>
    /// <param name="exception">The exception that ended ExecuteAsync; the worker is no longer running when this is called</param>
    /// <remarks>Runs on a thread-pool thread. Exceptions thrown here fault the worker task and surface from <see cref="StopAsync"/>.</remarks>
    protected virtual void OnExecuteFailed(Exception exception)
    {
        // Override to report worker failures
    }

    private async Task RunAsync(CancellationToken cancellationToken)
    {
        try
        {
            await ExecuteAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Expected on StopAsync
        }
        catch (Exception ex)
        {
            OnExecuteFailed(ex);
        }
        finally
        {
            lock (_gate)
            {
                _isRunning = false;
            }
        }
    }

    // Must be called under _gate. Disposes the source only when no run is active,
    // so no Cancel can be in flight on it.
    private void ReleaseCancellationSourceLocked()
    {
        if (_isRunning)
        {
            return;
        }

        _cancellationTokenSource?.Dispose();
        _cancellationTokenSource = null;
    }
}

/// <summary>Periodic background worker that executes at regular intervals</summary>
public abstract class PeriodicBackgroundWorker : BackgroundWorker
{
    private readonly TimeSpan _interval;

    protected PeriodicBackgroundWorker(TimeSpan interval)
    {
        _interval = interval;
    }

    protected override async Task ExecuteAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await DoWorkAsync(cancellationToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                OnError(ex);
            }

            try
            {
                await Task.Delay(_interval, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    /// <summary>Perform the periodic work</summary>
    protected abstract Task DoWorkAsync(CancellationToken cancellationToken);

    /// <summary>Handle errors in background work</summary>
    protected virtual void OnError(Exception ex)
    {
        // Override to handle errors
    }
}

/// <summary>Cleanup worker that removes old files and expired data</summary>
public class CleanupWorker : PeriodicBackgroundWorker
{
    private readonly string _downloadDirectory;
    private readonly int _retentionDays;

    /// <summary>Create a cleanup worker that runs hourly</summary>
    /// <param name="downloadDirectory">Directory whose files are checked for expiry</param>
    /// <param name="retentionDays">Files older than this many days are deleted</param>
    public CleanupWorker(string downloadDirectory, int retentionDays = 30)
        : base(TimeSpan.FromHours(1))
    {
        _downloadDirectory = downloadDirectory;
        _retentionDays = retentionDays;
    }

    protected override async Task DoWorkAsync(CancellationToken cancellationToken)
    {
        if (!Directory.Exists(_downloadDirectory))
        {
            return;
        }

        var cutoffDate = DateTime.UtcNow.AddDays(-_retentionDays);

        try
        {
            foreach (var file in Directory.GetFiles(_downloadDirectory))
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    break;
                }

                var fileInfo = new FileInfo(file);
                if (fileInfo.LastWriteTimeUtc < cutoffDate)
                {
                    File.Delete(file);
                }
            }

            await Task.CompletedTask;
        }
        catch (Exception ex)
        {
            OnError(ex);
        }
    }

    protected override void OnError(Exception ex)
    {
        System.Diagnostics.Debug.WriteLine($"Cleanup worker error: {ex.Message}");
    }
}

/// <summary>Monitoring worker for system health checks</summary>
public class MonitoringWorker : PeriodicBackgroundWorker
{
    /// <summary>Raised after each periodic health check with its result</summary>
    public event EventHandler<HealthCheckResult>? HealthCheckCompleted;

    /// <summary>Create a monitoring worker that runs every five minutes</summary>
    public MonitoringWorker() : base(TimeSpan.FromMinutes(5))
    {
    }

    protected override async Task DoWorkAsync(CancellationToken cancellationToken)
    {
        var result = PerformHealthCheck();
        HealthCheckCompleted?.Invoke(this, result);
        await Task.CompletedTask;
    }

    private HealthCheckResult PerformHealthCheck()
    {
        var result = new HealthCheckResult
        {
            Timestamp = DateTime.UtcNow,
            AvailableMemory = GC.GetTotalMemory(false),
            ProcessorCount = Environment.ProcessorCount,
            AvailableDiskSpace = GetAvailableDiskSpace()
        };

        return result;
    }

    private long GetAvailableDiskSpace()
    {
        try
        {
            var drive = DriveInfo.GetDrives().FirstOrDefault();
            return drive?.AvailableFreeSpace ?? 0;
        }
        catch
        {
            return 0;
        }
    }

    protected override void OnError(Exception ex)
    {
        System.Diagnostics.Debug.WriteLine($"Monitoring worker error: {ex.Message}");
    }
}

/// <summary>Health check result data</summary>
public class HealthCheckResult
{
    /// <summary>UTC time at which the check was performed</summary>
    public DateTime Timestamp { get; set; }

    /// <summary>Managed heap size in bytes, as reported by <c>GC.GetTotalMemory(false)</c></summary>
    public long AvailableMemory { get; set; }

    /// <summary>Number of logical processors on the host</summary>
    public int ProcessorCount { get; set; }

    /// <summary>Free space in bytes on the first drive returned by <c>DriveInfo.GetDrives()</c></summary>
    public long AvailableDiskSpace { get; set; }

    /// <summary>True when at least 100 MB of disk space is free</summary>
    public bool IsHealthy => AvailableDiskSpace > 100 * 1024 * 1024; // At least 100MB free
}
