using Dapper;
using ReactAppApi.Models;
using System.Data;

namespace ReactAppApi.Services
{
    public class OutboxProcessor: BackgroundService
    {
        private readonly IServiceScopeFactory _scopeFactory;
        private readonly ILogger<OutboxProcessor> _logger;
        private readonly IEventPublisher _publisher;

        public OutboxProcessor(
            IServiceScopeFactory scopeFactory,
            IEventPublisher publisher,
            ILogger<OutboxProcessor> logger)
        {
            _scopeFactory = scopeFactory;
            _publisher = publisher;
            _logger = logger;
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            _logger.LogInformation("OutboxProcessor started");

            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    using var scope = _scopeFactory.CreateScope();
                    var conn = scope.ServiceProvider.GetRequiredService<IDbConnection>();

                    var messages = await conn.QueryAsync<OutboxMessage>(
                        @"SELECT TOP 10 *
                          FROM OutboxMessages
                          WHERE ProcessedOnUtc IS NULL
                          ORDER BY OccurredOnUtc");

                    foreach (var msg in messages)
                    {
                        try
                        {
                            await _publisher.PublishAsync(msg.Type, msg.Payload);

                            await conn.ExecuteAsync(
                                @"UPDATE OutboxMessages
                                  SET ProcessedOnUtc = @Now
                                  WHERE Id = @Id",
                                new { Now = DateTime.UtcNow, msg.Id });
                        }
                        catch (Exception ex)
                        {
                            _logger.LogError(ex, "Failed to publish OutboxMessage {Id}", msg.Id);
                        }
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "OutboxProcessor loop failed");
                }

                await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
            }
        }
    }
}
