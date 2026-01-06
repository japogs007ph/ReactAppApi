using System.Text.Json;
using System.Text;
using RabbitMQ.Client;

namespace ReactAppApi.Services
{
    public class EventPublisher : IEventPublisher
    {
        private readonly ConnectionFactory _factory;
        private IConnection? _connection;
        private IChannel? _channel;

        public EventPublisher()
        {
            _factory = new ConnectionFactory { HostName = "localhost" };
        }

        private async Task EnsureConnectedAsync()
        {
            if (_connection != null && _channel != null)
                return;

            _connection = await _factory.CreateConnectionAsync();
            _channel = await _connection.CreateChannelAsync();
        }

        public async Task PublishAsync(string eventType, string payload)
        {
            await EnsureConnectedAsync();

            await _channel!.QueueDeclareAsync(
                queue: eventType,
                durable: true,
                exclusive: false,
                autoDelete: false);

            var body = Encoding.UTF8.GetBytes(payload);

            await _channel.BasicPublishAsync(
                exchange: "",
                routingKey: eventType,
                body: body);
        }
    }
}
