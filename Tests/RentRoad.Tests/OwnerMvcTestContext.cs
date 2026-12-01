using System.Security.Claims;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using RentRoad.Controllers;
using RentRoad.Services.Listings;

namespace RentRoad.Tests;

/// <summary>
/// Supplies isolated MVC, policy, and anti-forgery services with ephemeral in-memory protection keys.
/// </summary>
internal sealed class OwnerMvcTestContext : IDisposable
{
    public ServiceProvider Services { get; }

    /// <summary>
    /// Registers framework services without web hosting, application configuration, persistent keys, or Azure access.
    /// </summary>
    public OwnerMvcTestContext()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddControllers().AddApplicationPart(typeof(MyListingsController).Assembly);
        services.AddMvcCore().AddViews();
        services.AddAuthentication();
        services.AddAuthorization();
        services.AddAntiforgery();
        services.AddDataProtection().UseEphemeralDataProtectionProvider();
        Services = services.BuildServiceProvider();
    }

    /// <summary>
    /// Constructs an owner controller with the trusted synthetic principal and nonpersistent TempData.
    /// </summary>
    public MyListingsController Controller(IListingService service, ClaimsPrincipal? user = null)
        => ConfigureController(new MyListingsController(service), "MyListings", user);

    /// <summary>
    /// Supplies request/route/TempData state for any isolated MVC controller under test.
    /// </summary>
    public T ConfigureController<T>(T controller, string controllerName, ClaimsPrincipal? user = null) where T : Microsoft.AspNetCore.Mvc.Controller
    {
        var context = HttpContext(user);
        controller.ControllerContext = new ControllerContext
        {
            HttpContext = context, RouteData = new RouteData(),
            ActionDescriptor = new ControllerActionDescriptor { ControllerName = controllerName }
        };
        controller.TempData = new TempDataDictionary(context, new EmptyTempDataProvider());
        return controller;
    }

    /// <summary>
    /// Builds an HTTPS request context entirely in memory.
    /// </summary>
    public DefaultHttpContext HttpContext(ClaimsPrincipal? user = null)
    {
        var context = new DefaultHttpContext { RequestServices = Services, User = user ?? Principal() };
        context.Request.Scheme = "https";
        context.Request.Host = new HostString("rentroad.invalid");
        return context;
    }

    /// <summary>
    /// Produces a synthetic authenticated Identity principal, never an application login or credential.
    /// </summary>
    public static ClaimsPrincipal Principal(string id = "owner") =>
        new(new ClaimsIdentity(new[] { new Claim(ClaimTypes.NameIdentifier, id) }, "TestIdentity"));

    /// <summary>
    /// Releases only the isolated framework service provider.
    /// </summary>
    public void Dispose() => Services.Dispose();

    /// <summary>
    /// Prevents ViewResult inspection from reading or writing cookie-backed TempData.
    /// </summary>
    private sealed class EmptyTempDataProvider : ITempDataProvider
    {
        /// <summary>
        /// Returns empty temporary state without reading cookies.
        /// </summary>
        public IDictionary<string, object> LoadTempData(HttpContext context) => new Dictionary<string, object>();

        /// <summary>
        /// Leaves persistence unused because no Razor views execute in these tests.
        /// </summary>
        public void SaveTempData(HttpContext context, IDictionary<string, object> values)
        {
        }
    }
}
