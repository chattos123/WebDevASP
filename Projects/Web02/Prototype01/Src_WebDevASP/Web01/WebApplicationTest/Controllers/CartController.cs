using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using WebApplicationTest.Data;
using WebApplicationTest.Models;

namespace WebApplicationTest.Controllers
{
    // Shopping cart.
    [ApiController]
    [Authorize]
    [Route("api/v1/[controller]")]
    [Route("api/[controller]")] // legacy unversioned alias, remove after clients migrate to /api/v1
    public class CartController : ControllerBase
    {
        private readonly AppDbContext _db;
        public CartController(AppDbContext db) => _db = db;

        private int UserId => int.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!);

        [HttpGet]
        public async Task<IActionResult> Get()
        {
            var items = await _db.CartItems.Where(c => c.UserId == UserId)
                .Include(c => c.Product)
                .Select(c => new
                {
                    c.Id, c.ProductId, c.Quantity,
                    Name = c.Product!.Name, Price = c.Product.Price,
                    ImageUrl = c.Product.ImageUrl, Stock = c.Product.Stock,
                    IsActive = c.Product.IsActive,
                    LineTotal = c.Product.Price * c.Quantity
                }).ToListAsync();

            return Ok(new { items, total = items.Sum(i => i.LineTotal) });
        }

        [HttpPost]
        public async Task<IActionResult> Add([FromBody] AddCartRequest req)
        {
            if (req.Quantity < 1) return BadRequest(new { message = "Quantity must be at least 1." });

            // Inactive products cannot be added.
            var product = await _db.Products.FirstOrDefaultAsync(p => p.Id == req.ProductId && p.IsActive);
            if (product == null) return NotFound(new { message = "Product not found." });

            var item = await _db.CartItems.FirstOrDefaultAsync(c => c.UserId == UserId && c.ProductId == req.ProductId);
            var newQty = (item?.Quantity ?? 0) + req.Quantity;
            // Reject if the quantity exceeds stock.
            if (newQty > product.Stock)
                return BadRequest(new { message = $"Only {product.Stock} in stock." });

            if (item == null)
                _db.CartItems.Add(new CartItem { UserId = UserId, ProductId = req.ProductId, Quantity = req.Quantity });
            else
            {
                item.Quantity = newQty;
                item.UpdatedAt = DateTime.UtcNow;
            }

            try
            {
                await _db.SaveChangesAsync();
            }
            catch (DbUpdateException)
            {
                // Unique index on (UserId, ProductId) guards against duplicate rows
                // from a race between two "Add to cart" clicks / multi-tab edits.
                return Conflict(new { message = "Cart was updated concurrently. Please retry." });
            }

            return Ok(new { message = "Added to cart." });
        }

        [HttpPut("{id:int}")]
        public async Task<IActionResult> UpdateQty(int id, [FromBody] AddCartRequest req)
        {
            var item = await _db.CartItems.Include(c => c.Product)
                .FirstOrDefaultAsync(c => c.Id == id && c.UserId == UserId);
            if (item == null) return NotFound();
            if (req.Quantity < 1) return BadRequest(new { message = "Quantity must be at least 1." });
            if (req.Quantity > item.Product!.Stock)
                return BadRequest(new { message = $"Only {item.Product.Stock} in stock." });

            item.Quantity = req.Quantity;
            item.UpdatedAt = DateTime.UtcNow;
            await _db.SaveChangesAsync();
            return NoContent();
        }

        [HttpDelete("{id:int}")]
        public async Task<IActionResult> Remove(int id)
        {
            // Only the owner can remove the item.
            var item = await _db.CartItems.FirstOrDefaultAsync(c => c.Id == id && c.UserId == UserId);
            if (item == null) return NotFound();
            _db.CartItems.Remove(item);
            await _db.SaveChangesAsync();
            return NoContent();
        }
    }
}
