using CoubDownloader.Application.Services;
using CoubDownloader.Domain.Exceptions;
using CoubDownloader.Domain.Models;
using CoubDownloader.Presentation.CLI;
using FluentAssertions;
using Moq;
using Xunit;

namespace CoubDownloader.Tests;

/// <summary>
/// Tests for the <c>download</c> command of <see cref="CommandLineInterface"/> with a mocked download service.
/// </summary>
public class CommandLineInterfaceDownloadTests
{
    private const string VideoUrl = "https://coub.com/view/abc123";
    private const string SourceUrl = "https://coub.com/files/abc123.mp4";

    private readonly Mock<ICoubDownloadService> _downloadService = new();
    private readonly Mock<IVideoConversionService> _conversionService = new();
    private readonly Mock<IBatchProcessingService> _batchService = new();

    private CommandLineInterface CreateSut() =>
        new(_downloadService.Object, _conversionService.Object, _batchService.Object);

    private static CoubVideo CreateVideo(string title) => new()
    {
        Id = "abc123",
        Title = title,
        Url = VideoUrl,
        SourceUrl = SourceUrl,
        Duration = 5,
        Width = 640,
        Height = 480
    };

    /// <summary>
    /// Sets up the mocks so the file download writes a small file at the requested path and verification passes.
    /// </summary>
    private void SetupSuccessfulFileDownload(CoubVideo video)
    {
        _downloadService
            .Setup(s => s.DownloadVideoAsync(VideoUrl, It.IsAny<CancellationToken>()))
            .ReturnsAsync(video);

        _downloadService
            .Setup(s => s.DownloadVideoFileAsync(
                SourceUrl,
                It.IsAny<string>(),
                It.IsAny<IProgress<int>?>(),
                It.IsAny<CancellationToken>()))
            .Returns<string, string, IProgress<int>?, CancellationToken>((_, path, _, _) =>
            {
                var directory = Path.GetDirectoryName(Path.GetFullPath(path));
                if (!string.IsNullOrEmpty(directory))
                {
                    Directory.CreateDirectory(directory);
                }

                File.WriteAllText(path, "video-bytes");
                return Task.FromResult(path);
            });

        _downloadService
            .Setup(s => s.VerifyDownloadAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
    }

    /// <summary>
    /// Tests that <c>--output</c> with a file path is passed unchanged to the file download.
    /// </summary>
    [Fact]
    public async Task Download_WithOutputFilePath_DownloadsToThatPath()
    {
        var tempDirectory = Path.Combine(Path.GetTempPath(), $"coub-cli-{Guid.NewGuid():N}");
        var outputPath = Path.Combine(tempDirectory, "clip.mp4");
        try
        {
            SetupSuccessfulFileDownload(CreateVideo("Any Title"));

            var exitCode = await CreateSut().ExecuteAsync(new[] { "download", "--url", VideoUrl, "--output", outputPath });

            exitCode.Should().Be(0);
            _downloadService.Verify(s => s.DownloadVideoFileAsync(
                SourceUrl,
                outputPath,
                It.IsAny<IProgress<int>?>(),
                It.IsAny<CancellationToken>()), Times.Once);
        }
        finally
        {
            if (Directory.Exists(tempDirectory))
            {
                Directory.Delete(tempDirectory, recursive: true);
            }
        }
    }

    /// <summary>
    /// Tests that without <c>--output</c> the file is named from the sanitized video title in the current directory.
    /// </summary>
    [Fact]
    public async Task Download_WithoutOutput_UsesSanitizedTitleAsFileName()
    {
        const string expectedFileName = "Test CoubTitle.mp4";
        SetupSuccessfulFileDownload(CreateVideo("Test: Coub/Title*"));

        try
        {
            var exitCode = await CreateSut().ExecuteAsync(new[] { "download", "--url", VideoUrl });

            exitCode.Should().Be(0);
            _downloadService.Verify(s => s.DownloadVideoFileAsync(
                SourceUrl,
                expectedFileName,
                It.IsAny<IProgress<int>?>(),
                It.IsAny<CancellationToken>()), Times.Once);
        }
        finally
        {
            if (File.Exists(expectedFileName))
            {
                File.Delete(expectedFileName);
            }
        }
    }

    /// <summary>
    /// Tests that a missing <c>--url</c> returns exit code 1 and never calls the download service.
    /// </summary>
    [Fact]
    public async Task Download_WithoutUrl_ReturnsOneWithoutCallingService()
    {
        var exitCode = await CreateSut().ExecuteAsync(new[] { "download" });

        exitCode.Should().Be(1);
        _downloadService.Verify(s => s.DownloadVideoAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        _downloadService.Verify(s => s.DownloadVideoFileAsync(
            It.IsAny<string>(),
            It.IsAny<string>(),
            It.IsAny<IProgress<int>?>(),
            It.IsAny<CancellationToken>()), Times.Never);
    }

    /// <summary>
    /// Tests that a <see cref="VideoDownloadException"/> from the file download is reported as exit code 1.
    /// </summary>
    [Fact]
    public async Task Download_WhenVideoDownloadFails_ReturnsOne()
    {
        _downloadService
            .Setup(s => s.DownloadVideoAsync(VideoUrl, It.IsAny<CancellationToken>()))
            .ReturnsAsync(CreateVideo("Any Title"));

        _downloadService
            .Setup(s => s.DownloadVideoFileAsync(
                SourceUrl,
                It.IsAny<string>(),
                It.IsAny<IProgress<int>?>(),
                It.IsAny<CancellationToken>()))
            .ThrowsAsync(new VideoDownloadException("Access forbidden to video", SourceUrl, 403));

        var exitCode = await CreateSut().ExecuteAsync(new[] { "download", "--url", VideoUrl, "--output", "unused.mp4" });

        exitCode.Should().Be(1);
        _downloadService.Verify(s => s.VerifyDownloadAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }
}
