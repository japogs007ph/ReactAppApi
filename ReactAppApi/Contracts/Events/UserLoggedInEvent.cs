namespace ReactAppApi.Contracts.Events
{
    public record UserLoggedInEvent(
       int UserId,
       string UserName,
       DateTime LoginAt
   );
}
