using System.ComponentModel.DataAnnotations;

namespace K_Sweet_Kreations_Co_Backend_API.Models;

public class CakeMenuSettings
{
    [Key, System.ComponentModel.DataAnnotations.Schema.DatabaseGenerated(System.ComponentModel.DataAnnotations.Schema.DatabaseGeneratedOption.None)] public int Id { get; set; } = 1;
    [Required, MaxLength(36), ConcurrencyCheck] public string Revision { get; set; } = "";
    [Required] public string MenuJson { get; set; } = "";
}
