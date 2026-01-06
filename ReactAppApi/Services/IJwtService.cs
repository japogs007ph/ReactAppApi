using ReactAppApi.Models;

namespace ReactAppApi.Services
{
    public interface IJwtService
    {
        string GenerateToken(User user);
    }
}
