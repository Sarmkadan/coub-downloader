using CoubDownloader.Infrastructure;
using CoubDownloader.Presentation.CLI;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace CoubDownloader.Tests;

/// <summary>
/// Tests for the shared service registration used by the command-line entry point.
/// </summary>
public class DependencyInjectionTests
{
    private static IServiceCollection BuildCliServices()
    {
        var configuration = new ConfigurationBuilder().Build();
        return new ServiceCollection().AddCoubDownloaderCli(configuration);
    }

    /// <summary>
    /// Tests that the CLI and everything it depends on resolve from a scope, including the scoped services
    /// and the CoubApiClient dependencies (logger and cache).
    /// </summary>
    [Fact]
    public async Task AddCoubDownloaderCli_ResolvesCommandLineInterfaceFromScope()
    {
        var options = new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true };
        await using var provider = BuildCliServices().BuildServiceProvider(options);
        await using var scope = provider.CreateAsyncScope();

        var cli = scope.ServiceProvider.GetService<CommandLineInterface>();

        cli.Should().NotBeNull();
    }

    /// <summary>
    /// Tests that the version command completes with exit code 0.
    /// </summary>
    [Fact]
    public async Task ExecuteAsync_VersionCommand_ReturnsZero()
    {
        await using var provider = BuildCliServices().BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        var cli = scope.ServiceProvider.GetRequiredService<CommandLineInterface>();

        var exitCode = await cli.ExecuteAsync(new[] { "version" });

        exitCode.Should().Be(0);
    }

    /// <summary>
    /// Tests that an unrecognised command completes with exit code 1.
    /// </summary>
    [Fact]
    public async Task ExecuteAsync_UnknownCommand_ReturnsOne()
    {
        await using var provider = BuildCliServices().BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        var cli = scope.ServiceProvider.GetRequiredService<CommandLineInterface>();

        var exitCode = await cli.ExecuteAsync(new[] { "no-such-command" });

        exitCode.Should().Be(1);
    }
}
