using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using RentRoad.Controllers;
using RentRoad.Services.Messaging;
using RentRoad.ViewModels.Messaging;
using Xunit;

namespace RentRoad.Tests;

/// <summary>Verifies thin MVC forwarding, explicit status contracts, localized results and post-save notification sequencing.</summary>
public sealed class MessagingMvcTests
{
    /// <summary>Maps every service outcome while invoking notification only after successful persistence.</summary>
    [Theory]
    [InlineData(MessagingServiceStatus.Success, 200)]
    [InlineData(MessagingServiceStatus.Unauthenticated, 401)]
    [InlineData(MessagingServiceStatus.Forbidden, 403)]
    [InlineData(MessagingServiceStatus.NotFound, 404)]
    [InlineData(MessagingServiceStatus.ValidationFailed, 400)]
    [InlineData(MessagingServiceStatus.Conflict, 409)]
    [InlineData(MessagingServiceStatus.PersistenceFailed, 503)]
    [InlineData(MessagingServiceStatus.ConcurrencyFailed, 409)]
    public async Task Send_MapsServiceOutcomeAndNotifiesOnlyConfirmedSuccess(MessagingServiceStatus status, int expected)
    {
        var service = new MessagingMvcStub { Status = status }; var notifier = new MessagingNotifierSpy(service.Calls);
        var controller = Controller(service, notifier); var input = new MessageSendInputViewModel { Content = "  Exact\ntext  ", ClientMessageId = Guid.NewGuid() };
        using var cancellation = new CancellationTokenSource();
        var result = Assert.IsType<JsonResult>(await controller.SendAsync(1, input, cancellation.Token));
        var response = Assert.IsType<MessagingResponseViewModel<MessageViewModel>>(result.Value);
        Assert.Equal(expected, result.StatusCode); Assert.Equal(status.ToString(), response.Status);
        Assert.Equal(input.ToSubmission(), service.LastSubmission); Assert.Same(controller.User, service.LastUser); Assert.Equal(cancellation.Token, service.LastCancellation);
        if (status == MessagingServiceStatus.Success)
        {
            Assert.Equal(new[] { "Saved", "Notified" }, service.Calls); Assert.Same(service.LastSendResult, notifier.Result); Assert.Equal(cancellation.Token, notifier.Cancellation);
            Assert.Equal(input.ClientMessageId, response.Data!.ClientMessageId); Assert.True(response.IsSuccess);
        }
        else
        {
            Assert.Equal(0, notifier.Count); Assert.Null(response.Data); Assert.False(response.IsSuccess);
            var error = Assert.Single(response.Errors); Assert.Equal(SharedResource.Get(error.ResourceKey), error.Message);
        }
    }

    /// <summary>Keeps saved HTTP success intact when the existing notifier reports unavailable delivery.</summary>
    [Fact]
    public async Task Send_PreservesSavedSuccessWhenRealtimeIsUnavailable()
    {
        var service = new MessagingMvcStub(); var notifier = new MessagingNotifierSpy(service.Calls) { Outcome = MessageRealtimeNotificationStatus.Unavailable };
        var result = Assert.IsType<JsonResult>(await Controller(service, notifier).SendAsync(1, new() { Content = "Saved", ClientMessageId = Guid.NewGuid() }));
        var body = Assert.IsType<MessagingResponseViewModel<MessageViewModel>>(result.Value);
        Assert.Equal(200, result.StatusCode); Assert.True(body.IsSuccess); Assert.Equal("Unavailable", body.NotificationStatus); Assert.NotNull(body.Data);
    }

    /// <summary>Forwards repeated-success flags to the notifier's established suppression contract rather than fabricating a new save.</summary>
    [Fact]
    public async Task Send_PreservesAlreadyAppliedAndOriginalToken()
    {
        var service = new MessagingMvcStub { AlreadyApplied = true }; var notifier = new MessagingNotifierSpy { Outcome = MessageRealtimeNotificationStatus.Skipped };
        var token = Guid.NewGuid(); var result = Assert.IsType<JsonResult>(await Controller(service, notifier).SendAsync(1, new() { Content = "Saved", ClientMessageId = token }));
        var body = Assert.IsType<MessagingResponseViewModel<MessageViewModel>>(result.Value);
        Assert.True(body.AlreadyApplied); Assert.Equal(token, body.Data!.ClientMessageId); Assert.True(notifier.Result!.AlreadyApplied); Assert.Equal("Skipped", body.NotificationStatus);
    }

    /// <summary>Never calls persistence or notification after malformed HTTP binding, and does not echo framework diagnostic strings.</summary>
    [Fact]
    public async Task InvalidBinding_IsSanitizedAndStopsServiceCalls()
    {
        var service = new MessagingMvcStub(); var notifier = new MessagingNotifierSpy(); var controller = Controller(service, notifier);
        controller.ModelState.AddModelError("$.clientMessageId", "PRIVATE-SQL-DIAGNOSTIC");
        var result = Assert.IsType<JsonResult>(await controller.SendAsync(1, new() { Content = "PRIVATE-BODY" }));
        var body = Assert.IsType<MessagingResponseViewModel<object>>(result.Value); Assert.Equal(400, result.StatusCode);
        var error = Assert.Single(body.Errors); Assert.Equal("ClientMessageId", error.Field); Assert.Equal(SharedResource.Get(error.ResourceKey), error.Message);
        Assert.DoesNotContain("PRIVATE", error.Message); Assert.Empty(service.Calls); Assert.Equal(0, notifier.Count);
    }

    /// <summary>Produces a strongly typed empty inbox while forwarding page arguments rather than reimplementing pagination.</summary>
    [Fact]
    public async Task Inbox_PreparesModelAndPreservesPageContext()
    {
        var service = new MessagingMvcStub(); var result = Assert.IsType<ViewResult>(await Controller(service, new()).IndexAsync(3, 4));
        Assert.Equal("Index", result.ViewName); var model = Assert.IsType<MessagingInboxViewModel>(result.Model);
        Assert.Equal(new ConversationInboxParameters(3, 4), service.InboxParameters); Assert.Empty(model.Conversations); Assert.Equal(3, model.PageNumber);
        Assert.Equal(4, model.PageSize); Assert.Equal(0, model.TotalPages);
    }

    /// <summary>Does not retrieve history or prepare a private page when context authorization fails.</summary>
    [Fact]
    public async Task Conversation_StopsBeforeHistoryOnAuthorizationFailure()
    {
        var service = new MessagingMvcStub { Status = MessagingServiceStatus.NotFound };
        var result = Assert.IsType<JsonResult>(await Controller(service, new()).ConversationAsync(1));
        Assert.Equal(404, result.StatusCode); Assert.Equal(new[] { "Context" }, service.Calls);
    }

    /// <summary>Does not render partial data or report an empty history when its dependency actually failed.</summary>
    [Fact]
    public async Task Conversation_ReportsHistoryDependencyFailure()
    {
        var service = new MessagingMvcStub { HistoryStatus = MessagingServiceStatus.PersistenceFailed };
        var result = Assert.IsType<JsonResult>(await Controller(service, new()).ConversationAsync(1));
        Assert.Equal(503, result.StatusCode); Assert.Equal(new[] { "Context", "History" }, service.Calls);
    }

    /// <summary>Preserves opaque start failures and trusted redirect IDs while accepting only a listing identifier.</summary>
    [Fact]
    public async Task Start_UsesListingAndPrincipalWithTrustedPrgDestination()
    {
        var service = new MessagingMvcStub { AlreadyExists = true }; var controller = Controller(service, new());
        var result = Assert.IsType<RedirectToActionResult>(await controller.StartAsync(new() { ListingId = 2 }));
        Assert.Equal("Conversation", result.ActionName); Assert.Equal(1, result.RouteValues!["conversationId"]); Assert.Equal(2, service.LastListingId); Assert.Same(controller.User, service.LastUser);
    }

    /// <summary>Forwards keyset inputs unchanged and preserves read operations as distinct explicit calls.</summary>
    [Fact]
    public async Task Reads_ForwardCursorsAndObservedBoundariesWithoutNotifications()
    {
        var service = new MessagingMvcStub(); var notifier = new MessagingNotifierSpy(); var controller = Controller(service, notifier);
        await controller.HistoryAsync(1, 4, null, 7); Assert.Equal(new MessageHistoryParameters(4, null, 7), service.HistoryParameters);
        var read = Assert.IsType<JsonResult>(await controller.ReadAsync(1, new() { ThroughMessageId = 7 }));
        Assert.Equal(7, Assert.IsType<MessagingResponseViewModel<MessageReadViewModel>>(read.Value).Data!.ThroughMessageId); Assert.Equal(0, notifier.Count);
    }

    /// <summary>Propagates request cancellation rather than notifying or manufacturing a successful result.</summary>
    [Fact]
    public async Task CanceledService_DoesNotNotify()
    {
        var service = new MessagingMvcStub { ThrowCancellation = true }; var notifier = new MessagingNotifierSpy(); using var cancellation = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Controller(service, notifier).SendAsync(1, new() { Content = "Pending", ClientMessageId = Guid.NewGuid() }, cancellation.Token));
        Assert.Equal(0, notifier.Count); Assert.Equal(cancellation.Token, service.LastCancellation);
    }

    /// <summary>Creates a unit MVC boundary using only a trusted synthetic principal and standard antiforgery options.</summary>
    private static MessagesController Controller(MessagingMvcStub service, MessagingNotifierSpy notifier) => new(service, notifier, Options.Create(new AntiforgeryOptions()))
    {
        ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { User = MessagingTestDatabase.User() } }
    };
}
