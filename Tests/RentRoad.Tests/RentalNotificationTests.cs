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
/// Verifies durable notification recipients, participant links, dispatch retries and lease handling.
/// </summary>
[Collection("Account and notification workflows")]
public sealed class RentalNotificationTests : AccountWorkflowTestBase
{
    /// <summary>
    /// Atomically creates one delivery per trusted event, sends only after commit and keeps retry identities stable.
    /// </summary>
    [Fact]
    public async Task Rentals_QueueExactRecipientsAndLinks_WithoutRetryDuplicates()
    {
        var input=new RentalRequestCreate(1,new(2027,1,5),new(2027,1,7),ClientRequestId:Guid.NewGuid());
        int requestId;
        using (var scope=host.Application.Services.CreateScope())
        {
            var rentals=scope.ServiceProvider.GetRequiredService<IRentalRequestService>();
            var result=await rentals.CreateAsync(OwnerMvcTestContext.Principal("test-renter"),input);
            Assert.True(result.IsSuccess);
            requestId=result.Value!.RentalRequestId;
            Assert.True((await rentals.CreateAsync(OwnerMvcTestContext.Principal("test-renter"),input)).IsSuccess);
            Assert.Empty(mail.Items);
            var db=scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            Assert.Single(await db.Messages.Where(m=>m.RentalRequestId==requestId).ToArrayAsync());
            Assert.Equal("test-owner",(await db.RentalEmailNotifications.SingleAsync()).RecipientId);
        }
        Assert.True(await DispatchAsync());
        Assert.False(await DispatchAsync());
        Assert.Equal("owner@example.test",Assert.Single(mail.Items).Recipient);
        Assert.Contains($"tab=incoming&requestId={requestId}#rental-{requestId}",mail.Items[0].Text);
        using (var scope=host.Application.Services.CreateScope())
        {
            var rentals=scope.ServiceProvider.GetRequiredService<IRentalRequestService>();
            Assert.True((await rentals.ApproveAsync(requestId,OwnerMvcTestContext.Principal("test-owner"))).IsSuccess);
            Assert.True((await rentals.ApproveAsync(requestId,OwnerMvcTestContext.Principal("test-owner"))).IsSuccess);
            Assert.Single(mail.Items);
            Assert.Equal(2,await scope.ServiceProvider.GetRequiredService<ApplicationDbContext>().RentalEmailNotifications.CountAsync());
        }
        Assert.True(await DispatchAsync());
        Assert.False(await DispatchAsync());
        Assert.Equal(2,mail.Items.Count);
        Assert.Equal("renter@example.test",mail.Items[1].Recipient);
        Assert.Contains($"tab=renting&requestId={requestId}#rental-{requestId}",mail.Items[1].Text);
        Assert.NotEqual(mail.Items[0].MessageId,mail.Items[1].MessageId);
    }

    /// <summary>
    /// Follows captured owner and renter email routes through sign-in while rejecting another participant's tab.
    /// </summary>
    [Fact]
    public async Task RentalEmailLinks_ResolveAfterAuthentication_AndKeepParticipantAuthorization()
    {
        await CreateRequestAsync();
        Assert.True(await DispatchAsync());
        var incoming = Link(Assert.Single(mail.Items));
        Assert.Equal("https://rentroad.example.test", incoming.GetLeftPart(UriPartial.Authority));
        using var anonymous = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { BaseAddress = host.Client.BaseAddress };
        using var challenge = await anonymous.GetAsync(incoming.PathAndQuery);
        Assert.Equal(HttpStatusCode.Redirect, challenge.StatusCode);
        Assert.Contains("/Identity/Account/Login", challenge.Headers.Location!.ToString());
        using var signedIn = await PostAsync(anonymous, challenge.Headers.Location!.PathAndQuery,
            new() { ["Input.Email"] = "owner@example.test", ["Input.Password"] = PASSWORD });
        Assert.Equal(HttpStatusCode.Redirect, signedIn.StatusCode);
        Assert.Equal(incoming.PathAndQuery, signedIn.Headers.Location!.OriginalString);
        Assert.Contains("data-rental-focus=\"true\"", await anonymous.GetStringAsync(signedIn.Headers.Location));
        int requestId;
        using (var scope = host.Application.Services.CreateScope())
        {
            requestId = (await scope.ServiceProvider.GetRequiredService<ApplicationDbContext>().RentalRequests.SingleAsync()).RentalRequestId;
            Assert.True((await scope.ServiceProvider.GetRequiredService<IRentalRequestService>()
                .ApproveAsync(requestId, OwnerMvcTestContext.Principal("test-owner"))).IsSuccess);
        }
        Assert.True(await DispatchAsync());
        var approval = Link(mail.Items[1]);
        using var renter = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { BaseAddress = host.Client.BaseAddress };
        renter.DefaultRequestHeaders.Add("X-Test-Renter", "true");
        Assert.Contains("data-rental-focus=\"true\"", await renter.GetStringAsync(approval.PathAndQuery));
        using var wrongAccount = await anonymous.GetAsync(approval.PathAndQuery);
        Assert.Equal(HttpStatusCode.NotFound, wrongAccount.StatusCode);
        using var wrongTab = await renter.GetAsync(incoming.PathAndQuery);
        Assert.Equal(HttpStatusCode.NotFound, wrongTab.StatusCode);
    }

    /// <summary>
    /// Bounds failures to five attempts while retaining the successful rental and authoritative message.
    /// </summary>
    [Fact]
    public async Task RentalDeliveryFailure_DoesNotUndoRental_AndRetriesAreBounded()
    {
        mail.Result=EmailSendResult.Unavailable;
        await CreateRequestAsync();
        for(var attempt=1;attempt<=5;attempt++)
        {
            Assert.True(await DispatchAsync());
            using var scope=host.Application.Services.CreateScope();
            var db=scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var item=await db.RentalEmailNotifications.SingleAsync();
            Assert.Equal(attempt,item.Attempts);
            Assert.Null(item.LeaseId);
            Assert.Null(item.SentAtUtc);
            item.NextAttemptAtUtc=DateTime.UnixEpoch;
            await db.SaveChangesAsync();
        }
        Assert.False(await DispatchAsync());
        Assert.Equal(5,mail.Items.Count);
        Assert.Single(mail.Items.Select(item=>item.MessageId).Distinct());
        using var read=host.Application.Services.CreateScope();
        var database=read.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        Assert.Equal(RentalEmailState.Exhausted,(await database.RentalEmailNotifications.SingleAsync()).State);
        Assert.Equal(RentalStatus.Pending,(await database.RentalRequests.SingleAsync()).Status);
        Assert.Single(await database.Messages.ToArrayAsync());
    }

    /// <summary>
    /// Resolves current verified Identity data at send time and suppresses unverified or forged recipients/events.
    /// </summary>
    [Theory]
    [InlineData("unverified")]
    [InlineData("wrong-recipient")]
    [InlineData("current-address")]
    public async Task RentalDelivery_ValidatesTrustedRecipientAtDispatch(string mode)
    {
        await CreateRequestAsync();
        using(var scope=host.Application.Services.CreateScope())
        {
            var db=scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var user=await db.Users.SingleAsync(u=>u.Id=="test-owner");
            if(mode=="unverified") user.EmailConfirmed=false;
            if(mode=="current-address") user.Email="new.owner@example.test";
            if(mode=="wrong-recipient") (await db.RentalEmailNotifications.SingleAsync()).RecipientId="test-renter";
            await db.SaveChangesAsync();
        }
        Assert.True(await DispatchAsync());
        if(mode=="current-address") Assert.Equal("new.owner@example.test",Assert.Single(mail.Items).Recipient);
        else Assert.Empty(mail.Items);
    }

    /// <summary>
    /// A disabled worker, historical event, ordinary chat or rejected action cannot create arbitrary outgoing mail.
    /// </summary>
    [Fact]
    public async Task HistoricalMessagesAndFailedActions_AreNotBackfilled()
    {
        using var scope=host.Application.Services.CreateScope();
        var options=scope.ServiceProvider.GetRequiredService<IOptions<OutboundEmailOptions>>().Value;
        options.RentalNotificationsEnabled=false;
        var rentals=scope.ServiceProvider.GetRequiredService<IRentalRequestService>();
        var result=await rentals.CreateAsync(OwnerMvcTestContext.Principal("test-renter"),new(1,new(2027,1,5),new(2027,1,7)));
        Assert.True(result.IsSuccess);
        var db=scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        Assert.Empty(await db.RentalEmailNotifications.ToArrayAsync());
        options.RentalNotificationsEnabled=true;
        Assert.False(await DispatchAsync());
        Assert.False((await rentals.ApproveAsync(result.Value!.RentalRequestId,OwnerMvcTestContext.Principal("test-renter"))).IsSuccess);
        var conversation=await db.Conversations.SingleAsync();
        db.Messages.Add(new() {ConversationId=conversation.ConversationId,SenderId="test-renter",Content="ordinary private chat",SentAtUtc=DateTime.UtcNow});
        await db.SaveChangesAsync();
        Assert.False(await DispatchAsync());
        Assert.Empty(mail.Items);
    }

    /// <summary>
    /// Leased deliveries cannot be claimed again by another normal polling worker.
    /// </summary>
    [Fact]
    public async Task RentalDelivery_RespectsActiveLease()
    {
        await CreateRequestAsync();
        using(var scope=host.Application.Services.CreateScope())
        {
            var db=scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var item=await db.RentalEmailNotifications.SingleAsync();
            item.LeaseId=Guid.NewGuid();item.LeaseExpiresAtUtc=DateTime.UtcNow.AddMinutes(3);
            await db.SaveChangesAsync();
        }
        Assert.False(await DispatchAsync());
        Assert.Empty(mail.Items);
    }

    /// <summary>
    /// Creates one committed trusted rental event through the production transactional service.
    /// </summary>
    private async Task CreateRequestAsync()
    {
        using var scope=host.Application.Services.CreateScope();
        var result=await scope.ServiceProvider.GetRequiredService<IRentalRequestService>().CreateAsync(OwnerMvcTestContext.Principal("test-renter"),new(1,new(2027,1,5),new(2027,1,7)));
        Assert.True(result.IsSuccess);
    }

    /// <summary>
    /// Processes an outbox item within its own request-independent scope.
    /// </summary>
    private async Task<bool> DispatchAsync()
    {
        using var scope=host.Application.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<RentalEmailDispatcher>().ProcessOneAsync();
    }

}
