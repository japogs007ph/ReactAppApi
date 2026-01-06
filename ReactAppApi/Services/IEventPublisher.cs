namespace ReactAppApi.Services
{

    public interface IEventPublisher
    {
        Task PublishAsync<T>(T @event);
    }
}
