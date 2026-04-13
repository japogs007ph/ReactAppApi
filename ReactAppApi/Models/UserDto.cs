namespace ReactAppApi.Models
{
    public class UserDto
    {
        public record CreateUserDto(string UserName, string Password, string Role);
        public record UpdateUserDto(string UserName, string Role);
    }
}
