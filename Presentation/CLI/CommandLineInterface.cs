#nullable enable
// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

using System.Reflection;
using System.Runtime.InteropServices;
using CoubDownloader.Application.Services;
using CoubDownloader.Domain.Enums;
using CoubDownloader.Domain.Exceptions;
using CoubDownloader.Domain.Models;
using CoubDownloader.Infrastructure.Utilities;

namespace CoubDownloader.Presentation.CLI;

/// <summary>
/// Main command-line interface handler for the Coub Downloader application.
/// </summary>
/// <remarks>
/// This class serves as the primary entry point for command-line operations,
/// routing user commands to appropriate services and handling all CLI interactions.
/// </remarks>
public class CommandLineInterface
{
	private readonly ICoubDownloadService _downloadService;
	private readonly IVideoConversionService _conversionService;
	private readonly IBatchProcessingService _batchService;
	private readonly CommandParser _commandParser;

	/// <summary>
	/// Initializes a new instance of the <see cref="CommandLineInterface"/> class.
	/// </summary>
	/// <param name="downloadService">Service for downloading Coub videos from URLs.</param>
	/// <param name="conversionService">Service for converting video files between formats.</param>
	/// <param name="batchService">Service for processing multiple videos in batch operations.</param>
	public CommandLineInterface(
		ICoubDownloadService downloadService,
		IVideoConversionService conversionService,
		IBatchProcessingService batchService)
	{
		ArgumentNullException.ThrowIfNull(downloadService);
		ArgumentNullException.ThrowIfNull(conversionService);
		ArgumentNullException.ThrowIfNull(batchService);

		_downloadService = downloadService;
		_conversionService = conversionService;
		_batchService = batchService;
		_commandParser = new CommandParser();
	}

	/// <summary>
	/// Executes the command-line interface with provided arguments.
	/// </summary>
	/// <param name="args">Command-line arguments passed to the application.</param>
	/// <param name="cancellationToken">Cancels a running download; a cancelled download returns exit code 1.</param>
	/// <returns>Exit code: 0 for success, 1 for failure.</returns>
	public async Task<int> ExecuteAsync(string[] args, CancellationToken cancellationToken = default)
	{
		try
		{
			ArgumentNullException.ThrowIfNull(args);

			if (args.Length == 0)
			{
				DisplayHelp();
				return 0;
			}

			var command = args[0].ToLowerInvariant();

			return command switch
			{
				"download" => await HandleDownloadCommand(args, cancellationToken),
				"convert" => await HandleConvertCommand(args),
				"batch" => await HandleBatchCommand(args),
				"info" => await HandleInfoCommand(args),
				"version" => HandleVersionCommand(),
				"help" => HandleHelpCommand(),
				_ => HandleUnknownCommand(command)
			};
		}
	catch (Exception ex)
	{
		DisplayError($"Fatal error: {ex.Message}");
		return 1;
	}
	}

	private async Task<int> HandleDownloadCommand(string[] args, CancellationToken cancellationToken)
	{
		var options = _commandParser.ParseDownloadOptions(args);

		if (string.IsNullOrEmpty(options.Url))
		{
			DisplayError("URL is required. Use: coub-downloader download --url <url>");
			return 1;
		}

		Console.WriteLine($"📥 Downloading from: {options.Url}");
		Console.WriteLine($" Output: {options.OutputPath ?? "default"}");

		try
		{
			var video = await _downloadService.DownloadVideoAsync(options.Url, cancellationToken);

			if (video is null)
			{
				DisplayError("Download failed");
				return 1;
			}

			Console.WriteLine($" Title: {video.Title}");
			Console.WriteLine($" Duration: {video.Duration}s");
			Console.WriteLine($" Resolution: {video.Width}x{video.Height}");

			if (string.IsNullOrWhiteSpace(video.SourceUrl))
			{
				DisplayError("Video has no downloadable source URL");
				return 1;
			}

			var outputPath = ResolveDownloadPath(options.OutputPath, video);

			// Progress callbacks from Progress<T> are dispatched asynchronously, so they are suppressed
			// once the download has finished to keep the final line from being overwritten.
			var progressLock = new object();
			var progressStopped = false;
			var progress = new Progress<int>(percent =>
			{
				lock (progressLock)
				{
					if (!progressStopped)
					{
						Console.Write($"\r Progress: {percent}%");
					}
				}
			});

			string filePath;
			try
			{
				filePath = await _downloadService.DownloadVideoFileAsync(video.SourceUrl, outputPath, progress, cancellationToken);
			}
			finally
			{
				lock (progressLock)
				{
					progressStopped = true;
					Console.WriteLine();
				}
			}

			if (!await _downloadService.VerifyDownloadAsync(filePath, cancellationToken))
			{
				DisplayError($"Downloaded file failed verification: {filePath}");
				return 1;
			}

			var fileInfo = new FileInfo(filePath);
			Console.WriteLine($"✓ Download completed: {fileInfo.FullName}");
			Console.WriteLine($" Size: {FileUtilities.FormatFileSize(fileInfo.Length)}");
			return 0;
		}
		catch (CoubDownloaderException ex)
		{
			DisplayError(ex.Message);
			return 1;
		}
		catch (OperationCanceledException)
		{
			DisplayError("Download cancelled");
			return 1;
		}
	}

	/// <summary>
	/// Resolves the file path a downloaded video is written to.
	/// </summary>
	/// <param name="outputPath">The <c>--output</c> value; <c>null</c> or whitespace selects the default file name.</param>
	/// <param name="video">The video whose title (or id) names the default file.</param>
	/// <returns>
	/// The output path itself, a file named after the video inside <paramref name="outputPath"/> when it is an
	/// existing directory or ends with a separator, or a file named after the video in the current directory.
	/// </returns>
	private static string ResolveDownloadPath(string? outputPath, CoubVideo video)
	{
		var fileName = GetDefaultFileName(video);

		if (string.IsNullOrWhiteSpace(outputPath))
		{
			return fileName;
		}

		if (outputPath.EndsWith(Path.DirectorySeparatorChar) ||
			outputPath.EndsWith(Path.AltDirectorySeparatorChar) ||
			Directory.Exists(outputPath))
		{
			return Path.Combine(outputPath, fileName);
		}

		return outputPath;
	}

	private static string GetDefaultFileName(CoubVideo video)
	{
		// Sanitize without an extension first so an empty title is detected before ".mp4" is appended.
		var baseName = FileUtilities.GenerateSafeFileName(video.Title ?? string.Empty, string.Empty);
		if (baseName.Length == 0)
		{
			baseName = FileUtilities.GenerateSafeFileName(video.Id ?? string.Empty, string.Empty);
		}

		return FileUtilities.GenerateSafeFileName(baseName, ".mp4");
	}

	private async Task<int> HandleConvertCommand(string[] args)
	{
		var options = _commandParser.ParseConvertOptions(args);

		if (string.IsNullOrEmpty(options.InputFile))
		{
			DisplayError("Input file is required. Use: coub-downloader convert --input <file>");
			return 1;
		}

		Console.WriteLine($"🎬 Converting: {options.InputFile}");
		Console.WriteLine($" Format: {options.Format}");
		Console.WriteLine($" Quality: {options.Quality}");

		var settings = new ConversionSettings
		{
			Format = options.Format,
			Quality = options.Quality,
			Width = options.Width ?? 1920,
			Height = options.Height ?? 1080,
			FrameRate = options.FrameRate ?? 30
		};

		settings.ApplyQualityPreset();

		var outputPath = await _conversionService.ConvertVideoAsync(
			options.InputFile,
			options.OutputFile ?? "output.mp4",
			settings);

		if (!string.IsNullOrEmpty(outputPath))
		{
			Console.WriteLine($"✓ Conversion completed: {outputPath}");
			return 0;
		}

		DisplayError("Conversion failed");
		return 1;
	}

	private async Task<int> HandleBatchCommand(string[] args)
	{
		var options = _commandParser.ParseBatchOptions(args);

		var urls = new List<string>();
		if (options.Files is not null)
		{
			urls.AddRange(options.Files.Where(url => !string.IsNullOrWhiteSpace(url)));
		}

		var inputFileIndex = Array.FindIndex(args, arg => string.Equals(arg, "--input-file", StringComparison.OrdinalIgnoreCase));
		if (inputFileIndex >= 0)
		{
			var inputFile = inputFileIndex + 1 < args.Length ? args[inputFileIndex + 1] : null;
			if (string.IsNullOrWhiteSpace(inputFile))
			{
				DisplayError("--input-file requires a file path");
				return 1;
			}

			if (!File.Exists(inputFile))
			{
				DisplayError($"Input file not found: {inputFile}");
				return 1;
			}

			urls.AddRange(File.ReadAllLines(inputFile)
				.Select(line => line.Trim())
				.Where(line => line.Length > 0 && !line.StartsWith('#')));
		}

		if (urls.Count == 0)
		{
			DisplayError("At least one Coub URL is required. Use --files <url1,url2,...> or --input-file <path>");
			return 1;
		}

		var tasks = new List<DownloadTask>();
		foreach (var url in urls)
		{
			var videoId = ValidationHelper.IsValidCoubUrl(url)
				? new Uri(url).AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries).LastOrDefault()
				: null;

			if (videoId is null)
			{
				DisplayError($"Not a Coub video URL: {url}");
				return 1;
			}

			tasks.Add(new DownloadTask { Id = Guid.NewGuid().ToString(), VideoId = videoId, Url = url });
		}

		Console.WriteLine($"📦 Processing {tasks.Count} files");

		var job = await _batchService.CreateBatchJobAsync(
			options.Name ?? "Batch Job",
			options.OutputDirectory ?? "./output",
			new ConversionSettings { Format = options.Format, Quality = options.Quality });

		Console.WriteLine($"✓ Batch job created: {job.Id}");

		await _batchService.AddTasksAsync(job.Id, tasks);
		var progress = new Progress<BatchProgress>(value =>
			Console.WriteLine($"{value.Completed}/{value.Failed}/{value.Total}"));
		var result = await _batchService.StartBatchAsync(job.Id, progress);

		Console.WriteLine($"Summary: {result.CompletedTasks} completed, {result.FailedTasks} failed, {result.TotalTasks} total");

		if (result.FailedTasks == 0)
		{
			Console.WriteLine("✓ Batch completed");
			return 0;
		}

		DisplayError($"Batch finished with {result.FailedTasks} failed task(s)");
		return 1;
	}

	private async Task<int> HandleInfoCommand(string[] args)
	{
		var options = _commandParser.ParseInfoOptions(args);

		if (string.IsNullOrEmpty(options.Url))
		{
			DisplayError("URL is required");
			return 1;
		}

		Console.WriteLine($"🔍 Analyzing: {options.Url}");

		try
		{
			var ffmpegAvailable = await _conversionService.IsFfmpegAvailableAsync();
			var version = ffmpegAvailable ? await _conversionService.GetFfmpegVersionAsync() : "Not found";

			Console.WriteLine($"\nℹ️ System Information:");
			Console.WriteLine($" FFmpeg available: {(ffmpegAvailable ? "✓ Yes" : "✗ No")}");
			Console.WriteLine($" FFmpeg version: {version}");
			Console.WriteLine($" .NET version: {RuntimeInformation.FrameworkDescription}");
			Console.WriteLine($" OS: {RuntimeInformation.OSDescription}");

			return 0;
		}
		catch (Exception ex)
		{
			DisplayError(ex.Message);
			return 1;
		}
	}

	private int HandleVersionCommand()
	{
		var version = Assembly.GetExecutingAssembly().GetName().Version?.ToString() ?? "1.0.0";
		Console.WriteLine($"Coub Downloader v{version}");
		Console.WriteLine("Author: Vladyslav Zaiets (https://sarmkadan.com)");
		return 0;
	}

	private int HandleHelpCommand()
	{
		DisplayHelp();
		return 0;
	}

	private int HandleUnknownCommand(string command)
	{
		DisplayError($"Unknown command: {command}");
		Console.WriteLine("Use 'coub-downloader help' for available commands");
		return 1;
	}

	private void DisplayHelp()
	{
		Console.WriteLine(@"╔══════════════════════════════════════════════════════════════════════════╗
║ COUB DOWNLOADER - Command Reference ║
╚══════════════════════════════════════════════════════════════════════════╝

USAGE:
coub-downloader <command> [options]

COMMANDS:

download	Download a Coub video file
Options:
	--url <url>	Coub video URL (required)
	--output <path>	Output file path, or a directory to save into (default: <title>.mp4 in the current directory)
	--format <fmt>	MP4 or WEBM (default: MP4)
	--quality <level>	Low, Medium, High, Ultra (default: High)

convert	Convert video file
Options:
	--input <file>	Input file path (required)
	--output <file>	Output file path
	--format <fmt>	MP4 or WEBM
	--quality <level>	Low, Medium, High, Ultra
	--width <px>	Video width
	--height <px>	Video height
	--fps <num>	Frame rate (default: 30)

batch	Download multiple Coub videos
Options:
	--files <url1,url2,...>	Comma-separated Coub video URLs
	--input-file <path>	Text file with one Coub video URL per line (blank lines and lines starting with # are skipped)
	--output <dir>	Output directory
	--name <name>	Batch job name
	--format <fmt>	Output format

info	Display system information
Options:
	--url <url>	Coub video URL

version	Display version information

help	Show this help message

EXAMPLES:
coub-downloader download --url https://coub.com/view/abc123
coub-downloader convert --input video.mp4 --quality Ultra --width 1080
coub-downloader batch --files https://coub.com/view/abc123,https://coub.com/view/def456 --output ./converted
coub-downloader batch --input-file urls.txt --output ./converted
coub-downloader info --url https://coub.com/view/abc123

For more information, visit: https://github.com/vladyslav-zaiets/coub-downloader
	");
	}

	private void DisplayError(string message)
	{
		Console.ForegroundColor = ConsoleColor.Red;
		Console.WriteLine($"✗ ERROR: {message}");
		Console.ResetColor();
	}
}