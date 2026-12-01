using System.Security.Claims;
using Microsoft.AspNetCore.Identity;
using RentRoad.Tests;
using RentRoad.Models;
using RentRoad.Models.Enums;
using RentRoad.Data;
using RentRoad.Services.Rentals;

var host = new PublicPagesHost { ConfigureServices = services =>
{
    services.AddScoped<IRentalRequestService, RentalRequestService>();
    services.AddScoped<IRentalManagementReadService, RentalManagementReadService>();
    services.AddSingleton<TimeProvider>(new Clock());
    services.AddTransient<IStartupFilter, PreviewIdentity>();
} };
await host.InitializeAsync();
using (var scope = host.Application.Services.CreateScope())
{
    var database = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
    database.Users.Add(new ApplicationUser { Id = "test-renter", DisplayName = "Preview renter" });
    foreach (var status in Enum.GetValues<RentalStatus>())
    {
        var first = status == RentalStatus.Pending ? 14 : status == RentalStatus.Active ? 8 : 10;
        database.RentalRequests.Add(new RentalRequest { RentalRequestId = 17 + (int)status, ListingId = 1, RenterId = "test-renter",
            StartDate = new(2026, 12, first), EndDate = new(2026, 12, first + 2), Status = status, DailyPriceAtRequestCents = 1250,
            TotalPriceCents = 2500, CreatedAtUtc = new DateTime(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc),
            DecisionAtUtc = status == RentalStatus.Pending ? null : new DateTime(2026, 12, 2, 12, 0, 0, DateTimeKind.Utc),
            CompletedAtUtc = status == RentalStatus.Completed ? new DateTime(2026, 12, 12, 12, 0, 0, DateTimeKind.Utc) : null });
    }
    await database.SaveChangesAsync();
}
Console.WriteLine("PRIVATE_PREVIEW=" + host.Client.BaseAddress);
try { await host.Application.WaitForShutdownAsync(); }
finally { await host.DisposeAsync(); }

/// <summary>Supplies deterministic UTC boundaries only within the disposable preview.</summary>
sealed class Clock : TimeProvider
{
    /// <summary>Returns a day with eligible activation and completion fixtures.</summary>
    public override DateTimeOffset GetUtcNow() => new(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);
}

/// <summary>Provides only synthetic owner/renter principals to this private visual fixture.</summary>
sealed class PreviewIdentity : IStartupFilter
{
    /// <summary>Selects the fixture role from the management page/action without changing real authentication.</summary>
    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
    {
        app.Use(async (context, continuation) =>
        {
            var owner = context.Request.Path.StartsWithSegments("/rentals/incoming") || context.Request.Path.Value?.EndsWith("/cancel") == false && context.Request.Method == "POST";
            context.User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimTypes.NameIdentifier, owner ? "test-owner" : "test-renter"), new Claim(ClaimTypes.Name, "Preview user") }, IdentityConstants.ApplicationScheme));
            await continuation();
        });
        next(app);
    };
}
