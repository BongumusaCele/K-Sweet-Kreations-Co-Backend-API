using System.Data;
using System.Globalization;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Json;
using K_Sweet_Kreations_Co_Backend_API.Data;
using K_Sweet_Kreations_Co_Backend_API.Dtos;
using K_Sweet_Kreations_Co_Backend_API.Models;
using K_Sweet_Kreations_Co_Backend_API.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;

namespace K_Sweet_Kreations_Co_Backend_API.Controllers;

[ApiController, Route("api/website"), Authorize]
public class WebsiteController(ApplicationDbContext db, WebsiteService service, PrivateImageStore images, IConfiguration configuration, CheckoutReturnStore? returns = null, Microsoft.AspNetCore.DataProtection.IDataProtectionProvider? protection = null) : ControllerBase
{
    private int UserId => int.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!);
    private bool Team => User.IsInRole("Admin") || User.IsInRole("Staff");
    private bool SignedIn => User.Identity?.IsAuthenticated == true;
    // The account acting, or null for a guest using a tracking code.
    private int? Actor => SignedIn ? UserId : null;
    private const string NoTrackingMatch = "No order matches this tracking code. Check the code and try again.";

    // Retrying an identical submission refers to the record it created instead of creating another.
    // Guests share owner 0; their random submission identifiers keep them apart.
    private async Task<(WebsiteSubmission Submission, bool Replay)> Submission(string kind, CollectionDetails dto)
    {
        if (dto.SubmissionId == Guid.Empty) throw new WebsiteException(400, "A submission identifier is required. Reload the form and try again.");
        var hash = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(dto, dto.GetType())));
        var owner = Actor ?? 0;
        var previous = await db.WebsiteSubmissions.FindAsync(owner, kind, dto.SubmissionId);
        if (previous != null)
        {
            if (previous.PayloadHash != hash) throw new WebsiteException(409, "This submission was already saved with different details. Check your orders before starting a new form.");
            return (previous, true);
        }
        var submission = new WebsiteSubmission { CustomerId = owner, Kind = kind, Id = dto.SubmissionId, PayloadHash = hash };
        db.WebsiteSubmissions.Add(submission);
        return (submission, false);
    }

    // Orders and quote requests are open to guests and Customers, but not to bakery accounts.
    // A session cookie that no longer authenticates is reported instead of silently becoming a guest order.
    private IActionResult? GuestOrCustomerProblem(CollectionDetails dto)
    {
        if (!SignedIn && Request.Cookies.ContainsKey("ksk_session"))
        {
            Response.Cookies.Delete("ksk_session", new CookieOptions { Path = "/api" });
            return Unauthorized(new { message = "Your session has expired. Please sign in again." });
        }
        if (SignedIn && !User.IsInRole("Customer"))
            throw new WebsiteException(403, "Bakery accounts cannot place customer orders.");
        if (!SignedIn && string.IsNullOrWhiteSpace(dto.Email))
            throw new WebsiteException(400, "Enter your email address so the bakery can reach you.");
        return null;
    }

    // Saves a new order or request (or finds the one a retry refers to) and tells the browser how to reach it.
    // Guest access uses the stored code hash; confirmation emails include the issued code.
    // retries return an expiring private link without invalidating earlier codes or emailed links.
    private async Task<IActionResult> Submit<T>(string kind, CollectionDetails dto, Func<Task<T>> create,
        Func<int, Task<T?>> find, Func<T, int> key) where T : class, IGuestTrackable
    {
        if (GuestOrCustomerProblem(dto) is IActionResult problem) return problem;
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable);
        var (submission, replay) = await Submission(kind, dto);
        var record = !replay ? await create() : submission.RecordId is int existing ? await find(existing) : null;
        string? code = null;
        if (record is { CustomerId: null })
        {
            code = replay && record.TrackingCodeHash != null && protection != null ? GuestEmailAccess.Create(protection, record.TrackingCodeHash) : GuestTracking.NewCode();
                        if (!code.StartsWith(GuestEmailAccess.Prefix, StringComparison.Ordinal)) {
                record.TrackingCodeHash = GuestTracking.Hash(code);
                db.GuestCodesForEmail[record.TrackingCodeHash] = GuestTracking.Format(code);
            }
        }
        await db.SaveChangesAsync();
        if (!replay && record != null)
        {
            submission.RecordId = key(record);
            await db.SaveChangesAsync();
        }
        await transaction.CommitAsync();
        int? id = record == null ? null : key(record);
        if (kind == "order" && id.HasValue) returns?.Remember(HttpContext, id.Value, Actor, code == null ? null : code.StartsWith(GuestEmailAccess.Prefix, StringComparison.Ordinal) ? code : GuestTracking.Format(code));
        return Ok(new
        {
            id,
            reference = id is int recordId ? kind == "order" ? WebsiteService.Reference(recordId) : $"REQ-{recordId:D6}" : null,
            trackingCode = code == null ? null : code.StartsWith(GuestEmailAccess.Prefix, StringComparison.Ordinal) ? code : GuestTracking.Format(code)
        });
    }

    // Guests prove access with the tracking code in a header, so it stays out of URLs and server logs.
    private string GuestCodeHash()
    {
        var hash = GuestEmailAccess.Resolve(Request.Headers["X-Tracking-Code"].ToString(), protection);
        return hash ?? throw new WebsiteException(404, NoTrackingMatch);
    }

    // Every mutation runs in a serializable transaction. Unique indexes protect
    // quotation conversion and payment references even across simultaneous requests.
    private async Task<IActionResult> Write(Func<Task> operation)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable);
        await operation();
        await db.SaveChangesAsync();
        await transaction.CommitAsync();
        return NoContent();
    }

    [HttpGet, AllowAnonymous]
    public async Task<IActionResult> Snapshot()
    {
        if (Request.Cookies.ContainsKey("ksk_session") && User.Identity?.IsAuthenticated != true)
        {
            Response.Cookies.Delete("ksk_session", new CookieOptions { Path = "/api" });
            return Unauthorized(new { message = "Your session has expired. Please sign in again." });
        }
        return Ok(await service.Snapshot(User.Identity?.IsAuthenticated == true ? UserId : null, User.FindFirstValue(ClaimTypes.Role)));
    }

    [HttpPost("orders"), AllowAnonymous, EnableRateLimiting("identity")]
    public Task<IActionResult> Checkout(WebsiteCheckoutDto dto) => Submit("order", dto, async () =>
    {
        if (dto.Items.Select(i => i.Id).Distinct().Count() != dto.Items.Count) throw new WebsiteException(400, "Combine duplicate cart items.");
        var date = WebsiteRules.Collection(dto.Date, dto.Time, false, await service.Blocked());
        var ids = dto.Items.Select(i => i.Id).ToArray();
        var products = await db.Products.Where(p => ids.Contains(p.ProductId) && p.Available && p.DeletedAt == null).ToListAsync();
        if (products.Count != dto.Items.Count) throw new WebsiteException(409, "An item is no longer available. Update your cart.");
        var order = new CustomerOrder
        {
            CustomerId = Actor,
            GuestEmail = SignedIn ? null : dto.Email!.Trim().ToLowerInvariant(),
            ContactName = dto.Name.Trim(),
            ContactPhone = dto.Phone.Trim(),
            Instructions = dto.Instructions.Trim(),
            CollectionDateTime = date,
            OrderStatus = "Awaiting confirmation"
        };
        foreach (var item in dto.Items)
        {
            var product = products.Single(p => p.ProductId == item.Id);
            if (product.StartingPrice <= 0) throw new WebsiteException(409, "A product has no valid price. Contact the bakery.");
            order.OrderItems.Add(new OrderItem { ProductId = product.ProductId, UnitPrice = product.StartingPrice, Quantity = item.Quantity });
        }
        order.TotalAmount = order.OrderItems.Sum(i => i.UnitPrice * i.Quantity);
        if (dto.ExpectedTotal.HasValue && dto.ExpectedTotal.Value != order.TotalAmount) throw new WebsiteException(409, "Prices changed since your review. Refresh your cart and review the new total before paying.");
        if (order.TotalAmount > 99999999.99m) throw new WebsiteException(400, "This order exceeds the maximum total. Contact the bakery.");
        WebsiteService.History(order, order.OrderStatus, Actor);
        db.CustomerOrders.Add(order);
        return order;
    }, id => db.CustomerOrders.FirstOrDefaultAsync(o => o.OrderId == id), o => o.OrderId);

    [HttpPost("requests"), AllowAnonymous, EnableRateLimiting("identity"), RequestSizeLimit(3 * 1024 * 1024)]
    public async Task<IActionResult> CreateRequest([FromForm] WebsiteRequestDto dto, IFormFile? file)
    {
        string? stored = null;
        try
        {
            return await Submit("request", dto, async () =>
            {
                var date = WebsiteRules.Collection(dto.Date, dto.Time, true, await service.Blocked());
                if (file != null) stored = await images.Save(file, "custom-cakes");
                var inspiration = dto.InspirationId.HasValue
                    ? await db.CakeInspirations.AsNoTracking().FirstOrDefaultAsync(c => c.Id == dto.InspirationId && c.Published)
                        ?? throw new WebsiteException(400, "This inspiration is no longer available. Choose another cake.")
                    : null;
                if (file == null && inspiration == null) throw new WebsiteException(400, "Add an inspiration image for your cake design.");
                var design = inspiration == null ? dto.Comments.Trim() : $"Inspired by cake #{inspiration.Id}: {inspiration.Title}. {dto.Comments.Trim()}";
                if (design.Length > 1000) throw new WebsiteException(400, "Shorten your design notes to leave room for the inspiration reference.");
                var request = new CustomCakeRequest
                {
                    CustomerId = Actor,
                    GuestEmail = SignedIn ? null : dto.Email!.Trim().ToLowerInvariant(),
                    ContactName = dto.Name.Trim(),
                    ContactPhone = dto.Phone.Trim(),
                    CakeSize = dto.Size.Trim(),
                    Flavour = string.IsNullOrWhiteSpace(dto.Flavour) ? "To be discussed" : dto.Flavour.Trim(),
                    Filling = string.IsNullOrWhiteSpace(dto.Filling) ? null : dto.Filling.Trim(),
                    CustomizationDetails = design,
                    CollectionDateTime = date,
                    Status = "Submitted"
                };
                if (stored != null) request.CustomCakeImages.Add(new CustomCakeImage { StoredFileName = stored, ImageUrl = "private" });
                db.CustomCakeRequests.Add(request);
                return request;
            }, id => db.CustomCakeRequests.FirstOrDefaultAsync(r => r.CustomCakeRequestId == id), r => r.CustomCakeRequestId);
        }
        catch { if (stored != null) await images.Delete("custom-cakes", stored); throw; }
    }

    // Guest tracking: one code opens the guest's request and/or order. Rate-limited like sign-in.
    [HttpGet("guest"), AllowAnonymous, EnableRateLimiting("identity")]
    public async Task<IActionResult> GuestRecords() =>
        Ok(await service.GuestRecords(GuestCodeHash()) ?? throw new WebsiteException(404, NoTrackingMatch));

    public record GuestLookupDto(string Reference, string Code);
    [HttpPost("guest/lookup"), AllowAnonymous, EnableRateLimiting("identity")]
    public async Task<IActionResult> GuestLookup(GuestLookupDto dto)
    {
        const string message = "No order matches this reference and guest access code. Check both and try again.";
        var reference = dto.Reference?.Trim().ToUpperInvariant() ?? "";
        var code = GuestTracking.Normalize(dto.Code);
        if (reference.Length > 30 || code == null) throw new WebsiteException(404, message);
        var hash = GuestTracking.Hash(code);
        var parts = reference.Split('-');
        if (parts.Length != 2 || !int.TryParse(parts[1], out var id) || id <= 0) throw new WebsiteException(404, message);
        var matches = parts[0] == "KSK"
            ? await db.CustomerOrders.AnyAsync(o => o.OrderId == id && o.TrackingCodeHash == hash)
            : parts[0] == "REQ" && await db.CustomCakeRequests.AnyAsync(r => r.CustomCakeRequestId == id && r.TrackingCodeHash == hash);
        if (!matches) throw new WebsiteException(404, message);
        return Ok(await service.GuestRecords(hash) ?? throw new WebsiteException(404, message));
    }

    [HttpPost("guest/requests/{id:int}/respond"), AllowAnonymous, EnableRateLimiting("identity")]
    public Task<IActionResult> GuestRespond(int id, WebsiteStatusDto dto) => Write(async () =>
        await RespondToQuote(await service.GuestRequest(id, GuestCodeHash()), dto));

    [HttpPost("guest/orders/{id:int}/cancel"), AllowAnonymous, EnableRateLimiting("identity")]
    public Task<IActionResult> GuestCancel(int id) => Write(async () =>
        RequestCancellation(await service.GuestOrder(id, GuestCodeHash())));

    [HttpPost("guest/orders/{id:int}/proof"), AllowAnonymous, EnableRateLimiting("identity"), RequestSizeLimit(6 * 1024 * 1024)]
    public Task<IActionResult> GuestProof(int id, IFormFile file, [FromForm, System.ComponentModel.DataAnnotations.Required,
        System.ComponentModel.DataAnnotations.StringLength(100)] string reference) =>
        SubmitProof(() => service.GuestOrder(id, GuestCodeHash()), file, reference);

    // A signed-in Customer adds guest orders to their account by proving they hold the tracking code.
    // Matching by email alone would let anyone who registers with someone else's address see their orders.
    [HttpPost("claim"), Authorize(Roles = "Customer"), EnableRateLimiting("identity")]
    public Task<IActionResult> Claim(WebsiteClaimDto dto) => Write(async () =>
    {
        var hash = GuestEmailAccess.Resolve(dto.Code, protection) ?? throw new WebsiteException(404, NoTrackingMatch);
        var orders = await db.CustomerOrders.Where(o => o.TrackingCodeHash == hash).ToListAsync();
        var requests = await db.CustomCakeRequests.Where(r => r.TrackingCodeHash == hash).ToListAsync();
        var records = orders.Cast<IGuestTrackable>().Concat(requests).ToList();
        if (records.Count == 0) throw new WebsiteException(404, NoTrackingMatch);
        if (records.Any(r => r.CustomerId != null && r.CustomerId != UserId))
            throw new WebsiteException(409, "This order is already linked to another account.");
        foreach (var record in records) record.CustomerId = UserId;
    });

    [HttpPost("requests/{id:int}/quote"), Authorize(Roles = "Admin,Staff")]
    public Task<IActionResult> Quote(int id, WebsiteQuoteDto dto) => Write(async () =>
    {
        var request = await service.Request(id, UserId, true);
        if (request.Status is not ("Submitted" or "Under review" or "Quoted" or "Expired")) throw new WebsiteException(409, "This request cannot be quoted.");
        if (request.CollectionDateTime <= DateTime.UtcNow) throw new WebsiteException(409, "Arrange a future collection date before quoting.");
        var local = request.CollectionDateTime.AddHours(2);
        if ((await service.Blocked()).Contains(local.ToString("yyyy-MM-dd"))) throw new WebsiteException(409, "Collection date is blocked.");
        foreach (var old in request.Quotations.Where(q => q.Status == "Quoted")) old.Status = "Superseded";
        request.Quotations.Add(new Quotation
        {
            ConsultantId = UserId,
            QuotedAmount = decimal.Round(dto.Amount, 2, MidpointRounding.AwayFromZero),
            Notes = dto.Notes.Trim(),
            Status = "Quoted",
            ExpiresAt = DateTime.UtcNow.AddDays(3)
        });
        request.Status = "Quoted";
    });

    [HttpPatch("requests/{id:int}/status"), Authorize(Roles = "Admin,Staff")]
    public Task<IActionResult> RequestStatus(int id, WebsiteStatusDto dto) => Write(async () =>
    {
        var request = await service.Request(id, UserId, true);
        if (dto.Status is not ("Under review" or "Declined") || request.Status is "Accepted" or "Declined") throw new WebsiteException(409, "Invalid request transition.");
        request.Status = dto.Status;
        foreach (var q in request.Quotations.Where(q => q.Status == "Quoted")) q.Status = "Superseded";
    });

    [HttpPost("requests/{id:int}/respond"), Authorize(Roles = "Customer")]
    public Task<IActionResult> Respond(int id, WebsiteStatusDto dto) => Write(async () =>
        await RespondToQuote(await service.Request(id, UserId, false), dto));

    // Shared by Customers and guests. An accepted quote becomes one order that inherits the request's
    // owner, guest email and tracking code, so a guest follows it with the code they already have.
    private async Task RespondToQuote(CustomCakeRequest request, WebsiteStatusDto dto)
    {
        var quote = request.Quotations.OrderByDescending(q => q.CreatedAt).ThenByDescending(q => q.QuotationId).FirstOrDefault();
        if (request.Status != "Quoted" || quote?.Status != "Quoted" || quote.ExpiresAt == null || quote.ExpiresAt <= DateTime.UtcNow)
            throw new WebsiteException(409, "This quotation is no longer available. Ask the bakery to review it.");
        if (dto.Status is not ("Accepted" or "Declined")) throw new WebsiteException(400, "Accept or decline the quotation.");
        if (dto.Status == "Accepted")
        {
            if (request.CollectionDateTime <= DateTime.UtcNow || (await service.Blocked()).Contains(WebsiteService.Date(request.CollectionDateTime)))
                throw new WebsiteException(409, "Collection is no longer available. Contact the bakery.");
            if (await db.CustomerOrders.AnyAsync(o => o.RequestId == request.CustomCakeRequestId || o.QuotationId == quote.QuotationId)) throw new WebsiteException(409, "An order already exists for this request.");
            var order = new CustomerOrder
            {
                CustomerId = request.CustomerId,
                GuestEmail = request.GuestEmail,
                TrackingCodeHash = request.TrackingCodeHash,
                QuotationId = quote.QuotationId,
                RequestId = request.CustomCakeRequestId,
                ContactName = request.ContactName,
                ContactPhone = request.ContactPhone,
                Instructions = request.CustomizationDetails ?? "",
                TotalAmount = quote.QuotedAmount,
                CollectionDateTime = request.CollectionDateTime,
                OrderStatus = "Awaiting confirmation",
                SlotApproved = true
            };
            WebsiteService.History(order, order.OrderStatus, Actor);
            db.CustomerOrders.Add(order);
        }
        request.Status = quote.Status = dto.Status;
    }

    [HttpPatch("orders/{id:int}/status"), Authorize(Roles = "Admin,Staff")]
    public Task<IActionResult> OrderStatus(int id, WebsiteStatusDto dto) => Write(async () =>
    {
        var order = await service.Order(id, UserId, true);
        if (dto.Status == "Cancelled" && await db.StitchCheckouts.AnyAsync(c => c.OrderId == id && (c.State == "Creating" || c.State == "Pending" || c.State == "Uncertain"))) throw new WebsiteException(409, "Cancel the active checkout before cancelling this order.");
        WebsiteRules.Transition(order, dto.Status, User.IsInRole("Admin"));
        order.OrderStatus = dto.Status;
        WebsiteService.History(order, dto.Status, UserId);
    });

    [HttpPost("orders/{id:int}/approve-slot"), Authorize(Roles = "Admin,Staff")]
    public Task<IActionResult> ApproveSlot(int id) => Write(async () =>
    {
        var order = await service.Order(id, UserId, true);
        if (order.OrderStatus is "Cancelled" or "Collected") throw new WebsiteException(409, "This order is closed.");
        if (order.CollectionDateTime <= DateTime.UtcNow || (await service.Blocked()).Contains(WebsiteService.Date(order.CollectionDateTime)))
            throw new WebsiteException(409, "Collection is unavailable. Contact the customer.");
        order.SlotApproved = true;
        WebsiteService.History(order, "Collection approved", UserId);
        if (order.Payments.Any(p => p.PaymentMethod.StartsWith("Stitch"))) WebsiteService.ConfirmPaidOrder(order, UserId);
    });

    [HttpPost("orders/{id:int}/cancel"), Authorize(Roles = "Customer")]
    public Task<IActionResult> Cancel(int id) => Write(async () =>
        RequestCancellation(await service.Order(id, UserId, false)));

    private static void RequestCancellation(CustomerOrder order)
    {
        if (order.OrderStatus is "Cancelled" or "Collected") throw new WebsiteException(409, "This order is closed.");
        order.CancelRequested = true;
    }

    [HttpPost("orders/{id:int}/proof"), Authorize(Roles = "Customer"), RequestSizeLimit(6 * 1024 * 1024)]
    public Task<IActionResult> Proof(int id, IFormFile file, [FromForm, System.ComponentModel.DataAnnotations.Required,
        System.ComponentModel.DataAnnotations.StringLength(100)] string reference) =>
        SubmitProof(() => service.Order(id, UserId, false), file, reference);

    // Shared by Customers and guests: one pending EFT proof at a time, deposit first for custom orders.
    private async Task<IActionResult> SubmitProof(Func<Task<CustomerOrder>> load, IFormFile file, string reference)
    {
        if (!configuration.GetValue<bool>("Payments:LegacyEftEnabled")) throw new WebsiteException(410, "Use secure online checkout to pay for this order.");
        string? stored = null;
        try
        {
            return await Write(async () =>
            {
                var order = await load();
                var paid = WebsiteRules.Paid(order);
                if (order.OrderStatus is "Cancelled" or "Collected" || paid >= order.TotalAmount) throw new WebsiteException(409, "This order does not accept payments.");
                if (await db.StitchCheckouts.AnyAsync(c => c.OrderId == order.OrderId && (c.State == "Creating" || c.State == "Pending" || c.State == "Uncertain")))
                    throw new WebsiteException(409, "Check or cancel the Stitch checkout before submitting EFT proof.");
                if (order.Payments.Any(p => p.PaymentStatus == "Pending")) throw new WebsiteException(409, "A payment is already awaiting verification.");
                var normalized = reference.Trim().ToUpperInvariant();
                if (await db.Payments.AnyAsync(p => p.PaymentReference == normalized)) throw new WebsiteException(409, "This payment reference has already been submitted.");
                stored = await images.Save(file, "payment-proofs");
                order.Payments.Add(new Payment
                {
                    Amount = order.QuotationId.HasValue && paid == 0 ? WebsiteRules.Deposit(order.TotalAmount) : order.TotalAmount - paid,
                    PaymentMethod = "EFT",
                    PaymentStatus = "Pending",
                    PaymentReference = normalized,
                    StoredProofName = stored
                });
            });
        }
        catch { if (stored != null) await images.Delete("payment-proofs", stored); throw; }
    }

    [HttpPatch("payments/{id:int}/verify"), Authorize(Roles = "Admin")]
    public Task<IActionResult> Verify(int id, WebsiteStatusDto dto) => Write(async () =>
    {
        var payment = await db.Payments.Include(p => p.CustomerOrder).ThenInclude(o => o.Payments).FirstOrDefaultAsync(p => p.PaymentId == id)
            ?? throw new WebsiteException(404, "Payment not found.");
        if (dto.Status is not ("Verified" or "Rejected")) throw new WebsiteException(400, "Verify or reject the payment.");
        var order = payment.CustomerOrder;
        if (payment.PaymentMethod != "EFT") throw new WebsiteException(400, "Gateway payments are confirmed by the payment provider.");
        if (payment.PaymentStatus != "Pending" || order.OrderStatus == "Cancelled") throw new WebsiteException(409, "This payment cannot be reviewed.");
        if (dto.Status == "Verified" && WebsiteRules.Paid(order) + payment.Amount > order.TotalAmount) throw new WebsiteException(409, "Payment exceeds the outstanding balance.");
        payment.PaymentStatus = dto.Status == "Verified" ? "Completed" : "Rejected";
        payment.PaidAt = dto.Status == "Verified" ? DateTime.UtcNow : null;
        WebsiteService.History(order, dto.Status == "Verified" ? "EFT payment verified" : "EFT proof rejected", UserId);
    });

    [HttpGet("payments/{id:int}/proof")]
    public async Task<IActionResult> ProofFile(int id)
    {
        var payment = await db.Payments.Include(p => p.CustomerOrder).FirstOrDefaultAsync(p => p.PaymentId == id && (Team || p.CustomerOrder.CustomerId == UserId));
        if (payment?.StoredProofName == null) return NotFound();
        var stream = await images.Open("payment-proofs", payment.StoredProofName);
        if (stream == null) return NotFound();
        Response.Headers.CacheControl = "no-store";
        return File(stream, PrivateImageStore.Mime(payment.StoredProofName), $"EFT-proof-{payment.PaymentId}{Path.GetExtension(payment.StoredProofName)}");
    }

    [HttpPost("products/upload"), Authorize(Roles = "Admin"), RequestSizeLimit(3 * 1024 * 1024)]
    public Task<IActionResult> AddProductWithImage([FromForm] WebsiteProductDto dto, IFormFile? file) => SaveProductWithImage(null, dto, file);
    [HttpPut("products/{id:int}/upload"), Authorize(Roles = "Admin"), RequestSizeLimit(3 * 1024 * 1024)]
    public Task<IActionResult> UpdateProductWithImage(int id, [FromForm] WebsiteProductDto dto, IFormFile? file) => SaveProductWithImage(id, dto, file);
    private async Task<IActionResult> SaveProductWithImage(int? id, WebsiteProductDto dto, IFormFile? file)
    {
        string? stored = null;
        try
        {
            return await Write(async () => {
                var product = id.HasValue ? await db.Products.FindAsync(id.Value) ?? throw new WebsiteException(404, "Product not found.") : new Product();
                if (product.DeletedAt != null) throw new WebsiteException(404, "This product has been deleted.");
                if (file?.Length > 0) stored = await images.Save(file, "products");
                product.ProductName = dto.Name.Trim(); product.Description = dto.Description.Trim(); product.Category = dto.Category;
                product.StartingPrice = decimal.Round(dto.Price, 2, MidpointRounding.AwayFromZero); product.Available = dto.Active;
                product.Size = dto.Size.Trim(); product.Servings = dto.Servings.Trim();
                if (stored != null) product.Image = $"/uploads/products/{stored}";
                if (!id.HasValue) db.Products.Add(product);
            });
        }
        catch { if (stored != null) await images.Delete("products", stored); throw; }
    }

    [HttpPost("products"), Authorize(Roles = "Admin")]
    public Task<IActionResult> AddProduct([FromBody] WebsiteProductDto dto) => SaveProduct(null, dto);
    [HttpPut("products/{id:int}"), Authorize(Roles = "Admin")]
    public Task<IActionResult> UpdateProduct(int id, [FromBody] WebsiteProductDto dto) => SaveProduct(id, dto);
    private Task<IActionResult> SaveProduct(int? id, WebsiteProductDto dto) => Write(async () =>
    {
        if (dto.Image.Length > 0 && !dto.Image.StartsWith("/uploads/products/", StringComparison.Ordinal) && !dto.Image.StartsWith("/images/", StringComparison.Ordinal))
            throw new WebsiteException(400, "Use a bakery product image path.");
        var p = id.HasValue ? await db.Products.FindAsync(id.Value) ?? throw new WebsiteException(404, "Product not found.") : new Product();
        if (p.DeletedAt != null) throw new WebsiteException(404, "This product has been deleted.");
        p.ProductName = dto.Name.Trim(); p.Description = dto.Description.Trim(); p.Category = dto.Category;
        p.StartingPrice = decimal.Round(dto.Price, 2, MidpointRounding.AwayFromZero); p.Available = dto.Active;
        p.Size = dto.Size.Trim(); p.Servings = dto.Servings.Trim(); p.Image = dto.Image;
        if (!id.HasValue) db.Products.Add(p);
    });

    [HttpDelete("products/{id:int}"), Authorize(Roles = "Admin")]
    public Task<IActionResult> DeleteProduct(int id) => Write(async () =>
    {
        var product = await db.Products.FindAsync(id) ?? throw new WebsiteException(404, "Product not found.");
        // Keep the row and its media for historical order items; never cascade-delete orders.
        product.DeletedAt ??= DateTime.UtcNow;
        product.Available = false;
    });

    [HttpPut("blocked/{date}"), Authorize(Roles = "Admin")]
    public Task<IActionResult> Block(string date) => Write(async () =>
    {
        if (!DateTime.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var value) || value.Date < WebsiteRules.SouthAfricaNow.Date)
            throw new WebsiteException(400, "Choose a valid future date.");
        if (await db.CustomerOrders.AnyAsync(o => o.CollectionDateTime >= value.AddHours(-2) && o.CollectionDateTime < value.AddDays(1).AddHours(-2) && o.OrderStatus != "Cancelled" && o.OrderStatus != "Collected"))
            throw new WebsiteException(409, "Existing orders use this date. Arrange their collections before blocking it.");
        if (!await db.BlockedCollectionDates.AnyAsync(d => d.Date == date)) db.BlockedCollectionDates.Add(new BlockedCollectionDate { Date = date });
    });
    [HttpDelete("blocked/{date}"), Authorize(Roles = "Admin")]
    public Task<IActionResult> Unblock(string date) => Write(async () =>
    {
        var record = await db.BlockedCollectionDates.FirstOrDefaultAsync(d => d.Date == date);
        if (record != null) db.BlockedCollectionDates.Remove(record);
    });

    [HttpPost("enquiries"), AllowAnonymous]
    public Task<IActionResult> Enquiry(WebsiteEnquiryDto dto) => Write(() =>
    {
        db.Enquiries.Add(new Enquiry
        {
            Name = dto.Name.Trim(),
            Email = dto.Email.Trim().ToLowerInvariant(),
            Subject = dto.Subject.Trim(),
            Message = dto.Message.Trim(),
            Status = "New",
            CustomerId = User.Identity?.IsAuthenticated == true ? UserId : null
        });
        return Task.CompletedTask;
    });
    [HttpPatch("enquiries/{id:int}/status"), Authorize(Roles = "Admin,Staff")]
    public Task<IActionResult> EnquiryStatus(int id, WebsiteStatusDto dto) => Write(async () =>
    {
        if (dto.Status is not ("New" or "In progress" or "Resolved")) throw new WebsiteException(400, "Choose a valid enquiry status.");
        var e = await db.Enquiries.FindAsync(id) ?? throw new WebsiteException(404, "Enquiry not found."); e.Status = dto.Status;
    });
    [HttpPost("reviews"), Authorize(Roles = "Customer")]
    public Task<IActionResult> Review(WebsiteReviewDto dto) => Write(() =>
    {
        db.CustomerReviews.Add(new CustomerReview { CustomerId = UserId, Name = dto.Name.Trim(), Rating = dto.Rating, Message = dto.Message.Trim() });
        return Task.CompletedTask;
    });
    [HttpPatch("reviews/{id:int}/status"), Authorize(Roles = "Admin")]
    public Task<IActionResult> ReviewStatus(int id, WebsiteStatusDto dto) => Write(async () =>
    {
        if (dto.Status is not ("Published" or "Hidden")) throw new WebsiteException(400, "Publish or hide the feedback.");
        var r = await db.CustomerReviews.FindAsync(id) ?? throw new WebsiteException(404, "Feedback not found."); r.Status = dto.Status;
    });
}
