using System.Text.Json;
using K_Sweet_Kreations_Co_Backend_API.Data;
using K_Sweet_Kreations_Co_Backend_API.Models;
using K_Sweet_Kreations_Co_Backend_API.Services;
using Microsoft.EntityFrameworkCore;

namespace K_Sweet_Kreations_Co_Tests;

public class GuestOrderingTests
{
    [Fact]
    public void TrackingCodesAreRandomTwelveCharacterCrockfordCodes()
    {
        var codes = Enumerable.Range(0, 500).Select(_ => GuestTracking.NewCode()).ToList();
        Assert.All(codes, c => Assert.Matches("^[0-9A-HJKMNP-TV-Z]{12}$", c));
        Assert.Equal(codes.Count, codes.Distinct().Count());
    }

    [Theory]
    [InlineData("abcd-efgh-jkmn", "ABCDEFGHJKMN")]
    [InlineData(" ABCD EFGH JKMN ", "ABCDEFGHJKMN")]
    [InlineData("OOOO-IIII-LLLL", "000011111111")]
    public void TrackingCodesAcceptWhatPeopleTypeOrPaste(string input, string expected)
        => Assert.Equal(expected, GuestTracking.Normalize(input));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("ABCD-EFGH-JKM")]
    [InlineData("ABCD-EFGH-JKMNP")]
    [InlineData("ABCD-EFGH-JKMU")]
    [InlineData("ABCD_EFGH_JKMN")]
    public void MalformedTrackingCodesAreRejected(string? input) => Assert.Null(GuestTracking.Normalize(input));

    [Fact]
    public void TrackingCodesAreStoredOnlyAsHashesAndShownInGroups()
    {
        const string code = "ABCDEFGHJKMN";
        var hash = GuestTracking.Hash(code);
        Assert.Equal(64, hash.Length);
        Assert.DoesNotContain(code, hash);
        Assert.Equal("ABCD-EFGH-JKMN", GuestTracking.Format(code));
    }

    private static async Task<ApplicationDbContext> Context()
    {
        var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        db.UserAccounts.Add(new UserAccount { UserId = 3, FullName = "Customer", Email = "customer@test.example" });
        db.Products.Add(new Product { ProductId = 1, ProductName = "Cake", Size = "20 cm", StartingPrice = 100, Available = true });
        await db.SaveChangesAsync();
        return db;
    }

    private static CustomerOrder Order(int? customerId, string? hash, string? email = null)
    {
        var order = new CustomerOrder
        {
            CustomerId = customerId, GuestEmail = email, TrackingCodeHash = hash, ContactName = "Guest",
            TotalAmount = 100, OrderStatus = "Awaiting confirmation", CollectionDateTime = DateTime.UtcNow.AddDays(3)
        };
        order.OrderItems.Add(new OrderItem { ProductId = 1, Quantity = 1, UnitPrice = 100 });
        order.Payments.Add(new Payment { Amount = 100, PaymentStatus = "Pending", PaymentReference = $"REF{Guid.NewGuid():N}", StoredProofName = "proof.pdf" });
        return order;
    }

    [Fact]
    public async Task TrackingCodeOpensOnlyItsOwnRecordsWithoutPrivateFileLinks()
    {
        await using var db = await Context();
        var mine = GuestTracking.Hash("AAAAAAAAAAAA");
        db.CustomerOrders.AddRange(Order(null, mine, "guest@test.example"), Order(null, GuestTracking.Hash("BBBBBBBBBBBB"), "other@test.example"));
        db.CustomCakeRequests.Add(new CustomCakeRequest { CustomerId = null, GuestEmail = "guest@test.example", TrackingCodeHash = mine, CakeSize = "20 cm", Flavour = "Vanilla", Status = "Submitted" });
        await db.SaveChangesAsync();

        var result = JsonSerializer.SerializeToElement(await new WebsiteService(db).GuestRecords(mine));
        var orders = result.GetProperty("orders").EnumerateArray().ToArray();
        Assert.Single(orders);
        Assert.Equal("guest@test.example", orders[0].GetProperty("owner").GetString());
        Assert.True(orders[0].GetProperty("guest").GetBoolean());
        Assert.Equal(JsonValueKind.Null, orders[0].GetProperty("payments")[0].GetProperty("proofUrl").ValueKind);
        Assert.Equal(1, result.GetProperty("requests").GetArrayLength());
        Assert.DoesNotContain("other@test.example", result.ToString());
        Assert.Null(await new WebsiteService(db).GuestRecords(GuestTracking.Hash("CCCCCCCCCCCC")));
    }

    [Fact]
    public async Task GuestOrdersReachTheBakeryButNotOtherCustomers()
    {
        await using var db = await Context();
        db.CustomerOrders.AddRange(Order(null, GuestTracking.Hash("AAAAAAAAAAAA"), "guest@test.example"), Order(3, null));
        await db.SaveChangesAsync();

        var staff = JsonSerializer.SerializeToElement(await new WebsiteService(db).Snapshot(2, "Staff"));
        var guestOrder = staff.GetProperty("orders").EnumerateArray().Single(o => o.GetProperty("guest").GetBoolean());
        Assert.Equal("guest@test.example", guestOrder.GetProperty("owner").GetString());

        var customer = JsonSerializer.SerializeToElement(await new WebsiteService(db).Snapshot(3, "Customer"));
        Assert.Single(customer.GetProperty("orders").EnumerateArray());
        Assert.DoesNotContain("guest@test.example", customer.ToString());

        var anonymous = JsonSerializer.SerializeToElement(await new WebsiteService(db).Snapshot(null, null));
        Assert.Equal(0, anonymous.GetProperty("orders").GetArrayLength());
    }

    [Fact]
    public void GuestActionsAreRecordedWithoutAnAccount()
    {
        var order = new CustomerOrder();
        WebsiteService.History(order, "Awaiting confirmation", null);
        WebsiteService.History(order, "Confirmed", 7);
        Assert.Equal("Changed by guest customer.", order.OrderStatusHistory.First().Notes);
        Assert.Equal("Changed by account 7.", order.OrderStatusHistory.Last().Notes);
    }
}
