using System.Net;
using System.Security.Claims;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using RentRoad.Data;
using RentRoad.Models;
using RentRoad.Models.Enums;
using RentRoad.Services.Accounts;
using RentRoad.Services.Email;
using RentRoad.Services.Listings;
using RentRoad.Services.Messaging;
using RentRoad.Services.Rentals;
using RentRoad.Services.Storage;
using Xunit;

namespace RentRoad.Tests;

/// <summary>
/// Shares isolated browser/test infrastructure with production account, rental and listing implementations.
/// </summary>
public static class AccountWorkflowFixture
{
    /// <summary>
    /// Creates a private test host, never running production startup or resolving SMTP secrets.
    /// </summary>
    public static PublicPagesHost Host(InMemoryListingImageStorage storage,CapturedEmailSender mail)=>new()
    {
        ConfigureServices=services=>
        {
            services.AddScoped<ApplicationDbContext>(_=>
            {
                var connection=new SqliteConnection(storage.ConnectionString);
                connection.Open();
                connection.CreateCollation("Latin1_General_100_BIN2",string.CompareOrdinal);
                return new ListingTestDbContext(new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection,contextOwnsConnection:true).Options);
            });
            services.AddMessagingRealtime();
            services.AddSingleton<IOptions<BlobImageStorageOptions>>(Options.Create(new BlobImageStorageOptions()));
            services.AddSingleton<IBlobImageStorageService>(storage);
            services.AddScoped<IListingImageService,ListingImageService>();
            services.AddScoped<IRentalRequestService,RentalRequestService>();
            services.AddScoped<IRentalManagementReadService,RentalManagementReadService>();
            services.AddSingleton<IOutboundEmailSender>(mail);
            services.Configure<OutboundEmailOptions>(options=>
            {
                options.Enabled=true;options.RentalNotificationsEnabled=true;
                options.PublicOrigin="https://rentroad.example.test";
            });
            var worker=services.Single(item=>item.ImplementationType==typeof(RentalEmailWorker));
            services.Remove(worker);
        },
        ConfigureApplication=app=>
        {
            app.MapGet("/__task13e/state",async (ApplicationDbContext db)=>new {listings=await db.Listings.Select(item=>new {item.ListingId,item.Status,item.Title}).ToArrayAsync(),images=await db.ListingImages.Select(item=>new {item.ListingId,item.ListingImageId,item.IsPrimary,item.DisplayOrder}).ToArrayAsync(),windows=await db.AvailabilityWindows.Select(item=>new {item.ListingId,item.AvailabilityWindowId,item.StartDate,item.EndDate}).ToArrayAsync()});
            app.MapGet("/__task13e/fault",(int? delay)=>{storage.DelayMilliseconds=delay??0;return "private fixture";});
            app.MapGet("/__task13e/mail",()=>mail.Items.Select(item=>new {item.Recipient,item.Subject,item.Text}));
        }
    };

    /// <summary>
    /// Prepares synthetic password accounts exclusively in the private fixture database.
    /// </summary>
    public static async Task SeedAsync(PublicPagesHost host)
    {
        using var scope=host.Application.Services.CreateScope();
        var users=scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var owner=(await users.FindByIdAsync("test-owner"))!;
        owner.UserName="owner.name";owner.Email="owner@example.test";owner.EmailConfirmed=true;
        Assert.True((await users.UpdateAsync(owner)).Succeeded);
        Assert.True((await users.AddPasswordAsync(owner,AccountWorkflowTestBase.PASSWORD)).Succeeded);
        var db=scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var window=await db.AvailabilityWindows.SingleAsync(item=>item.ListingId==1);
        window.EndDate=new(2027,7,1);
        await db.SaveChangesAsync();
        Assert.True((await users.CreateAsync(new() {Id="test-renter",UserName="renter.name",DisplayName="Renter",Email="renter@example.test",EmailConfirmed=true},AccountWorkflowTestBase.PASSWORD)).Succeeded);
    }
}
