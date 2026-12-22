using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using WebApplicationTest.Data;
using WebApplicationTest.Models;
using WebApplicationTest.Services;

namespace WebApplicationTest.Controllers
{
    // Browse, search and view products; admins manage products, categories and stock.
    [ApiController]
    [Route("api/v1/[controller]")]
    [Route("api/[controller]")] // legacy unversioned alias, remove after clients migrate to /api/v1
    public class ProductsController : ControllerBase
    {
        private readonly AppDbContext _db;
        private readonly ICacheService _cache;
        public ProductsController(AppDbContext db, ICacheService cache)
        {
            _db = db;
            _cache = cache;
        }

        // Cache lifetimes. Cache is cleared whenever an admin changes data.
        private static readonly TimeSpan ListTtl = TimeSpan.FromMinutes(5);
        private static readonly TimeSpan DetailTtl = TimeSpan.FromMinutes(10);
        private static readonly TimeSpan CategoryTtl = TimeSpan.FromHours(1);

        [HttpGet]
        public async Task<IActionResult> List([FromQuery] string? q, [FromQuery] int? categoryId,
            [FromQuery] decimal? minPrice, [FromQuery] decimal? maxPrice,
            [FromQuery] string? sort, [FromQuery] int page = 1, [FromQuery] int pageSize = 12)
        {
            page = Math.Max(1, page);
            pageSize = Math.Clamp(pageSize, 1, 50);

            // Only cache the common "no filter text" browsing paths — free-text
            // search results are not cached (low hit-rate, high cardinality).
            var cacheable = string.IsNullOrWhiteSpace(q);
            //issue : Unlimited cache entries. Anyone can request ?sort=a1, ?sort=a2, ?page=1…100000, ?
            // minPrice=0.01, 0.02 and so on. Each unique combination is a miss, runs a database query,
            // and is stored for 5 minutes. AddMemoryCache() has no size limit, and CacheService also
            // records every key in a HashSet that only shrinks on explicit removal.
            // A simple loop can push memory up until the app slows or crashes.
            // Normalise and validate the inputs first, then build the key from the cleaned values.
            // For example, clamp minPrice and maxPrice to a reasonable range, and round to 2 decimal places.
            var cacheKey = $"products:list:{categoryId}:{minPrice}:{maxPrice}:{sort}:{page}:{pageSize}";

            Task<object> Fetch() => FetchListAsync(q, categoryId, minPrice, maxPrice, sort, page, pageSize);

            var result = cacheable
                ? await _cache.GetOrCreateAsync(cacheKey, ListTtl, Fetch)
                : await Fetch();

            return Ok(result);
        }

        private async Task<object> FetchListAsync(string? q, int? categoryId, decimal? minPrice,
            decimal? maxPrice, string? sort, int page, int pageSize)
        {
            // Inactive products are hidden from the public catalog.
            var query = _db.Products.Include(p => p.Category).Where(p => p.IsActive);
            if (!string.IsNullOrWhiteSpace(q))
            {
                var term = q.Trim().ToLower();
                query = query.Where(p => p.Name.ToLower().Contains(term) || p.Description.ToLower().Contains(term));
            }
            if (categoryId.HasValue) query = query.Where(p => p.CategoryId == categoryId);
            if (minPrice.HasValue) query = query.Where(p => p.Price >= minPrice);
            if (maxPrice.HasValue) query = query.Where(p => p.Price <= maxPrice);

            query = sort switch
            {
                // SQLite cannot ORDER BY a decimal column; order by a double cast instead.
                "price_asc" => query.OrderBy(p => (double)p.Price),
                "price_desc" => query.OrderByDescending(p => (double)p.Price),
                "name" => query.OrderBy(p => p.Name),
                _ => query.OrderByDescending(p => p.Id)
            };

            var total = await query.CountAsync();
            var items = await query.Skip((page - 1) * pageSize).Take(pageSize)
                .Select(p => new
                {
                    p.Id, p.Sku, p.Name, p.Description, p.Price, p.Stock, p.ImageUrl,
                    p.CategoryId, Category = p.Category!.Name
                }).ToListAsync();

            return new { total, page, pageSize, items };
        }

        [HttpGet("{id:int}")]
        public async Task<IActionResult> Get(int id)
        {
            var result = await _cache.GetOrCreateAsync($"products:detail:{id}", DetailTtl, async () =>
            {
                var p = await _db.Products.Include(x => x.Category).Include(x => x.Images)
                    .FirstOrDefaultAsync(x => x.Id == id && x.IsActive);
                if (p == null) return null;

                var avgRating = await _db.Reviews.Where(r => r.ProductId == id)
                    .Select(r => (double?)r.Rating).AverageAsync();

                return new
                {
                    p.Id, p.Sku, p.Name, p.Description, p.Usage, p.Ingredients, p.Price, p.Stock,
                    p.ImageUrl, p.CategoryId, Category = p.Category!.Name,
                    Images = p.Images.OrderBy(i => i.SortOrder).Select(i => i.Url),
                    AverageRating = avgRating
                };
            });

            if (result == null) return NotFound();
            return Ok(result);
        }

        [HttpGet("categories")]
        public Task<object> Categories() =>
            _cache.GetOrCreateAsync("categories:tree", CategoryTtl, async () =>
                (object)await _db.Categories.OrderBy(c => c.Name)
                    .Select(c => new { c.Id, c.Name, c.Slug, c.Description, c.ParentId })
                    .ToListAsync());

        // Reviews for a product (public).
        [HttpGet("{id:int}/reviews")]
        public async Task<IActionResult> GetReviews(int id) =>
            Ok(await _db.Reviews.Where(r => r.ProductId == id)
                .Include(r => r.User)
                .OrderByDescending(r => r.Id)
                .Select(r => new { r.Id, r.Rating, r.Comment, r.CreatedAt, ReviewerName = r.User!.FullName })
                .ToListAsync());

        // ---------- Admin: manage products and inventory ----------
        [Authorize(Roles = "Admin")]
        [HttpGet("admin/all")]
        public async Task<IActionResult> AdminAll() =>
            Ok(await _db.Products.Include(p => p.Category).OrderByDescending(p => p.Id)
                .Select(p => new
                {
                    p.Id, p.Sku, p.Name, p.Description, p.Usage, p.Ingredients, p.Price, p.Stock,
                    p.ImageUrl, p.CategoryId, p.IsActive, p.Version, Category = p.Category!.Name
                }).ToListAsync());

        [Authorize(Roles = "Admin")]
        [HttpPost]
        public async Task<IActionResult> Create([FromBody] ProductUpsert req)
        {
            var error = Validate(req);
            if (error != null) return BadRequest(new { message = error });
            if (!await _db.Categories.AnyAsync(c => c.Id == req.CategoryId))
                return BadRequest(new { message = "Invalid category." });
            if (await _db.Products.AnyAsync(p => p.Sku == req.Sku))
                return Conflict(new { message = "SKU already exists." });

            var p = new Product { Sku = req.Sku.Trim(), Name = req.Name.Trim() };
            Apply(p, req);
            _db.Products.Add(p);
            _db.AuditLogs.Add(new AuditLog { Action = "Product.Created", Details = req.Sku });
            await _db.SaveChangesAsync();

            // Clear related cache entries.
            InvalidateCatalogCache();

            return CreatedAtAction(nameof(Get), new { id = p.Id }, new { p.Id });
        }

        [Authorize(Roles = "Admin")]
        [HttpPut("{id:int}")]
        public async Task<IActionResult> Update(int id, [FromBody] ProductUpsert req)
        {
            // issue
            var error = Validate(req);
            if (error != null) return BadRequest(new { message = error });
            var p = await _db.Products.FindAsync(id);
            if (p == null) return NotFound();
            if (!await _db.Categories.AnyAsync(c => c.Id == req.CategoryId))
                return BadRequest(new { message = "Invalid category." });
            if (await _db.Products.AnyAsync(x => x.Sku == req.Sku && x.Id != id))
                return Conflict(new { message = "SKU already exists." });

            p.Sku = req.Sku.Trim();
            p.Name = req.Name.Trim();
            // issue: Apply(p, req) writes p.Stock = r.Stock from the form the admin loaded earlier.
            // Any sales since then are erased, which can cause overselling.
            Apply(p, req);
            // issue: understand version number usage. The Version property is incremented here, but not checked against the request.
            p.Version++;
            p.UpdatedAt = DateTime.UtcNow;
            _db.AuditLogs.Add(new AuditLog { Action = "Product.Updated", Details = $"Id={id}" });

            try
            {
                await _db.SaveChangesAsync();
            }
            catch (DbUpdateConcurrencyException)
            {
                // Stock changed during this edit (e.g. a checkout). Reject instead of overwriting.
                return Conflict(new { message = "This product was modified by another operation. Please reload and try again." });
            }

            InvalidateCatalogCache();
            return NoContent();
        }

        [Authorize(Roles = "Admin")]
        [HttpDelete("{id:int}")]
        public async Task<IActionResult> Delete(int id)
        {
            var p = await _db.Products.FindAsync(id);
            if (p == null) return NotFound();
            // Soft delete so past orders keep their references.
            p.IsActive = false;
            _db.AuditLogs.Add(new AuditLog { Action = "Product.Deactivated", Details = $"Id={id}" });
            await _db.SaveChangesAsync();
            InvalidateCatalogCache();
            return NoContent();
        }

        // Adjust stock directly and record it in the inventory history.
        [Authorize(Roles = "Admin")]
        [HttpPost("{id:int}/inventory-adjust")]
        public async Task<IActionResult> AdjustInventory(int id, [FromBody] int qtyChange)
        {
            var p = await _db.Products.FindAsync(id);
            if (p == null) return NotFound();
            if (p.Stock + qtyChange < 0) return BadRequest(new { message = "Resulting stock cannot be negative." });

            p.Stock += qtyChange;
            p.Version++;
            _db.InventoryTransactions.Add(new InventoryTransaction
            {
                ProductId = id,
                QtyChange = qtyChange,
                Reason = "Adjustment"
            });
            _db.AuditLogs.Add(new AuditLog { Action = "Inventory.Adjusted", Details = $"Id={id},Change={qtyChange}" });
            await _db.SaveChangesAsync();
            InvalidateCatalogCache();
            return Ok(new { p.Id, p.Stock });
        }

        // ---------- Admin: categories ----------
        [Authorize(Roles = "Admin")]
        [HttpPost("categories")]
        public async Task<IActionResult> CreateCategory([FromBody] CategoryUpsert req)
        {
            if (string.IsNullOrWhiteSpace(req.Name) || string.IsNullOrWhiteSpace(req.Slug))
                return BadRequest(new { message = "Name and slug are required." });
            if (await _db.Categories.AnyAsync(c => c.Slug == req.Slug))
                return Conflict(new { message = "Slug already exists." });

            var c = new Category { Name = req.Name.Trim(), Slug = req.Slug.Trim(), Description = req.Description, ParentId = req.ParentId };
            _db.Categories.Add(c);
            await _db.SaveChangesAsync();
            InvalidateCatalogCache();
            return CreatedAtAction(nameof(Categories), new { id = c.Id });
        }

        [Authorize(Roles = "Admin")]
        [HttpPut("categories/{id:int}")]
        public async Task<IActionResult> UpdateCategory(int id, [FromBody] CategoryUpsert req)
        {
            var c = await _db.Categories.FindAsync(id);
            if (c == null) return NotFound();
            if (await _db.Categories.AnyAsync(x => x.Slug == req.Slug && x.Id != id))
                return Conflict(new { message = "Slug already exists." });

            c.Name = req.Name.Trim();
            c.Slug = req.Slug.Trim();
            c.Description = req.Description;
            c.ParentId = req.ParentId;
            await _db.SaveChangesAsync();
            InvalidateCatalogCache();
            return NoContent();
        }

        private void InvalidateCatalogCache()
        {
            _cache.RemoveByPrefix("products:list:");
            _cache.RemoveByPrefix("products:detail:");
            _cache.Remove("categories:tree");
        }

        private static string? Validate(ProductUpsert r)
        {
            if (string.IsNullOrWhiteSpace(r.Sku)) return "SKU is required.";
            if (string.IsNullOrWhiteSpace(r.Name)) return "Name is required.";
            if (r.Price < 0) return "Price cannot be negative.";
            if (r.Stock < 0) return "Stock cannot be negative.";
            return null;
        }

        private static void Apply(Product p, ProductUpsert r)
        {
            p.Description = r.Description ?? "";
            p.Usage = r.Usage;
            p.Ingredients = r.Ingredients;
            p.Price = r.Price;
            p.Stock = r.Stock;
            p.ImageUrl = r.ImageUrl;
            p.CategoryId = r.CategoryId;
            p.IsActive = r.IsActive;
        }
    }
}
