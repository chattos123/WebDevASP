using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using WebApplicationTest.Data;
using WebApplicationTest.Models;
using WebApplicationTest.Services;

namespace WebApplicationTest.Controllers
{
    // Admin only: manage users, view reports, manage coupons.
    [ApiController]
    [Authorize(Roles = "Admin")]
    [Route("api/v1/admin")]
    [Route("api/admin")] // legacy unversioned alias, remove after clients migrate to /api/v1
    public class AdminController : ControllerBase
    {
        private readonly AppDbContext _db;
        private readonly ICacheService _cache;
        public AdminController(AppDbContext db, ICacheService cache)
        {
            _db = db;
            _cache = cache;
        }

        // Cache hit/miss counts and hit ratio.
        [HttpGet("metrics/cache")]
        public IActionResult CacheMetrics() => Ok(_cache.GetStats());

        // ---------- Manage Users ----------
        [HttpGet("users")]
        public async Task<IActionResult> Users() =>
            Ok(await _db.Users.OrderByDescending(u => u.Id)
                .Select(u => new { u.Id, u.Email, u.FullName, u.Role, u.IsActive, u.LockedUntil, u.CreatedAt })
                .ToListAsync());

        [HttpPut("users/{id:int}/role")]
        public async Task<IActionResult> SetRole(int id, [FromBody] UserRoleRequest req)
        {
            if (req.Role != "Customer" && req.Role != "Admin")
                return BadRequest(new { message = "Role must be Customer or Admin." });

            var user = await _db.Users.FindAsync(id);
            if (user == null) return NotFound();

            user.Role = req.Role;
            _db.AuditLogs.Add(new AuditLog { Action = "User.RoleChanged", Details = $"UserId={id},Role={req.Role}" });
            await _db.SaveChangesAsync();
            return NoContent();
        }

        [HttpPost("users/{id:int}/unlock")]
        public async Task<IActionResult> Unlock(int id)
        {
            var user = await _db.Users.FindAsync(id);
            if (user == null) return NotFound();
            user.LockedUntil = null;
            user.FailedLoginCount = 0;
            await _db.SaveChangesAsync();
            return NoContent();
        }

        [HttpPost("users/{id:int}/deactivate")]
        public async Task<IActionResult> DeactivateUser(int id)
        {
            var user = await _db.Users.FindAsync(id);
            if (user == null) return NotFound();
            user.IsActive = false; // soft delete
            _db.AuditLogs.Add(new AuditLog { Action = "User.Deactivated", Details = $"UserId={id}" });
            await _db.SaveChangesAsync();
            return NoContent();
        }

        // ---------- Sales Reports ----------
        [HttpGet("reports/summary")]
        public async Task<IActionResult> Summary()
        {
            var totalOrders = await _db.Orders.CountAsync();
            var totalRevenue = await _db.Orders
                .Where(o => o.Status == "Confirmed" || o.Status == "Packed" || o.Status == "Shipped" || o.Status == "Delivered")
                .SumAsync(o => (decimal?)o.Total) ?? 0;
            var pendingPayment = await _db.Orders.CountAsync(o => o.Status == "PendingPayment");
            var cancelled = await _db.Orders.CountAsync(o => o.Status == "Cancelled");
            var totalUsers = await _db.Users.CountAsync();
            var totalProducts = await _db.Products.CountAsync(p => p.IsActive);
            var lowStock = await _db.Products.Where(p => p.IsActive && p.Stock <= 5)
                .Select(p => new { p.Id, p.Sku, p.Name, p.Stock }).ToListAsync();

            return Ok(new { totalOrders, totalRevenue, pendingPayment, cancelled, totalUsers, totalProducts, lowStock });
        }

        [HttpGet("reports/sales-by-day")]
        public async Task<IActionResult> SalesByDay([FromQuery] int days = 30)
        {
            var since = DateTime.UtcNow.AddDays(-days);
            var data = await _db.Orders
                .Where(o => o.CreatedAt >= since && o.Status != "Cancelled")
                .GroupBy(o => o.CreatedAt.Date)
                .Select(g => new { Date = g.Key, Orders = g.Count(), Revenue = g.Sum(o => o.Total) })
                .OrderBy(x => x.Date)
                .ToListAsync();
            return Ok(data);
        }

        [HttpGet("audit-logs")]
        public async Task<IActionResult> AuditLogs([FromQuery] int page = 1, [FromQuery] int pageSize = 50) =>
            Ok(await _db.AuditLogs.OrderByDescending(a => a.Id)
                .Skip((Math.Max(1, page) - 1) * pageSize).Take(Math.Clamp(pageSize, 1, 200))
                .ToListAsync());

        // ---------- Manage Coupons ----------
        [HttpGet("coupons")]
        public async Task<IActionResult> Coupons() => Ok(await _db.Coupons.OrderByDescending(c => c.Id).ToListAsync());

        [HttpPost("coupons")]
        public async Task<IActionResult> CreateCoupon([FromBody] CouponUpsert req)
        {
            if (string.IsNullOrWhiteSpace(req.Code)) return BadRequest(new { message = "Code is required." });
            if (await _db.Coupons.AnyAsync(c => c.Code == req.Code))
                return Conflict(new { message = "Coupon code already exists." });

            var coupon = new Coupon
            {
                Code = req.Code.Trim().ToUpperInvariant(),
                DiscountValue = req.DiscountValue,
                IsPercent = req.IsPercent,
                ValidFrom = req.ValidFrom,
                ValidTo = req.ValidTo,
                Reusable = req.Reusable,
                IsActive = req.IsActive
            };
            _db.Coupons.Add(coupon);
            await _db.SaveChangesAsync();
            return Ok(coupon);
        }

        [HttpPut("coupons/{id:int}")]
        public async Task<IActionResult> UpdateCoupon(int id, [FromBody] CouponUpsert req)
        {
            var coupon = await _db.Coupons.FindAsync(id);
            if (coupon == null) return NotFound();
            if (await _db.Coupons.AnyAsync(c => c.Code == req.Code && c.Id != id))
                return Conflict(new { message = "Coupon code already exists." });

            coupon.Code = req.Code.Trim().ToUpperInvariant();
            coupon.DiscountValue = req.DiscountValue;
            coupon.IsPercent = req.IsPercent;
            coupon.ValidFrom = req.ValidFrom;
            coupon.ValidTo = req.ValidTo;
            coupon.Reusable = req.Reusable;
            coupon.IsActive = req.IsActive;
            await _db.SaveChangesAsync();
            return NoContent();
        }

        [HttpDelete("coupons/{id:int}")]
        public async Task<IActionResult> DeleteCoupon(int id)
        {
            var coupon = await _db.Coupons.FindAsync(id);
            if (coupon == null) return NotFound();
            coupon.IsActive = false;
            await _db.SaveChangesAsync();
            return NoContent();
        }
    }
}
