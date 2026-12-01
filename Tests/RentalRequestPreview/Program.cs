using System.Security.Claims;
using Microsoft.AspNetCore.Identity;
using RentRoad.Tests;
using RentRoad.Models;
using RentRoad.Data;
using RentRoad.Services.Rentals;

var host = new PublicPagesHost { ConfigureServices = services =>
{
    services.AddScoped<IRentalRequestService, RentalRequestService>();
    services.AddTransient<IStartupFilter, RenterFilter>();
} };
await host.InitializeAsync();
using (var scope = host.Application.Services.CreateScope())
{
    var database = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
    database.Users.Add(new ApplicationUser { Id = "test-renter", DisplayName = "Preview renter" });
    await database.SaveChangesAsync();
}
Console.WriteLine("PRIVATE_PREVIEW=" + host.Client.BaseAddress);
try { await host.Application.WaitForShutdownAsync(); }
finally { await host.DisposeAsync(); }

/// <summary>Provides a synthetic renter solely inside this private loopback preview.</summary>
sealed class RenterFilter : IStartupFilter
{
    /// <summary>Sets a test principal without authenticating any real user or changing application startup.</summary>
    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
    {
        app.Use(async (context, continuation) =>
        {
            context.User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimTypes.NameIdentifier, "test-renter"), new Claim(ClaimTypes.Name, "Preview renter") }, IdentityConstants.ApplicationScheme));
            await continuation();
        });
        next(app);
    };
}
