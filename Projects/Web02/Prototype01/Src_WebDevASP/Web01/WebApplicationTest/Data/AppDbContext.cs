using Microsoft.EntityFrameworkCore;
using WebApplicationTest.Models;
using WebApplicationTest.Services;

namespace WebApplicationTest.Data
{
    public class AppDbContext : DbContext
    {
        public AppDbContext(DbContextOptions<AppDbContext> options) : base(options) { }

        public DbSet<User> Users => Set<User>();
        public DbSet<Address> Addresses => Set<Address>();
        public DbSet<Category> Categories => Set<Category>();
        public DbSet<Product> Products => Set<Product>();
        public DbSet<ProductImage> ProductImages => Set<ProductImage>();
        public DbSet<CartItem> CartItems => Set<CartItem>();
        public DbSet<Coupon> Coupons => Set<Coupon>();
        public DbSet<CouponRedemption> CouponRedemptions => Set<CouponRedemption>();
        public DbSet<Order> Orders => Set<Order>();
        public DbSet<OrderItem> OrderItems => Set<OrderItem>();
        public DbSet<Shipment> Shipments => Set<Shipment>();
        public DbSet<Refund> Refunds => Set<Refund>();
        public DbSet<Payment> Payments => Set<Payment>();
        public DbSet<OutboxMessage> OutboxMessages => Set<OutboxMessage>();
        public DbSet<InventoryTransaction> InventoryTransactions => Set<InventoryTransaction>();
        public DbSet<Review> Reviews => Set<Review>();
        public DbSet<WishlistItem> WishlistItems => Set<WishlistItem>();
        public DbSet<AuditLog> AuditLogs => Set<AuditLog>();

        // minor issue: change the name from b to a meaningful name like modelBuilder for clarity
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            // ---- Unique email ----
            modelBuilder.Entity<User>().HasIndex(u => u.Email).IsUnique();

            // ---- Catalog ----
            modelBuilder.Entity<Category>().HasIndex(c => c.Slug).IsUnique();
            modelBuilder.Entity<Category>()
                .HasOne(c => c.Parent)
                .WithMany()
                .HasForeignKey(c => c.ParentId)
                .OnDelete(DeleteBehavior.Restrict);

            modelBuilder.Entity<Product>().HasIndex(p => p.Sku).IsUnique();
            modelBuilder.Entity<Product>().Property(p => p.Price).HasColumnType("decimal(18,2)");
            // Index for catalog browsing: CategoryId + IsActive + Price.
            modelBuilder.Entity<Product>().HasIndex(p => new { p.CategoryId, p.IsActive, p.Price });

            // ---- Cart: unique (UserId, ProductId) to prevent duplicate rows on concurrent adds ----
            modelBuilder.Entity<CartItem>().HasIndex(c => new { c.UserId, c.ProductId }).IsUnique();

            // ---- Coupons ----
            modelBuilder.Entity<Coupon>().HasIndex(c => c.Code).IsUnique();
            modelBuilder.Entity<Coupon>().Property(c => c.DiscountValue).HasColumnType("decimal(18,2)");

            // A coupon can be used once per customer unless Reusable=true; enforced at
            // the application layer (OrdersController) by checking for an existing
            // CouponRedemption row, plus this unique index as a hard guarantee.
            // issue06 : CouponRedemption unique index blocks Reusable coupons from
            // being used more than once
            // AppDbContext creates a hard unique index on (CouponId, UserId) for CouponRedemption,
            // even though Coupon has a Reusable flag (Entities.cs:111).
            // If a user tries to reuse a Reusable=true coupon, checkout throws a DbUpdateException
            // (500).
            /*The problem HasIndex(r => new { r.CouponId, r.UserId }).IsUnique() allows only one 
             * redemption row per coupon and user, for every coupon. That causes two bugs:
             * Reusable coupons fail on second use. Coupon.Reusable = true means a customer can 
             * use it many times. But the second checkout inserts a second row for the 
             * same coupon and user, the database rejects it, and the customer gets a 500 error. 
             * This happens at the last step, after stock has already been reserved
             * One-time coupons are lost when an order fails. A redemption row is never removed 
             * when an order is cancelled, expires unpaid, or is refunded. 
             * The customer paid nothing but can never use the coupon again. 
             * In the shipped shop.db, both redemptions belong to orders that ended up Refunded.*/
            modelBuilder.Entity<CouponRedemption>().HasIndex(r => new { r.CouponId, r.UserId }).IsUnique();

            // ---- Orders ----
            modelBuilder.Entity<Order>().Property(o => o.Subtotal).HasColumnType("decimal(18,2)");
            modelBuilder.Entity<Order>().Property(o => o.Tax).HasColumnType("decimal(18,2)");
            modelBuilder.Entity<Order>().Property(o => o.ShippingFee).HasColumnType("decimal(18,2)");
            modelBuilder.Entity<Order>().Property(o => o.DiscountAmount).HasColumnType("decimal(18,2)");
            modelBuilder.Entity<Order>().Property(o => o.Total).HasColumnType("decimal(18,2)");
            modelBuilder.Entity<Order>().HasIndex(o => o.OrderGuid).IsUnique();
            // Index for order history lookups.
            modelBuilder.Entity<Order>().HasIndex(o => new { o.UserId, o.CreatedAt });
            modelBuilder.Entity<OrderItem>().Property(o => o.UnitPrice).HasColumnType("decimal(18,2)");
            modelBuilder.Entity<OrderItem>().HasIndex(i => i.OrderId);

            // Unique key so a retried payment cannot create a second Payment row.
            modelBuilder.Entity<Payment>().HasIndex(p => p.IdempotencyKey).IsUnique();
            modelBuilder.Entity<Payment>().Property(p => p.Amount).HasColumnType("decimal(18,2)");
            modelBuilder.Entity<Refund>().Property(r => r.Amount).HasColumnType("decimal(18,2)");

            // ---- Reviews (one per user per product) ----
            modelBuilder.Entity<Review>().HasIndex(r => new { r.UserId, r.ProductId }).IsUnique();

            // ---- Wishlist: no duplicate product per user ----
            modelBuilder.Entity<WishlistItem>().HasIndex(w => new { w.UserId, w.ProductId }).IsUnique();
        }
    }

    public static class DbSeeder
    {
        // EF Core Migrations replace EnsureCreated(). A database created earlier
        // by EnsureCreated() has tables but no __EFMigrationsHistory, so we record
        // InitialCreate as already applied (baseline) instead of re-creating tables.
        private static void MigrateOrBaseline(AppDbContext db)
        {
            // issue 08: MigrateOrBaseline uses raw SQL check for SQLite 'Users' table only
            // MigrateOrBaseline runs SELECT COUNT(*) FROM sqlite_master WHERE name='Users'
            // and hardcodes migration ID '20261206120052_InitialCreate'.
            // This is brittle if switching providers (SQL Server/PostgreSQL) or renaming tables.
            // If the database has other tables but not 'Users', it will try to
            // create the migrations history table and insert a baseline migration,
            // which may fail if other tables already exist.
            var hasHistory = db.Database.GetAppliedMigrations().Any();
            var legacyTables = db.Database
                .SqlQuery<int>($"SELECT COUNT(*) AS Value FROM sqlite_master WHERE type='table' AND name='Users'")
                .AsEnumerable().First() > 0;

            if (!hasHistory && legacyTables)
            {
                db.Database.ExecuteSqlRaw(
                    "CREATE TABLE IF NOT EXISTS \"__EFMigrationsHistory\" (" +
                    "\"MigrationId\" TEXT NOT NULL CONSTRAINT \"PK___EFMigrationsHistory\" PRIMARY KEY, " +
                    "\"ProductVersion\" TEXT NOT NULL);");
                db.Database.ExecuteSqlRaw(
                    "INSERT INTO \"__EFMigrationsHistory\" (\"MigrationId\", \"ProductVersion\") " +
                    "VALUES ('20261206120052_InitialCreate', '9.0.0');");
            }

            db.Database.Migrate();
        }

        // NOTE: Products below are SAMPLE placeholders. Replace names, prices,
        // descriptions and images with the real catalogue before going live.
        public static void Seed(AppDbContext db)
        {
            MigrateOrBaseline(db);

            if (!db.Users.Any())
            {
                // issue07: The admin password is hardcoded in the source code.
                // This is a security risk. It should be generated randomly and printed
                // to the console or logged, or set via an environment variable.
                db.Users.Add(new User
                {
                    Email = "admin@shop.local",
                    FullName = "Store Admin",
                    PasswordHash = PasswordHasher.Hash("Admin@123"),
                    Role = "Admin"
                });
            }

            if (!db.Categories.Any())
            {
                var cats = new[]
                {
                    new Category { Name = "Herbal Juices & Drinks", Slug = "herbal-juices-drinks", Description = "Plant-based wellness drinks" },
                    new Category { Name = "Herbal Powders", Slug = "herbal-powders", Description = "Traditional powders for daily wellness" },
                    new Category { Name = "Oils & Topicals", Slug = "oils-topicals", Description = "Cold-pressed oils and natural topicals" },
                    new Category { Name = "Books & Guides", Slug = "books-guides", Description = "Naturopathy lifestyle guides" },
                };
                db.Categories.AddRange(cats);
                db.SaveChanges();

                int C(string n) => cats.First(c => c.Name == n).Id;

                db.Products.AddRange(
                    new Product { Sku = "JUICE-GRN-500", Name = "Green Detox Juice (500 ml)", Description = "A blend of leafy greens and herbs inspired by naturopathic daily routines.", Usage = "Take on an empty stomach in the morning.", Ingredients = "Wheatgrass, mint, amla, cucumber", Price = 249, Stock = 100, CategoryId = C("Herbal Juices & Drinks"), ImageUrl = "/img/juice.svg" },
                    new Product { Sku = "PWD-TRIPHALA-200", Name = "Triphala Powder (200 g)", Description = "Traditional three-fruit herbal powder.", Usage = "1 tsp with warm water at night.", Ingredients = "Amla, Haritaki, Bibhitaki", Price = 199, Stock = 150, CategoryId = C("Herbal Powders"), ImageUrl = "/img/powder.svg" },
                    new Product { Sku = "PWD-MORINGA-250", Name = "Moringa Leaf Powder (250 g)", Description = "Shade-dried moringa leaf powder.", Usage = "1 tsp in water or smoothies.", Ingredients = "100% moringa leaf", Price = 299, Stock = 120, CategoryId = C("Herbal Powders"), ImageUrl = "/img/powder.svg" },
                    new Product { Sku = "OIL-COCONUT-500", Name = "Cold-Pressed Coconut Oil (500 ml)", Description = "Wood-pressed virgin coconut oil.", Usage = "Cooking and external use.", Ingredients = "Coconut", Price = 449, Stock = 80, CategoryId = C("Oils & Topicals"), ImageUrl = "/img/oil.svg" },
                    new Product { Sku = "OIL-MASSAGE-100", Name = "Herbal Massage Oil (100 ml)", Description = "Herb-infused oil for traditional massage.", Usage = "Warm slightly and massage.", Ingredients = "Sesame oil, herbs", Price = 349, Stock = 60, CategoryId = C("Oils & Topicals"), ImageUrl = "/img/oil.svg" },
                    new Product { Sku = "BOOK-NATLIVING-01", Name = "Natural Living Guide", Description = "A practical guide to naturopathic lifestyle and diet.", Price = 299, Stock = 200, CategoryId = C("Books & Guides"), ImageUrl = "/img/book.svg" }
                );
            }

            if (!db.Coupons.Any())
            {
                db.Coupons.Add(new Coupon
                {
                    Code = "WELCOME10",
                    DiscountValue = 10,
                    IsPercent = true,
                    Reusable = false,
                    ValidFrom = DateTime.UtcNow.AddDays(-1),
                    ValidTo = DateTime.UtcNow.AddYears(1)
                });
            }

            db.SaveChanges();
        }
    }
}
