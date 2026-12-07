using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using WebApplicationTest.Data;
using WebApplicationTest.Models;
using WebApplicationTest.Services;

namespace WebApplicationTest.Controllers
{
    [ApiController]
    [Route("api/v1/[controller]")]
    [Route("api/[controller]")] // legacy unversioned alias, remove after clients migrate to /api/v1
    public class AuthController : ControllerBase
    {
        // Lock the account for 15 minutes after 5 failed logins.
        private const int MaxFailedAttempts = 5;
        private static readonly TimeSpan LockoutDuration = TimeSpan.FromMinutes(15);

        private readonly AppDbContext _db;
        private readonly TokenService _tokens;
        private readonly ILogger<AuthController> _logger;

        public AuthController(AppDbContext db, TokenService tokens, ILogger<AuthController> logger)
        {
            _db = db;
            _tokens = tokens;
            _logger = logger;
        }

        private int UserId => int.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!);

        // Register a new account.
        [EnableRateLimiting("auth")]
        [HttpPost("register")]
        public async Task<IActionResult> Register([FromBody] RegisterRequest req)
        {
            if (string.IsNullOrWhiteSpace(req.Email) || !req.Email.Contains('@'))
                return BadRequest(new { message = "A valid email is required." });
            if (string.IsNullOrWhiteSpace(req.FullName))
                return BadRequest(new { message = "Full name is required." });
            // Basic password rule: minimum length.
            if (string.IsNullOrEmpty(req.Password) || req.Password.Length < 6)
                return BadRequest(new { message = "Password must be at least 6 characters." });

            var email = req.Email.Trim().ToLowerInvariant();
            // Email must be unique.
            if (await _db.Users.AnyAsync(u => u.Email == email))
                return Conflict(new { message = "Email is already registered." });

            var user = new User
            {
                Email = email,
                FullName = req.FullName.Trim(),
                PasswordHash = PasswordHasher.Hash(req.Password),
                Phone = req.Phone,
                Role = "Customer"
            };
            _db.Users.Add(user);

            // Queue a welcome email (no real email confirmation flow).
            _db.OutboxMessages.Add(new OutboxMessage
            {
                Type = "WelcomeEmail",
                Payload = $"{{\"email\":\"{email}\"}}"
            });

            await _db.SaveChangesAsync();
            _logger.LogInformation("User registered: {Email}", email);

            return Ok(BuildAuthResponse(user));
        }

        // Login.
        [EnableRateLimiting("auth")]
        [HttpPost("login")]
        public async Task<IActionResult> Login([FromBody] LoginRequest req)
        {
            var email = (req.Email ?? "").Trim().ToLowerInvariant();
            var user = await _db.Users.FirstOrDefaultAsync(u => u.Email == email);

            // Generic error message regardless of which check fails (don't leak which part was wrong).
            if (user == null || !user.IsActive)
                return Unauthorized(new { message = "Invalid email or password." });

            if (user.LockedUntil.HasValue && user.LockedUntil > DateTime.UtcNow)
                return StatusCode(423, new { message = $"Account locked until {user.LockedUntil:T} due to repeated failed logins." });

            if (!PasswordHasher.Verify(req.Password ?? "", user.PasswordHash))
            {
                user.FailedLoginCount++;
                if (user.FailedLoginCount >= MaxFailedAttempts)
                {
                    user.LockedUntil = DateTime.UtcNow.Add(LockoutDuration);
                    user.FailedLoginCount = 0;
                    _logger.LogWarning("Account locked for {Email} after {N} failed attempts", email, MaxFailedAttempts);
                }
                await _db.SaveChangesAsync();
                return Unauthorized(new { message = "Invalid email or password." });
            }

            user.FailedLoginCount = 0;
            user.LockedUntil = null;
            await _db.SaveChangesAsync();

            return Ok(BuildAuthResponse(user));
        }

        // Reset password, step 1: request a reset token.
        [EnableRateLimiting("auth")]
        [HttpPost("forgot-password")]
        public async Task<IActionResult> ForgotPassword([FromBody] ForgotPasswordRequest req)
        {
            var email = (req.Email ?? "").Trim().ToLowerInvariant();
            var user = await _db.Users.FirstOrDefaultAsync(u => u.Email == email);

            // Always return 200 regardless of whether the email exists, to avoid
            // leaking which emails are registered (enumeration protection).
            if (user != null)
            {
                user.PasswordResetToken = Guid.NewGuid().ToString("N");
                user.PasswordResetTokenExpiresAt = DateTime.UtcNow.AddMinutes(30);
                _db.OutboxMessages.Add(new OutboxMessage
                {
                    Type = "PasswordResetEmail",
                    Payload = $"{{\"email\":\"{email}\",\"token\":\"{user.PasswordResetToken}\"}}"
                });
                await _db.SaveChangesAsync();
            }

            return Ok(new { message = "If that email is registered, a reset link has been sent." });
        }

        // Reset password, step 2: use the token to set a new password.
        [EnableRateLimiting("auth")]
        [HttpPost("reset-password")]
        public async Task<IActionResult> ResetPassword([FromBody] ResetPasswordRequest req)
        {
            var email = (req.Email ?? "").Trim().ToLowerInvariant();
            var user = await _db.Users.FirstOrDefaultAsync(u => u.Email == email);
            if (user == null || user.PasswordResetToken != req.Token ||
                user.PasswordResetTokenExpiresAt == null || user.PasswordResetTokenExpiresAt < DateTime.UtcNow)
                return BadRequest(new { message = "Invalid or expired reset token." });

            if (string.IsNullOrEmpty(req.NewPassword) || req.NewPassword.Length < 6)
                return BadRequest(new { message = "Password must be at least 6 characters." });

            user.PasswordHash = PasswordHasher.Hash(req.NewPassword);
            user.PasswordResetToken = null;
            user.PasswordResetTokenExpiresAt = null;
            user.FailedLoginCount = 0;
            user.LockedUntil = null;
            await _db.SaveChangesAsync();

            return Ok(new { message = "Password has been reset. Please log in." });
        }

        [Authorize]
        [HttpGet("me")]
        public async Task<IActionResult> Me()
        {
            var user = await _db.Users.FindAsync(UserId);
            if (user == null) return NotFound();
            return Ok(new { user.Id, user.Email, user.FullName, user.Role, user.Phone });
        }

        // Update profile.
        [Authorize]
        [HttpPut("me")]
        public async Task<IActionResult> UpdateProfile([FromBody] UpdateProfileRequest req)
        {
            if (string.IsNullOrWhiteSpace(req.FullName))
                return BadRequest(new { message = "Full name is required." });

            var user = await _db.Users.FindAsync(UserId);
            if (user == null) return NotFound();

            user.FullName = req.FullName.Trim();
            user.Phone = req.Phone;
            user.UpdatedAt = DateTime.UtcNow;
            await _db.SaveChangesAsync();
            return Ok(new { user.Id, user.Email, user.FullName, user.Role, user.Phone });
        }

        [Authorize]
        [HttpPost("change-password")]
        public async Task<IActionResult> ChangePassword([FromBody] ChangePasswordRequest req)
        {
            var user = await _db.Users.FindAsync(UserId);
            if (user == null) return NotFound();
            if (!PasswordHasher.Verify(req.CurrentPassword ?? "", user.PasswordHash))
                return BadRequest(new { message = "Current password is incorrect." });
            if (string.IsNullOrEmpty(req.NewPassword) || req.NewPassword.Length < 6)
                return BadRequest(new { message = "New password must be at least 6 characters." });

            user.PasswordHash = PasswordHasher.Hash(req.NewPassword);
            await _db.SaveChangesAsync();
            return Ok(new { message = "Password changed." });
        }

        // ---------- Addresses ----------
        [Authorize]
        [HttpGet("addresses")]
        public async Task<IActionResult> GetAddresses() =>
            Ok(await _db.Addresses.Where(a => a.UserId == UserId).OrderByDescending(a => a.IsDefault).ToListAsync());

        [Authorize]
        [HttpPost("addresses")]
        public async Task<IActionResult> AddAddress([FromBody] AddressUpsert req)
        {
            if (string.IsNullOrWhiteSpace(req.Line1) || string.IsNullOrWhiteSpace(req.City) ||
                string.IsNullOrWhiteSpace(req.PostalCode))
                return BadRequest(new { message = "Address line, city and postal code are required." });

            if (req.IsDefault)
                await _db.Addresses.Where(a => a.UserId == UserId)
                    .ExecuteUpdateAsync(s => s.SetProperty(a => a.IsDefault, false));

            var addr = new Address
            {
                UserId = UserId,
                Line1 = req.Line1.Trim(),
                Line2 = req.Line2,
                City = req.City.Trim(),
                PostalCode = req.PostalCode.Trim(),
                Country = string.IsNullOrWhiteSpace(req.Country) ? "India" : req.Country,
                IsDefault = req.IsDefault
            };
            _db.Addresses.Add(addr);
            await _db.SaveChangesAsync();
            return Ok(addr);
        }

        [Authorize]
        [HttpPut("addresses/{id:int}")]
        public async Task<IActionResult> UpdateAddress(int id, [FromBody] AddressUpsert req)
        {
            var addr = await _db.Addresses.FirstOrDefaultAsync(a => a.Id == id && a.UserId == UserId);
            if (addr == null) return NotFound();

            if (req.IsDefault)
                await _db.Addresses.Where(a => a.UserId == UserId)
                    .ExecuteUpdateAsync(s => s.SetProperty(a => a.IsDefault, false));

            addr.Line1 = req.Line1.Trim();
            addr.Line2 = req.Line2;
            addr.City = req.City.Trim();
            addr.PostalCode = req.PostalCode.Trim();
            addr.Country = string.IsNullOrWhiteSpace(req.Country) ? "India" : req.Country;
            addr.IsDefault = req.IsDefault;
            await _db.SaveChangesAsync();
            return NoContent();
        }

        [Authorize]
        [HttpDelete("addresses/{id:int}")]
        public async Task<IActionResult> DeleteAddress(int id)
        {
            // Only the owner can delete the address.
            var addr = await _db.Addresses.FirstOrDefaultAsync(a => a.Id == id && a.UserId == UserId);
            if (addr == null) return NotFound();

            // Orders keep their own snapshot of the ship-to details (ShipName/ShipAddress/...),
            // so detach the FK instead of failing with a constraint violation.
            await _db.Orders.Where(o => o.AddressId == id)
                .ExecuteUpdateAsync(s => s.SetProperty(o => o.AddressId, (int?)null));

            _db.Addresses.Remove(addr);
            await _db.SaveChangesAsync();
            return NoContent();
        }

        // Deactivate the account.
        [Authorize]
        [HttpPost("me/deactivate")]
        public async Task<IActionResult> DeactivateAccount()
        {
            var user = await _db.Users.FindAsync(UserId);
            if (user == null) return NotFound();
            user.IsActive = false; // soft delete, keeps order history
            await _db.SaveChangesAsync();
            return Ok(new { message = "Account deactivated." });
        }

        private object BuildAuthResponse(User user) => new
        {
            token = _tokens.CreateToken(user),
            user = new { user.Id, user.Email, user.FullName, user.Role }
        };
    }
}
