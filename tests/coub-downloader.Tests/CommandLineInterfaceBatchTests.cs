using CoubDownloader.Application.Services;
using CoubDownloader.Domain.Models;
using CoubDownloader.Presentation.CLI;
using FluentAssertions;
using Moq;
using Xunit;

namespace CoubDownloader.Tests;

/// <summary>
/// Tests for the <c>batch</c> command of <see cref="CommandLineInterface"/> with a mocked batch service.
/// </summary>
public class CommandLineInterfaceBatchTests
{
    private const string BatchJobId = "batch-1";

    private readonly Mock<ICoubDownloadService> _downloadService = new();
    private readonly Mock<IVideoConversionService> _conversionService = new();
    private readonly Mock<IBatchProcessingService> _batchService = new();

    private CommandLineInterface CreateSut() =>
        new(_downloadService.Object, _conversionService.Object, _batchService.Object);

    /// <summary>
    /// Sets up the batch service so the job is created, tasks are accepted and the batch finishes with the given counts.
    /// </summary>
    private void SetupBatch(int completed, int failed)
    {
        _batchService
            .Setup(s => s.CreateBatchJobAsync(
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<ConversionSettings?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BatchJob { Id = BatchJobId, Name = "Batch Job", OutputDirectory = "./output" });

        _batchService
            .Setup(s => s.AddTasksAsync(BatchJobId, It.IsAny<IEnumerable<DownloadTask>>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        _batchService
            .Setup(s => s.StartBatchAsync(BatchJobId, It.IsAny<IProgress<BatchProgress>?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BatchJob
            {
                Id = BatchJobId,
                Name = "Batch Job",
                OutputDirectory = "./output",
                TotalTasks = completed + failed,
                CompletedTasks = completed,
                FailedTasks = failed
            });
    }

    private static bool IsNonEmptyGuid(string value) =>
        Guid.TryParse(value, out var parsed) && parsed != Guid.Empty;

    /// <summary>
    /// Tests that <c>batch</c> without <c>--files</c> fails and creates no batch job.
    /// </summary>
    [Fact]
    public async Task Batch_WithoutFiles_ReturnsOneAndCreatesNothing()
    {
        var exitCode = await CreateSut().ExecuteAsync(["batch"]);

        exitCode.Should().Be(1);
        _batchService.Verify(
            s => s.CreateBatchJobAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<ConversionSettings?>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    /// <summary>
    /// Tests that a trailing <c>--files</c> with no value fails and creates no batch job.
    /// </summary>
    [Fact]
    public async Task Batch_WithFilesFlagAndNoValue_ReturnsOneAndCreatesNothing()
    {
        var exitCode = await CreateSut().ExecuteAsync(["batch", "--files"]);

        exitCode.Should().Be(1);
        _batchService.Verify(
            s => s.CreateBatchJobAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<ConversionSettings?>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    /// <summary>
    /// Tests that a non-Coub URL in <c>--files</c> fails before any batch job is created.
    /// </summary>
    [Fact]
    public async Task Batch_WithNonCoubUrl_ReturnsOneAndCreatesNothing()
    {
        var exitCode = await CreateSut().ExecuteAsync(["batch", "--files", "https://example.com/view/abc123"]);

        exitCode.Should().Be(1);
        _batchService.Verify(
            s => s.CreateBatchJobAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<ConversionSettings?>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    /// <summary>
    /// Tests that three URLs in <c>--files</c> produce one task per URL, added before the batch is started.
    /// </summary>
    [Fact]
    public async Task Batch_WithThreeUrls_AddsThreeTasksThenStartsBatch()
    {
        SetupBatch(completed: 3, failed: 0);
        var calls = new List<string>();
        IReadOnlyList<DownloadTask> addedTasks = [];

        _batchService
            .Setup(s => s.AddTasksAsync(BatchJobId, It.IsAny<IEnumerable<DownloadTask>>(), It.IsAny<CancellationToken>()))
            .Callback<string, IEnumerable<DownloadTask>, CancellationToken>((_, tasks, _) =>
            {
                calls.Add("add");
                addedTasks = tasks.ToList();
            })
            .Returns(Task.CompletedTask);

        _batchService
            .Setup(s => s.StartBatchAsync(BatchJobId, It.IsAny<IProgress<BatchProgress>?>(), It.IsAny<CancellationToken>()))
            .Callback(() => calls.Add("start"))
            .ReturnsAsync(new BatchJob { Id = BatchJobId, TotalTasks = 3, CompletedTasks = 3, FailedTasks = 0 });

        var exitCode = await CreateSut().ExecuteAsync(
        [
            "batch",
            "--files",
            "https://coub.com/view/aaa111,https://coub.com/view/bbb222,https://coub.com/view/ccc333"
        ]);

        exitCode.Should().Be(0);
        calls.Should().Equal("add", "start");
        addedTasks.Should().HaveCount(3);
        addedTasks.Select(t => t.VideoId).Should().Equal("aaa111", "bbb222", "ccc333");
        addedTasks.Select(t => t.Url).Should().Equal(
            "https://coub.com/view/aaa111",
            "https://coub.com/view/bbb222",
            "https://coub.com/view/ccc333");
        addedTasks.Should().OnlyContain(t => IsNonEmptyGuid(t.Id));
        addedTasks.Select(t => t.Id).Distinct().Should().HaveCount(3);
    }

    /// <summary>
    /// Tests that <c>--input-file</c> skips blank lines and <c>#</c> comments and trims surrounding whitespace.
    /// </summary>
    [Fact]
    public async Task Batch_WithInputFile_SkipsBlankAndCommentLines()
    {
        SetupBatch(completed: 2, failed: 0);
        var directory = Path.Combine(Path.GetTempPath(), $"coub-batch-{Guid.NewGuid():N}");
        var inputFile = Path.Combine(directory, "urls.txt");
        try
        {
            Directory.CreateDirectory(directory);
            File.WriteAllLines(inputFile,
            [
                "# first batch",
                "https://coub.com/view/aaa111",
                "",
                "   ",
                "   # indented comment",
                "  https://coub.com/view/bbb222  "
            ]);

            var exitCode = await CreateSut().ExecuteAsync(["batch", "--input-file", inputFile]);

            exitCode.Should().Be(0);
            _batchService.Verify(s => s.AddTasksAsync(
                BatchJobId,
                It.Is<IEnumerable<DownloadTask>>(tasks => tasks.Select(t => t.VideoId).SequenceEqual(new[] { "aaa111", "bbb222" })),
                It.IsAny<CancellationToken>()),
                Times.Once);
        }
        finally
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
    }

    /// <summary>
    /// Tests that a missing <c>--input-file</c> path fails and creates no batch job.
    /// </summary>
    [Fact]
    public async Task Batch_WithMissingInputFile_ReturnsOneAndCreatesNothing()
    {
        var missingFile = Path.Combine(Path.GetTempPath(), $"missing-{Guid.NewGuid():N}.txt");

        var exitCode = await CreateSut().ExecuteAsync(["batch", "--input-file", missingFile]);

        exitCode.Should().Be(1);
        _batchService.Verify(
            s => s.CreateBatchJobAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<ConversionSettings?>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    /// <summary>
    /// Tests that an input file containing only blank lines and comments is treated as empty input.
    /// </summary>
    [Fact]
    public async Task Batch_WithInputFileOnlyComments_ReturnsOneAndCreatesNothing()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"coub-batch-{Guid.NewGuid():N}");
        var inputFile = Path.Combine(directory, "urls.txt");
        try
        {
            Directory.CreateDirectory(directory);
            File.WriteAllLines(inputFile, ["# nothing here", "", "   "]);

            var exitCode = await CreateSut().ExecuteAsync(["batch", "--input-file", inputFile]);

            exitCode.Should().Be(1);
            _batchService.Verify(
                s => s.CreateBatchJobAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<ConversionSettings?>(), It.IsAny<CancellationToken>()),
                Times.Never);
        }
        finally
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
    }

    /// <summary>
    /// Tests that a batch with failed tasks returns a non-zero exit code.
    /// </summary>
    [Fact]
    public async Task Batch_WithFailedTasks_ReturnsNonZero()
    {
        SetupBatch(completed: 2, failed: 1);

        var exitCode = await CreateSut().ExecuteAsync(
        [
            "batch",
            "--files",
            "https://coub.com/view/aaa111,https://coub.com/view/bbb222,https://coub.com/view/ccc333"
        ]);

        exitCode.Should().Be(1);
        _batchService.Verify(s => s.StartBatchAsync(BatchJobId, It.IsAny<IProgress<BatchProgress>?>(), It.IsAny<CancellationToken>()), Times.Once);
    }
}
