using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using WebApplicationTest.Data;
using WebApplicationTest.Models;
using WebApplicationTest.Services;

namespace WebApplicationTest.Controllers
{
    // Checkout, payment, order history, cancel, and admin order processing.
    // Order lifecycle:
    //   PendingPayment -> Confirmed -> Packed -> Shipped -> Delivered
    //   PendingPayment | Confirmed | Packed -> Cancelled   (not after Shipped)
    //   Delivered -> Refunded
    [ApiController]
    [Authorize]
    [Route("api/v1/[controller]")] //issue: The legacy api/[controller] alias doubles every route and is still the only one the UI calls
    [Route("api/[controller]")] // legacy unversioned alias, remove after clients migrate to /api/v1
    public class OrdersController : ControllerBase
    {
        // issue: Statuses and payment methods are magic strings repeated across files. Use enums or constants
        private static readonly string[] ValidStatuses =
            { "PendingPayment", "Confirmed", "Packed", "Shipped", "Delivered", "Cancelled", "Refunded" };
        private static readonly string[] ValidPayments = { "COD", "ONLINE" };
        private static readonly TimeSpan PaymentWindow = TimeSpan.FromMinutes(15);
        // issue: ax (5% flat) and shipping (free) are hard-coded. Move them to configuration
        private const decimal TaxRate = 0.05m; // 5% simplified tax for demo purposes
        private const decimal ShippingFlat = 0m; // free shipping for demo purposes

        // issue: The OrderController API depends directly upon the concrete AppDbContext and PaymentGatewayService. This makes it hard to unit test the controller in isolation.
        // Use interfaces and dependency injection to allow mocking these dependencies in tests.
        // Before:  Controller ──► AppDbContext, PaymentGatewayService
        // After:   Controller ──► IOrderService ──► AppDbContext, IPaymentGateway
        // improvoment in testability, maintainability and robustness
        private readonly AppDbContext _db;
        private readonly PaymentGatewayService _gateway;
        public OrdersController(AppDbContext db, PaymentGatewayService gateway)
        {
            _db = db;
            _gateway = gateway;
        }
        // issue: The ! only silences the compiler. If the claim is missing, FindFirstValue returns null and int.Parse(null) throws an ArgumentNullException. If the value is not a number, it throws a FormatException. Either one reaches the global handler and the client gets a 500, when the correct answer is 401.
        private int UserId => int.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!);

        // ---------------------------------------------------------------
        // Checkout and place order.
        // In one short transaction: reduce stock, create the order and items,
        // and write an outbox message. If any item is out of stock, everything
        // is rolled back and the caller gets 409 Conflict.
        // ---------------------------------------------------------------
        [HttpPost("checkout")]
        public async Task<IActionResult> Checkout([FromBody] CheckoutRequest req)
        {
            // issue: Only checks for blank values. There is no format or length check on phone or pincode.
            if (string.IsNullOrWhiteSpace(req.Name) || string.IsNullOrWhiteSpace(req.Phone) ||
                string.IsNullOrWhiteSpace(req.Address) || string.IsNullOrWhiteSpace(req.Pincode))
                return BadRequest(new { message = "Name, phone, address and pincode are required." });

            
            var payment = (req.PaymentMethod ?? "COD").ToUpperInvariant();

            if (!ValidPayments.Contains(payment))
                return BadRequest(new { message = "Invalid payment method." });

            // issue: use private function and divide the large function. One method does validation, cart loading, pricing, coupons, stock, order creation and outbox.
            // Cart must not be empty.

            var cart = await _db.CartItems.Where(c => c.UserId == UserId)
                .Include(c => c.Product).ToListAsync();
            if (cart.Count == 0) return BadRequest(new { message = "Your cart is empty." });

            // Sort by ProductId to avoid deadlocks between concurrent checkouts.
            cart = cart.OrderBy(c => c.ProductId).ToList();

            // Recalculate prices and apply the coupon before the transaction.
            decimal subtotal = cart.Sum(c => c.Product!.Price * c.Quantity);
            decimal discount = 0;
            Coupon? coupon = null;

            if (!string.IsNullOrWhiteSpace(req.CouponCode))
            {
                // issue: in the CreateCoupon coupons are always stored in uppervalue if the admin gives lower event
                // so lower value coupon code can give problem here
                coupon = await _db.Coupons.FirstOrDefaultAsync(c => c.Code == req.CouponCode && c.IsActive);
                if (coupon == null || coupon.ValidFrom > DateTime.UtcNow || coupon.ValidTo < DateTime.UtcNow)
                {
                    // Coupon is invalid or expired.
                    return BadRequest(new { message = "Coupon is invalid or expired." });
                }
                // A coupon can be used once per customer unless it is reusable.
                if (!coupon.Reusable &&
                    await _db.CouponRedemptions.AnyAsync(r => r.CouponId == coupon.Id && r.UserId == UserId))
                {
                    return BadRequest(new { message = "You have already used this coupon." });
                }
                discount = coupon.IsPercent ? subtotal * coupon.DiscountValue / 100m : coupon.DiscountValue;
                discount = Math.Min(discount, subtotal);
            }

            var tax = Math.Round((subtotal - discount) * TaxRate, 2);
            var total = subtotal - discount + tax + ShippingFlat;

            await using var tx = await _db.Database.BeginTransactionAsync();
            // issuer: every order is created with
            /* Status = "PendingPayment",
                PendingPaymentExpiresAt = DateTime.UtcNow.Add(PaymentWindow)   // 15 minutes
             So after 15 mins
            The flow then splits by payment method:

            ONLINE: checkout.html calls /orders/pay right after checkout, and Pay moves the order to Confirmed and clears the expiry.
            COD: checkout.html only calls /orders/pay when the method is ONLINE, so nothing ever moves a COD order out of PendingPayment.
             */
            try
            {
                var order = new Order
                {
                    UserId = UserId,
                    AddressId = req.AddressId,
                    CouponId = coupon?.Id,
                    PaymentMethod = payment,
                    Status = "PendingPayment",
                    Subtotal = subtotal,
                    DiscountAmount = discount,
                    Tax = tax,
                    ShippingFee = ShippingFlat,
                    Total = total,
                    ShipName = req.Name.Trim(),
                    ShipPhone = req.Phone.Trim(),
                    ShipAddress = req.Address.Trim(),
                    ShipPincode = req.Pincode.Trim(),
                    PendingPaymentExpiresAt = DateTime.UtcNow.Add(PaymentWindow)
                };

                // issue: too much business logic in the boundary class. 
                foreach (var c in cart)
                {
                    var p = c.Product!;
                    // Cannot order inactive products.
                    if (!p.IsActive)
                    {
                        await tx.RollbackAsync();
                        return Conflict(new { message = $"'{p.Name}' is no longer available." });
                    }

                    // Single UPDATE that only succeeds if enough stock remains.
                    var rows = await _db.Products
                        .Where(x => x.Id == p.Id && x.IsActive && x.Stock >= c.Quantity)
                        .ExecuteUpdateAsync(s => s
                            .SetProperty(x => x.Stock, x => x.Stock - c.Quantity)
                            .SetProperty(x => x.Version, x => x.Version + 1));

                    if (rows == 0)
                    {
                        // Not enough stock: roll back.
                        await tx.RollbackAsync();
                        return Conflict(new { message = $"'{p.Name}' just went out of stock. Please update your cart." });
                    }

                    _db.InventoryTransactions.Add(new InventoryTransaction
                    {
                        ProductId = p.Id,
                        QtyChange = -c.Quantity,
                        Reason = "Purchase"
                    });

                    order.Items.Add(new OrderItem
                    {
                        ProductId = p.Id,
                        ProductName = p.Name,
                        UnitPrice = p.Price, // price at order time
                        Quantity = c.Quantity
                    });
                }

                // issue: Order.Id is an auto-increment column.The database assigns it during SaveChangesAsync
                // order id is 0 here
                _db.Orders.Add(order);
                _db.CartItems.RemoveRange(cart);

                // order is is still 0 here
                /*** CouponRedemptions.OrderId is 0 for every redemption. In your shop.db, both rows have OrderId = 0. 
                 *** You cannot tell which order used a coupon, and you cannot release a coupon when 
                 *** that order is cancelled (the fix for ORD-10 needs this link).*/

                if (coupon != null)
                    _db.CouponRedemptions.Add(new CouponRedemption { CouponId = coupon.Id, UserId = UserId, OrderId = order.Id });

                // Outbox message is saved in the same transaction as the order.
                _db.OutboxMessages.Add(new OutboxMessage
                {
                    Type = "OrderCreated",
                    Payload = $"{{\"orderId\":{order.Id},\"guid\":\"{order.OrderGuid}\"}}"
                });

                // db assigns order id  = n (say)
                await _db.SaveChangesAsync();
                await tx.CommitAsync();

                return Ok(new { order.Id, order.OrderGuid, order.Subtotal, order.DiscountAmount, order.Tax, order.Total, order.Status });
            }
            catch
            {
                await tx.RollbackAsync();
                throw;
            }
        }

        // ---------------------------------------------------------------
        // Make payment. The gateway is called with no DB transaction open.
        // A unique index on Payment.IdempotencyKey means a retry with the same
        // key returns the existing payment instead of charging twice.
        // ---------------------------------------------------------------
        [HttpPost("pay")]
        public async Task<IActionResult> Pay([FromBody] PayRequest req)
        {
            var order = await _db.Orders.Include(o => o.Items)
                .FirstOrDefaultAsync(o => o.Id == req.OrderId && o.UserId == UserId);
            if (order == null) return NotFound(new { message = "Order not found." });

            if (order.Status != "PendingPayment")
            {
                var existing = await _db.Payments.FirstOrDefaultAsync(p => p.OrderId == order.Id);
                return Ok(new { order.Id, order.Status, TransactionRef = existing?.TransactionRef });
            }

            // Payment window has expired.
            if (order.PendingPaymentExpiresAt.HasValue && order.PendingPaymentExpiresAt < DateTime.UtcNow)
                return Conflict(new { message = "Payment window expired. Please re-checkout." });

            // 1) Call the external gateway with no DB transaction open.
            var authResult = await _gateway.AuthorizeAsync(req.IdempotencyKey, order.Total);

            // 2) Persist the payment attempt idempotently.
            Payment payment;
            try
            {
                payment = new Payment
                {
                    OrderId = order.Id,
                    IdempotencyKey = req.IdempotencyKey,
                    TransactionRef = authResult.TransactionRef,
                    Status = authResult.Success ? "Authorized" : "Failed",
                    Amount = order.Total
                };
                _db.Payments.Add(payment);
                await _db.SaveChangesAsync();
            }
            catch (DbUpdateException)
            {
                // Duplicate key: return the existing payment.
                payment = await _db.Payments.FirstAsync(p => p.IdempotencyKey == req.IdempotencyKey);
                return Ok(new { order.Id, order.Status, TransactionRef = payment.TransactionRef });
            }

            // Declined: client can retry or pick another method.
            if (!authResult.Success)
                return BadRequest(new { message = "Payment authorization failed." });

            // Confirm the order in a short transaction. The Status check stops a
            // payment from reviving an order that was already cancelled.
            await using var tx = await _db.Database.BeginTransactionAsync();
            var rows = await _db.Orders.Where(o => o.Id == order.Id && o.Status == "PendingPayment")
                .ExecuteUpdateAsync(s => s
                    .SetProperty(o => o.Status, "Confirmed")
                    .SetProperty(o => o.PendingPaymentExpiresAt, (DateTime?)null)
                    .SetProperty(o => o.UpdatedAt, DateTime.UtcNow));

            if (rows == 0)
            {
                await tx.RollbackAsync();
                return Conflict(new { message = "Order is no longer pending payment (it may have expired)." });
            }

            _db.OutboxMessages.Add(new OutboxMessage
            {
                Type = "SendConfirmationEmail",
                Payload = $"{{\"orderId\":{order.Id}}}"
            });
            await _db.SaveChangesAsync();
            await tx.CommitAsync();

            return Ok(new { order.Id, Status = "Confirmed", TransactionRef = payment.TransactionRef });
        }

        // Order history.
        [HttpGet]
        public async Task<IActionResult> Mine() =>
            Ok(await _db.Orders.Where(o => o.UserId == UserId)
                .OrderByDescending(o => o.Id)
                .Select(o => new
                {
                    o.Id, o.OrderGuid, o.Status, o.Subtotal, o.DiscountAmount, o.Tax, o.ShippingFee, o.Total,
                    o.PaymentMethod, o.CreatedAt, o.PendingPaymentExpiresAt, o.TrackingNumber,
                    Items = o.Items.Select(i => new { i.ProductId, i.ProductName, i.Quantity, i.UnitPrice })
                }).ToListAsync());

        [HttpGet("{id:int}")]
        public async Task<IActionResult> Get(int id)
        {
            var isAdmin = User.IsInRole("Admin");
            // Customers can only see their own orders.
            var o = await _db.Orders.Include(x => x.Items)
                .FirstOrDefaultAsync(x => x.Id == id && (isAdmin || x.UserId == UserId));
            if (o == null) return NotFound();
            return Ok(o);
        }

        // Cancel order (customer). Not allowed after Shipped.
        [HttpPost("{id:int}/cancel")]
        public async Task<IActionResult> Cancel(int id)
        {
            var o = await _db.Orders.Include(x => x.Items)
                .FirstOrDefaultAsync(x => x.Id == id && x.UserId == UserId);
            if (o == null) return NotFound();

            // The WHERE clause ensures cancel and ship cannot both succeed.
            var rows = await _db.Orders
                .Where(x => x.Id == id && new[] { "PendingPayment", "Confirmed", "Packed" }.Contains(x.Status))
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.Status, "Cancelled")
                                          .SetProperty(x => x.PendingPaymentExpiresAt, (DateTime?)null)
                                          .SetProperty(x => x.UpdatedAt, DateTime.UtcNow));

            if (rows == 0)
                return Conflict(new { message = "Order can no longer be cancelled (it may already be shipped)." });

            await RestockAsync(o, "Cancellation");

            // Refund if already paid.
            var payment = await _db.Payments.FirstOrDefaultAsync(p => p.OrderId == id && p.Status == "Authorized");
            if (payment != null)
            {
                payment.Status = "Refunded";
                _db.Refunds.Add(new Refund { PaymentId = payment.Id, Amount = payment.Amount, Status = "Completed" });
            }

            _db.AuditLogs.Add(new AuditLog { UserId = UserId, Action = "Order.Cancelled", Details = $"OrderId={id}" });
            await _db.SaveChangesAsync();
            return NoContent();
        }

        // ---------- Reviews (only buyers who received the product) ----------
        [HttpPost("reviews")]
        public async Task<IActionResult> AddReview([FromBody] ReviewRequest req)
        {
            if (req.Rating < 1 || req.Rating > 5)
                return BadRequest(new { message = "Rating must be between 1 and 5." });

            // Verify the product was purchased and delivered.
            var purchased = await _db.Orders.Where(o => o.UserId == UserId && o.Status == "Delivered")
                .SelectMany(o => o.Items)
                .AnyAsync(i => i.ProductId == req.ProductId);
            if (!purchased)
                return BadRequest(new { message = "You can only review products you have purchased and received." });

            if (await _db.Reviews.AnyAsync(r => r.UserId == UserId && r.ProductId == req.ProductId))
                return Conflict(new { message = "You have already reviewed this product." });

            _db.Reviews.Add(new Review { UserId = UserId, ProductId = req.ProductId, Rating = req.Rating, Comment = req.Comment });
            await _db.SaveChangesAsync();
            return Ok(new { message = "Review submitted." });
        }

        // ---------- Wishlist ----------
        [HttpGet("wishlist")]
        public async Task<IActionResult> GetWishlist() =>
            Ok(await _db.WishlistItems.Where(w => w.UserId == UserId)
                .Join(_db.Products, w => w.ProductId, p => p.Id, (w, p) => new { p.Id, p.Name, p.Price, p.ImageUrl, p.Stock })
                .ToListAsync());

        [HttpPost("wishlist")]
        public async Task<IActionResult> AddWishlist([FromBody] WishlistRequest req)
        {
            if (await _db.WishlistItems.AnyAsync(w => w.UserId == UserId && w.ProductId == req.ProductId))
                return Ok(new { message = "Already in wishlist." });
            _db.WishlistItems.Add(new WishlistItem { UserId = UserId, ProductId = req.ProductId });
            await _db.SaveChangesAsync();
            return Ok(new { message = "Added to wishlist." });
        }

        [HttpDelete("wishlist/{productId:int}")]
        public async Task<IActionResult> RemoveWishlist(int productId)
        {
            var item = await _db.WishlistItems.FirstOrDefaultAsync(w => w.UserId == UserId && w.ProductId == productId);
            if (item == null) return NotFound();
            _db.WishlistItems.Remove(item);
            await _db.SaveChangesAsync();
            return NoContent();
        }

        // ---------- Admin: process orders ----------
        [Authorize(Roles = "Admin")]
        [HttpGet("admin/all")]
        public async Task<IActionResult> AdminAll([FromQuery] string? status) =>
            Ok(await _db.Orders.Where(o => status == null || o.Status == status)
                .OrderByDescending(o => o.Id)
                .Select(o => new
                {
                    o.Id, o.Status, o.Total, o.PaymentMethod, o.CreatedAt,
                    Customer = o.User!.FullName, o.User.Email,
                    o.ShipName, o.ShipPhone, o.ShipAddress, o.ShipPincode, o.TrackingNumber,
                    Items = o.Items.Select(i => new { i.ProductName, i.Quantity, i.UnitPrice })
                }).ToListAsync());

        // Generic status setter. Prefer the Pack/Ship/Deliver/Refund endpoints
        // below, which enforce the order state rules.
        [Authorize(Roles = "Admin")]
        [HttpPut("{id:int}/status")]
        public async Task<IActionResult> SetStatus(int id, [FromBody] StatusRequest req)
        {
            if (!ValidStatuses.Contains(req.Status))
                return BadRequest(new { message = "Invalid status." });

            var o = await _db.Orders.Include(x => x.Items).FirstOrDefaultAsync(x => x.Id == id);
            if (o == null) return NotFound();

            if (req.Status == "Cancelled" && o.Status != "Cancelled")
                await RestockAsync(o, "Cancellation");

            o.Status = req.Status;
            o.UpdatedAt = DateTime.UtcNow;
            _db.AuditLogs.Add(new AuditLog { Action = "Order.StatusChanged", Details = $"OrderId={id},Status={req.Status}" });
            await _db.SaveChangesAsync();
            return NoContent();
        }

        [Authorize(Roles = "Admin")]
        [HttpPost("{id:int}/pack")]
        public async Task<IActionResult> Pack(int id)
        {
            var rows = await _db.Orders.Where(o => o.Id == id && o.Status == "Confirmed")
                .ExecuteUpdateAsync(s => s.SetProperty(o => o.Status, "Packed").SetProperty(o => o.UpdatedAt, DateTime.UtcNow));
            if (rows == 0) return Conflict(new { message = "Order must be Confirmed before it can be packed." });
            _db.AuditLogs.Add(new AuditLog { Action = "Order.Packed", Details = $"OrderId={id}" });
            await _db.SaveChangesAsync();
            return NoContent();
        }

        // Only Packed orders can ship; this prevents a race with customer cancel.
        [Authorize(Roles = "Admin")]
        [HttpPost("{id:int}/ship")]
        public async Task<IActionResult> Ship(int id, [FromBody] ShipRequest req)
        {
            var rows = await _db.Orders.Where(o => o.Id == id && o.Status == "Packed")
                .ExecuteUpdateAsync(s => s
                    .SetProperty(o => o.Status, "Shipped")
                    .SetProperty(o => o.TrackingNumber, req.TrackingNumber)
                    .SetProperty(o => o.UpdatedAt, DateTime.UtcNow));
            if (rows == 0)
                return Conflict(new { message = "Order must be Packed before it can be shipped (or it was already cancelled)." });

            _db.Shipments.Add(new Shipment { OrderId = id, Carrier = req.Carrier, TrackingNumber = req.TrackingNumber, Status = "Shipped" });
            _db.OutboxMessages.Add(new OutboxMessage { Type = "ShippedEmail", Payload = $"{{\"orderId\":{id}}}" });
            _db.AuditLogs.Add(new AuditLog { Action = "Order.Shipped", Details = $"OrderId={id}" });
            await _db.SaveChangesAsync();
            return NoContent();
        }

        [Authorize(Roles = "Admin")]
        [HttpPost("{id:int}/deliver")]
        public async Task<IActionResult> Deliver(int id)
        {
            var rows = await _db.Orders.Where(o => o.Id == id && o.Status == "Shipped")
                .ExecuteUpdateAsync(s => s.SetProperty(o => o.Status, "Delivered").SetProperty(o => o.UpdatedAt, DateTime.UtcNow));
            if (rows == 0) return Conflict(new { message = "Order must be Shipped before it can be marked Delivered." });
            _db.OutboxMessages.Add(new OutboxMessage { Type = "DeliveredEmail", Payload = $"{{\"orderId\":{id}}}" });
            _db.AuditLogs.Add(new AuditLog { Action = "Order.Delivered", Details = $"OrderId={id}" });
            await _db.SaveChangesAsync();
            return NoContent();
        }

        // Refund a delivered order.
        [Authorize(Roles = "Admin")]
        [HttpPost("{id:int}/refund")]
        public async Task<IActionResult> Refund(int id)
        {
            var order = await _db.Orders.FirstOrDefaultAsync(o => o.Id == id && o.Status == "Delivered");
            if (order == null) return Conflict(new { message = "Only Delivered orders can be refunded." });

            var payment = await _db.Payments.FirstOrDefaultAsync(p => p.OrderId == id);
            if (payment == null) return BadRequest(new { message = "No payment found for this order." });

            payment.Status = "Refunded";
            _db.Refunds.Add(new Refund { PaymentId = payment.Id, Amount = payment.Amount, Status = "Completed" });
            order.Status = "Refunded";
            order.UpdatedAt = DateTime.UtcNow;
            _db.AuditLogs.Add(new AuditLog { Action = "Order.Refunded", Details = $"OrderId={id}" });
            await _db.SaveChangesAsync();
            return NoContent();
        }

        private async Task RestockAsync(Order o, string reason)
        {
            var items = o.Items.Count > 0 ? o.Items : await _db.OrderItems.Where(i => i.OrderId == o.Id).ToListAsync();
            foreach (var item in items)
            {
                await _db.Products.Where(p => p.Id == item.ProductId)
                    .ExecuteUpdateAsync(s => s
                        .SetProperty(p => p.Stock, p => p.Stock + item.Quantity)
                        .SetProperty(p => p.Version, p => p.Version + 1));
                _db.InventoryTransactions.Add(new InventoryTransaction
                {
                    ProductId = item.ProductId,
                    QtyChange = item.Quantity,
                    Reason = reason
                });
            }
        }
    }
}
