namespace ReactAppApi.Models
{
    public class OutboxMessage
    {
        public Guid Id { get; set; }
        public string Type { get; set; } = default!;
        public string Payload { get; set; } = default!;
        public DateTime OccurredOnUtc { get; set; }
        public DateTime? ProcessedOnUtc { get; set; }

        public int Status { get; set; }
        public int RetryCount { get; set; }
        public string? LastError { get; set; }
    }
}
