using System.Net;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using RentRoad.Data;
using RentRoad.Models;
using RentRoad.Models.Enums;
using RentRoad.Services.Listings;
using RentRoad.Services.Rentals;
using Xunit;

namespace RentRoad.Tests;

/// <summary>
/// Verifies real editor persistence, inclusive dates, stable window identities and reservation protection.
/// </summary>
public sealed class ListingEditorAvailabilityTests : IAsyncLifetime
{
    private readonly InMemoryListingImageStorage storage=new();
    private PublicPagesHost host=null!;
    private HttpClient owner=null!;

    /// <summary>
    /// Creates only private application fixtures and synthetic account principals.
    /// </summary>
    public async Task InitializeAsync()
    {
        host=AccountWorkflowFixture.Host(storage,new CapturedEmailSender());
        await host.InitializeAsync();
        await AccountWorkflowFixture.SeedAsync(host);
        owner=new HttpClient(new HttpClientHandler {AllowAutoRedirect=false}) {BaseAddress=host.Client.BaseAddress};
        owner.DefaultRequestHeaders.Add("X-Test-Owner","true");
    }

    /// <summary>
    /// Releases the isolated relational fixture after shutting down its host.
    /// </summary>
    public async Task DisposeAsync(){owner.Dispose();await host.DisposeAsync();storage.Dispose();}

    /// <summary>
    /// A draft needs at least one complete valid range and cannot silently save duplicates or overlaps.
    /// </summary>
    [Theory]
    [InlineData("empty")]
    [InlineData("missing-end")]
    [InlineData("reversed")]
    [InlineData("duplicate")]
    [InlineData("overlap")]
    public async Task SaveDraft_RejectsInvalidRangesWithoutCreatingListing(string mode)
    {
        using var scope=host.Application.Services.CreateScope();
        var db=scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var before=await db.Listings.CountAsync();
        var editor=scope.ServiceProvider.GetRequiredService<ListingEditorService>();
        var principal=OwnerMvcTestContext.Principal("test-owner");
        var opened=await editor.OpenAsync(principal,null,null);
        var ranges=mode switch
        {
            "empty"=>Array.Empty<ListingAvailabilityPeriod>(),
            "missing-end"=>new[]{new ListingAvailabilityPeriod(new(2027,1,1),default)},
            "reversed"=>new[]{new ListingAvailabilityPeriod(new(2027,1,5),new(2027,1,1))},
            "duplicate"=>new[]{new ListingAvailabilityPeriod(new(2027,1,1),new(2027,1,10)),new(new(2027,1,1),new(2027,1,10))},
            _=>new[]{new ListingAvailabilityPeriod(new(2027,1,1),new(2027,1,10)),new(new(2027,1,9),new(2027,1,12))}
        };
        var result=await editor.SaveAsync(opened.Value!.Token,principal,new() {Title="draft",AvailabilityWindows=ranges});
        Assert.Equal(ListingServiceStatus.ValidationFailed,result.Status);
        Assert.Equal(before,await db.Listings.CountAsync());
    }

    /// <summary>
    /// One inclusive same-day range persists automatically without the add-another action and can publish after review.
    /// </summary>
    [Fact]
    public async Task FirstRange_SaveReviewPublish_PreservesInclusiveDatesAndIdentity()
    {
        var values=new Dictionary<string,string> {["Title"]="One day camera",["Description"]="Fixture description",["Category"]="Cameras",["Condition"]="Good",["DailyPriceCad"]="12.50",["PickupArea"]="Vancouver",["DateRanges[0].StartDate"]="2027-01-05",["DateRanges[0].LastDay"]="2027-01-05"};
        var opened=JsonNode.Parse(await owner.GetStringAsync("/my/listings/editor/session"))!;
        var token=opened["state"]!["token"]!.GetValue<string>();
        using var saved=await AccountWorkflowTestBase.PostAsync(owner,"/my/listings/create",values);
        Assert.Equal(HttpStatusCode.Redirect,saved.StatusCode);
        var id=int.Parse(saved.Headers.Location!.ToString().Split('/')[3]);
        int windowId;
        using(var scope=host.Application.Services.CreateScope())
        {
            var db=scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var item=await db.AvailabilityWindows.SingleAsync(window=>window.ListingId==id);
            windowId=item.AvailabilityWindowId;
            Assert.Equal(new DateOnly(2027,1,5),item.StartDate);
            Assert.Equal(new DateOnly(2027,1,6),item.EndDate);
            db.ListingImages.Add(new() {ListingId=id,ContainerName="fixture",BlobName="fixture.png",ContentType="image/png",SizeBytes=8,IsPrimary=true,CreatedAtUtc=DateTime.UtcNow});
            await db.SaveChangesAsync();
        }
        var review=await owner.GetStringAsync($"/my/listings/{id}/review");
        Assert.Contains("Confirm",review);
        using var scope2=host.Application.Services.CreateScope();
        var editor=scope2.ServiceProvider.GetRequiredService<ListingEditorService>();
        var principal=OwnerMvcTestContext.Principal("test-owner");
        var session=await editor.OpenAsync(principal,id,null);
        var listing=session.Value!.Listing!;
        var reviewed=await editor.ReviewAsync(session.Value!.Token,principal,RentRoad.ViewModels.Listings.ListingFormViewModel.FromListing(listing).ToServiceUpdate());
        Assert.True(reviewed.IsSuccess);
        Assert.True((await editor.ConfirmAsync(session.Value.Token,reviewed.Value!.Nonce!,principal)).IsSuccess);
        var read=scope2.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        Assert.Equal(ListingStatus.Published,(await read.Listings.SingleAsync(item=>item.ListingId==id)).Status);
        Assert.Equal(windowId,(await read.AvailabilityWindows.SingleAsync(item=>item.ListingId==id)).AvailabilityWindowId);
    }

    /// <summary>
    /// Existing ranges update by stable identity; repeated saves cannot duplicate windows, reservations or history.
    /// </summary>
    [Fact]
    public async Task ExistingRanges_KeepStableIds_AndRejectForeignIdsAndReservationLoss()
    {
        using var scope=host.Application.Services.CreateScope();
        var db=scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var principal=OwnerMvcTestContext.Principal("test-owner");
        var listings=scope.ServiceProvider.GetRequiredService<IListingService>();
        var rentals=scope.ServiceProvider.GetRequiredService<IRentalRequestService>();
        var request=await rentals.CreateAsync(OwnerMvcTestContext.Principal("test-renter"),new(1,new(2027,1,5),new(2027,1,7)));
        Assert.True((await rentals.ApproveAsync(request.Value!.RentalRequestId,principal)).IsSuccess);
        var listing=(await scope.ServiceProvider.GetRequiredService<ListingEditorService>().OpenAsync(principal,1,null)).Value!.Listing!;
        var originalId=Assert.Single(listing.AvailabilityWindows).AvailabilityWindowId;
        var input=RentRoad.ViewModels.Listings.ListingFormViewModel.FromListing(listing);
        input.DateRanges![0].LastDay=new(2027,1,31);
        input.DateRanges.Add(new() {StartDate=new(2027,3,1),LastDay=new(2027,3,31)});
        Assert.True((await listings.UpdateAsync(1,principal,input.ToServiceUpdate())).IsSuccess);
        var updated=(await scope.ServiceProvider.GetRequiredService<ListingEditorService>().OpenAsync(principal,1,null)).Value!.Listing!;
        Assert.Equal(originalId,updated.AvailabilityWindows.Single(item=>item.StartDate==new DateOnly(2026,12,1)).AvailabilityWindowId);
        input=RentRoad.ViewModels.Listings.ListingFormViewModel.FromListing(updated);
        Assert.True((await listings.UpdateAsync(1,principal,input.ToServiceUpdate())).IsSuccess);
        Assert.Equal(2,await db.AvailabilityWindows.CountAsync(item=>item.ListingId==1));
        input.DateRanges![0].WindowId=(await db.AvailabilityWindows.FirstAsync(item=>item.ListingId==2)).AvailabilityWindowId;
        Assert.False((await listings.UpdateAsync(1,principal,input.ToServiceUpdate())).IsSuccess);
        input=RentRoad.ViewModels.Listings.ListingFormViewModel.FromListing(updated);
        input.DateRanges!.RemoveAll(item=>item.WindowId==originalId);
        Assert.False((await listings.UpdateAsync(1,principal,input.ToServiceUpdate())).IsSuccess);
        Assert.Equal(2,await db.AvailabilityWindows.CountAsync(item=>item.ListingId==1));
        Assert.Equal(RentalStatus.Approved,(await db.RentalRequests.SingleAsync()).Status);
        Assert.Equal(2,await db.Messages.CountAsync());
    }
}
