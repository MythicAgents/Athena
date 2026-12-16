#if WINDOWS_SERVICE
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using System;
using System.Threading;
using System.Threading.Tasks;
using Autofac;
using Agent.Interfaces;
using Agent.Config;
using Agent;


public class Worker : BackgroundService
{
    private readonly ILogger<Worker> _logger;

    public Worker(ILogger<Worker> logger)
    {
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation("Worker running at: {time}", DateTimeOffset.Now);

        try
        {
            var containerBuilder = Agent.Config.ContainerBuilder.Build();
            using var container = containerBuilder.Build();
            using var scope = container.BeginLifetimeScope();
            var agent = scope.Resolve<IAgent>();
            await agent.Start();
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Worker stopped unexpectedly.");
        }
    }
}

#endif