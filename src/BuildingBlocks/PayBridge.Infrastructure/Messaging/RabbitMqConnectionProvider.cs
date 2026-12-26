using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using RabbitMQ.Client;

namespace PayBridge.Infrastructure.Messaging;

/// <summary>
/// Owns the single long-lived AMQP connection of a service. Channels are created per publisher /
/// consumer. Reconnection is lazy: callers retry and a fresh connection is created when needed.
/// </summary>
public sealed class RabbitMqConnectionProvider(
    IOptions<RabbitMqOptions> options,
    IHostEnvironment environment,
    ILogger<RabbitMqConnectionProvider> logger) : IAsyncDisposable
{
    private readonly SemaphoreSlim _lock = new(1, 1);
    private IConnection? _connection;

    public bool IsConnected => _connection is { IsOpen: true };

    public async Task<IConnection> GetConnectionAsync(CancellationToken ct)
    {
        if (_connection is { IsOpen: true } open) return open;

        await _lock.WaitAsync(ct);
        try
        {
            if (_connection is { IsOpen: true } existing) return existing;
            if (_connection is not null)
            {
                await _connection.DisposeAsync();
                _connection = null;
            }

            var rabbitMqOptions = options.Value;
            var factory = new ConnectionFactory
            {
                HostName = rabbitMqOptions.HostName,
                Port = rabbitMqOptions.Port,
                UserName = rabbitMqOptions.UserName,
                Password = rabbitMqOptions.Password,
                VirtualHost = rabbitMqOptions.VirtualHost,
                ClientProvidedName = environment.ApplicationName,
                AutomaticRecoveryEnabled = false, // we re-create channels/consumers ourselves
                RequestedHeartbeat = TimeSpan.FromSeconds(30)
            };
            _connection = await factory.CreateConnectionAsync(ct);
            logger.LogInformation("Connected to RabbitMQ at {Host}:{Port}", rabbitMqOptions.HostName, rabbitMqOptions.Port);
            return _connection;
        }
        finally
        {
            _lock.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_connection is not null) await _connection.DisposeAsync();
        _lock.Dispose();
    }
}

public sealed class RabbitMqHealthCheck(RabbitMqConnectionProvider provider) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken ct = default)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(3));
            var connection = await provider.GetConnectionAsync(cts.Token);
            return connection.IsOpen
                ? HealthCheckResult.Healthy("RabbitMQ connection open")
                : HealthCheckResult.Unhealthy("RabbitMQ connection closed");
        }
        catch (Exception ex)
        {
            return HealthCheckResult.Unhealthy("RabbitMQ unreachable", ex);
        }
    }
}
