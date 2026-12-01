using System.Globalization;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.Extensions.Primitives;
using RentRoad.Controllers;
using RentRoad.Models;
using RentRoad.Models.Enums;
using RentRoad.Services.Listings;
using RentRoad.ViewModels.Listings;
using Xunit;

namespace RentRoad.Tests;

/// <summary>
/// Exercises thin availability MVC delegation, half-open DateOnly inputs, private display, and preserved feedback.
/// </summary>
public sealed class ListingAvailabilityMvcTests : IDisposable
{
    private readonly OwnerMvcTestContext mvc = new();
    private readonly AvailabilityServiceStub service = new();

    /// <summary>
    /// Releases only in-memory framework services.
    /// </summary>
    public void Dispose() => mvc.Dispose();

    /// <summary>
    /// Verifies owner snapshots expose periods and private reasons without unrelated entity/account information.
    /// </summary>
    [Fact]
    public async Task Index_ReturnsOwnerAvailabilityAndTrustedStatus()
    {
        service.Current.Status = ListingStatus.Archived;
        var view = Assert.IsType<ViewResult>(await Controller().IndexAsync(17));
        var model = Assert.IsType<ListingAvailabilityManagementViewModel>(view.Model);
        Assert.Equal("Index", view.ViewName);
        Assert.Equal(17, model.ListingId);
        Assert.True(model.CanEdit);
        Assert.Equal(new DateOnly(2027, 1, 1), Assert.Single(model.AvailabilityWindows).Period.EndDate);
        Assert.Equal("Private maintenance", Assert.Single(model.AvailabilityBlocks).Reason);
        Assert.Equal(23, model.AvailabilityWindows[0].WindowId);
        Assert.Equal(29, model.AvailabilityBlocks[0].BlockId);
        Assert.Null(model.StartDate);
        Assert.Null(model.Feedback);
        Assert.DoesNotContain("private-owner", JsonSerializer.Serialize(model));
        Assert.Equal("private-title", model.ListingTitle);
        Assert.Equal(new[] { "Read" }, service.Calls);
    }

    /// <summary>
    /// Verifies each mutation calls only its matching existing service operation and redirects to management on success.
    /// </summary>
    [Theory]
    [InlineData(ListingAvailabilityOperation.CreateWindow)]
    [InlineData(ListingAvailabilityOperation.UpdateWindow)]
    [InlineData(ListingAvailabilityOperation.RemoveWindow)]
    [InlineData(ListingAvailabilityOperation.ReplaceWindows)]
    [InlineData(ListingAvailabilityOperation.CreateBlock)]
    [InlineData(ListingAvailabilityOperation.UpdateBlock)]
    [InlineData(ListingAvailabilityOperation.RemoveBlock)]
    public async Task Mutations_UseExistingServicesAndPostRedirectGet(ListingAvailabilityOperation operation)
    {
        var controller = Controller();
        using var cancellation = new CancellationTokenSource();

        var result = Assert.IsType<RedirectToActionResult>(await InvokeAsync(controller, operation, cancellation.Token));

        Assert.Equal("Index", result.ActionName);
        Assert.Equal(17, result.RouteValues!["listingId"]);
        Assert.Equal(new[] { operation.ToString() }, service.Calls);
        Assert.Equal(17, service.ListingId);
        Assert.Same(controller.User, service.Principal);
        Assert.Equal(cancellation.Token, service.Token);
        if (operation is ListingAvailabilityOperation.CreateWindow or ListingAvailabilityOperation.UpdateWindow)
            Assert.Equal(Period().ToServicePeriod(), service.Period);
        if (operation is ListingAvailabilityOperation.CreateBlock or ListingAvailabilityOperation.UpdateBlock)
            Assert.Equal(Block().ToServiceBlock(), service.Block);
        if (operation == ListingAvailabilityOperation.ReplaceWindows)
            Assert.Equal(new[] { Period().ToServicePeriod() }, service.Replacement);
    }

    /// <summary>
    /// Verifies semantic date errors retain dates/reason and are mapped to editable fields rather than hiding failures in redirects.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DateValidation_PreservesSubmittedValuesAndFieldErrors(bool block)
    {
        service.WindowResult = ListingServiceResult<AvailabilityWindow>.Failure(ListingServiceStatus.ValidationFailed,
            new ListingValidationError("AvailabilityWindows[2]", "Start must precede end."));
        service.BlockResult = ListingServiceResult<AvailabilityBlock>.Failure(ListingServiceStatus.ValidationFailed,
            new ListingValidationError("AvailabilityBlocks", "Start must precede end."), new ListingValidationError("Reason", "Reason is too long."));
        var controller = Controller();
        var input = Block();

        var view = Assert.IsType<ViewResult>(block ? await controller.UpdateBlockAsync(17, 29, input) : await controller.UpdateWindowAsync(17, 23, input));

        Assert.Equal(400, view.StatusCode);
        var model = Assert.IsType<ListingAvailabilityManagementViewModel>(view.Model);
        Assert.Equal(input.StartDate, model.StartDate);
        Assert.Equal(input.LastDay, model.LastDay);
        Assert.Equal(input.Reason, model.Reason);
        Assert.Equal(block ? 29 : 23, model.Feedback!.RecordId);
        Assert.NotEmpty(controller.ModelState["LastDay"]!.Errors);
        if (block) Assert.NotEmpty(controller.ModelState["Reason"]!.Errors);
        Assert.Equal(ListingServiceStatus.ValidationFailed, model.Feedback.Status);
    }

    /// <summary>
    /// Verifies real MVC DateOnly binding rejects malformed or missing dates and never calls a write operation.
    /// </summary>
    [Theory]
    [InlineData("bad-date")]
    [InlineData("")]
    public async Task DateBindingFailures_KeepAttemptedValuesAndSkipWrites(string raw)
    {
        var controller = Controller();
        var input = new ListingAvailabilityBlockInputViewModel();
        Assert.False(await controller.TryUpdateModelAsync(input, "", Form(new()
            { ["StartDate"] = raw, ["LastDay"] = "2026-12-10", ["Reason"] = "Retained reason" })));

        var view = Assert.IsType<ViewResult>(await controller.CreateBlockAsync(17, input));

        Assert.Equal(400, view.StatusCode);
        Assert.Equal(new[] { "Read" }, service.Calls);
        Assert.Equal(raw, controller.ModelState["StartDate"]!.AttemptedValue);
        var model = Assert.IsType<ListingAvailabilityManagementViewModel>(view.Model);
        Assert.Null(model.StartDate);
        Assert.Equal(new DateOnly(2026, 12, 10), model.LastDay);
        Assert.Equal("Retained reason", model.Reason);
    }

    /// <summary>
    /// Verifies rental/state conflicts produce explicit feedback while keeping the proposed dates and trusted current status.
    /// </summary>
    [Theory]
    [InlineData(ListingServiceStatus.Conflict)]
    [InlineData(ListingServiceStatus.InvalidState)]
    public async Task Conflicts_Return409AndPreserveFeedback(ListingServiceStatus status)
    {
        service.WindowResult = ListingServiceResult<AvailabilityWindow>.Failure(status,
            new ListingValidationError("RentalRequests", "Existing rental coverage must be retained."));
        service.Current.Status = ListingStatus.Published;
        var controller = Controller();

        var view = Assert.IsType<ViewResult>(await controller.UpdateWindowAsync(17, 23, Period()));

        Assert.Equal(409, view.StatusCode);
        var model = Assert.IsType<ListingAvailabilityManagementViewModel>(view.Model);
        Assert.Equal(status, model.Feedback!.Status);
        Assert.Equal(ListingStatus.Published, model.Status);
        Assert.NotEmpty(controller.ModelState[string.Empty]!.Errors);
        Assert.Equal(Period().StartDate, model.StartDate);
    }

    /// <summary>
    /// Verifies replacement errors preserve proposed rows, including an explicit empty-set request.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Replacement_PreservesProposedRowsAndCollectionErrors(bool clear)
    {
        service.ReplacementResult = ListingServiceResult<Listing>.Failure(ListingServiceStatus.ValidationFailed,
            new ListingValidationError(clear ? "AvailabilityWindows" : "AvailabilityWindows[0]", "Invalid window configuration."));
        var input = new ListingAvailabilityReplacementViewModel { Windows = clear ? null : new() { Period() } };
        var controller = Controller();

        var view = Assert.IsType<ViewResult>(await controller.ReplaceWindowsAsync(17, input));

        Assert.Equal(400, view.StatusCode);
        var model = Assert.IsType<ListingAvailabilityManagementViewModel>(view.Model);
        Assert.Equal(clear ? 0 : 1, model.Windows.Count);
        Assert.Single(model.AvailabilityWindows);
        Assert.NotEmpty(controller.ModelState[clear ? "Windows" : "Windows[0]"]!.Errors);
        Assert.Equal(input.ToServicePeriods(), service.Replacement);
    }

    /// <summary>
    /// Verifies terminal authorization/missing results do not return any private block information.
    /// </summary>
    [Theory]
    [InlineData(ListingServiceStatus.Unauthenticated)]
    [InlineData(ListingServiceStatus.Forbidden)]
    [InlineData(ListingServiceStatus.NotFound)]
    public async Task AvailabilityActions_MapAuthorizationAndMissingOutcomes(ListingServiceStatus status)
    {
        service.ReadResult = ListingServiceResult<Listing>.Failure(status);
        service.ReplacementResult = ListingServiceResult<Listing>.Failure(status);
        service.WindowResult = ListingServiceResult<AvailabilityWindow>.Failure(status);
        service.BlockResult = ListingServiceResult<AvailabilityBlock>.Failure(status);
        foreach (var operation in Enum.GetValues<ListingAvailabilityOperation>())
        {
            var result = await InvokeAsync(Controller(), operation);
            if (status == ListingServiceStatus.Unauthenticated) Assert.IsType<ChallengeResult>(result);
            else if (status == ListingServiceStatus.Forbidden) Assert.IsType<ForbidResult>(result);
            else Assert.IsType<NotFoundResult>(result);
        }
        var read = await Controller().IndexAsync(17);
        Assert.IsNotType<ViewResult>(read);
    }

    /// <summary>
    /// Verifies invalid form submissions still require an owned snapshot before any private notes can be redisplayed.
    /// </summary>
    [Fact]
    public async Task InvalidForms_CannotExposeAnotherOwnersAvailability()
    {
        service.ReadResult = ListingServiceResult<Listing>.Failure(ListingServiceStatus.Forbidden);
        var controller = Controller();
        controller.ModelState.AddModelError("StartDate", "Invalid date.");
        Assert.IsType<ForbidResult>(await controller.UpdateWindowAsync(17, 23, Period()));
        Assert.Equal(new[] { "Read" }, service.Calls);
    }

    /// <summary>
    /// Verifies form binding ignores ownership, IDs, status, listing scalars, and other entity relationships.
    /// </summary>
    [Fact]
    public async Task AvailabilityBinding_PreventsOverpostingAndUsesRouteIds()
    {
        var fields = new Dictionary<string, string>
        {
            ["StartDate"] = "2026-12-01", ["LastDay"] = "2026-12-31", ["Reason"] = "Allowed private reason",
            ["OwnerId"] = "attacker", ["ListingId"] = "999", ["windowId"] = "999", ["blockId"] = "999",
            ["Status"] = "Published", ["Title"] = "Overwritten", ["DailyPriceCents"] = "1",
            ["Images[0].BlobName"] = "private-blob", ["CreatedAtUtc"] = "2000-01-01"
        };
        var controller = Controller();
        var input = new ListingAvailabilityBlockInputViewModel();
        Assert.True(await controller.TryUpdateModelAsync(input, "", Form(fields)));
        await controller.UpdateBlockAsync(17, 29, input);
        Assert.Equal(17, service.ListingId);
        Assert.Equal(29, service.RecordId);
        Assert.Same(controller.User, service.Principal);
        Assert.Equal("Allowed private reason", service.Block!.Reason);
        Assert.DoesNotContain("attacker", JsonSerializer.Serialize(service.Block));
        Assert.DoesNotContain("Overwritten", JsonSerializer.Serialize(service.Block));
    }

    /// <summary>
    /// Verifies replacement binding accepts only indexed period fields and cannot submit unrelated listing scalar updates.
    /// </summary>
    [Fact]
    public async Task ReplacementBinding_ForwardsOnlyDatePeriods()
    {
        var controller = Controller();
        var input = new ListingAvailabilityReplacementViewModel();
        Assert.True(await controller.TryUpdateModelAsync(input, "", Form(new()
        {
            ["Windows[0].StartDate"] = "2026-12-01", ["Windows[0].LastDay"] = "2026-12-31",
            ["Windows[0].ListingId"] = "999", ["Windows[0].AvailabilityWindowId"] = "999",
            ["Title"] = "Overwritten", ["OwnerId"] = "attacker"
        })));
        await controller.ReplaceWindowsAsync(17, input);
        Assert.Equal(new[] { Period().ToServicePeriod() }, service.Replacement);
        Assert.Equal(new[] { "ReplaceWindows" }, service.Calls);
    }

    /// <summary>
    /// Verifies cancellation is forwarded to reads and mutations without becoming a validation response.
    /// </summary>
    [Fact]
    public async Task AvailabilityActions_PropagateCancellation()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Controller().IndexAsync(17, cancellation.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => InvokeAsync(Controller(), ListingAvailabilityOperation.CreateWindow, cancellation.Token));
        Assert.Equal(cancellation.Token, service.Token);
    }

    /// <summary>
    /// Configures only isolated MVC request state, without application startup or Razor rendering.
    /// </summary>
    private ListingAvailabilityController Controller() => mvc.ConfigureController(new ListingAvailabilityController(service), "ListingAvailability");

    /// <summary>
    /// Invokes a selected mutation for shared delegation and terminal-outcome tests.
    /// </summary>
    private static Task<IActionResult> InvokeAsync(ListingAvailabilityController controller, ListingAvailabilityOperation operation,
        CancellationToken token = default) => operation switch
    {
        ListingAvailabilityOperation.CreateWindow => controller.CreateWindowAsync(17, Period(), token),
        ListingAvailabilityOperation.UpdateWindow => controller.UpdateWindowAsync(17, 23, Period(), token),
        ListingAvailabilityOperation.RemoveWindow => controller.RemoveWindowAsync(17, 23, token),
        ListingAvailabilityOperation.ReplaceWindows => controller.ReplaceWindowsAsync(17, new() { Windows = new() { Period() } }, token),
        ListingAvailabilityOperation.CreateBlock => controller.CreateBlockAsync(17, Block(), token),
        ListingAvailabilityOperation.UpdateBlock => controller.UpdateBlockAsync(17, 29, Block(), token),
        _ => controller.RemoveBlockAsync(17, 29, token)
    };

    /// <summary>
    /// Supplies an exact half-open period without time-zone or inclusive-end conversion.
    /// </summary>
    private static ListingAvailabilityWindowInputViewModel Period() => new() { StartDate = new(2026, 12, 1), LastDay = new(2026, 12, 31) };

    /// <summary>
    /// Supplies editable private block data using the same dates as a window input.
    /// </summary>
    private static ListingAvailabilityBlockInputViewModel Block() => new() { StartDate = new(2026, 12, 1), LastDay = new(2026, 12, 31), Reason = "Retained private reason" };

    /// <summary>
    /// Creates actual MVC form value providers using invariant ISO date input.
    /// </summary>
    private static FormValueProvider Form(Dictionary<string, string> fields) => new(BindingSource.Form,
        new FormCollection(fields.ToDictionary(pair => pair.Key, pair => new StringValues(pair.Value))), CultureInfo.InvariantCulture);
}
