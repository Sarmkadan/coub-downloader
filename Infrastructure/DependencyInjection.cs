#nullable enable
// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

using CoubDownloader.Application.Services;
using CoubDownloader.Domain.Models.Options;
using CoubDownloader.Infrastructure.Caching;
using CoubDownloader.Infrastructure.Integration;
using CoubDownloader.Infrastructure.Middleware;
using CoubDownloader.Infrastructure.Repositories;
using CoubDownloader.Presentation.CLI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace CoubDownloader.Infrastructure;

/// <summary>
/// Extension methods for registering dependencies in the DI container.
/// </summary>
public static class DependencyInjection
{
    /// <summary>Add all application services to the DI container</summary>
    public static IServiceCollection AddApplicationServices(this IServiceCollection services)
    {
        // Register HTTP client with default configuration
        services.AddHttpClient<ICoubDownloadService, CoubDownloadService>()
            .ConfigureHttpClient(client =>
            {
                client.Timeout = TimeSpan.FromSeconds(30);
            });
        
        // Register Coub API Client
        services.AddHttpClient<ICoubApiClient, CoubApiClient>()
            .ConfigureHttpClient(client =>
            {
                client.Timeout = TimeSpan.FromSeconds(15); // Shorter timeout for API calls
            });

        // Register FFmpegWrapper
        services.AddSingleton<IFFmpegWrapper, FFmpegWrapper>();

        // Register services
        services.AddScoped<IVideoConversionService, VideoConversionService>();
        services.AddScoped<IAudioProcessingService, AudioProcessingService>();
        services.AddScoped<IBatchProcessingService, BatchProcessingService>();

        return services;
    }

    /// <summary>Add all repositories to the DI container (in-memory for phase 1)</summary>
    public static IServiceCollection AddRepositories(this IServiceCollection services)
    {
        // Register in-memory repositories
        services.AddSingleton<IDownloadTaskRepository, InMemoryDownloadTaskRepository>();
        services.AddSingleton<ICoubVideoRepository, InMemoryCoubVideoRepository>();
        services.AddSingleton<IBatchJobRepository, InMemoryBatchJobRepository>();
        services.AddSingleton<IDownloadResultRepository, InMemoryDownloadResultRepository>();

        return services;
    }

    /// <summary>Configure all application dependencies</summary>
    public static IServiceCollection AddCoubDownloaderServices(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<DownloadOptions>().Bind(configuration.GetSection("Download")).ValidateDataAnnotations().ValidateOnStart();
        services.AddOptions<ConversionOptions>().Bind(configuration.GetSection("Conversion")).ValidateDataAnnotations().ValidateOnStart();
        services.AddOptions<AudioOptions>().Bind(configuration.GetSection("Audio")).ValidateDataAnnotations().ValidateOnStart();
        services.AddOptions<ApiOptions>().Bind(configuration.GetSection("Api")).ValidateDataAnnotations().ValidateOnStart();
        services.AddOptions<LoggingOptions>().Bind(configuration.GetSection("Logging")).ValidateDataAnnotations().ValidateOnStart();

        services
            .AddRepositories()
            .AddApplicationServices();

        return services;
    }

    /// <summary>
    /// Registers everything the command-line entry point needs: the application services, the logger and cache
    /// that <c>CoubApiClient</c> depends on, the <see cref="CommandLineInterface"/> and the HTTP client factory.
    /// </summary>
    /// <remarks>
    /// <see cref="CommandLineInterface"/> is scoped because the services it uses are scoped, so resolve it from a scope.
    /// The file logger writes to <c>./logs</c> relative to the working directory and creates that directory on first resolution.
    /// </remarks>
    public static IServiceCollection AddCoubDownloaderCli(this IServiceCollection services, IConfiguration configuration)
    {
        services
            .AddCoubDownloaderServices(configuration)
            .AddHttpClient();

        services.AddSingleton<ILoggingService>(_ => new FileLoggingService("./logs"));
        services.AddSingleton<ICacheService>(_ => new MemoryCacheService(3600));
        services.AddScoped<CommandLineInterface>();

        return services;
    }
}
