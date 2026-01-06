using Dapper;
using Microsoft.AspNetCore.Mvc;
using System.Data.SqlClient;
using ReactAppApi.Models;
using ReactAppApi.Services;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace ReactAppApi.Controllers
{
    [ApiController]
    [Route("api/[controller]")]
    public class UsersController : ControllerBase
    {
        private readonly string _connectionString;
        private readonly IJwtService _jwtService;

        public UsersController(IConfiguration configuration, IJwtService jwtService)
        {
            _connectionString = configuration.GetConnectionString("DefaultConnection")
                ?? throw new Exception("Connection string not found.");
            _jwtService = jwtService;
        }

        [HttpPost("login")]
        public async Task<IActionResult> Login(LoginDto dto)
        {
            using var connection = new SqlConnection(_connectionString);
            await connection.OpenAsync();

            using var transaction = connection.BeginTransaction();

            try
            {
                var user = await connection.QuerySingleOrDefaultAsync<User>(
                    "SELECT * FROM LoginInfo WHERE UserName = @UserName",
                    new { dto.UserName },
                    transaction);

                if (user == null || !VerifyPasswordHash(dto.Password, user.PasswordHash, user.PasswordSalt))
                {
                    transaction.Rollback();
                    return Unauthorized();
                }

                // Update login info
                await connection.ExecuteAsync(
                    @"UPDATE LoginInfo 
                      SET LastLoginAt = @Now, FailedLoginAttempts = 0 
                      WHERE Id = @Id",
                    new { Now = DateTime.UtcNow, Id = user.Id },
                    transaction);

                // Create login event
                var loginEvent = new
                {
                    user.Id,
                    user.Username,
                    LoginAt = DateTime.UtcNow
                };

                // Store event in Outbox
                await connection.ExecuteAsync(
                    @"INSERT INTO OutboxMessages 
                      (Id, Type, Payload, OccurredOnUtc)
                      VALUES (@Id, @Type, @Payload, @OccurredOnUtc)",
                    new
                    {
                        Id = Guid.NewGuid(),
                        Type = "UserLoggedIn",
                        Payload = JsonSerializer.Serialize(loginEvent),
                        OccurredOnUtc = DateTime.UtcNow
                    },
                    transaction);

                transaction.Commit();

                var token = _jwtService.GenerateToken(user);
                return Ok(new { Token = token });
            }
            catch (Exception ex)
            {
                transaction.Rollback();
                return StatusCode(500, ex.Message);
            }
        }

        // ----------------- Password Helpers -----------------
        // Generate hash + salt
        private void CreatePasswordHash(string password, out byte[] hash, out byte[] salt)
        {
            // HMACSHA512 automatically generates a 128-byte key
            using var hmac = new HMACSHA512();
            salt = hmac.Key; // 128 bytes
            hash = hmac.ComputeHash(Encoding.UTF8.GetBytes(password));
        }

        // Verify password
        private bool VerifyPasswordHash(string password, byte[] hash, byte[] salt)
        {
            using var hmac = new HMACSHA512(salt); // salt = full 128-byte key
            var computed = hmac.ComputeHash(Encoding.UTF8.GetBytes(password));
            return computed.SequenceEqual(hash);
        }

        // ----------------- Hidden Admin Seeder -----------------
        [HttpPost("seed-admin")]
        [ApiExplorerSettings(IgnoreApi = true)] // Hides from Swagger
        public async Task<IActionResult> SeedAdmin()
        {
            try
            {

                string username = "admin";
                string password = "Admin@123";

                // Generate hash + salt
                CreatePasswordHash(password, out byte[] hash, out byte[] salt);

                using var connection = new SqlConnection(_connectionString);
                await connection.OpenAsync();

                // Check if admin already exists
                var exists = await connection.QuerySingleOrDefaultAsync<int>(
                    "SELECT COUNT(1) FROM LoginInfo WHERE UserName = @UserName",
                    new { UserName = username });

                if (exists > 0)
                    return Ok("Admin already exists.");

                // Insert admin
                await connection.ExecuteAsync(
                    @"INSERT INTO LoginInfo (UserName, PasswordHash, PasswordSalt)
                  VALUES (@UserName, @Hash, @Salt)",
                    new { UserName = username, Hash = hash, Salt = salt });

                return Ok("Admin user created successfully.");
            }
            catch (Exception ex)
            {
                return StatusCode(500, new
                {
                    Message = ex.Message,
                    Type = ex.GetType().Name,
                    StackTrace = ex.StackTrace
                });
            }
        }
    }
}
