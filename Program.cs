#nullable enable
// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

using CoubDownloader.Infrastructure;
using CoubDownloader.Presentation.CLI;
using CoubDownloader.Presentation.Demo;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

const int CancelledExitCode = 130;

var configuration = new ConfigurationBuilder()
    .SetBasePath(Directory.GetCurrentDirectory())
    .AddJsonFile("appsettings.json", optional: true, reloadOnChange: true)
    .Build();

var services = new ServiceCollection();
services.AddCoubDownloaderCli(configuration);

await using var serviceProvider = services.BuildServiceProvider();
using var cancellation = new CancellationTokenSource();

Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    cancellation.Cancel();
};

var isDemo = args.Length > 0 && string.Equals(args[0], "demo", StringComparison.OrdinalIgnoreCase);

await using var scope = serviceProvider.CreateAsyncScope();

Task<int> work = isDemo
    ? DemoApplication.RunAsync(scope.ServiceProvider)
    : scope.ServiceProvider.GetRequiredService<CommandLineInterface>().ExecuteAsync(args);

// Command handlers do not accept a cancellation token, so on Ctrl+C the in-flight work is abandoned
// and the process exits; the scope and service provider are disposed on the way out.
var cancelled = Task.Delay(Timeout.Infinite, cancellation.Token);
if (await Task.WhenAny(work, cancelled) != work)
{
    Console.Error.WriteLine("Cancelled.");
    return CancelledExitCode;
}

return await work;
