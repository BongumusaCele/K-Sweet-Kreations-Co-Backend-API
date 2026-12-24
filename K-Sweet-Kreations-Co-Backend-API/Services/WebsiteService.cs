using K_Sweet_Kreations_Co_Backend_API.Data;
using K_Sweet_Kreations_Co_Backend_API.Models;
using Microsoft.EntityFrameworkCore;

namespace K_Sweet_Kreations_Co_Backend_API.Services;

public class WebsiteService(ApplicationDbContext db, IConfiguration? configuration = null)
{
    public static string Date(DateTime utc) => DateTime.SpecifyKind(utc, DateTimeKind.Utc).AddHours(2).ToString("yyyy-MM-dd");
    public static string Time(DateTime utc) => DateTime.SpecifyKind(utc, DateTimeKind.Utc).AddHours(2).ToString("HH:mm");
    public static string Reference(int orderId) => $"KSK-{orderId:D6}";
    public static object ProductView(Product p) => new
    {
        id = p.ProductId,
        name = p.ProductName,
        description = p.Description,
        category = p.Category,
        price = p.StartingPrice,
        active = p.Available,
        size = p.Size,
        servings = p.Servings,
        image = string.IsNullOrEmpty(p.Image) ? p.ProductImages.OrderByDescending(i => i.IsPrimary).FirstOrDefault()?.ImageUrl ?? "" : p.Image
    };

    // Guests have no account, so their contact email is stored on the record itself.
    private static string Owner(UserAccount? customer, string? guestEmail) => customer?.Email ?? guestEmail ?? "";
    private static string Name(string contactName, UserAccount? customer) =>
        contactName.Length > 0 ? contactName : customer?.FullName ?? "";

    // privateFiles: false for the guest tracking view, whose callers cannot open authenticated file URLs.
    public static object RequestView(CustomCakeRequest r, bool privateFiles = true)
    {
        var q = r.Quotations.OrderByDescending(q => q.CreatedAt).ThenByDescending(q => q.QuotationId).FirstOrDefault();
        return new
        {
            id = r.CustomCakeRequestId,
            owner = Owner(r.Customer, r.GuestEmail),
            guest = r.CustomerId == null,
            name = Name(r.ContactName, r.Customer),
            phone = r.ContactPhone,
            reference = $"REQ-{r.CustomCakeRequestId:D6}",
            size = r.CakeSize,
            flavour = r.Flavour,
            filling = r.Filling,
            comments = r.CustomizationDetails,
            date = Date(r.CollectionDateTime),
            time = Time(r.CollectionDateTime),
            status = r.Status == "Quoted" && q?.ExpiresAt <= DateTime.UtcNow ? "Expired" : r.Status,
            amount = q?.QuotedAmount,
            notes = q?.Notes,
            expiresAt = q?.ExpiresAt is DateTime expiry ? DateTime.SpecifyKind(expiry, DateTimeKind.Utc) : (DateTime?)null,
            image = privateFiles
                ? r.CustomCakeImages.Select(i => new { url = $"/api/CustomCakeImages/{i.CustomCakeImageId}/file" }).FirstOrDefault()
                : null
        };
    }

    public static object OrderView(CustomerOrder o, bool privateFiles = true) => new
    {
        id = o.OrderId,
        reference = Reference(o.OrderId),
        requestId = o.RequestId ?? o.Quotation?.CustomCakeRequestId,
        owner = Owner(o.Customer, o.GuestEmail),
        guest = o.CustomerId == null,
        name = Name(o.ContactName, o.Customer),
        phone = o.ContactPhone,
        type = o.QuotationId.HasValue ? "Custom" : "Standard",
        total = o.TotalAmount,
        paid = WebsiteRules.Paid(o),
        status = o.OrderStatus,
        date = Date(o.CollectionDateTime),
        time = Time(o.CollectionDateTime),
        slotApproved = o.SlotApproved,
        cancelRequested = o.CancelRequested,
        instructions = o.Instructions,
        items = o.OrderItems.Select(i => new
        {
            name = i.Product.ProductName,
            size = i.Product.Size,
            image = i.Product.Image,
            quantity = i.Quantity,
            price = i.UnitPrice
        }).Concat(o.Quotation == null ? [] : new[] {
                new { name = "Custom cake", size = o.Quotation.CustomCakeRequest.CakeSize, image = "", quantity = 1, price = o.TotalAmount }
            }),
        payments = o.Payments.Select(p => new
        {
            id = p.PaymentId,
            amount = p.Amount,
            method = p.PaymentMethod,
            status = p.PaymentStatus == "Completed" ? "Verified" : p.PaymentStatus == "Pending" ? "Awaiting verification" : p.PaymentStatus,
            reference = p.PaymentReference,
            proofUrl = privateFiles && p.StoredProofName != null ? $"/api/website/payments/{p.PaymentId}/proof" : null
        }),
        stitch = o.StitchCheckouts.OrderByDescending(c => c.Id).Select(c => new { id = c.Id, amount = c.Amount, state = c.State, checkoutUrl = c.State == "Pending" ? c.Url : null, method = StitchPayments.Method(c.Reference) }).FirstOrDefault(),
        history = o.OrderStatusHistory.OrderBy(h => h.ChangedAt).Select(h => new { status = h.Status, at = DateTime.SpecifyKind(h.ChangedAt, DateTimeKind.Utc) })
    };

    private IQueryable<CustomCakeRequest> RequestDetails() => db.CustomCakeRequests.AsNoTracking().Include(r => r.Customer)
        .Include(r => r.Quotations).Include(r => r.CustomCakeImages);
    private IQueryable<CustomerOrder> OrderDetails() => db.CustomerOrders.AsNoTracking().Include(o => o.Customer)
        .Include(o => o.StitchCheckouts).Include(o => o.Payments).Include(o => o.OrderStatusHistory).Include(o => o.OrderItems).ThenInclude(i => i.Product)
        .Include(o => o.Quotation!).ThenInclude(q => q.CustomCakeRequest);

    public async Task<object> Snapshot(int? userId, string? role)
    {
        var admin = userId.HasValue && role == "Admin";
        var team = userId.HasValue && (role is "Admin" or "Staff");
        // Account directories are independent of purchases, requests and enquiries.
        // Project only directory fields; credentials and sessions never leave the API.
        var accounts = admin ? await db.UserAccounts.AsNoTracking()
            .Where(u => u.Role == "Customer" || u.Role == "Staff")
            .OrderByDescending(u => u.CreatedAt).ThenByDescending(u => u.UserId)
            .Select(u => new {
                id = u.UserId, name = u.FullName, email = u.Email, phone = u.PhoneNumber,
                role = u.Role, active = u.Active, createdAt = u.CreatedAt,
                orderCount = u.CustomerOrders.Count, requestCount = u.CustomerCakeRequests.Count
            }).ToListAsync() : [];
        var products = await db.Products.AsNoTracking().Include(p => p.ProductImages)
            .Where(p => p.DeletedAt == null && (admin || p.Available)).OrderBy(p => p.ProductId).ToListAsync();
        var requests = userId.HasValue ? await RequestDetails()
            .Where(r => team || r.CustomerId == userId).OrderByDescending(r => r.CreatedAt).ToListAsync() : [];
        var orders = userId.HasValue ? await OrderDetails()
            .Where(o => team || o.CustomerId == userId).OrderByDescending(o => o.CreatedAt).ToListAsync() : [];
        var enquiries = team ? await db.Enquiries.AsNoTracking().OrderByDescending(e => e.CreatedAt).ToListAsync() : [];
        var reviews = await db.CustomerReviews.AsNoTracking().Where(r => team || r.Status == "Published").OrderByDescending(r => r.CreatedAt).ToListAsync();
        return new
        {
            customers = accounts.Where(u => u.role == "Customer").Select(u => new {
                u.id, u.name, u.email, u.phone, u.active,
                createdAt = DateTime.SpecifyKind(u.createdAt, DateTimeKind.Utc), u.orderCount, u.requestCount
            }),
            staff = accounts.Where(u => u.role == "Staff").Select(u => new {
                u.id, u.name, u.email, u.phone, u.active,
                createdAt = DateTime.SpecifyKind(u.createdAt, DateTimeKind.Utc)
            }),
            inspirations = (await db.CakeInspirations.AsNoTracking().Where(c => admin || c.Published)
                .OrderByDescending(c => c.Id).ToListAsync()).Select(c => new {
                    id = c.Id, title = c.Title, description = c.Description, size = c.Size,
                    servings = c.Servings, flavour = c.Flavour, filling = c.Filling,
                    pricePaid = c.PricePaid, images = System.Text.Json.JsonSerializer.Deserialize<string[]>(c.ImagesJson),
                    published = c.Published, orderId = admin ? (int?)c.OrderId : null,
                    publicationApproved = admin ? (bool?)c.PublicationApproved : null
                }),
            cakeMenu = await CakeMenu.Read(db),
            products = products.Select(ProductView),
            blocked = await db.BlockedCollectionDates.OrderBy(d => d.Date).Select(d => d.Date).ToListAsync(),
            requests = requests.Select(r => RequestView(r)),
            orders = orders.Select(o => OrderView(o)),
            enquiries = enquiries.Select(e => new { id = e.EnquiryId, name = e.Name, email = e.Email, subject = e.Subject, message = e.Message, status = e.Status }),
            reviews = reviews.Select(r => new { id = r.Id, name = r.Name, rating = r.Rating, message = r.Message, status = r.Status }),
            testMode = configuration?.GetValue<bool>("Website:TestMode") == true,
            localEmailPreview = admin && configuration?.GetValue<bool>("LocalPreview:Enabled") == true,
            emailPreview = configuration?.GetValue<bool>("LocalPreview:Enabled") == true && configuration?.GetValue<bool>("LocalPreview:SendEmails") != true,
            notifications = Array.Empty<object>()
        };
    }

    // Everything one tracking code opens: the guest's request and/or order (an accepted quote shares its code).
    public async Task<object?> GuestRecords(string codeHash)
    {
        var requests = await RequestDetails().Where(r => r.TrackingCodeHash == codeHash).OrderByDescending(r => r.CreatedAt).ToListAsync();
        var orders = await OrderDetails().Where(o => o.TrackingCodeHash == codeHash).OrderByDescending(o => o.CreatedAt).ToListAsync();
        if (requests.Count == 0 && orders.Count == 0) return null;
        return new
        {
            requests = requests.Select(r => RequestView(r, privateFiles: false)),
            orders = orders.Select(o => OrderView(o, privateFiles: false))
        };
    }

    public async Task<CustomerOrder> Order(int id, int userId, bool team)
        => await db.CustomerOrders.Include(o => o.Payments).Include(o => o.OrderStatusHistory)
            .FirstOrDefaultAsync(o => o.OrderId == id && (team || o.CustomerId == userId))
            ?? throw new WebsiteException(404, "Order not found.");
    public async Task<CustomCakeRequest> Request(int id, int userId, bool team)
        => await db.CustomCakeRequests.Include(r => r.Quotations)
            .FirstOrDefaultAsync(r => r.CustomCakeRequestId == id && (team || r.CustomerId == userId))
            ?? throw new WebsiteException(404, "Cake request not found.");
    public async Task<CustomerOrder> GuestOrder(int id, string codeHash)
        => await db.CustomerOrders.Include(o => o.Payments).Include(o => o.OrderStatusHistory)
            .FirstOrDefaultAsync(o => o.OrderId == id && o.TrackingCodeHash == codeHash)
            ?? throw new WebsiteException(404, "Order not found.");
    public async Task<CustomCakeRequest> GuestRequest(int id, string codeHash)
        => await db.CustomCakeRequests.Include(r => r.Quotations)
            .FirstOrDefaultAsync(r => r.CustomCakeRequestId == id && r.TrackingCodeHash == codeHash)
            ?? throw new WebsiteException(404, "Cake request not found.");
    public async Task<object> PaymentOrder(int id) => OrderView(await OrderDetails().FirstAsync(o => o.OrderId == id));
    public static void ConfirmPaidOrder(CustomerOrder order, int? actor = null)
    {
        if (order.OrderStatus != "Awaiting confirmation" || !order.SlotApproved || order.CollectionDateTime <= DateTime.UtcNow) return;
        var required = order.QuotationId.HasValue ? WebsiteRules.Deposit(order.TotalAmount) : order.TotalAmount;
        if (WebsiteRules.Paid(order) < required) return;
        order.OrderStatus = "Confirmed";
        History(order, "Confirmed", actor);
    }
    public Task<List<string>> Blocked() => db.BlockedCollectionDates.Select(d => d.Date).ToListAsync();

    // actor is null when a guest acts through their tracking code.
    public static void History(CustomerOrder order, string status, int? actor) => order.OrderStatusHistory.Add(new OrderStatusHistory
    {
        Status = status,
        Notes = actor.HasValue ? $"Changed by account {actor}." : "Changed by guest customer.",
        ChangedAt = DateTime.UtcNow
    });
}
