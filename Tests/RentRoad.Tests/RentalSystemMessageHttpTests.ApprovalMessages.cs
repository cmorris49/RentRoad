using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using RentRoad.Data;
using RentRoad.Models.Enums;
using RentRoad.Services.Messaging;
using Xunit;

namespace RentRoad.Tests;

/// <summary>
/// Verifies renter approval delivery through the real MVC, SignalR and persisted history boundaries.
/// </summary>
public sealed partial class RentalSystemMessageHttpTests
{
    /// <summary>
    /// Sends a trusted incoming approval through the existing owner workflow and skips duplicate live delivery on retry.
    /// </summary>
    /// <returns>Completion of real HTTP, WebSocket, unread and history assertions.</returns>
    [Fact]
    public async Task ApprovalMessage_RealOwnerWorkflowNotifiesRenterAndPreservesHistory()
    {
        var request = (await SubmitAsync()).Value!;
        using (var scope = host.Application.Services.CreateScope())
        {
            var messaging = scope.ServiceProvider.GetRequiredService<IMessagingService>();
            var initial = Assert.Single((await messaging.GetHistoryAsync(1, MessagingTestDatabase.User("owner"))).Value!.Messages);
            await messaging.MarkReadThroughAsync(1, MessagingTestDatabase.User("owner"), initial.MessageId);
        }

        await using var renterSocket = await renter.ConnectAsync();
        await using var ownerSocket = await owner.ConnectAsync();
        await renterSocket.InvokeAsync("JoinConversation", 1);
        var tokens = await owner.Client.GetFromJsonAsync<JsonElement>("/demo/__isolated/antiforgery");
        var form = new Dictionary<string, string>
        {
            [tokens.GetProperty("fieldName").GetString()!] = tokens.GetProperty("token").GetString()!
        };
        var path = $"/demo/rentals/{request.RentalRequestId}/approve";
        Assert.Equal(HttpStatusCode.Redirect, (await owner.Client.PostAsync(path, new FormUrlEncodedContent(form))).StatusCode);
        var firstHint = await renterSocket.NextEventAsync();
        var secondHint = await renterSocket.NextEventAsync();
        Assert.Equal(new[] { "ConversationUpdated", "MessageAvailable" },
            new[] { firstHint.GetProperty("target").GetString(), secondHint.GetProperty("target").GetString() }.Order());
        Assert.Equal("ConversationUpdated", (await ownerSocket.NextEventAsync()).GetProperty("target").GetString());
        Assert.Equal(1, (await renter.Client.GetFromJsonAsync<JsonElement>("/demo/messages/unread-count"))
            .GetProperty("data").GetProperty("unreadCount").GetInt32());
        Assert.Equal(0, (await owner.Client.GetFromJsonAsync<JsonElement>("/demo/messages/unread-count"))
            .GetProperty("data").GetProperty("unreadCount").GetInt32());
        var history = (await host.HistoryAsync("renter-a")).Value!.Messages;
        Assert.Equal(2, history.Count);
        Assert.Equal(RentalMessageEventType.RequestSubmitted, history[0].RentalEvent!.EventType);
        Assert.Equal(RentalMessageEventType.RequestApproved, history[1].RentalEvent!.EventType);
        Assert.True(history[0].MessageId < history[1].MessageId);
        Assert.False(history[1].IsMine);
        Assert.Null(history[1].ReadAtUtc);
        var page = await host.HistoryAsync("renter-a", new(1));
        Assert.Equal(history[1].MessageId, Assert.Single(page.Value!.Messages).MessageId);
        Assert.True(page.Value.HasMore);
        var previous = await host.HistoryAsync("renter-a", new(1, BeforeMessageId: history[1].MessageId));
        Assert.Equal(history[0].MessageId, Assert.Single(previous.Value!.Messages).MessageId);
        var html = await renter.Client.GetStringAsync("/demo/messages/1");
        Assert.Contains("has been approved!", html);
        Assert.Contains("Approved total (CAD): CA$36.00", html);
        Assert.Contains("Automatic message", html);
        Assert.Contains("&lt;script&gt;", html);
        Assert.DoesNotContain("<script>alert", html);
        Assert.DoesNotContain("message-row-system", html);
        Assert.DoesNotContain("rental-event-details", html);
        Assert.Contains($"transactions?tab=renting&amp;requestId={request.RentalRequestId}#rental-{request.RentalRequestId}", html);
        Assert.Equal(HttpStatusCode.Redirect, (await owner.Client.PostAsync(path, new FormUrlEncodedContent(form))).StatusCode);
        Assert.False(await renterSocket.HasEventAsync());
        Assert.False(await ownerSocket.HasEventAsync());
        using var finalScope = host.Application.Services.CreateScope();
        var database = finalScope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        Assert.Equal(2, await database.Messages.CountAsync());
        Assert.Equal(RentalStatus.Approved, (await database.RentalRequests.SingleAsync()).Status);
        var finalMessaging = finalScope.ServiceProvider.GetRequiredService<IMessagingService>();
        Assert.Equal(1, (await finalMessaging.MarkReadThroughAsync(1, MessagingTestDatabase.User(), history[1].MessageId)).Value!.NewlyReadCount);
        Assert.Equal(0, (await finalMessaging.GetUnreadCountAsync(MessagingTestDatabase.User())).Value);
    }
}
