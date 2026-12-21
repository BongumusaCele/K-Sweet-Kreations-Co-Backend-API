using K_Sweet_Kreations_Co_Backend_API.Data;
using K_Sweet_Kreations_Co_Backend_API.Dtos;
using K_Sweet_Kreations_Co_Backend_API.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace K_Sweet_Kreations_Co_Backend_API.Controllers;

[ApiController, Route("api/website/cake-menu"), Authorize(Roles = "Admin")]
public class CakeMenuController(ApplicationDbContext db) : ControllerBase
{
    [HttpPut]
    public async Task<IActionResult> Update(CakeMenuDto menu) => Ok(await CakeMenu.Save(db, menu));
}
