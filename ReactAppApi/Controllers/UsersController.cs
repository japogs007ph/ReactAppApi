using Dapper;
using Microsoft.AspNetCore.Mvc;
using ReactAppApi.Models;
using ReactAppApi.Services;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ReactAppApi.Contracts.Events;
using Microsoft.Data.SqlClient;
using static ReactAppApi.Models.UserDto;
using Microsoft.AspNetCore.Authorization;

namespace ReactAppApi.Controllers
{
    [ApiController]
    [Route("api/[controller]")]
    public class UsersController : ControllerBase
    {
        private readonly string _connectionString;
        private readonly IJwtService _jwtService;
        private readonly bool _secureCookies;

        public record LoginResponse(string AccessToken, string UserName, string Role);

        public UsersController(IConfiguration configuration, IJwtService jwtService)
        {
            _connectionString = configuration.GetConnectionString("DefaultConnection")
                ?? throw new Exception("Connection string not found.");
            _jwtService = jwtService;

            _secureCookies =
               configuration.GetValue<bool>(
                   "CookieSettings:Secure"
               );
        }

        // ---------------------------------------------------------
        // LOGIN
        // ---------------------------------------------------------

        [AllowAnonymous]
        [HttpPost("login")]
        public async Task<IActionResult> Login(LoginDto dto)
        {
            using var connection = new SqlConnection(_connectionString);
            await connection.OpenAsync();

            using var transaction = connection.BeginTransaction();

            try
            {
                var user = await connection.QuerySingleOrDefaultAsync<User>(
                    "SELECT * FROM LoginInfo WHERE UserName = @UserName and IsActive = 1",
                    new { dto.UserName },
                    transaction);

                if (user == null || !VerifyPasswordHash(dto.Password, user.PasswordHash, user.PasswordSalt))
                {
                    transaction.Rollback();
                    return Unauthorized();
                }

                await connection.ExecuteAsync(
                    @"UPDATE LoginInfo 
                      SET LastLoginAt = @Now, FailedLoginAttempts = 0 
                      WHERE Id = @Id",
                    new { Now = DateTime.UtcNow, Id = user.Id },
                    transaction);

                var loginEvent = new UserLoggedInEvent(
                    user.Id,
                    user.UserName,
                    DateTime.UtcNow
                );

                await connection.ExecuteAsync(
                    @"INSERT INTO OutboxMessages
                      (Id, Type, Payload, OccurredOnUtc, Status, RetryCount)
                      VALUES (@Id, @Type, @Payload, @OccurredOnUtc, 0, 0)",
                    new
                    {
                        Id = Guid.NewGuid(),
                        Type = "UserLoggedIn.v1",
                        Payload = JsonSerializer.Serialize(loginEvent),
                        OccurredOnUtc = DateTime.UtcNow
                    },
                    transaction);

                transaction.Commit();

                var accessToken = _jwtService.GenerateToken(user);
                var refreshToken = _jwtService.GenerateRefreshToken();

                await connection.ExecuteAsync(
                    @"INSERT INTO RefreshTokens (Id, UserId, Token, ExpiresAt)
                    VALUES (@Id, @UserId, @Token, @ExpiresAt)",
                    new
                    {
                        Id = Guid.NewGuid(),
                        UserId = user.Id,
                        Token = refreshToken,
                        ExpiresAt = DateTime.UtcNow.AddDays(7)
                    });

                // -------------------------------------------------
                // Store refresh token in HttpOnly cookie
                // -------------------------------------------------

                SetRefreshTokenCookie(refreshToken);

                // -------------------------------------------------
                // Return access token only
                // -------------------------------------------------

                return Ok(
                    new LoginResponse(
                        accessToken,
                        user.UserName,
                        user.Role
                    )
                );
            }
            catch
            {
                transaction.Rollback();
                throw;
            }
        }

        // ---------------------------------------------------------
        // REFRESH TOKEN
        // ---------------------------------------------------------

        [AllowAnonymous]
        [HttpPost("refresh")]
        public async Task<IActionResult> Refresh()
        {
            var refreshToken = Request.Cookies["RefreshToken"];

            if (string.IsNullOrWhiteSpace(refreshToken))
                return Unauthorized("Refresh token not found.");

            using var connection = new SqlConnection(_connectionString);
            await connection.OpenAsync();

            var tokenRow = await connection.QuerySingleOrDefaultAsync<dynamic>(
                @"SELECT * FROM RefreshTokens 
                WHERE Token = @Token AND RevokedAt IS NULL AND ExpiresAt > SYSUTCDATETIME()",
                new { Token = refreshToken });

            if (tokenRow == null)
                return Unauthorized("Invalid refresh token");

            var user = await connection.QuerySingleAsync<User>(
                "SELECT * FROM LoginInfo WHERE Id = @Id",
                new { Id = (int)tokenRow.UserId });

            if (!user.IsActive)
                return Unauthorized();

            var newAccessToken = _jwtService.GenerateToken(user);
            var newRefreshToken = _jwtService.GenerateRefreshToken();

            // Rotate refresh token
            await connection.ExecuteAsync(
                @"UPDATE RefreshTokens SET RevokedAt = SYSUTCDATETIME() WHERE Id = @Id;
                  INSERT INTO RefreshTokens (Id, UserId, Token, ExpiresAt)
                  VALUES (@NewId, @UserId, @Token, @ExpiresAt)",
                new
                {
                    Id = (Guid)tokenRow.Id,
                    NewId = Guid.NewGuid(),
                    UserId = user.Id,
                    Token = newRefreshToken,
                    ExpiresAt = DateTime.UtcNow.AddDays(7)
                });

            // -------------------------------------------------
            // Replace refresh cookie
            // -------------------------------------------------

            SetRefreshTokenCookie(newRefreshToken);

            // -------------------------------------------------
            // Return new access token
            // -------------------------------------------------

            return Ok(new
            {
                accessToken = newAccessToken
            });
        }

        // ---------------------------------------------------------
        // LOGOUT
        // ---------------------------------------------------------

        [AllowAnonymous]
        [HttpPost("logout")]
        public IActionResult Logout()
        {
            Response.Cookies.Delete(
                "RefreshToken",
                new CookieOptions
                {
                    HttpOnly = true,
                    Secure = _secureCookies,
                    SameSite = SameSiteMode.Lax
                });

            return Ok();
        }

        // ---------------------------------------------------------
        // GET USERS
        // ---------------------------------------------------------

        [Authorize]
        [HttpGet]
        public async Task<IActionResult> GetUsers()
        {
            using var connection = new SqlConnection(_connectionString);

            var users = await connection.QueryAsync(
                @"SELECT Id, UserName, Role, IsActive
                FROM LoginInfo WHERE Id <> 1");

            return Ok(users);
        }

        // ---------------------------------------------------------
        // CREATE USER
        // ---------------------------------------------------------

        [Authorize]
        [HttpPost]
        public async Task<IActionResult> CreateUser(CreateUserDto dto)
        {
            try
            {
                CreatePasswordHash(dto.Password, out byte[] hash, out byte[] salt);

                using var connection = new SqlConnection(_connectionString);

                await connection.ExecuteAsync(
                    @"INSERT INTO LoginInfo (UserName, PasswordHash, PasswordSalt, Role)
                    VALUES (@UserName, @Hash, @Salt, @Role)",
                    new
                    {
                        dto.UserName,
                        Hash = hash,
                        Salt = salt,
                        dto.Role
                    });

                return Ok();
            }
            catch (SqlException ex)
            {
                // 2601 = duplicate key
                // 2627 = unique constraint violation
                if (ex.Number == 2627 || ex.Number == 2601)
                {
                    return BadRequest("Username already exists");
                }

                return StatusCode(500, "Database error");
            }
        }

        // ---------------------------------------------------------
        // UPDATE USER
        // ---------------------------------------------------------

        [Authorize]
        [HttpPut("{id}")]
        public async Task<IActionResult> UpdateUser(int id, UpdateUserDto dto)
        {
            try
            {
                using var connection = new SqlConnection(_connectionString);

                await connection.ExecuteAsync(
                    @"UPDATE LoginInfo
                      SET UserName = @UserName,
                          Role = @Role
                      WHERE Id = @Id",
                    new
                    {
                        Id = id,
                        dto.UserName,
                        dto.Role,
                    });

                return Ok();
            }
            catch (SqlException ex)
            {
                if (ex.Number == 2627 || ex.Number == 2601)
                {
                    return BadRequest("Username already exists");
                }

                return StatusCode(500, "Database error");
            }
        }

        // ---------------------------------------------------------
        // DELETE USER
        // ---------------------------------------------------------

        [Authorize]
        [HttpDelete("{id}")]
        public async Task<IActionResult> DeleteUser(int id)
        {
            using var connection = new SqlConnection(_connectionString);

            await connection.ExecuteAsync(
                "UPDATE LoginInfo SET IsActive = 0 WHERE Id = @Id",
                new { Id = id });

            return Ok();
        }

        // ---------------------------------------------------------
        // ACTIVATE USER
        // ---------------------------------------------------------

        [Authorize]
        [HttpPost("activate/{id}")]
        public async Task<IActionResult> ActivateUser(int id)
        {
            using var connection = new SqlConnection(_connectionString);

            await connection.ExecuteAsync(
                @"UPDATE LoginInfo 
                  SET IsActive = 1 
                  WHERE Id = @Id",
                new { Id = id });

            return Ok();
        }

        // ---------------------------------------------------------
        // PASSWORD HELPERS
        // ---------------------------------------------------------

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

        // ---------------------------------------------------------
        // REFRESH TOKEN COOKIE
        // ---------------------------------------------------------

        private void SetRefreshTokenCookie(
            string refreshToken)
        {
            Response.Cookies.Append(
                "RefreshToken",
                refreshToken,
                new CookieOptions
                {
                    HttpOnly = true,
                    Secure = _secureCookies,
                    SameSite = SameSiteMode.Lax,
                    Expires =
                        DateTimeOffset.UtcNow.AddDays(7),
                    Path = "/"
                });
        }

        // ---------------------------------------------------------
        // HIDDEN ADMIN SEEDER
        // ---------------------------------------------------------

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
