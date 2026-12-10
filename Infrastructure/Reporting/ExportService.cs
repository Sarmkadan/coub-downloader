#nullable enable
// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

using System.Globalization;
using System.Net;
using System.Xml;
using System.Xml.Linq;
using CoubDownloader.Domain.Enums;
using CoubDownloader.Domain.Models;
using CoubDownloader.Infrastructure.Middleware;
using CoubDownloader.Presentation.Formatters;

namespace CoubDownloader.Infrastructure.Reporting;

/// <summary>Export service for generating reports in multiple formats</summary>
public class ExportService
{
    private readonly JsonFormatter _jsonFormatter;
    private readonly CsvFormatter _csvFormatter;
    private readonly ILoggingService _logger;

    /// <summary>Initializes a new instance of the <see cref="ExportService"/> class</summary>
    /// <param name="logger">The logging service used to report export operations</param>
    public ExportService(ILoggingService logger)
    {
        _logger = logger;
        _jsonFormatter = new JsonFormatter();
        _csvFormatter = new CsvFormatter();
    }

    /// <summary>Export batch job report to file</summary>
    public async Task<bool> ExportBatchReportAsync(BatchJob batch, string outputPath, ExportFormat format)
    {
        try
        {
            var content = format switch
            {
                ExportFormat.Json => _jsonFormatter.FormatBatchJob(batch),
                ExportFormat.Csv => _csvFormatter.FormatBatchTasks(batch),
                ExportFormat.Xml => GenerateXmlReport(batch),
                _ => throw new ArgumentException("Unsupported format")
            };

            await File.WriteAllTextAsync(outputPath, content);
            _logger.LogInfo($"Batch report exported to {outputPath}", "ExportService");
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogError($"Failed to export report to {outputPath}", ex, "ExportService");
            return false;
        }
    }

    /// <summary>Export download results</summary>
    public async Task<bool> ExportDownloadResultsAsync(
        List<DownloadResult> results,
        string outputPath,
        ExportFormat format)
    {
        try
        {
            var content = format switch
            {
                ExportFormat.Json => GenerateJsonResults(results),
                ExportFormat.Csv => GenerateCsvResults(results),
                ExportFormat.Xml => GenerateXmlResults(results),
                _ => throw new ArgumentException("Unsupported format")
            };

            await File.WriteAllTextAsync(outputPath, content);
            _logger.LogInfo($"Results exported to {outputPath}", "ExportService");
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogError($"Failed to export results", ex, "ExportService");
            return false;
        }
    }

    /// <summary>Generate HTML report for batch job</summary>
    public string GenerateHtmlReport(BatchJob batch)
    {
        var completedTasks = batch.Tasks.Count(t => t.State == ProcessingState.Completed);
        var failedTasks = batch.Tasks.Count(t => t.State == ProcessingState.Failed);
        var progress = batch.Tasks.Count > 0 ? (completedTasks * 100) / batch.Tasks.Count : 0;

        var html = $@"
<!DOCTYPE html>
<html>
<head>
    <title>Batch Report - {WebUtility.HtmlEncode(batch.Name)}</title>
    <style>
        body {{ font-family: Arial, sans-serif; margin: 20px; }}
        .header {{ background: #f0f0f0; padding: 10px; border-radius: 5px; }}
        .stats {{ display: grid; grid-template-columns: repeat(4, 1fr); gap: 10px; margin: 20px 0; }}
        .stat-box {{ background: #e8f4f8; padding: 15px; border-radius: 5px; }}
        .progress-bar {{ width: 100%; height: 20px; background: #ddd; border-radius: 10px; overflow: hidden; }}
        .progress-fill {{ height: 100%; background: #4CAF50; width: {progress}%; }}
        table {{ width: 100%; border-collapse: collapse; margin-top: 20px; }}
        th, td {{ padding: 10px; text-align: left; border-bottom: 1px solid #ddd; }}
        th {{ background: #f0f0f0; }}
    </style>
</head>
<body>
    <div class='header'>
        <h1>Batch Job Report</h1>
        <p><strong>{WebUtility.HtmlEncode(batch.Name)}</strong> (ID: {WebUtility.HtmlEncode(batch.Id)})</p>
        <p>Created: {batch.CreatedAt:yyyy-MM-dd HH:mm:ss}</p>
    </div>

    <div class='stats'>
        <div class='stat-box'>
            <h3>Total Tasks</h3>
            <p style='font-size: 24px; margin: 0;'>{batch.Tasks.Count}</p>
        </div>
        <div class='stat-box'>
            <h3>Completed</h3>
            <p style='font-size: 24px; margin: 0; color: green;'>{completedTasks}</p>
        </div>
        <div class='stat-box'>
            <h3>Failed</h3>
            <p style='font-size: 24px; margin: 0; color: red;'>{failedTasks}</p>
        </div>
        <div class='stat-box'>
            <h3>Progress</h3>
            <div class='progress-bar'>
                <div class='progress-fill'></div>
            </div>
            <p style='margin: 5px 0;'>{progress}%</p>
        </div>
    </div>

    <h2>Tasks</h2>
    <table>
        <thead>
            <tr>
                <th>Task ID</th>
                <th>State</th>
                <th>Format</th>
                <th>Quality</th>
                <th>Created</th>
            </tr>
        </thead>
        <tbody>
            {string.Join("", batch.Tasks.Select(t => $@"
            <tr>
                <td>{WebUtility.HtmlEncode(t.Id)}</td>
                <td>{WebUtility.HtmlEncode(t.State.ToString())}</td>
                <td>{WebUtility.HtmlEncode(t.Format.ToString())}</td>
                <td>{WebUtility.HtmlEncode(t.Quality.ToString())}</td>
                <td>{t.CreatedAt:yyyy-MM-dd HH:mm}</td>
            </tr>"))}
        </tbody>
    </table>
</body>
</html>";

        return html;
    }

    private string GenerateXmlReport(BatchJob batch)
    {
        var document = new XDocument(
            new XElement("BatchJob",
                new XElement("Id", batch.Id),
                new XElement("Name", batch.Name),
                new XElement("State", batch.State.ToString()),
                new XElement("CreatedAt", batch.CreatedAt.ToString("O", CultureInfo.InvariantCulture)),
                new XElement("TaskCount", batch.Tasks.Count),
                new XElement("Tasks",
                    batch.Tasks.Select(t => new XElement("Task",
                        new XElement("Id", t.Id),
                        new XElement("State", t.State.ToString()),
                        new XElement("Format", t.Format.ToString()),
                        new XElement("Quality", t.Quality.ToString()))))));

        return ToXmlString(document);
    }

    /// <summary>
    /// Serializes an XDocument with an XML declaration. Text and attribute values are escaped by the writer.
    /// </summary>
    private static string ToXmlString(XDocument document)
    {
        var settings = new XmlWriterSettings { Indent = true, Encoding = new System.Text.UTF8Encoding(false) };
        using var stream = new MemoryStream();
        using (var writer = XmlWriter.Create(stream, settings))
        {
            document.Save(writer);
        }

        return settings.Encoding.GetString(stream.ToArray());
    }

    private static string GenerateCsvResults(List<DownloadResult> results)
    {
        var sb = new System.Text.StringBuilder();
        sb.AppendLine("id,title,status,size,duration,path");

        foreach (var result in results)
        {
            var status = result.Success ? "completed" : "failed";

            sb.AppendLine(string.Join(",",
                EscapeCsvField(result.Id),
                EscapeCsvField(result.Title),
                EscapeCsvField(status),
                result.OutputFileSizeBytes.ToString(CultureInfo.InvariantCulture),
                result.ProcessingTimeMs.ToString(CultureInfo.InvariantCulture),
                EscapeCsvField(result.OutputFilePath)));
        }

        return sb.ToString();
    }

    /// <summary>
    /// Escapes a single CSV field per RFC 4180: fields containing a comma, quote, or line break
    /// are wrapped in double quotes, and embedded quotes are doubled. A value starting with
    /// <c>=</c>, <c>+</c>, <c>-</c> or <c>@</c> is prefixed with a single quote so spreadsheet
    /// applications do not evaluate it as a formula.
    /// </summary>
    internal static string EscapeCsvField(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        if (value[0] is '=' or '+' or '-' or '@')
        {
            value = "'" + value;
        }

        if (value.IndexOfAny(CsvSpecialChars) < 0)
        {
            return value;
        }

        return $"\"{value.Replace("\"", "\"\"")}\"";
    }

    private static readonly char[] CsvSpecialChars = [',', '"', '\r', '\n'];

    private string GenerateJsonResults(List<DownloadResult> results)
    {
        var dtos = results.Select(r => new
        {
            r.TaskId,
            r.Success,
            r.OutputFilePath,
            r.OutputFileSizeBytes,
            r.ProcessingTimeMs,
            r.Format,
            r.Quality,
            r.ErrorMessage
        }).ToList();

        return System.Text.Json.JsonSerializer.Serialize(dtos,
            new System.Text.Json.JsonSerializerOptions { WriteIndented = true });
    }

    private string GenerateXmlResults(List<DownloadResult> results)
    {
        var document = new XDocument(
            new XElement("Results",
                results.Select(r => new XElement("Result",
                    new XElement("TaskId", r.TaskId),
                    new XElement("Success", r.Success.ToString()),
                    new XElement("OutputPath", r.OutputFilePath),
                    new XElement("FileSize", r.OutputFileSizeBytes),
                    new XElement("ProcessingTime", r.ProcessingTimeMs),
                    new XElement("ErrorMessage", r.ErrorMessage)))));

        return ToXmlString(document);
    }
}

/// <summary>Export format types</summary>
public enum ExportFormat
{
    /// <summary>JavaScript Object Notation format</summary>
    Json,
    /// <summary>Comma-Separated Values format</summary>
    Csv,
    /// <summary>eXtensible Markup Language format</summary>
    Xml,
    /// <summary>HyperText Markup Language format</summary>
    Html
}

/// <summary>Report builder for fluent API</summary>
public class ReportBuilder
{
    private readonly List<string> _sections = [];

    /// <summary>Adds a section to the report</summary>
    /// <param name="title">The section title</param>
    /// <param name="content">The section content</param>
    /// <returns>The report builder instance for method chaining</returns>
    public ReportBuilder AddSection(string title, string content)
    {
        _sections.Add($"## {title}\n{content}");
        return this;
    }

    /// <summary>Adds a table section to the report</summary>
    /// <param name="title">The table title</param>
    /// <param name="data">The dictionary containing key-value pairs for the table</param>
    /// <returns>The report builder instance for method chaining</returns>
    public ReportBuilder AddTable(string title, Dictionary<string, string> data)
    {
        var table = $"## {title}\n\n";
        table += "| Key | Value |\n";
        table += "| --- | --- |\n";

        foreach (var kvp in data)
        {
            table += $"| {kvp.Key} | {kvp.Value} |\n";
        }

        _sections.Add(table);
        return this;
    }

    /// <summary>Builds the final report string</summary>
    /// <returns>The complete report as a string</returns>
    public string Build()
    {
        return string.Join("\n\n", _sections);
    }
}
