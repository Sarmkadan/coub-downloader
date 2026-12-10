using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Threading.Tasks;
using System.Xml.Linq;
using CoubDownloader.Domain.Enums;
using CoubDownloader.Domain.Models;
using CoubDownloader.Infrastructure.Middleware;
using CoubDownloader.Infrastructure.Reporting;
using FluentAssertions;
using Moq;
using Xunit;

namespace CoubDownloader.Tests;

/// <summary>
/// Contains unit tests for the CSV export of download results in <see cref="ExportService"/>.
/// </summary>
public class ExportServiceTests : IDisposable
{
    private const string CsvHeader = "id,title,status,size,duration,path";

    private readonly Mock<ILoggingService> _mockLogger;
    private readonly ExportService _sut;
    private readonly List<string> _tempFiles = new();

    public ExportServiceTests()
    {
        _mockLogger = new Mock<ILoggingService>();
        _sut = new ExportService(_mockLogger.Object);
    }

    public void Dispose()
    {
        foreach (var file in _tempFiles)
        {
            if (File.Exists(file))
            {
                File.Delete(file);
            }
        }
    }

    private string NewTempFile()
    {
        var path = Path.GetTempFileName();
        _tempFiles.Add(path);
        return path;
    }

    private static DownloadResult CreateResult(
        string id = "r1",
        string? title = "Sample",
        bool success = true,
        long size = 1024,
        long durationMs = 500,
        string? path = "/out/sample.mp4") => new()
    {
        Id = id,
        TaskId = "t1",
        Title = title,
        Success = success,
        OutputFileSizeBytes = size,
        ProcessingTimeMs = durationMs,
        OutputFilePath = path,
        CompletedAt = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc)
    };

    private async Task<string> ExportCsvAsync(List<DownloadResult> results)
    {
        var path = NewTempFile();
        var ok = await _sut.ExportDownloadResultsAsync(results, path, ExportFormat.Csv);
        ok.Should().BeTrue();
        return await File.ReadAllTextAsync(path);
    }

    // Test cases for ExportDownloadResultsAsync (CSV)

    [Fact]
    public async Task ExportDownloadResultsAsync_Csv_WritesExpectedHeader()
    {
        var csv = await ExportCsvAsync(new List<DownloadResult> { CreateResult() });

        csv.Should().StartWith(CsvHeader + Environment.NewLine);
    }

    [Fact]
    public async Task ExportDownloadResultsAsync_Csv_WritesRowWithAllColumns()
    {
        var csv = await ExportCsvAsync(new List<DownloadResult>
        {
            CreateResult(id: "r1", title: "Sample", success: true, size: 2048, durationMs: 750, path: "/out/a.mp4")
        });

        var lines = csv.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
        lines.Should().HaveCount(2);
        lines[1].Should().Be("r1,Sample,completed,2048,750,/out/a.mp4");
    }

    [Fact]
    public async Task ExportDownloadResultsAsync_Csv_FailedResult_ReportsFailedStatus()
    {
        var csv = await ExportCsvAsync(new List<DownloadResult>
        {
            CreateResult(success: false, path: null)
        });

        var lines = csv.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
        lines[1].Should().Be("r1,Sample,failed,1024,500,");
    }

    [Fact]
    public async Task ExportDownloadResultsAsync_Csv_NullTitleAndPath_WritesEmptyFields()
    {
        var csv = await ExportCsvAsync(new List<DownloadResult>
        {
            CreateResult(title: null, path: null)
        });

        var lines = csv.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
        lines[1].Should().Be("r1,,completed,1024,500,");
    }

    [Fact]
    public async Task ExportDownloadResultsAsync_Csv_TitleWithComma_IsQuoted()
    {
        var csv = await ExportCsvAsync(new List<DownloadResult>
        {
            CreateResult(title: "Cats, dogs and birds")
        });

        csv.Should().Contain("r1,\"Cats, dogs and birds\",completed,");
    }

    [Fact]
    public async Task ExportDownloadResultsAsync_Csv_TitleWithQuotes_AreDoubledAndQuoted()
    {
        var csv = await ExportCsvAsync(new List<DownloadResult>
        {
            CreateResult(title: "He said \"hi\"")
        });

        csv.Should().Contain("r1,\"He said \"\"hi\"\"\",completed,");
    }

    [Fact]
    public async Task ExportDownloadResultsAsync_Csv_TitleWithNewline_IsQuoted()
    {
        var csv = await ExportCsvAsync(new List<DownloadResult>
        {
            CreateResult(title: "line one\nline two")
        });

        csv.Should().Contain("r1,\"line one\nline two\",completed,");
    }

    [Fact]
    public async Task ExportDownloadResultsAsync_Csv_PathWithComma_IsQuoted()
    {
        var csv = await ExportCsvAsync(new List<DownloadResult>
        {
            CreateResult(path: "/out/a, b.mp4")
        });

        csv.Should().Contain(",completed,1024,500,\"/out/a, b.mp4\"");
    }

    [Fact]
    public async Task ExportDownloadResultsAsync_Csv_EmptyList_WritesHeaderOnly()
    {
        var csv = await ExportCsvAsync(new List<DownloadResult>());

        csv.Should().Be(CsvHeader + Environment.NewLine);
    }

    [Fact]
    public async Task ExportDownloadResultsAsync_Csv_UnwritablePath_ReturnsFalseAndLogs()
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"), "missing", "out.csv");

        var ok = await _sut.ExportDownloadResultsAsync(
            new List<DownloadResult> { CreateResult() }, path, ExportFormat.Csv);

        ok.Should().BeFalse();
        _mockLogger.Verify(l => l.LogError(It.IsAny<string>(), It.IsAny<Exception>(), It.IsAny<string?>()), Times.Once);
    }

    // Test cases for EscapeCsvField

    [Theory]
    [InlineData(null, "")]
    [InlineData("", "")]
    [InlineData("plain", "plain")]
    [InlineData("a,b", "\"a,b\"")]
    [InlineData("say \"x\"", "\"say \"\"x\"\"\"")]
    [InlineData("a\rb", "\"a\rb\"")]
    [InlineData("a\nb", "\"a\nb\"")]
    [InlineData("semi;colon", "semi;colon")]
    public void EscapeCsvField_ReturnsRfc4180Value(string? input, string expected)
    {
        ExportService.EscapeCsvField(input).Should().Be(expected);
    }

    [Theory]
    [InlineData("=SUM(A1)", "'=SUM(A1)")]
    [InlineData("+1+1", "'+1+1")]
    [InlineData("-2", "'-2")]
    [InlineData("@cmd", "'@cmd")]
    [InlineData("=a,b", "\"'=a,b\"")]
    [InlineData("a=b", "a=b")]
    public void EscapeCsvField_NeutralizesSpreadsheetFormulas(string input, string expected)
    {
        ExportService.EscapeCsvField(input).Should().Be(expected);
    }

    [Fact]
    public async Task ExportDownloadResultsAsync_Csv_FormulaTitle_IsNeutralized()
    {
        var csv = await ExportCsvAsync(new List<DownloadResult>
        {
            CreateResult(title: "=SUM(A1)")
        });

        var lines = csv.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
        lines[1].Should().Be("r1,'=SUM(A1),completed,1024,500,/out/sample.mp4");
    }

    // Test cases for GenerateHtmlReport and XML export with markup-like batch names

    private const string MarkupName = "<script>x</script> & co";

    private static BatchJob CreateBatch(string name) => new()
    {
        Id = "b1",
        Name = name,
        OutputDirectory = "/out",
        CreatedAt = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
        Tasks = new List<DownloadTask>
        {
            new()
            {
                Id = "t1",
                VideoId = "v1",
                Url = "https://coub.com/view/v1",
                OutputPath = "/out/a.mp4",
                State = ProcessingState.Completed,
                CreatedAt = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc)
            }
        }
    };

    [Fact]
    public void GenerateHtmlReport_BatchNameWithMarkup_IsEncoded()
    {
        var html = _sut.GenerateHtmlReport(CreateBatch(MarkupName));

        html.Should().NotContain("<script>");
        html.Should().Contain(WebUtility.HtmlEncode(MarkupName));
    }

    [Fact]
    public async Task ExportBatchReportAsync_Xml_BatchNameWithMarkup_ParsesAndRoundTrips()
    {
        var path = NewTempFile();
        var ok = await _sut.ExportBatchReportAsync(CreateBatch(MarkupName), path, ExportFormat.Xml);
        ok.Should().BeTrue();

        var xml = await File.ReadAllTextAsync(path);
        xml.Should().StartWith("<?xml version=\"1.0\" encoding=\"utf-8\"?>");

        var document = XDocument.Parse(xml);
        document.Root!.Name.LocalName.Should().Be("BatchJob");
        document.Root.Element("Name")!.Value.Should().Be(MarkupName);
    }

    [Fact]
    public async Task ExportDownloadResultsAsync_Xml_ErrorMessageWithMarkup_ParsesAndRoundTrips()
    {
        const string error = "timeout <retry> & give up";
        var path = NewTempFile();
        var results = new List<DownloadResult> { CreateResult(success: false) };
        results[0].ErrorMessage = error;

        var ok = await _sut.ExportDownloadResultsAsync(results, path, ExportFormat.Xml);
        ok.Should().BeTrue();

        var document = XDocument.Parse(await File.ReadAllTextAsync(path));
        document.Root!.Element("Result")!.Element("ErrorMessage")!.Value.Should().Be(error);
    }
}
