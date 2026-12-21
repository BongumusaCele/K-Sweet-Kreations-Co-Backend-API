using System.ComponentModel.DataAnnotations;

namespace K_Sweet_Kreations_Co_Backend_API.Dtos;

public class CakeSizeOption
{
    [Required, StringLength(50)] public string Name { get; set; } = "";
    [Range(typeof(decimal), "0.01", "99999999.99", ParseLimitsInInvariantCulture = true, ConvertValueInInvariantCulture = true)] public decimal? StartingPrice { get; set; }
    [StringLength(100)] public string Servings { get; set; } = "";
    [StringLength(200)] public string Note { get; set; } = "";
}
public class CakeMenuDto
{
    [Required, StringLength(36)] public string Revision { get; set; } = "initial";
    [Required, MinLength(1), MaxLength(50)] public List<CakeSizeOption> Sizes { get; set; } = [];
    [Required, MaxLength(50)] public List<string> ClassicFlavours { get; set; } = [];
    [Required, MaxLength(50)] public List<string> ElevatedFlavours { get; set; } = [];
    [Required, StringLength(500)] public string ElevatedNote { get; set; } = "";
    [Required, StringLength(1000)] public string PricingNote { get; set; } = "";
}
