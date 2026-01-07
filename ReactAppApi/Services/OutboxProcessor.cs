using Dapper;
using ReactAppApi.Contracts.Events;
using ReactAppApi.Models;
using System.Data;
using Microsoft.Data.SqlClient;
using System.Text.Json;

namespace ReactAppApi.Services
{
    public class OutboxProcessor : BackgroundService
    {
        private readonly string _connectionString;
        private readonly IEventPublisher _publisher;
        private readonly ILogger<OutboxProcessor> _logger;

        private const int MAX_RETRIES = 5;

        public OutboxProcessor(
            IConfiguration configuration,
            IEventPublisher publisher,
            ILogger<OutboxProcessor> logger)
        {
            _connectionString = configuration.GetConnectionString("DefaultConnection")!;
            _publisher = publisher;
            _logger = logger;
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                await ProcessOutboxAsync(stoppingToken);
                await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
            }
        }

        private async Task ProcessOutboxAsync(CancellationToken token)
        {
            using var connection = new SqlConnection(_connectionString);
            await connection.OpenAsync(token);

            var messages = await connection.QueryAsync<OutboxMessage>(
                @"SELECT TOP 10 *
              FROM OutboxMessages
              WHERE ProcessedOnUtc IS NULL
                AND RetryCount < @MaxRetries
              ORDER BY OccurredOnUtc",
                new { MaxRetries = MAX_RETRIES });

            foreach (var message in messages)
            {
                try
                {
                    if (message.Type == "UserLoggedIn")
                    {
                        var evt = JsonSerializer.Deserialize<UserLoggedInEvent>(message.Payload)!;
                        await _publisher.PublishAsync(evt);
                    }

                    await connection.ExecuteAsync(
                        @"UPDATE OutboxMessages
                      SET ProcessedOnUtc = @Now
                      WHERE Id = @Id",
                        new { Now = DateTime.UtcNow, message.Id });
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Failed to process outbox message {Id}", message.Id);

                    await connection.ExecuteAsync(
                        @"UPDATE OutboxMessages
                      SET RetryCount = RetryCount + 1,
                          LastError = @Error
                      WHERE Id = @Id",
                        new { Error = ex.Message, message.Id });
                }
            }
        }
    }
}
