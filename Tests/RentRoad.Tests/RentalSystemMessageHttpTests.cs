using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using RentRoad.Data;
using RentRoad.Models;
using RentRoad.Services.Messaging;
using RentRoad.Services.Rentals;
using Xunit;

namespace RentRoad.Tests;

/// <summary>Renders the real request events and verifies deep-link authorization and actual SignalR delivery.</summary>
public sealed partial class RentalSystemMessageHttpTests : IAsyncLifetime
{
    private MessagingRealtimeHost host = null!;
    private RealtimeAccount renter = null!;
    private RealtimeAccount owner = null!;
    private DateOnly firstDay;

    /// <summary>Starts a disposable cookie-authenticated host and inserts future availability only in its private database.</summary>
    public async Task InitializeAsync()
    {
        host = await MessagingRealtimeHost.StartAsync(includeMvc: true, renderViews: true);
        renter = await host.AccountAsync("renter-a");
        owner = await host.AccountAsync("owner");
        using var scope = host.Application.Services.CreateScope();
        var database = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        firstDay = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(3);
        database.AvailabilityWindows.Add(new AvailabilityWindow { ListingId = 1, StartDate = firstDay, EndDate = firstDay.AddDays(20) });
        await database.Listings.Where(item => item.ListingId == 1).ExecuteUpdateAsync(setters =>
            setters.SetProperty(item => item.Title, "<script>alert('title')</script> & Camera"));
        await database.SaveChangesAsync();
    }

    /// <summary>Releases private cookies, the ephemeral server and the test-only database.</summary>
    public async Task DisposeAsync() { renter.Dispose(); owner.Dispose(); await host.DisposeAsync(); }

    /// <summary>Submits through the actual application service using only the scoped private fixture database.</summary>
    private async Task<RentalRequestServiceResult> SubmitAsync()
    {
        using var scope = host.Application.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<IRentalRequestService>().CreateAsync(
            MessagingTestDatabase.User(), new(1, firstDay, firstDay.AddDays(3)));
    }

    /// <summary>Renders distinct participant actions, safely encodes titles and opens the exact authorized history record.</summary>
    [Fact]
    public async Task Events_RenderSafeParticipantCardsAndDeepLinks()
    {
        var request = (await SubmitAsync()).Value!;
        var renterHtml = await renter.Client.GetStringAsync("/demo/messages/1");
        var ownerHtml = await owner.Client.GetStringAsync("/demo/messages/1");
        Assert.DoesNotContain("message-row-system", renterHtml);
        Assert.Contains("class=\"message-content\" data-rental-event-body", renterHtml);
        Assert.Contains("Automatic message", renterHtml);
        Assert.Contains("awaiting the owner", renterHtml);
        Assert.Contains("View My Rental", renterHtml);
        Assert.DoesNotContain(">Review Request</a>", renterHtml);
        Assert.Contains("Review Request", ownerHtml);
        Assert.DoesNotContain(">View My Rental</a>", ownerHtml);
        Assert.Contains("&lt;script&gt;", ownerHtml);
        Assert.DoesNotContain("<script>alert", ownerHtml);
        Assert.Contains("3 rental days", ownerHtml);
        Assert.Contains("CA$36.00", ownerHtml);
        Assert.Contains("Pending", ownerHtml);
        Assert.Contains($"/demo/rentals/transactions?tab=incoming&amp;requestId={request.RentalRequestId}#rental-{request.RentalRequestId}", ownerHtml);
        Assert.Contains($"/demo/rentals/transactions?tab=renting&amp;requestId={request.RentalRequestId}#rental-{request.RentalRequestId}", renterHtml);
        foreach (var (account, route) in new[] { (owner, "incoming"), (renter, "mine") })
        {
            var html = await account.Client.GetStringAsync($"/demo/rentals/{route}?requestId={request.RentalRequestId}&pageNumber=999");
            Assert.Contains($"id=\"rental-{request.RentalRequestId}\"", html);
            Assert.Contains($"data-rental-record=\"{request.RentalRequestId}\"", html);
        }
        using var outsider = await host.AccountAsync("other-owner");
        foreach (var route in new[] { "incoming", "mine" })
        {
            Assert.Equal(HttpStatusCode.NotFound, (await outsider.Client.GetAsync($"/demo/rentals/{route}?requestId={request.RentalRequestId}")).StatusCode);
        }
        Assert.Equal(HttpStatusCode.NotFound, (await renter.Client.GetAsync($"/demo/rentals/transactions?tab=incoming&requestId={request.RentalRequestId}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await owner.Client.GetAsync($"/demo/rentals/transactions?tab=renting&requestId={request.RentalRequestId}")).StatusCode);
        var count = await owner.Client.GetFromJsonAsync<JsonElement>("/demo/messages/unread-count");
        Assert.Equal(1, count.GetProperty("data").GetProperty("unreadCount").GetInt32());
    }

    /// <summary>Preserves the form-generated token through MVC and returns the original rental after owner decline.</summary>
    [Fact]
    public async Task Events_ActualFormPostAndRetry_KeepOneRequestAfterDecision()
    {
        var html = await renter.Client.GetStringAsync("/demo/listings/1/request");
        var token = System.Text.RegularExpressions.Regex.Match(html, "name=\"ClientRequestId\"[^>]*value=\"([^\"]+)\"").Groups[1].Value;
        Assert.True(Guid.TryParse(token, out _));
        var antiforgery = await renter.Client.GetFromJsonAsync<JsonElement>("/demo/__isolated/antiforgery");
        var form = new Dictionary<string, string>
        {
            [antiforgery.GetProperty("fieldName").GetString()!] = antiforgery.GetProperty("token").GetString()!,
            ["ClientRequestId"] = token,
            ["FirstDay"] = firstDay.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture),
            ["LastDay"] = firstDay.AddDays(2).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture)
        };
        Assert.Equal(HttpStatusCode.Redirect, (await renter.Client.PostAsync("/demo/listings/1/request", new FormUrlEncodedContent(form))).StatusCode);
        using (var scope = host.Application.Services.CreateScope())
        {
            var database = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var request = await database.RentalRequests.SingleAsync();
            Assert.Equal(Guid.Parse(token), request.ClientRequestId);
            var result = await scope.ServiceProvider.GetRequiredService<IRentalRequestService>().DeclineAsync(request.RentalRequestId, MessagingTestDatabase.User("owner"));
            Assert.True(result.IsSuccess);
        }
        Assert.Equal(HttpStatusCode.Redirect, (await renter.Client.PostAsync("/demo/listings/1/request", new FormUrlEncodedContent(form))).StatusCode);
        using var finalScope = host.Application.Services.CreateScope();
        var finalDatabase = finalScope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        Assert.Single(await finalDatabase.RentalRequests.ToListAsync());
        Assert.Single(await finalDatabase.Messages.ToListAsync());
    }

    /// <summary>Notifies the owner's device without requiring conversation membership and skips repeated request dispatch.</summary>
    [Fact]
    public async Task Events_NotifyOwnerInboxAfterCommit_WithoutDuplicateHints()
    {
        await using var socket = await owner.ConnectAsync();
        var request = await SubmitAsync();
        Assert.True(request.IsSuccess);
        var notification = await socket.NextEventAsync();
        Assert.Equal("ConversationUpdated", notification.GetProperty("target").GetString());
        Assert.Equal(1, notification.GetProperty("arguments")[0].GetProperty("conversationId").GetInt32());
        var history = await host.HistoryAsync("owner");
        Assert.NotNull(Assert.Single(history.Value!.Messages).RentalEvent);
        Assert.True((await SubmitAsync()).AlreadyPending);
        Assert.False(await socket.HasEventAsync());
    }

    /// <summary>Ignores spoofed event and author fields at the ordinary JSON send boundary.</summary>
    [Fact]
    public async Task Events_UserSendCannotCreateTrustedEvent()
    {
        var tokenResponse = await renter.Client.GetFromJsonAsync<JsonElement>("/demo/__isolated/antiforgery");
        var requestToken = tokenResponse.GetProperty("token").GetString();
        var headerName = tokenResponse.GetProperty("headerName").GetString();
        using var submission = new HttpRequestMessage(HttpMethod.Post, "/demo/messages/1/send")
        {
            Content = JsonContent.Create(new { content = "System · Rental request", clientMessageId = Guid.NewGuid(),
                senderId = "owner", rentalRequestId = 777, rentalEventType = 1, rentalEvent = new { status = "Approved" } })
        };
        submission.Headers.Add(headerName!, requestToken);
        using var response = await renter.Client.SendAsync(submission);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var saved = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(JsonValueKind.Null, saved.GetProperty("data").GetProperty("rentalEvent").ValueKind);
        Assert.True(saved.GetProperty("data").GetProperty("isMine").GetBoolean());
    }
}
