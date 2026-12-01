using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Localization;
using Microsoft.AspNetCore.Mvc;

namespace RentRoad.Controllers;

/// <summary>
/// Persists a supported interface language without accepting external return destinations.
/// </summary>
[AllowAnonymous]
[Route("language")]
public sealed class CultureController : Controller
{
    /// <summary>
    /// Saves the selected culture for future visits and returns to the current local page.
    /// </summary>
    /// <param name="culture">The supported English or French language identifier.</param>
    /// <param name="returnUrl">The optional local navigation destination.</param>
    /// <returns>A local redirect or a bad request for an unsupported language.</returns>
    [HttpPost]
    [ValidateAntiForgeryToken]
    public IActionResult Set([FromForm] string culture, [FromForm] string? returnUrl = null)
    {
        if (culture is not ("en" or "fr"))
        {
            return BadRequest();
        }

        Response.Cookies.Append(CookieRequestCultureProvider.DefaultCookieName,
            CookieRequestCultureProvider.MakeCookieValue(new RequestCulture(culture)), new CookieOptions
            {
                Expires = DateTimeOffset.UtcNow.AddYears(1),
                IsEssential = true,
                HttpOnly = true,
                Secure = Request.IsHttps,
                SameSite = SameSiteMode.Lax,
                Path = Request.PathBase.HasValue ? Request.PathBase.Value : "/"
            });
        return LocalRedirect(Url.IsLocalUrl(returnUrl) ? returnUrl! : Url.Content("~/"));
    }
}
