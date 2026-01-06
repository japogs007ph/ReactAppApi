using System.Text.Json;
using System.Text;
using RabbitMQ.Client;

namespace ReactAppApi.Services
{
    public class EventPublisher : IEventPublisher, IDisposable
    {
        private readonly ConnectionFactory _factory;
        private IConnection? _connection;
        private IChannel? _channel;

        public EventPublisher(IConfiguration configuration)
        {
            _factory = new ConnectionFactory
            {
                HostName = configuration["RabbitMQ:Host"] ?? "localhost"
            };
        }

        private async Task EnsureConnectedAsync()
        {
            if (_connection is { IsOpen: true } &&
                _channel is { IsOpen: true })
                return;

            _channel?.Dispose();
            _connection?.Dispose();

            _connection = await _factory.CreateConnectionAsync();
            _channel = await _connection.CreateChannelAsync();
        }

        public async Task PublishAsync<T>(T @event)
        {
            await EnsureConnectedAsync();

            var eventType = typeof(T).Name;
            var payload = JsonSerializer.Serialize(@event);
            var body = Encoding.UTF8.GetBytes(payload);

            await _channel!.QueueDeclareAsync(
                queue: eventType,
                durable: true,
                exclusive: false,
                autoDelete: false);

            var props = new BasicProperties
            {
                Persistent = true
            };

            await _channel.BasicPublishAsync(
                exchange: "",
                routingKey: eventType,
                mandatory: true,
                basicProperties: props,
                body: body);
        }

        public void Dispose()
        {
            _channel?.Dispose();
            _connection?.Dispose();
        }
    }
}
