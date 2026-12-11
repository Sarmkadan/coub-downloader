using System;
using System.Collections.Concurrent;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using CoubDownloader.Infrastructure.BackgroundJobs;
using FluentAssertions;
using Xunit;

namespace CoubDownloader.Tests;

/// <summary>
/// Tests for BackgroundWorker, PeriodicBackgroundWorker and CleanupWorker.
/// </summary>
public class BackgroundWorkerTests
{
    private static readonly TimeSpan WaitLimit = TimeSpan.FromSeconds(10);

    /// <summary>Worker whose ExecuteAsync is scripted by the test and which signals each entry and failure.</summary>
    private sealed class ScriptedWorker : BackgroundWorker
    {
        private readonly Func<CancellationToken, Task> _body;
        private readonly SemaphoreSlim _entries = new(0);
        private readonly TaskCompletionSource<Exception> _failed =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _runs;

        public ScriptedWorker(Func<CancellationToken, Task> body)
        {
            _body = body;
        }

        public int Runs => Volatile.Read(ref _runs);

        public bool Running => IsRunning;

        public Task<Exception> Failed => _failed.Task;

        public Task WaitForEntryAsync() => _entries.WaitAsync(WaitLimit);

        protected override Task ExecuteAsync(CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _runs);
            _entries.Release();
            return _body(cancellationToken);
        }

        protected override void OnExecuteFailed(Exception exception)
        {
            _failed.TrySetResult(exception);
        }
    }

    /// <summary>Worker that records each DoWorkAsync call and each OnError call.</summary>
    private sealed class PeriodicTestWorker : PeriodicBackgroundWorker
    {
        private readonly Func<CancellationToken, Task> _work;
        private readonly SemaphoreSlim _invocations = new(0);
        private readonly SemaphoreSlim _errorSignals = new(0);
        private readonly SemaphoreSlim _exits = new(0);
        private readonly ConcurrentQueue<Exception> _errors = new();

        public PeriodicTestWorker(TimeSpan interval, Func<CancellationToken, Task> work)
            : base(interval)
        {
            _work = work;
        }

        public ConcurrentQueue<Exception> Errors => _errors;

        public bool Running => IsRunning;

        public Task WaitForInvocationAsync() => _invocations.WaitAsync(WaitLimit);

        public Task WaitForErrorAsync() => _errorSignals.WaitAsync(WaitLimit);

        public Task WaitForExitAsync() => _exits.WaitAsync(WaitLimit);

        protected override async Task ExecuteAsync(CancellationToken cancellationToken)
        {
            try
            {
                await base.ExecuteAsync(cancellationToken);
            }
            finally
            {
                _exits.Release();
            }
        }

        protected override Task DoWorkAsync(CancellationToken cancellationToken)
        {
            _invocations.Release();
            return _work(cancellationToken);
        }

        protected override void OnError(Exception ex)
        {
            _errors.Enqueue(ex);
            _errorSignals.Release();
        }
    }

    /// <summary>Exposes CleanupWorker's one-shot cleanup pass to the tests.</summary>
    private sealed class TestCleanupWorker : CleanupWorker
    {
        public TestCleanupWorker(string downloadDirectory, int retentionDays)
            : base(downloadDirectory, retentionDays)
        {
        }

        public Task RunOnceAsync() => DoWorkAsync(CancellationToken.None);
    }

    private static Task WaitForCancellationAsync(CancellationToken cancellationToken) =>
        Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);

    [Fact]
    public async Task Start_RunsExecuteAsyncOnce()
    {
        var worker = new ScriptedWorker(WaitForCancellationAsync);

        worker.Start();
        await worker.WaitForEntryAsync();

        worker.Runs.Should().Be(1);
        worker.Running.Should().BeTrue();

        await worker.StopAsync();
    }

    [Fact]
    public async Task Start_WhileRunning_DoesNotLaunchSecondLoop()
    {
        var worker = new ScriptedWorker(WaitForCancellationAsync);

        worker.Start();
        await worker.WaitForEntryAsync();

        worker.Start();
        worker.Start();

        await worker.StopAsync();

        worker.Runs.Should().Be(1);
    }

    [Fact]
    public async Task ConcurrentStart_LaunchesSingleLoop()
    {
        var worker = new ScriptedWorker(WaitForCancellationAsync);

        Parallel.For(0, 32, _ => worker.Start());
        await worker.WaitForEntryAsync();

        await worker.StopAsync();

        worker.Runs.Should().Be(1);
    }

    [Fact]
    public async Task StopAsync_CancelsTokenAndCompletesOnlyAfterExecuteAsyncReturns()
    {
        var entered = new SemaphoreSlim(0);
        var cancelObserved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var returned = false;
        CancellationToken observedToken = default;

        var worker = new ScriptedWorker(async ct =>
        {
            observedToken = ct;
            entered.Release();
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            }
            catch (OperationCanceledException)
            {
                // Cancelled by StopAsync; keep running until released
            }

            cancelObserved.TrySetResult();
            await release.Task;
            returned = true;
        });

        worker.Start();
        await entered.WaitAsync(WaitLimit);

        var stop = worker.StopAsync();
        await cancelObserved.Task.WaitAsync(WaitLimit);

        observedToken.IsCancellationRequested.Should().BeTrue();
        stop.IsCompleted.Should().BeFalse();

        release.SetResult();
        await stop.WaitAsync(WaitLimit);

        returned.Should().BeTrue();
        worker.Running.Should().BeFalse();
    }

    [Fact]
    public async Task StopAsync_BeforeStart_IsNoOp()
    {
        var worker = new ScriptedWorker(WaitForCancellationAsync);

        await worker.StopAsync().WaitAsync(WaitLimit);

        worker.Runs.Should().Be(0);
        worker.Running.Should().BeFalse();
    }

    [Fact]
    public async Task ExecuteAsyncThatFinishesOnItsOwn_ClearsIsRunning_AndCanRestart()
    {
        var worker = new ScriptedWorker(_ => Task.CompletedTask);

        worker.Start();
        await worker.WaitForEntryAsync();

        // StopAsync waits for the run to be fully finalized, so IsRunning is settled afterwards
        await worker.StopAsync().WaitAsync(WaitLimit);
        worker.Running.Should().BeFalse();

        worker.Start();
        await worker.WaitForEntryAsync();

        worker.Runs.Should().Be(2);

        await worker.StopAsync();
    }

    [Fact]
    public async Task ExecuteAsyncThatThrows_IsReportedToHook_NotRethrownFromStop_AndCanRestart()
    {
        var calls = 0;
        var worker = new ScriptedWorker(ct =>
        {
            if (Interlocked.Increment(ref calls) == 1)
            {
                throw new InvalidOperationException("boom");
            }

            return WaitForCancellationAsync(ct);
        });

        worker.Start();
        await worker.WaitForEntryAsync();

        var failure = await worker.Failed.WaitAsync(WaitLimit);
        failure.Should().BeOfType<InvalidOperationException>()
            .Which.Message.Should().Be("boom");

        await worker.StopAsync().WaitAsync(WaitLimit);
        worker.Running.Should().BeFalse();

        worker.Start();
        await worker.WaitForEntryAsync();

        worker.Runs.Should().Be(2);
        worker.Running.Should().BeTrue();

        await worker.StopAsync();
    }

    [Fact]
    public async Task StartStopStart_Works()
    {
        var worker = new ScriptedWorker(WaitForCancellationAsync);

        worker.Start();
        await worker.WaitForEntryAsync();
        await worker.StopAsync();
        worker.Running.Should().BeFalse();

        worker.Start();
        await worker.WaitForEntryAsync();
        worker.Running.Should().BeTrue();

        await worker.StopAsync();

        worker.Runs.Should().Be(2);
        worker.Running.Should().BeFalse();
    }

    [Fact]
    public async Task PeriodicWorker_InvokesDoWorkAsyncRepeatedly()
    {
        var worker = new PeriodicTestWorker(TimeSpan.FromMilliseconds(20), _ => Task.CompletedTask);

        worker.Start();
        for (var i = 0; i < 3; i++)
        {
            await worker.WaitForInvocationAsync();
        }

        await worker.StopAsync();
    }

    [Fact]
    public async Task PeriodicWorker_RoutesDoWorkExceptionToOnError_AndContinues()
    {
        var calls = 0;
        var worker = new PeriodicTestWorker(TimeSpan.FromMilliseconds(20), _ =>
        {
            if (Interlocked.Increment(ref calls) == 1)
            {
                throw new InvalidOperationException("boom");
            }

            return Task.CompletedTask;
        });

        worker.Start();
        await worker.WaitForErrorAsync();
        await worker.WaitForInvocationAsync();
        await worker.WaitForInvocationAsync();

        await worker.StopAsync();

        worker.Errors.Should().ContainSingle()
            .Which.Should().BeOfType<InvalidOperationException>()
            .Which.Message.Should().Be("boom");
    }

    [Fact]
    public async Task PeriodicWorker_OperationCanceledException_EndsLoop()
    {
        var worker = new PeriodicTestWorker(TimeSpan.FromMilliseconds(20), _ =>
            throw new OperationCanceledException());

        worker.Start();
        await worker.WaitForInvocationAsync();
        await worker.WaitForExitAsync();

        await worker.StopAsync();

        worker.Errors.Should().BeEmpty();
        worker.Running.Should().BeFalse();
    }

    [Fact]
    public async Task PeriodicWorker_StopAsync_ReturnsPromptlyDuringDelay()
    {
        var worker = new PeriodicTestWorker(TimeSpan.FromHours(1), _ => Task.CompletedTask);

        worker.Start();
        await worker.WaitForInvocationAsync();

        await worker.StopAsync().WaitAsync(TimeSpan.FromSeconds(5));

        worker.Running.Should().BeFalse();
    }

    [Fact]
    public async Task CleanupWorker_DeletesOnlyFilesOlderThanRetention()
    {
        var directory = Path.Combine(Path.GetTempPath(), "cleanup-worker-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);

        try
        {
            var oldFile = Path.Combine(directory, "old.mp4");
            var newFile = Path.Combine(directory, "new.mp4");
            File.WriteAllText(oldFile, "old");
            File.WriteAllText(newFile, "new");
            File.SetLastWriteTimeUtc(oldFile, DateTime.UtcNow.AddDays(-31));
            File.SetLastWriteTimeUtc(newFile, DateTime.UtcNow.AddDays(-1));

            var worker = new TestCleanupWorker(directory, 30);
            await worker.RunOnceAsync();

            File.Exists(oldFile).Should().BeFalse();
            File.Exists(newFile).Should().BeTrue();
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task CleanupWorker_LeavesSubdirectoriesUntouched()
    {
        var directory = Path.Combine(Path.GetTempPath(), "cleanup-worker-tests-" + Guid.NewGuid().ToString("N"));
        var subdirectory = Path.Combine(directory, "nested");
        Directory.CreateDirectory(subdirectory);

        try
        {
            var nestedFile = Path.Combine(subdirectory, "nested-old.mp4");
            File.WriteAllText(nestedFile, "nested");
            File.SetLastWriteTimeUtc(nestedFile, DateTime.UtcNow.AddDays(-365));
            File.SetLastWriteTimeUtc(subdirectory, DateTime.UtcNow.AddDays(-365));

            var worker = new TestCleanupWorker(directory, 30);
            await worker.RunOnceAsync();

            Directory.Exists(subdirectory).Should().BeTrue();
            File.Exists(nestedFile).Should().BeTrue();
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task CleanupWorker_MissingDirectory_DoesNotThrow()
    {
        var directory = Path.Combine(Path.GetTempPath(), "cleanup-worker-missing-" + Guid.NewGuid().ToString("N"));
        var worker = new TestCleanupWorker(directory, 30);

        var act = () => worker.RunOnceAsync();

        await act.Should().NotThrowAsync();
        Directory.Exists(directory).Should().BeFalse();
    }
}
