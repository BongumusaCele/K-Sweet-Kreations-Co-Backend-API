using System.ComponentModel.DataAnnotations;
using K_Sweet_Kreations_Co_Backend_API.Data;
using K_Sweet_Kreations_Co_Backend_API.Dtos;
using K_Sweet_Kreations_Co_Backend_API.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace K_Sweet_Kreations_Co_Tests;

public class CakeMenuTests
{
    [Fact]
    public void InitialMenuMatchesClientMenuAndValidation()
    {
        var menu = CakeMenu.Defaults();
        CakeMenu.Validate(menu);
        Assert.Equal(9, menu.Sizes.Count);
        Assert.Equal(4, menu.ClassicFlavours.Count);
        Assert.Equal(7, menu.ElevatedFlavours.Count);
        Assert.Equal(650, menu.Sizes[0].StartingPrice);
        Assert.Contains("heart", menu.Sizes[0].Note);
        Assert.Contains("additional charge", menu.ElevatedNote);
    }
    [Fact]
    public async Task SavedMenuPersistsAndStaleEditorsCannotOverwriteIt()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options;
        await using var first = new ApplicationDbContext(options);
        await first.Database.EnsureCreatedAsync();
        var old = await CakeMenu.Read(first);
        var edit = await CakeMenu.Read(first);
        edit.Sizes[0].Name = "Custom size";
        edit.ClassicFlavours.Add("New classic");
        var saved = await CakeMenu.Save(first, edit);
        Assert.NotEqual("initial", saved.Revision);
        await using var second = new ApplicationDbContext(options);
        var reloaded = await CakeMenu.Read(second);
        Assert.Equal("Custom size", reloaded.Sizes[0].Name);
        Assert.Contains("New classic", reloaded.ClassicFlavours);
        var error = await Assert.ThrowsAsync<WebsiteException>(() => CakeMenu.Save(second, old));
        Assert.Equal(409, error.Status);
    }
    [Fact]
    public void MenuRejectsDuplicatesWhitespaceAndMissingSizes()
    {
        var menu = CakeMenu.Defaults();
        menu.ElevatedFlavours.Add(menu.ClassicFlavours[0].ToUpperInvariant());
        Assert.Equal(400, Assert.Throws<WebsiteException>(() => CakeMenu.Validate(menu)).Status);
        menu = CakeMenu.Defaults(); menu.ClassicFlavours.Add(" ");
        Assert.Throws<WebsiteException>(() => CakeMenu.Validate(menu));
        menu = CakeMenu.Defaults(); menu.Sizes.Clear();
        Assert.Throws<WebsiteException>(() => CakeMenu.Validate(menu));
        menu = CakeMenu.Defaults(); menu.Sizes[0].StartingPrice = -1;
        Assert.Throws<WebsiteException>(() => CakeMenu.Validate(menu));
    }
    [Fact]
    public void FlavourAndFillingAreOptionalButDesignStillRequired()
    {
        var dto = new WebsiteRequestDto { Name = "Customer", Phone = "0821234567", Date = "2027-01-20", Time = "10:00", Size = "15 cm", Comments = "Birthday flowers" };
        Assert.True(Validator.TryValidateObject(dto, new ValidationContext(dto), [], true));
        dto.Comments = " ";
        Assert.False(Validator.TryValidateObject(dto, new ValidationContext(dto), [], true));
    }
    [Fact]
    public void SingletonMenuUsesAnExplicitKeyAndConcurrencyTokenOnBothProviders()
    {
        using var sql = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlServer("Server=localhost;Database=MetadataOnly;Trusted_Connection=True").Options);
        using var pg = new PostgresDbContext(new DbContextOptionsBuilder<PostgresDbContext>().UseNpgsql("Host=localhost;Database=MetadataOnly").Options);
        foreach (var db in new ApplicationDbContext[] { sql, pg })
        {
            var entity = db.Model.FindEntityType(typeof(K_Sweet_Kreations_Co_Backend_API.Models.CakeMenuSettings))!;
            Assert.Equal(Microsoft.EntityFrameworkCore.Metadata.ValueGenerated.Never, entity.FindProperty("Id")!.ValueGenerated);
            Assert.True(entity.FindProperty("Revision")!.IsConcurrencyToken);
        }
    }
}
