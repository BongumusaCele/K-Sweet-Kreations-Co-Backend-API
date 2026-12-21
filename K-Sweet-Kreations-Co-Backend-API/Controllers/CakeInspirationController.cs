using System.ComponentModel.DataAnnotations;
using System.Data;
using System.Text.Json;
using K_Sweet_Kreations_Co_Backend_API.Data;
using K_Sweet_Kreations_Co_Backend_API.Models;
using K_Sweet_Kreations_Co_Backend_API.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace K_Sweet_Kreations_Co_Backend_API.Controllers;

public class InspirationDto
{
    [Range(1, int.MaxValue)] public int OrderId { get; set; }
    [Required, StringLength(150)] public string Title { get; set; } = "";
    [Required, StringLength(1000)] public string Description { get; set; } = "";
    [Required, StringLength(100)] public string Size { get; set; } = "";
    [Required, StringLength(100)] public string Servings { get; set; } = "";
    [Required, StringLength(100)] public string Flavour { get; set; } = "";
    [Required, StringLength(100)] public string Filling { get; set; } = "";
    public bool Published { get; set; }
    public bool PublicationApproved { get; set; }
}

[ApiController, Route("api/website/inspirations"), Authorize(Roles = "Admin")]
public class CakeInspirationController(ApplicationDbContext db, PrivateImageStore images) : ControllerBase
{
    [HttpPost, RequestSizeLimit(11 * 1024 * 1024)]
    public Task<IActionResult> Create([FromForm] InspirationDto dto, List<IFormFile> files) => Save(null, dto, files);
    [HttpPut("{id:int}"), RequestSizeLimit(11 * 1024 * 1024)]
    public Task<IActionResult> Update(int id, [FromForm] InspirationDto dto, List<IFormFile> files) => Save(id, dto, files);

    private async Task<IActionResult> Save(int? id, InspirationDto dto, List<IFormFile> files)
    {
        if (files.Count > 5) throw new WebsiteException(400, "Choose up to five finished-cake photographs.");
        if (dto.Published && !dto.PublicationApproved)
            throw new WebsiteException(400, "Confirm permission to publish these photographs and details.");
        var stored = new List<string>();
        try
        {
            await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable);
            var entry = id.HasValue ? await db.CakeInspirations.FindAsync(id.Value)
                ?? throw new WebsiteException(404, "Inspiration not found.") : new CakeInspiration();
            if (id.HasValue && entry.OrderId != dto.OrderId) throw new WebsiteException(400, "The source order cannot be changed.");
            var order = await db.CustomerOrders.Include(o => o.Payments).FirstOrDefaultAsync(o => o.OrderId == dto.OrderId)
                ?? throw new WebsiteException(404, "Order not found.");
            if (!order.QuotationId.HasValue || order.OrderStatus != "Collected" || WebsiteRules.Paid(order) < order.TotalAmount)
                throw new WebsiteException(400, "Choose a collected, fully paid custom order.");
            if (!id.HasValue && await db.CakeInspirations.AnyAsync(c => c.OrderId == dto.OrderId))
                throw new WebsiteException(409, "This order already has an inspiration entry. Edit it instead.");
            foreach (var file in files) stored.Add(await images.Save(file, "products"));
            if (stored.Count > 0) entry.ImagesJson = JsonSerializer.Serialize(stored.Select(n => $"/uploads/products/{n}"));
            if (JsonSerializer.Deserialize<string[]>(entry.ImagesJson)?.Length is not > 0)
                throw new WebsiteException(400, "Upload at least one finished-cake photograph.");
            entry.OrderId = dto.OrderId; entry.Title = dto.Title.Trim(); entry.Description = dto.Description.Trim();
            entry.Size = dto.Size.Trim(); entry.Servings = dto.Servings.Trim();
            entry.Flavour = dto.Flavour.Trim(); entry.Filling = dto.Filling.Trim();
            entry.PricePaid = order.TotalAmount;
            entry.Published = dto.Published; entry.PublicationApproved = dto.PublicationApproved;
            if (!id.HasValue) db.CakeInspirations.Add(entry);
            await db.SaveChangesAsync();
            await transaction.CommitAsync();
            return NoContent();
        }
        catch
        {
            foreach (var name in stored) await images.Delete("products", name);
            throw;
        }
    }
}
