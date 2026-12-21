using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
namespace K_Sweet_Kreations_Co_Backend_API.Models;

public class CakeInspiration
{
    public int Id { get; set; }
    public int OrderId { get; set; }
    public CustomerOrder Order { get; set; } = null!;
    [MaxLength(150)] public string Title { get; set; } = "";
    [MaxLength(1000)] public string Description { get; set; } = "";
    [MaxLength(100)] public string Size { get; set; } = "";
    [MaxLength(100)] public string Servings { get; set; } = "";
    [MaxLength(100)] public string Flavour { get; set; } = "";
    [MaxLength(100)] public string Filling { get; set; } = "";
    [Column(TypeName = "decimal(10,2)")] public decimal PricePaid { get; set; }
    public string ImagesJson { get; set; } = "[]";
    public bool Published { get; set; }
    public bool PublicationApproved { get; set; }
}
