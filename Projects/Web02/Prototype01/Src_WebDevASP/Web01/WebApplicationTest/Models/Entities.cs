namespace WebApplicationTest.Models
{
    // ===================== Accounts =====================
    public class User
    {
        public int Id { get; set; }
        public required string Email { get; set; }
        public required string FullName { get; set; }
        public required string PasswordHash { get; set; }
        public string Role { get; set; } = "Customer"; // Customer | Admin
        public string? Phone { get; set; }

        // Account lockout after repeated failed logins.
        public int FailedLoginCount { get; set; } = 0;
        public DateTime? LockedUntil { get; set; }

        // Password reset token (simple flow, no real email).
        public string? PasswordResetToken { get; set; }
        public DateTime? PasswordResetTokenExpiresAt { get; set; }

        // Soft delete to keep order history.
        public bool IsActive { get; set; } = true;

        public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
        public DateTime? UpdatedAt { get; set; }

        public List<Address> Addresses { get; set; } = new();
    }

    // User addresses.
    public class Address
    {
        public int Id { get; set; }
        public int UserId { get; set; }
        public User? User { get; set; }
        public required string Line1{ get; set; }
        public string? Line2 { get; set; }
        public required string City { get; set; }
        public required string PostalCode { get; set; }
        public string Country { get; set; } = "India";
        public bool IsDefault { get; set; } = false;
        public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    }

    // ===================== Catalog =====================
    // Categories can be nested using ParentId.
    public class Category
    {
        public int Id { get; set; }
        public int? ParentId { get; set; }
        public Category? Parent { get; set; }
        public required string Name { get; set; }
        public required string Slug { get; set; }
        public string? Description { get; set; }
    }

    public class Product
    {
        public int Id { get; set; }

        // Sku is the unique product key.
        public required string Sku { get; set; }
        public required string Name { get; set; }
        public string Description { get; set; } = "";
        public string? Usage { get; set; }
        public string? Ingredients { get; set; }
        public decimal Price { get; set; }
        public int Stock { get; set; }
        public string? ImageUrl { get; set; }
        public bool IsActive { get; set; } = true;
        public int CategoryId { get; set; }
        public Category? Category { get; set; }

        // Version number, bumped on every write, to detect conflicting edits.
        // soumyajit: need to understand how to use this version number for concurrency control.
        public int Version { get; set; } = 0;

        public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
        public DateTime? UpdatedAt { get; set; }

        public List<ProductImage> Images { get; set; } = new();
    }

    public class ProductImage
    {
        public int Id { get; set; }
        public int ProductId { get; set; }
        public required string Url { get; set; }
        public int SortOrder { get; set; } = 0;
    }

    // ===================== Cart =====================
    public class CartItem
    {
        public int Id { get; set; }
        public int UserId { get; set; }
        public int ProductId { get; set; }
        public Product? Product { get; set; }
        public int Quantity { get; set; }
        public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
    }

    // ===================== Coupons =====================
    public class Coupon
    {
        public int Id { get; set; }
        public required string Code { get; set; }
        public decimal DiscountValue { get; set; } // flat amount
        public bool IsPercent { get; set; } = false; // if true, DiscountValue is a percentage
        public DateTime ValidFrom { get; set; } = DateTime.UtcNow;
        public DateTime ValidTo { get; set; } = DateTime.UtcNow.AddYears(1);
        public bool Reusable { get; set; } = false; // single-use unless reusable
        public bool IsActive { get; set; } = true;
    }

    public class CouponRedemption
    {
        public int Id { get; set; }
        public int CouponId { get; set; }
        public int UserId { get; set; }
        public int OrderId { get; set; }
        public DateTime RedeemedAt { get; set; } = DateTime.UtcNow;
    }

    // ===================== Orders =====================
    // Order lifecycle:
    //   PendingPayment -> Confirmed -> Packed -> Shipped -> Delivered
    //   PendingPayment | Confirmed | Packed -> Cancelled   (not after Shipped)
    //   Delivered -> Refunded
    public class Order
    {
        public int Id { get; set; }

        // Externally-safe idempotency anchor for payment authorization.
        public Guid OrderGuid { get; set; } = Guid.NewGuid();

        public int UserId { get; set; }
        public User? User { get; set; }

        public int? AddressId { get; set; }
        public Address? Address { get; set; }

        public int? CouponId { get; set; }
        public Coupon? Coupon { get; set; }

        public string Status { get; set; } = "PendingPayment";
        public string PaymentMethod { get; set; } = "COD";

        // Order-level totals (item prices are stored on OrderItem).
        public decimal Subtotal { get; set; }
        public decimal Tax { get; set; }
        public decimal ShippingFee { get; set; }
        public decimal DiscountAmount { get; set; }
        public decimal Total { get; set; }

        public required string ShipName { get; set; }
        public required string ShipPhone { get; set; }
        public required string ShipAddress { get; set; }
        public required string ShipPincode { get; set; }

        public string? TrackingNumber { get; set; }

        public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
        public DateTime? UpdatedAt { get; set; }

        // Unpaid orders are cancelled after this time (15 minutes).
        public DateTime? PendingPaymentExpiresAt { get; set; }

        public List<OrderItem> Items { get; set; } = new();
    }

    public class OrderItem
    {
        public int Id { get; set; }
        public int OrderId { get; set; }
        public int ProductId { get; set; }
        public required string ProductName { get; set; }
        public decimal UnitPrice { get; set; } // price at time of order
        public int Quantity { get; set; }
    }

    // Shipment tracking.
    public class Shipment
    {
        public int Id { get; set; }
        public int OrderId { get; set; }
        public string? Carrier { get; set; }
        public string? TrackingNumber { get; set; }
        public string Status { get; set; } = "Preparing"; // Preparing, Shipped, Delivered
        public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    }

    // Refunds.
    public class Refund
    {
        public int Id { get; set; }
        public int PaymentId { get; set; }
        public decimal Amount { get; set; }
        public string Status { get; set; } = "Pending"; // Pending, Completed, Failed
        public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    }

    // Idempotent payment record keyed by a unique IdempotencyKey (the OrderGuid).
    public class Payment
    {
        public int Id { get; set; }
        public int OrderId { get; set; }
        public Order? Order { get; set; }

        public required string IdempotencyKey { get; set; }
        public required string TransactionRef { get; set; }
        public string Provider { get; set; } = "MockGateway";
        public string Status { get; set; } = "Authorized"; // Authorized, Captured, Failed, Refunded
        public decimal Amount { get; set; }
        public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    }

    // Transactional outbox (order-created / email events) written inside the
    // SAME DB transaction as the business change for at-least-once delivery.
    public class OutboxMessage
    {
        public int Id { get; set; }
        public required string Type { get; set; }
        public required string Payload { get; set; }
        public bool Processed { get; set; } = false;
        public int Attempts { get; set; } = 0;
        public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    }

    // Stock changes history.
    public class InventoryTransaction
    {
        public int Id { get; set; }
        public int ProductId { get; set; }
        public int QtyChange { get; set; }
        public required string Reason { get; set; } // Purchase, Return, Adjustment, Cancellation, Shipment
        public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    }

    // ===================== Reviews & Wishlist =====================
    public class Review
    {
        public int Id { get; set; }
        public int UserId { get; set; }
        public User? User { get; set; }
        public int ProductId { get; set; }
        public int Rating { get; set; } // 1..5
        public string? Comment { get; set; }
        public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    }

    public class WishlistItem
    {
        public int Id { get; set; }
        public int UserId { get; set; }
        public int ProductId { get; set; }
        public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    }

    // ===================== Audit =====================
    public class AuditLog
    {
        public int Id { get; set; }
        public int? UserId { get; set; }
        public required string Action { get; set; } // e.g. "Order.StatusChanged", "Product.Updated"
        public string? Details { get; set; }
        public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    }

    // ---- DTOs ----
    public record RegisterRequest(string Email, string FullName, string Password, string? Phone);
    public record LoginRequest(string Email, string Password);
    public record ForgotPasswordRequest(string Email);
    public record ResetPasswordRequest(string Email, string Token, string NewPassword);
    public record UpdateProfileRequest(string FullName, string? Phone);
    public record ChangePasswordRequest(string CurrentPassword, string NewPassword);

    public record AddressUpsert(string Line1, string? Line2, string City, string PostalCode, string Country, bool IsDefault);

    public record AddCartRequest(int ProductId, int Quantity);
    public record CheckoutRequest(int? AddressId, string Name, string Phone, string Address, string Pincode,
        string PaymentMethod, string? CouponCode);

    public record ProductUpsert(string Sku, string Name, string Description, string? Usage, string? Ingredients,
        decimal Price, int Stock, string? ImageUrl, int CategoryId, bool IsActive);
    public record CategoryUpsert(string Name, string Slug, string? Description, int? ParentId);
    public record StatusRequest(string Status);
    public record ShipRequest(string? Carrier, string? TrackingNumber);

    public record PayRequest(int OrderId, string IdempotencyKey);

    public record ReviewRequest(int ProductId, int Rating, string? Comment);
    public record WishlistRequest(int ProductId);

    public record CouponUpsert(string Code, decimal DiscountValue, bool IsPercent, DateTime ValidFrom,
        DateTime ValidTo, bool Reusable, bool IsActive);

    public record UserRoleRequest(string Role);
}
