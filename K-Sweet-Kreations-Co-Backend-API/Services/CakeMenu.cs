using System.Text.Json;
using K_Sweet_Kreations_Co_Backend_API.Data;
using K_Sweet_Kreations_Co_Backend_API.Dtos;
using K_Sweet_Kreations_Co_Backend_API.Models;
using Microsoft.EntityFrameworkCore;

namespace K_Sweet_Kreations_Co_Backend_API.Services;

public static class CakeMenu
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    public static CakeMenuDto Defaults()
    {
        using var stream = typeof(CakeMenu).Assembly.GetManifestResourceStream("CakeMenuDefaults")!;
        return JsonSerializer.Deserialize<CakeMenuDto>(stream, Json)!;
    }
    public static async Task<CakeMenuDto> Read(ApplicationDbContext db)
    {
        var settings = await db.CakeMenuSettings.AsNoTracking().SingleOrDefaultAsync(s => s.Id == 1);
        if (settings == null) return Defaults();
        var menu = JsonSerializer.Deserialize<CakeMenuDto>(settings.MenuJson, Json)!;
        menu.Revision = settings.Revision;
        return menu;
    }
    public static void Validate(CakeMenuDto menu)
    {
        if (menu.Sizes == null || menu.Sizes.Count is < 1 or > 50 || menu.Sizes.Any(s => s == null))
            throw new WebsiteException(400, "Add between one and fifty cake sizes.");
        ValidateNames(menu.Sizes.Select(s => s.Name).ToList(), 50, "Cake sizes");
        foreach (var size in menu.Sizes)
        {
            size.Name = size.Name.Trim();
            size.Servings = (size.Servings ?? "").Trim();
            size.Note = (size.Note ?? "").Trim();
            if (size.Servings.Length > 100 || size.Note.Length > 200 || size.StartingPrice is <= 0 or > 99999999.99m)
                throw new WebsiteException(400, "Check cake size prices, serving guides and notes.");
        }
        ValidateNames(menu.ClassicFlavours, 100, "Classic flavours");
        ValidateNames(menu.ElevatedFlavours, 100, "Elevated flavours");
        var all = menu.ClassicFlavours.Concat(menu.ElevatedFlavours).Select(s => s.Trim()).ToList();
        if (all.Distinct(StringComparer.OrdinalIgnoreCase).Count() != all.Count)
            throw new WebsiteException(400, "Each flavour must appear only once, in either classic or elevated flavours.");
        menu.ClassicFlavours = menu.ClassicFlavours.Select(s => s.Trim()).ToList();
        menu.ElevatedFlavours = menu.ElevatedFlavours.Select(s => s.Trim()).ToList();
        menu.ElevatedNote = (menu.ElevatedNote ?? "").Trim();
        menu.PricingNote = (menu.PricingNote ?? "").Trim();
        if (menu.ElevatedNote.Length is < 1 or > 500 || menu.PricingNote.Length is < 1 or > 1000)
            throw new WebsiteException(400, "Provide the elevated-flavour and starting-price notes.");
    }
    private static void ValidateNames(List<string>? names, int length, string label)
    {
        if (names == null || names.Count > 50 || names.Any(s => string.IsNullOrWhiteSpace(s) || s.Trim().Length > length)
            || names.Select(s => s.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).Count() != names.Count)
            throw new WebsiteException(400, $"{label} must contain unique, nonblank names of up to {length} characters, with no more than fifty options.");
    }
    public static async Task<CakeMenuDto> Save(ApplicationDbContext db, CakeMenuDto menu)
    {
        Validate(menu);
        var settings = await db.CakeMenuSettings.SingleOrDefaultAsync(s => s.Id == 1);
        if ((settings?.Revision ?? "initial") != menu.Revision)
            throw new WebsiteException(409, "The cake menu changed in another session. Reload the latest menu before saving.");
        if (settings == null) { settings = new CakeMenuSettings(); db.CakeMenuSettings.Add(settings); }
        settings.Revision = Guid.NewGuid().ToString();
        menu.Revision = settings.Revision;
        settings.MenuJson = JsonSerializer.Serialize(menu, Json);
        try { await db.SaveChangesAsync(); }
        catch (DbUpdateConcurrencyException) { throw new WebsiteException(409, "The cake menu changed in another session. Reload the latest menu before saving."); }
        catch (DbUpdateException) { throw new WebsiteException(409, "The menu could not be saved. Reload the latest menu and try again."); }
        return menu;
    }
}
